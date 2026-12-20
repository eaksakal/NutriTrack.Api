using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NutriTrack.Api.Contracts.Meals;
using NutriTrack.Api.Services;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;

namespace NutriTrack.Api.Endpoints;

public static class MealEndpoints
{
    // Obergrenze wie im [Range]-Attribut von CreateMealEntryRequest: 10 kg in einer Mahlzeit ist
    // sicher ein Tippfehler, und eine offene Obergrenze laesst die Tagessumme beliebig entgleisen.
    private const decimal MaxQuantityInGrams = 10000m;

    private const string QuantityError =
        "Quantity must be greater than 0 and at most 10000 grams.";

    private static bool IsValidQuantity(decimal quantityInGrams) =>
        quantityInGrams > 0 && quantityInGrams <= MaxQuantityInGrams;

    // Laenge der Vorschlagsliste in /recent. Acht Zeilen passen ohne Scrollen ueber das
    // Eingabefeld und decken den Alltag ab (Kaffee, Brot, Joghurt, ...).
    private const int DefaultRecentLimit = 8;
    private const int MaxRecentLimit = 50;

    // So viele der juengsten Eintraege werden fuer /recent geladen, bevor je Lebensmittel
    // entdoppelt wird. Deckt auch den Fall ab, dass dasselbe Lebensmittel viele Male in Folge
    // vorkommt, und deckelt zugleich, was ein Aufruf in den Speicher holt.
    private const int RecentScanWindow = 200;

    // Ein Jahr plus Schalttag: der laengste Zeitraum, den die Auswertung im Frontend sinnvoll als
    // Tagesstreifen zeichnet. Die Grenze deckelt zugleich die Zeilenzahl, die /period unaggregiert
    // in den Speicher holt.
    private const int MaxPeriodDays = 366;

    private static readonly string MealTypeError =
        $"Invalid meal type. Use: {string.Join(", ", Enum.GetNames<MealType>())}";

    // Enum.TryParse akzeptiert auch numerische Strings und prueft dabei KEINEN Wertebereich:
    // "99" laeuft als MealType 99 durch, wird gespeichert und kommt spaeter als "99" zurueck.
    // Erst Enum.IsDefined schliesst nicht definierte Werte aus. Beide Endpunkte (POST und PUT)
    // gehen ueber diesen Helper, damit die Regel nicht wieder auseinanderlaeuft.
    private static bool TryParseMealType(string? value, out MealType mealType) =>
        Enum.TryParse(value, true, out mealType) && Enum.IsDefined(mealType);

    public static void MapMealEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/meals").WithTags("Meals").RequireAuthorization();

