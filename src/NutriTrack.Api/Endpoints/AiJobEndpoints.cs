using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NutriTrack.Api.Contracts.Ai;
using NutriTrack.Api.Services;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;

namespace NutriTrack.Api.Endpoints;

/// <summary>
/// KI-Erfassung ueber die Warteschlange: einreihen, sofort zurueck, Auswertung im Hintergrund
/// (AiJobWorker). Pruefen, Rueckmeldung, Bestaetigen und Verwerfen passieren auf der Startseite.
/// </summary>
public static class AiJobEndpoints
{
    private const int MaxMessageLength = 2000;

    /// <summary>Deckel gegen eine volllaufende Schlange, etwa wenn die KI tagelang ausfaellt und
    /// der Nutzer trotzdem weiter erfasst.</summary>
    private const int MaxOpenJobs = 20;

    public static void MapAiJobEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/ai/jobs").WithTags("Ai").RequireAuthorization();

        group.MapPost("/", async (
            EnqueueAiJobRequest request, ClaimsPrincipal user, AppDbContext db,
            AiRateLimiter limiter, AiJobSignal signal, TimeProvider time) =>
        {
            var text = request.Text?.Trim() ?? string.Empty;
            if (text.Length is 0 or > MaxMessageLength)
                return Results.BadRequest(new { Error = $"Der Text muss 1 bis {MaxMessageLength} Zeichen haben." });

            var userId = UserId(user);

            var open = await db.AiMealJobs.CountAsync(j => j.UserId == userId && j.Status != AiJobStatus.Done);
            if (open >= MaxOpenJobs)
                return Results.Json(
                    new { Error = $"Es warten schon {MaxOpenJobs} KI-Eingaben. Prüfe oder verwirf erst ein paar." },
                    statusCode: StatusCodes.Status429TooManyRequests);

            if (!limiter.TryAcquire(userId))
                return TooMany();

            var now = time.GetUtcNow().UtcDateTime;
            var localNow = DateTime.Now;
            var job = new AiMealJob
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Date = request.Date ?? DateOnly.FromDateTime(localNow),
                Time = TimeOnly.FromDateTime(localNow),
                OriginalText = text,
                MessagesJson = AiJobProcessor.SerializeMessages([new ChatMessage { Role = "user", Text = text }]),
                Status = AiJobStatus.Pending,
                QueuedAt = now,
                NextAttemptAt = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.AiMealJobs.Add(job);
            await db.SaveChangesAsync();
            signal.Notify();

            return Results.Accepted($"/api/ai/jobs/{job.Id}", ToResponse(job, []));
        });

        group.MapGet("/", async (ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = UserId(user);
            var jobs = await db.AiMealJobs.AsNoTracking()
                .Where(j => j.UserId == userId)
                .ToListAsync();
            var ids = jobs.Select(j => j.Id).ToList();
            var entries = await db.MealEntries.AsNoTracking()
                .Include(e => e.FoodItem)
                .Where(e => e.AiJobId != null && ids.Contains(e.AiJobId.Value))
                .ToListAsync();
            var byJob = entries.GroupBy(e => e.AiJobId!.Value).ToDictionary(g => g.Key, g => g.ToList());

            // Ein erledigter Auftrag verschwindet erst, wenn nichts mehr zu pruefen ist. Ohne
            // Eintraege bleibt er stehen: "nichts erkannt" ist ein Ergebnis, auf das der Nutzer
            // mit einer Rueckmeldung reagieren koennen soll.
            var visible = jobs
                .Where(j => j.Status != AiJobStatus.Done
                            || !byJob.TryGetValue(j.Id, out var own)
                            || own.Any(e => e.NeedsReview))
                .OrderByDescending(j => j.CreatedAt)
                .Select(j => ToResponse(j, byJob.GetValueOrDefault(j.Id) ?? []));

            return Results.Ok(visible);
        });

