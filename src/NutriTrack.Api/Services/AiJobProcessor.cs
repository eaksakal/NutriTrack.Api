using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NutriTrack.Api.Contracts.Ai;
using NutriTrack.Api.Contracts.Meals;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;

namespace NutriTrack.Api.Services;

/// <summary>
/// Verarbeitet genau einen faelligen KI-Auftrag je Aufruf. Der Worker ruft das in einer Schleife
/// auf, die Tests direkt - so bleibt jeder Lauf deterministisch pruefbar.
///
/// Der KI-Aufruf laeuft AUSSERHALB jeder Transaktion: er dauert bis zu 90 s, und SQLite hat einen
/// einzigen Schreiber. Geschrieben wird davor (Processing) und danach (Ergebnis), jeweils kurz.
/// </summary>
public class AiJobProcessor(
    AppDbContext db,
    AiMealAssistant assistant,
    AiProviderFactory providerFactory,
    AiFailureRecorder recorder,
    TimeProvider timeProvider,
    ILogger<AiJobProcessor> logger)
{
    public const int MaxMessages = 10;
    private const decimal MaxQuantityInGrams = 10000m;
    private const int MaxErrorLength = 200;

    /// <summary>Nach so langer erfolgloser Wartezeit gibt der Worker auf (Status Failed).</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

    /// <summary>Wartezeit, wenn gar kein Anbieter eingerichtet ist. Kein Fehlschlag: der
    /// Betreiber kann ihn jederzeit unter /admin nachtragen.</summary>
    private static readonly TimeSpan NotConfiguredDelay = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string SerializeMessages(IEnumerable<ChatMessage> messages) =>
        JsonSerializer.Serialize(messages, Json);

    public static List<ChatMessage> DeserializeMessages(string json) =>
        JsonSerializer.Deserialize<List<ChatMessage>>(json, Json) ?? [];

    /// <summary>Haengt eine Nachricht an und behaelt die juengsten <see cref="MaxMessages"/>.</summary>
    public static string AppendMessage(string json, string role, string text)
    {
        var messages = DeserializeMessages(json);
        messages.Add(new ChatMessage { Role = role, Text = text });
        return SerializeMessages(messages.TakeLast(MaxMessages));
    }

    /// <summary>
    /// Backoff nach dem n-ten Fehlschlag: 1, 5, 15, 30 min, danach stuendlich. Ein Ausfall von
    /// Minuten (Ollama-PC faehrt hoch) ist so schnell ueberbrueckt, ein Ausfall von Stunden kostet
    /// nicht jede Minute einen Eintrag im Fehlerprotokoll. Bei erschoepftem Kontingent mindestens
    /// 30 min - frueher nachzufragen verbraucht nur weiteres Kontingent.
    /// </summary>
    public static TimeSpan NextDelay(int attempts, bool quota)
    {
        var minutes = attempts switch
        {
            <= 1 => 1,
            2 => 5,
            3 => 15,
            4 => 30,
            _ => 60
        };
        if (quota)
            minutes = Math.Max(minutes, 30);
        return TimeSpan.FromMinutes(minutes);
    }

    public async Task ResetStuckAsync(CancellationToken ct = default)
    {
        var count = await db.AiMealJobs
            .Where(j => j.Status == AiJobStatus.Processing)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, AiJobStatus.Pending), ct);
        if (count > 0)
            logger.LogInformation("{Count} haengengebliebene KI-Auftraege wieder eingereiht.", count);
    }

    /// <returns>true, wenn ein Auftrag angefasst wurde (auch erfolglos).</returns>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var job = await db.AiMealJobs
            .Where(j => j.Status == AiJobStatus.Pending && j.NextAttemptAt <= now)
            .OrderBy(j => j.NextAttemptAt)
            .FirstOrDefaultAsync(ct);
        if (job is null)
            return false;

        var revision = job.Revision;
        var provider = providerFactory.Current();
        if (provider.MissingSetting is not null)
        {
            // QueuedAt rueckt mit: die Wartezeit ohne Anbieter ist kein Fehlschlag und darf das
            // 24-h-Limit nicht aufbrauchen - sonst scheiterte der Auftrag nach dem Einrichten
            // schon am ersten echten Aussetzer.
            await db.AiMealJobs
                .Where(j => j.Id == job.Id && j.Status == AiJobStatus.Pending && j.Revision == revision)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.NextAttemptAt, now + NotConfiguredDelay)
                    .SetProperty(j => j.QueuedAt, now)
                    .SetProperty(j => j.LastError, "KI ist nicht eingerichtet.")
                    .SetProperty(j => j.UpdatedAt, now), ct);
            return true;
        }

        // Atomar beanspruchen: kam zwischen Lesen und hier eine Nutzeraktion (Feedback, Retry,
        // Verwerfen), trifft das Update keine Zeile, und der Auftrag bleibt so, wie der Nutzer
        // ihn hinterlassen hat.
        var claimed = await db.AiMealJobs
            .Where(j => j.Id == job.Id && j.Status == AiJobStatus.Pending && j.Revision == revision)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, AiJobStatus.Processing)
                .SetProperty(j => j.UpdatedAt, now), ct);
        if (claimed == 0)
            return true;

        var messages = DeserializeMessages(job.MessagesJson);
        var options = new AiParseOptions(job.CreatedAt.ToLocalTime(), job.Id, Background: true);

        ParseMealResponse? result = null;
        Exception? failure = null;
        var uhr = Stopwatch.StartNew();
        try
        {
            result = await assistant.ParseAsync(messages, job.UserId, ct, options);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Herunterfahren: der Auftrag geht zurueck in die Schlange, ohne Fehlschlag.
            await db.AiMealJobs.Where(j => j.Id == job.Id && j.Status == AiJobStatus.Processing)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, AiJobStatus.Pending), CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            // Frisch laden: waehrend des KI-Aufrufs kann der Nutzer Feedback geschickt, verworfen
            // oder erneut angestossen haben. Dann ist dieses Ergebnis veraltet und wird verworfen.
            // Revision ist zusaetzlich Konkurrenz-Token: kommt die Nutzeraktion erst NACH diesem
            // Nachladen, scheitert das Speichern unten mit DbUpdateConcurrencyException.
            db.ChangeTracker.Clear();
            var current = await db.AiMealJobs.FirstOrDefaultAsync(j => j.Id == job.Id, CancellationToken.None);
            if (current is null || current.Revision != revision)
            {
                logger.LogInformation("KI-Auftrag {JobId} wurde waehrend der Auswertung geaendert; Ergebnis verworfen.", job.Id);
                return true;
            }

            now = timeProvider.GetUtcNow().UtcDateTime;
            current.UpdatedAt = now;

            if (failure is not null)
                await HandleFailureAsync(current, failure, uhr.ElapsedMilliseconds, now);
            else if (!string.IsNullOrWhiteSpace(result!.Question))
            {
                current.Status = AiJobStatus.NeedsInput;
                current.Question = result.Question;
                current.LastError = null;
                current.MessagesJson = AppendMessage(current.MessagesJson, "assistant", result.Question);
            }
            else
                await WriteEntriesAsync(current, result);

            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("KI-Auftrag {JobId} wurde beim Speichern geaendert; Ergebnis verworfen.", job.Id);
        }
        catch (Exception ex)
        {
            // Scheitert das Schreiben (etwa SQLite gesperrt), darf der Auftrag nicht bis zum
            // naechsten Neustart auf "Processing" haengen: zurueck in die Schlange, mit Backoff.
            logger.LogError(ex, "KI-Auftrag {JobId}: Ergebnis liess sich nicht speichern.", job.Id);
            db.ChangeTracker.Clear();
            var later = timeProvider.GetUtcNow().UtcDateTime + NextDelay(job.Attempts + 1, quota: false);
            await db.AiMealJobs
                .Where(j => j.Id == job.Id && j.Revision == revision && j.Status == AiJobStatus.Processing)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, AiJobStatus.Pending)
                    .SetProperty(j => j.Attempts, j => j.Attempts + 1)
                    .SetProperty(j => j.NextAttemptAt, later)
                    .SetProperty(j => j.LastError, "Ergebnis ließ sich nicht speichern."), CancellationToken.None);
        }

        return true;
    }

    private async Task HandleFailureAsync(AiMealJob job, Exception failure, long durationMs, DateTime now)
    {
        var quota = failure is AiQuotaException;
        if (failure is AiException aiEx)
        {
            var (kind, reason, status) = AiFailureRecorder.Describe(aiEx);
            await recorder.RecordAsync(kind, reason, durationMs, status, aiEx.Provider);
            job.LastError = Cap(kind == "Quota" ? "Kontingent der KI erschöpft." : "KI nicht erreichbar.");
        }
        else
        {
            logger.LogError(failure, "KI-Auftrag {JobId}: unerwarteter Fehler.", job.Id);
            job.LastError = "Interner Fehler bei der Auswertung.";
        }

        job.Attempts++;
        if (now - job.QueuedAt >= GiveUpAfter)
        {
            job.Status = AiJobStatus.Failed;
            return;
        }

        job.Status = AiJobStatus.Pending;
        job.NextAttemptAt = now + NextDelay(job.Attempts, quota);
    }

    private async Task WriteEntriesAsync(AiMealJob job, ParseMealResponse result)
    {
        // Erst die alten Eintraege dieses Auftrags weg: ein Retry nach einem Absturz oder ein
        // Feedback-Lauf ersetzt das Ergebnis, statt es zu verdoppeln.
        var old = await db.MealEntries.Where(e => e.AiJobId == job.Id).ToListAsync(CancellationToken.None);
        db.MealEntries.RemoveRange(old);

        var skipped = new List<string>();
        var summary = new List<string>();

        foreach (var item in result.Items)
        {
            if (item.QuantityInGrams <= 0 || item.QuantityInGrams > MaxQuantityInGrams)
            {
                skipped.Add(item.Label);
                continue;
            }

            var mealType = Enum.TryParse<MealType>(item.MealType, true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : MealType.Snack;

            var foodItemId = await ResolveFoodItemAsync(job, item);
            if (foodItemId is null)
            {
                skipped.Add(item.Label);
                continue;
            }

            db.MealEntries.Add(new MealEntry
            {
                Id = Guid.NewGuid(),
                UserId = job.UserId,
                FoodItemId = foodItemId.Value,
                QuantityInGrams = item.QuantityInGrams,
                MealType = mealType,
                Date = job.Date,
                Time = job.Time,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
                AiJobId = job.Id,
                NeedsReview = true
            });

            summary.Add($"{item.Label} {item.QuantityInGrams.ToString("0.##", CultureInfo.InvariantCulture)} g ({mealType})");
        }

        var notice = result.Notice;
        if (skipped.Count > 0)
            notice = Join(notice, $"Nicht übernommen (Menge unplausibel oder keine Werte): {string.Join(", ", skipped)}.");

        job.Notice = notice;
        job.Question = null;
        job.LastError = null;
        job.Status = AiJobStatus.Done;
        // Die Zusammenfassung gibt einer spaeteren Rueckmeldung ("war die grosse Portion") den
        // Bezug - das Modell sieht, was es beim letzten Mal erfasst hat.
        job.MessagesJson = AppendMessage(job.MessagesJson, "assistant",
            summary.Count == 0 ? "Erfasst: nichts." : "Erfasst: " + string.Join(", ", summary));
    }

    private async Task<Guid?> ResolveFoodItemAsync(AiMealJob job, ParsedItem item)
    {
        // Bezug auf einen eigenen frueheren Eintrag: derselbe FoodItem wie beim repeat-Endpunkt.
        if (item.Source == "history" && item.SourceEntryId is { } sourceId)
        {
            var source = await db.MealEntries.AsNoTracking()
                .Where(e => e.Id == sourceId && e.UserId == job.UserId)
                .Select(e => (Guid?)e.FoodItemId)
                .FirstOrDefaultAsync(CancellationToken.None);
            if (source is not null)
                return source;
        }

        // Ein Treffer ohne Namen taugt nicht fuer den globalen Katalog (der POST lehnt leere Namen
        // ab); dann gilt die Schaetzung unter dem Namen des Modells.
        var candidate = item.Candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Name));
        CreateMealEntryRequest request;
        if (candidate is not null)
        {
            request = new CreateMealEntryRequest
            {
                FoodName = candidate.Name,
                Brand = candidate.Brand,
                Barcode = candidate.Barcode,
                Calories = candidate.Calories,
                Protein = candidate.Protein,
                Carbohydrates = candidate.Carbohydrates,
                Fat = candidate.Fat,
                Fiber = candidate.Fiber,
                Sugar = candidate.Sugar,
                SaturatedFat = candidate.SaturatedFat,
                Sodium = candidate.Sodium,
                VitaminA = candidate.VitaminA,
                VitaminC = candidate.VitaminC,
                VitaminD = candidate.VitaminD,
                Calcium = candidate.Calcium,
                Iron = candidate.Iron,
                Potassium = candidate.Potassium
            };
        }
        else if (item.Estimate is { } estimate && !string.IsNullOrWhiteSpace(item.Label))
        {
            request = new CreateMealEntryRequest
            {
                FoodName = item.Label,
                Calories = estimate.Calories,
                Protein = estimate.Protein,
                Carbohydrates = estimate.Carbohydrates,
                Fat = estimate.Fat,
                Fiber = estimate.Fiber,
                Sugar = estimate.Sugar,
                SaturatedFat = estimate.SaturatedFat,
                Sodium = estimate.Sodium
            };
        }
        else
        {
            return null;
        }

        var food = await FoodItemCatalog.FindOrAddAsync(db, request);
        return food.Id;
    }

    private static string Cap(string text) => text.Length > MaxErrorLength ? text[..MaxErrorLength] : text;

    private static string Join(string? existing, string addition) =>
        string.IsNullOrWhiteSpace(existing) ? addition : $"{existing} {addition}";
}