        group.MapPost("/", async (CreateMealEntryRequest request, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;

            // Minimal APIs werten die DataAnnotations des Requests NICHT automatisch aus (dazu
            // braeuchte es AddValidation(), das nirgends aufgerufen wird). [Required] und
            // [Range] auf CreateMealEntryRequest sind deshalb wirkungslos - ohne die Pruefungen
            // hier landen negative Mengen in der DB und ziehen die Tagessumme ins Minus, und ein
            // leerer FoodName legt einen namenlosen FoodItem im GLOBALEN Katalog an, den das
            // Find-or-Create unten danach fuer jeden weiteren namenlosen Eintrag wiederverwendet.
            // Dieselbe Pruefung wie im PUT weiter unten - beide Wege schreiben dasselbe Feld.
            if (string.IsNullOrWhiteSpace(request.FoodName))
                return Results.BadRequest(new { Error = "Food name must not be empty." });

            if (!IsValidQuantity(request.QuantityInGrams))
                return Results.BadRequest(new { Error = QuantityError });

            // Find or create FoodItem (gemeinsam mit dem KI-Worker, siehe FoodItemCatalog)
            var foodItem = await FoodItemCatalog.FindOrAddAsync(db, request);

            if (!TryParseMealType(request.MealType, out var mealType))
                return Results.BadRequest(new { Error = MealTypeError });

            // Ein gemeinsamer Snapshot fuer Datum und Uhrzeit, damit ein Aufruf genau um
            // Mitternacht nicht Datum und Zeit aus zwei verschiedenen Tagen kombiniert.
            var localNow = DateTime.Now;

            var entry = new MealEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                FoodItemId = foodItem.Id,
                QuantityInGrams = request.QuantityInGrams,
                MealType = mealType,
                Date = request.Date ?? DateOnly.FromDateTime(localNow),
                Time = request.Time ?? TimeOnly.FromDateTime(localNow),
                // Wie bei FoodItem: CreatedAt ist ein technischer Zeitstempel und bleibt UTC.
                CreatedAt = DateTime.UtcNow
            };

            db.MealEntries.Add(entry);
            await db.SaveChangesAsync();

            return Results.Created($"/api/meals/{entry.Id}", MapToResponse(entry, foodItem));
        });

        group.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, DateOnly? date) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;
            var targetDate = date ?? LocalToday();

            var entries = await db.MealEntries
                .Include(m => m.FoodItem)
                .Where(m => m.UserId == userId && m.Date == targetDate)
                .OrderBy(m => m.Time)
                .ToListAsync();

            return Results.Ok(entries.Select(e => MapToResponse(e, e.FoodItem)));
        });

        group.MapGet("/summary", async (ClaimsPrincipal user, AppDbContext db, DateOnly? date) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;
            var targetDate = date ?? LocalToday();

            var entries = await db.MealEntries
                .Include(m => m.FoodItem)
                .Where(m => m.UserId == userId && m.Date == targetDate)
                .OrderBy(m => m.Time)
                .ToListAsync();

            var responses = entries.Select(e => MapToResponse(e, e.FoodItem)).ToList();

            return Results.Ok(new DailySummaryResponse
            {
                Date = targetDate,
                TotalEntries = responses.Count,
                TotalCalories = responses.Sum(r => r.Calories),
                TotalProtein = responses.Sum(r => r.Protein),
                TotalCarbohydrates = responses.Sum(r => r.Carbohydrates),
                TotalFat = responses.Sum(r => r.Fat),
                TotalFiber = responses.Sum(r => r.Fiber ?? 0),
                TotalSugar = responses.Sum(r => r.Sugar ?? 0),
                TotalSaturatedFat = responses.Sum(r => r.SaturatedFat ?? 0),
                TotalSodium = responses.Sum(r => r.Sodium ?? 0),
                TotalVitaminA = responses.Sum(r => r.VitaminA ?? 0),
                TotalVitaminC = responses.Sum(r => r.VitaminC ?? 0),
                TotalVitaminD = responses.Sum(r => r.VitaminD ?? 0),
                TotalCalcium = responses.Sum(r => r.Calcium ?? 0),
                TotalIron = responses.Sum(r => r.Iron ?? 0),
                TotalPotassium = responses.Sum(r => r.Potassium ?? 0),
                Entries = responses
            });
        });

        group.MapGet("/period", async (ClaimsPrincipal user, AppDbContext db, DateOnly? from, DateOnly? to) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;

            // Kein Vorbelegen wie beim Tagesendpunkt: ein Zeitraum ohne Grenzen hat keine
            // naheliegende Bedeutung, und ein stillschweigend gewaehlter Ausschnitt waere im
            // Diagramm nicht von einem echten Ergebnis zu unterscheiden.
            if (from is null || to is null)
                return Results.BadRequest(new { Error = "Bitte from und to als Datum im Format JJJJ-MM-TT angeben." });

            if (from > to)
                return Results.BadRequest(new { Error = "Das Startdatum darf nicht nach dem Enddatum liegen." });

            var fromDate = from.Value;
            var toDate = to.Value;
            var daysInPeriod = toDate.DayNumber - fromDate.DayNumber + 1;

            if (daysInPeriod > MaxPeriodDays)
                return Results.BadRequest(new { Error = $"Der Zeitraum darf höchstens {MaxPeriodDays} Tage umfassen." });

            // Wie bei /summary: die Zeilen kommen unaggregiert herein und werden im Speicher
            // summiert. decimal liegt unter SQLite als TEXT (siehe SqliteConventions), ein SUM()
            // in SQL waere eine Stringoperation. Der Datumsfilter bleibt in SQL - DateOnly steht
            // als nullengepolstertes 'yyyy-MM-dd' und ist damit lexikografisch korrekt vergleichbar.
            var entries = await db.MealEntries
                .Include(m => m.FoodItem)
                .Where(m => m.UserId == userId && m.Date >= fromDate && m.Date <= toDate)
                .ToListAsync();

            var responses = entries.Select(e => MapToResponse(e, e.FoodItem)).ToList();
            var byDate = responses.GroupBy(r => r.Date).ToDictionary(g => g.Key, g => g.ToList());

            // Ueber die Kalendertage laufen statt ueber die vorhandenen Gruppen: nur so stehen
            // auch die leeren Tage in der Liste, und die Sortierung ergibt sich von selbst.
            var days = new List<PeriodDaySummaryResponse>(daysInPeriod);
            for (var offset = 0; offset < daysInPeriod; offset++)
            {
                var date = fromDate.AddDays(offset);
                var ofDay = byDate.TryGetValue(date, out var found) ? found : [];

                days.Add(new PeriodDaySummaryResponse
                {
                    Date = date,
                    TotalEntries = ofDay.Count,
                    TotalCalories = ofDay.Sum(r => r.Calories),
                    TotalProtein = ofDay.Sum(r => r.Protein),
                    TotalCarbohydrates = ofDay.Sum(r => r.Carbohydrates),
                    TotalFat = ofDay.Sum(r => r.Fat)
                });
            }

            var daysWithEntries = days.Count(d => d.TotalEntries > 0);

            return Results.Ok(new PeriodSummaryResponse
            {
                From = fromDate,
                To = toDate,
                DaysInPeriod = daysInPeriod,
                DaysWithEntries = daysWithEntries,
                Averages = new PeriodAveragesResponse
                {
                    Calories = Average(responses.Sum(r => r.Calories), daysWithEntries),
                    Protein = Average(responses.Sum(r => r.Protein), daysWithEntries),
                    Carbohydrates = Average(responses.Sum(r => r.Carbohydrates), daysWithEntries),
                    Fat = Average(responses.Sum(r => r.Fat), daysWithEntries),
                    Fiber = Average(responses.Sum(r => r.Fiber ?? 0), daysWithEntries),
                    Sugar = Average(responses.Sum(r => r.Sugar ?? 0), daysWithEntries),
                    SaturatedFat = Average(responses.Sum(r => r.SaturatedFat ?? 0), daysWithEntries),
                    Sodium = AverageMicro(responses.Sum(r => r.Sodium ?? 0), daysWithEntries),
                    VitaminA = AverageMicro(responses.Sum(r => r.VitaminA ?? 0), daysWithEntries),
                    VitaminC = AverageMicro(responses.Sum(r => r.VitaminC ?? 0), daysWithEntries),
                    VitaminD = AverageMicro(responses.Sum(r => r.VitaminD ?? 0), daysWithEntries),
                    Calcium = AverageMicro(responses.Sum(r => r.Calcium ?? 0), daysWithEntries),
                    Iron = AverageMicro(responses.Sum(r => r.Iron ?? 0), daysWithEntries),
                    Potassium = AverageMicro(responses.Sum(r => r.Potassium ?? 0), daysWithEntries)
                },
                Days = days
            });
        });

        // Denselben Posten noch einmal eintragen - der zweite Kaffee des Tages, nur auf einer
        // anderen Mahlzeit. Es entsteht ein EIGENER Eintrag; die Menge des ersten anzuheben waere
        // etwas anderes: die Uhrzeit ginge verloren, und beim Loeschen verschwaenden beide.
        group.MapPost("/{id:guid}/repeat", async (Guid id, RepeatMealEntryRequest? request, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;

            var source = await db.MealEntries
                .Include(m => m.FoodItem)
                .FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId);

            // 404 statt 403 bei fremden Eintraegen, wie im PUT und DELETE.
            if (source is null)
                return Results.NotFound();

            var quantity = request?.QuantityInGrams ?? source.QuantityInGrams;
            if (!IsValidQuantity(quantity))
                return Results.BadRequest(new { Error = QuantityError });

            var mealType = source.MealType;
            if (!string.IsNullOrWhiteSpace(request?.MealType))
            {
                if (!TryParseMealType(request.MealType, out var gewaehlt))
                    return Results.BadRequest(new { Error = MealTypeError });
                mealType = gewaehlt;
            }

            var localNow = DateTime.Now;

            var entry = new MealEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                // Kein neuer FoodItem: die Naehrwerte des Originals gelten unveraendert weiter.
                FoodItemId = source.FoodItemId,
                QuantityInGrams = quantity,
                MealType = mealType,
                // Ohne Angabe heute und jetzt, nicht Datum und Uhrzeit des Originals: wiederholt
                // wird das Essen, nicht der Zeitpunkt.
                Date = request?.Date ?? DateOnly.FromDateTime(localNow),
                Time = request?.Time ?? TimeOnly.FromDateTime(localNow),
                CreatedAt = DateTime.UtcNow
            };

            db.MealEntries.Add(entry);
            await db.SaveChangesAsync();

            return Results.Created($"/api/meals/{entry.Id}", MapToResponse(entry, source.FoodItem));
        });

        // Zuletzt Gegessenes als Vorlage zum Wiedereintragen. Je Lebensmittel nur der juengste
        // Eintrag: wer zehn Tage hintereinander denselben Kaffee trinkt, bekommt sonst eine Liste
        // aus zehnmal Kaffee und sieht nichts anderes mehr.
        group.MapGet("/recent", async (ClaimsPrincipal user, AppDbContext db, int? limit) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;
            var anzahl = Math.Clamp(limit ?? DefaultRecentLimit, 1, MaxRecentLimit);

            // Erst ein Fenster der juengsten Eintraege holen, dann im Speicher entdoppeln: die
            // Gruppierung je FoodItem laesst sich in SQL nicht ohne Weiteres mit "nimm die ganze
            // Zeile des Juengsten" verbinden, und die gesamte Historie dafuer zu laden waere bei
            // langer Nutzung teuer. Das Fenster ist gross genug, dass auch bei viel Wiederholung
            // genug verschiedene Lebensmittel darin vorkommen.
            var fenster = await db.MealEntries
                .Include(m => m.FoodItem)
                .Where(m => m.UserId == userId)
                .OrderByDescending(m => m.Date)
                .ThenByDescending(m => m.Time)
                .Take(RecentScanWindow)
                .ToListAsync();

            // GroupBy behaelt in LINQ-to-Objects die Reihenfolge des ersten Vorkommens, und das
            // Fenster ist bereits absteigend sortiert: First() ist damit der juengste Eintrag je
            // Lebensmittel, und die Gruppen stehen weiterhin "zuletzt gegessen zuerst".
            var recent = fenster
                .GroupBy(m => m.FoodItemId)
                .Select(g => g.First())
                .Take(anzahl)
                .Select(m => MapToResponse(m, m.FoodItem));

            return Results.Ok(recent);
        });

        group.MapPut("/{id:guid}", async (Guid id, UpdateMealEntryRequest request, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;

            // FoodItem wird mitgeladen, weil die Antwort die Naehrwerte daraus hochrechnet.
            var entry = await db.MealEntries
                .Include(m => m.FoodItem)
                .FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId);

            // 404 statt 403 bei fremden Eintraegen, damit fremde IDs nicht unterscheidbar sind.
            if (entry is null)
                return Results.NotFound();

            if (!IsValidQuantity(request.QuantityInGrams))
                return Results.BadRequest(new { Error = QuantityError });

            if (!TryParseMealType(request.MealType, out var mealType))
                return Results.BadRequest(new { Error = MealTypeError });

            entry.QuantityInGrams = request.QuantityInGrams;
            entry.MealType = mealType;
            entry.Date = request.Date ?? entry.Date;
            entry.Time = request.Time ?? entry.Time;

            await db.SaveChangesAsync();

            return Results.Ok(MapToResponse(entry, entry.FoodItem));
        });

        group.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)!.Value;
            var entry = await db.MealEntries.FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId);

            if (entry is null)
                return Results.NotFound();

            db.MealEntries.Remove(entry);
            await db.SaveChangesAsync();

            return Results.NoContent();
        });
    }

    // Date und Time sind fachlich die LOKALE Tageszeit des Nutzers, und der Server laeuft mit
    // TZ=Europe/Berlin. Mit UtcNow war die vorbelegte Uhrzeit 1-2 h zu frueh und ein Eintrag
    // zwischen Mitternacht und 01/02 Uhr landete auf dem Vortag - bzw. beim Lesen ohne date-Parameter
    // wurde noch der Vortag angezeigt. Deshalb ueberall DateTime.Now (= TimeZoneInfo.Local).
    private static DateOnly LocalToday() => DateOnly.FromDateTime(DateTime.Now);

    // Makronaehrwerte stehen in Gramm im Zehntel-/Hundertstelbereich; zwei Nachkommastellen sind
    // hier die passende Anzeigegenauigkeit.
    private const int MacroDecimals = 2;

    // Mikronaehrstoffe kommen von OpenFoodFacts (Feld "<naehrstoff>_100g", siehe
    // OpenFoodFactsService/FoodEndpoints) in GRAMM pro 100 g und bleiben hier in dieser Einheit -
    // das Frontend rechnet selbst auf mg/µg hoch. Vitamin D liegt damit bei ~0.000005 g/100 g:
    // mit zwei Nachkommastellen war jeder dieser Werte 0.00 und die Tagessumme dauerhaft null.
    // Acht Stellen halten noch 1/100 µg fest (1 µg = 0.000001 g) und damit mehr Genauigkeit, als
    // die Quelldaten hergeben. Natrium gehoert mit dazu: es kommt ebenfalls in Gramm und wird im
    // Frontend in mg angezeigt.
    private const int MicroDecimals = 8;

    private static decimal Calc(decimal per100g, decimal grams) => Math.Round(per100g * grams / 100m, MacroDecimals);
    private static decimal? CalcN(decimal? per100g, decimal grams) => per100g.HasValue ? Math.Round(per100g.Value * grams / 100m, MacroDecimals) : null;
    private static decimal? CalcMicro(decimal? per100g, decimal grams) => per100g.HasValue ? Math.Round(per100g.Value * grams / 100m, MicroDecimals) : null;

    // Geteilt wird durch die Tage MIT Eintraegen, nicht durch die Laenge des Zeitraums: ein nicht
    // erfasster Tag ist keine Nullmahlzeit, sondern eine Luecke in den Daten. Ohne Eintrag im
    // ganzen Zeitraum gibt es keinen Schnitt - dann 0 statt einer Division durch null.
    private static decimal Average(decimal total, int daysWithEntries) =>
        daysWithEntries == 0 ? 0m : Math.Round(total / daysWithEntries, MacroDecimals);

    private static decimal AverageMicro(decimal total, int daysWithEntries) =>
        daysWithEntries == 0 ? 0m : Math.Round(total / daysWithEntries, MicroDecimals);

    internal static MealEntryResponse MapToResponse(MealEntry entry, FoodItem food) => new()
    {
        Id = entry.Id,
        FoodName = food.Name,
        Brand = food.Brand,
        QuantityInGrams = entry.QuantityInGrams,
        MealType = entry.MealType.ToString(),
        Date = entry.Date,
        Time = entry.Time,
        NeedsReview = entry.NeedsReview,
        AiJobId = entry.AiJobId,
        Calories = Calc(food.Calories, entry.QuantityInGrams),
        Protein = Calc(food.Protein, entry.QuantityInGrams),
        Carbohydrates = Calc(food.Carbohydrates, entry.QuantityInGrams),
        Fat = Calc(food.Fat, entry.QuantityInGrams),
        Fiber = CalcN(food.Fiber, entry.QuantityInGrams),
        Sugar = CalcN(food.Sugar, entry.QuantityInGrams),
        SaturatedFat = CalcN(food.SaturatedFat, entry.QuantityInGrams),
        Sodium = CalcMicro(food.Sodium, entry.QuantityInGrams),
        VitaminA = CalcMicro(food.VitaminA, entry.QuantityInGrams),
        VitaminC = CalcMicro(food.VitaminC, entry.QuantityInGrams),
        VitaminD = CalcMicro(food.VitaminD, entry.QuantityInGrams),
        Calcium = CalcMicro(food.Calcium, entry.QuantityInGrams),
        Iron = CalcMicro(food.Iron, entry.QuantityInGrams),
        Potassium = CalcMicro(food.Potassium, entry.QuantityInGrams)
    };
}