        group.MapPost("/{id:guid}/feedback", async (
            Guid id, AiJobFeedbackRequest request, ClaimsPrincipal user, AppDbContext db,
            AiRateLimiter limiter, AiJobSignal signal, TimeProvider time) =>
        {
            var text = request.Text?.Trim() ?? string.Empty;
            if (text.Length is 0 or > MaxMessageLength)
                return Results.BadRequest(new { Error = $"Der Text muss 1 bis {MaxMessageLength} Zeichen haben." });

            var userId = UserId(user);
            var job = await db.AiMealJobs.FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId);
            if (job is null)
                return Results.NotFound();

            if (!limiter.TryAcquire(userId))
                return TooMany();

            var now = time.GetUtcNow().UtcDateTime;
            job.MessagesJson = AiJobProcessor.AppendMessage(job.MessagesJson, "user", text);
            Requeue(job, now);
            await db.SaveChangesAsync();
            signal.Notify();

            return Results.Ok(ToResponse(job, []));
        });

        group.MapPost("/{id:guid}/retry", async (
            Guid id, ClaimsPrincipal user, AppDbContext db, AiJobSignal signal, TimeProvider time) =>
        {
            var userId = UserId(user);
            var job = await db.AiMealJobs.FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId);
            if (job is null)
                return Results.NotFound();
            if (job.Status != AiJobStatus.Failed)
                return Results.Conflict(new { Error = "Nur gescheiterte Auswertungen lassen sich neu anstoßen." });

            Requeue(job, time.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
            signal.Notify();

            return Results.Ok(ToResponse(job, []));
        });

        group.MapPost("/{id:guid}/confirm", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = UserId(user);
            var job = await db.AiMealJobs.FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId);
            if (job is null)
                return Results.NotFound();

            // Bestaetigt heisst: gewoehnliche Eintraege. Der Auftrag hat danach keinen Zweck mehr.
            await db.MealEntries
                .Where(e => e.AiJobId == id && e.UserId == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.NeedsReview, false)
                    .SetProperty(e => e.AiJobId, (Guid?)null));
            db.AiMealJobs.Remove(job);
            await db.SaveChangesAsync();

            return Results.NoContent();
        });

        group.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var userId = UserId(user);
            var job = await db.AiMealJobs.FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId);
            if (job is null)
                return Results.NotFound();

            await db.MealEntries.Where(e => e.AiJobId == id && e.UserId == userId).ExecuteDeleteAsync();
            db.AiMealJobs.Remove(job);
            await db.SaveChangesAsync();

            return Results.NoContent();
        });
    }

    /// <summary>Zurueck in die Schlange. Die Revision steigt, damit ein gerade laufender
    /// Worker-Aufruf sein dann veraltetes Ergebnis verwirft.</summary>
    private static void Requeue(AiMealJob job, DateTime now)
    {
        job.Status = AiJobStatus.Pending;
        job.Attempts = 0;
        job.QueuedAt = now;
        job.NextAttemptAt = now;
        job.Question = null;
        job.LastError = null;
        job.Revision++;
        job.UpdatedAt = now;
    }

    private static string UserId(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.NameIdentifier)!.Value;

    private static IResult TooMany() => Results.Json(
        new { Error = "Zu viele KI-Anfragen in der letzten Stunde. Versuche es später noch einmal." },
        statusCode: StatusCodes.Status429TooManyRequests);

    private static AiJobResponse ToResponse(AiMealJob job, List<MealEntry> entries) => new()
    {
        Id = job.Id,
        Date = job.Date,
        Time = job.Time,
        OriginalText = job.OriginalText,
        Status = job.Status.ToString(),
        Question = job.Question,
        LastError = job.LastError,
        Notice = job.Notice,
        Attempts = job.Attempts,
        NextAttemptAt = job.NextAttemptAt,
        CreatedAt = job.CreatedAt,
        Entries = entries
            .OrderBy(e => e.MealType).ThenBy(e => e.CreatedAt)
            .Select(e => MealEndpoints.MapToResponse(e, e.FoodItem))
            .ToList()
    };
}
