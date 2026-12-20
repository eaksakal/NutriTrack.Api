using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NutriTrack.Api.Contracts.Ai;
using NutriTrack.Api.Services;
using NutriTrack.Api.Tests.Infrastructure;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;

namespace NutriTrack.Api.Tests;

/// <summary>
/// Der Worker laeuft in den Tests nicht (AiJobs:WorkerEnabled=false in der Factory). Verarbeitet
/// wird ausdruecklich ueber AiJobProcessor.ProcessNextAsync - so ist jeder Lauf deterministisch.
/// </summary>
public class AiJobProcessorTests(NutriTrackApiFactory factory) : IClassFixture<NutriTrackApiFactory>
{
    private const string OneItem = """
    {
      "items": [
        { "searchTerm": "Broetchen", "label": "Broetchen", "quantityInGrams": 120,
          "mealType": "Breakfast", "productKind": "generic",
          "estimate": { "calories": 250, "protein": 9, "carbohydrates": 50, "fat": 2 } }
      ]
    }
    """;

    internal static async Task<Guid> SeedJobAsync(NutriTrackApiFactory factory, string userId, string text,
        DateOnly? date = null, Action<AiMealJob>? tweak = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Der Processor nimmt den aeltesten faelligen Auftrag ueber ALLE Nutzer. Die Tests einer
        // Klasse teilen sich eine Datenbank und laufen nacheinander - ohne Aufraeumen griffe sich
        // ein Test den liegengebliebenen Auftrag seines Vorgaengers.
        await db.AiMealJobs.ExecuteDeleteAsync();
        var now = DateTime.UtcNow;
        var job = new AiMealJob
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Date = date ?? DateOnly.FromDateTime(DateTime.Now),
            Time = new TimeOnly(8, 15),
            OriginalText = text,
            MessagesJson = AiJobProcessor.SerializeMessages([new ChatMessage { Role = "user", Text = text }]),
            Status = AiJobStatus.Pending,
            QueuedAt = now,
            NextAttemptAt = now.AddSeconds(-1),
            CreatedAt = now,
            UpdatedAt = now
        };
        tweak?.Invoke(job);
        db.AiMealJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    internal static async Task<bool> ProcessAsync(NutriTrackApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<AiJobProcessor>();
        return await processor.ProcessNextAsync(CancellationToken.None);
    }

    internal static async Task<AiMealJob?> LoadJobAsync(NutriTrackApiFactory factory, Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AiMealJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id);
    }

    private async Task<List<MealEntry>> EntriesOfAsync(Guid jobId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.MealEntries.AsNoTracking().Where(e => e.AiJobId == jobId).ToListAsync();
    }

    [Fact]
    public async Task Process_CreatesUnreviewedEntries_CountedInSummary()
    {
        factory.GeminiResponder = _ => StubGeminiHandler.Payload(OneItem);
        var (client, _, userId) = await factory.CreateUserAsync();
        var date = new DateOnly(2026, 12, 18);
        var jobId = await SeedJobAsync(factory, userId, "ein Broetchen", date);

        Assert.True(await ProcessAsync(factory));

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Done, job!.Status);
        Assert.Contains("Erfasst:", job.MessagesJson);

        var summary = await client.GetFromJsonAsync<JsonElement>("/api/meals/summary?date=2026-12-18");
        Assert.Equal(1, summary.GetProperty("totalEntries").GetInt32());
        Assert.Equal(300m, summary.GetProperty("totalCalories").GetDecimal());
        var entry = summary.GetProperty("entries")[0];
        Assert.True(entry.GetProperty("needsReview").GetBoolean());
        Assert.Equal(jobId, entry.GetProperty("aiJobId").GetGuid());
        Assert.Equal("Breakfast", entry.GetProperty("mealType").GetString());
        Assert.Equal("08:15:00", entry.GetProperty("time").GetString());
    }

    [Fact]
    public async Task Process_WithQuestion_SetsNeedsInput()
    {
        factory.GeminiResponder = _ => StubGeminiHandler.Payload("""
        { "question": "Mit Milch oder Joghurt?", "items": [] }
        """);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "Muesli");

        await ProcessAsync(factory);

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.NeedsInput, job!.Status);
        Assert.Equal("Mit Milch oder Joghurt?", job.Question);
        Assert.Empty(await EntriesOfAsync(jobId));
    }

    [Fact]
    public async Task Process_WhenProviderFails_SchedulesRetry()
    {
        factory.GeminiResponder = _ => StubGeminiHandler.Status(HttpStatusCode.InternalServerError);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "ein Apfel");

        await ProcessAsync(factory);

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
        Assert.Equal(1, job.Attempts);
        Assert.True(job.NextAttemptAt > DateTime.UtcNow.AddSeconds(30));
        Assert.NotNull(job.LastError);
        Assert.Empty(await EntriesOfAsync(jobId));

        // Nicht faellig: ein zweiter Lauf fasst ihn nicht an.
        Assert.False(await ProcessAsync(factory));
    }

    [Fact]
    public async Task Process_AfterTwentyFourHours_MarksFailed()
    {
        factory.GeminiResponder = _ => StubGeminiHandler.Status(HttpStatusCode.InternalServerError);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "ein Apfel",
            tweak: j => { j.QueuedAt = DateTime.UtcNow.AddHours(-25); j.Attempts = 20; });

        await ProcessAsync(factory);

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Failed, job!.Status);
    }

    [Fact]
    public async Task Process_DiscardsResult_WhenJobChangedDuringCall()
    {
        var (_, _, userId) = await factory.CreateUserAsync();
        Guid jobId = Guid.Empty;

        factory.GeminiResponder = _ =>
        {
            // Waehrend die KI "rechnet", schickt der Nutzer Feedback: die Revision steigt.
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AiMealJobs.Where(j => j.Id == jobId)
                .ExecuteUpdate(s => s.SetProperty(j => j.Revision, j => j.Revision + 1)
                                     .SetProperty(j => j.Status, AiJobStatus.Pending));
            return StubGeminiHandler.Payload(OneItem);
        };

        jobId = await SeedJobAsync(factory, userId, "ein Broetchen");
        await ProcessAsync(factory);

        Assert.Empty(await EntriesOfAsync(jobId));
        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
    }

    [Fact]
    public async Task Process_SkipsInvalidQuantity_AndNamesIt()
    {
        factory.GeminiResponder = _ => StubGeminiHandler.Payload("""
        {
          "items": [
            { "searchTerm": "Wasser", "label": "Wasser", "quantityInGrams": 50000,
              "mealType": "Snack", "productKind": "generic",
              "estimate": { "calories": 0, "protein": 0, "carbohydrates": 0, "fat": 0 } },
            { "searchTerm": "Apfel", "label": "Apfel", "quantityInGrams": 150,
              "mealType": "Snack", "productKind": "generic",
              "estimate": { "calories": 52, "protein": 0.3, "carbohydrates": 14, "fat": 0.2 } }
          ]
        }
        """);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "Wasser und ein Apfel");

        await ProcessAsync(factory);

        var entries = await EntriesOfAsync(jobId);
        Assert.Single(entries);
        var job = await LoadJobAsync(factory, jobId);
        Assert.Contains("Wasser", job!.Notice);
    }

    [Fact]
    public async Task Process_WithoutConfiguredProvider_StaysPendingWithoutAttempt()
    {
        using var withoutKey = new NoGeminiKeyFactory();
        await withoutKey.ResetDatabaseAsync();
        var (_, _, userId) = await withoutKey.CreateUserAsync();
        var jobId = await SeedJobAsync(withoutKey, userId, "ein Apfel");

        await ProcessAsync(withoutKey);

        var job = await LoadJobAsync(withoutKey, jobId);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
        Assert.Equal(0, job.Attempts);
        Assert.True(job.NextAttemptAt > DateTime.UtcNow);
    }

    private async Task ExecSqlAsync(string sql)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public async Task Process_WhenJobChangesWhileWriting_DiscardsResult()
    {
        // Review-Befund 1: Feedback trifft zwischen dem Nachladen und dem Speichern des Workers
        // ein. Der Hook speichert es ueber eine eigene Verbindung, genau wie ein echter Request.
        // Ohne Konkurrenz-Token ueberschriebe der Worker es mit "Done" und seinem Verlauf.
        factory.GeminiResponder = _ => StubGeminiHandler.Payload(OneItem);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "ein Broetchen");

        factory.SaveHook.Before = async context =>
        {
            var writesDone = context.ChangeTracker.Entries<AiMealJob>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Status == AiJobStatus.Done);
            if (!writesDone)
                return;
            factory.SaveHook.Before = null;
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().AiMealJobs
                .Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Revision, j => j.Revision + 1)
                    .SetProperty(j => j.Status, AiJobStatus.Pending)
                    .SetProperty(j => j.MessagesJson, "[{\"role\":\"user\",\"text\":\"Feedback\"}]"));
        };
        try
        {
            await ProcessAsync(factory);
        }
        finally
        {
            factory.SaveHook.Before = null;
        }

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
        Assert.Contains("Feedback", job.MessagesJson);
        Assert.Empty(await EntriesOfAsync(jobId));
    }

    [Fact]
    public async Task Process_WhenWritingFails_RequeuesInsteadOfHanging()
    {
        // Review-Befund 3: scheitert das Schreiben (etwa SQLite gesperrt), darf der Auftrag nicht
        // bis zum naechsten Neustart auf "Processing" stehen bleiben.
        factory.GeminiResponder = _ => StubGeminiHandler.Payload(OneItem);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "ein Broetchen");
        await ExecSqlAsync("CREATE TRIGGER boom BEFORE INSERT ON MealEntries BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        try
        {
            await ProcessAsync(factory);
        }
        finally
        {
            await ExecSqlAsync("DROP TRIGGER boom;");
        }

        var job = await LoadJobAsync(factory, jobId);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
        Assert.Equal(1, job.Attempts);
        Assert.True(job.NextAttemptAt > DateTime.UtcNow);
    }

    [Fact]
    public async Task Process_WithoutProvider_DoesNotEatIntoTwentyFourHours()
    {
        // Review-Befund 2: Wartezeit ohne eingerichteten Anbieter zaehlt nicht zum 24-h-Limit.
        using var withoutKey = new NoGeminiKeyFactory();
        await withoutKey.ResetDatabaseAsync();
        var (_, _, userId) = await withoutKey.CreateUserAsync();
        var jobId = await SeedJobAsync(withoutKey, userId, "ein Apfel",
            tweak: j => j.QueuedAt = DateTime.UtcNow.AddHours(-30));

        await ProcessAsync(withoutKey);

        var job = await LoadJobAsync(withoutKey, jobId);
        Assert.True(job!.QueuedAt > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task Process_SkipsNamelessCandidate_UsesLabel()
    {
        // Review-Befund 4: ein Treffer mit leerem Produktnamen darf keinen namenlosen FoodItem
        // im globalen Katalog anlegen.
        factory.OpenFoodFactsResponder = request => request.RequestUri!.ToString().Contains("search")
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                { "count": 1, "products": [ { "code": "3333333333333", "product_name": "  ",
                  "nutriments": { "energy-kcal_100g": 400 } } ] }
                """, System.Text.Encoding.UTF8, "application/json")
            }
            : null;
        factory.GeminiResponder = _ => StubGeminiHandler.Payload("""
        { "items": [ { "searchTerm": "Riegel X", "label": "Riegel X", "quantityInGrams": 40,
          "mealType": "Snack", "productKind": "branded",
          "estimate": { "calories": 450, "protein": 20, "carbohydrates": 40, "fat": 18 } } ] }
        """);
        var (_, _, userId) = await factory.CreateUserAsync();
        var jobId = await SeedJobAsync(factory, userId, "Riegel X");
        try
        {
            await ProcessAsync(factory);
        }
        finally
        {
            factory.OpenFoodFactsResponder = null;
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entry = await db.MealEntries.Include(e => e.FoodItem).SingleAsync(e => e.AiJobId == jobId);
        Assert.Equal("Riegel X", entry.FoodItem.Name);
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 5)]
    [InlineData(3, false, 15)]
    [InlineData(4, false, 30)]
    [InlineData(5, false, 60)]
    [InlineData(12, false, 60)]
    [InlineData(1, true, 30)]
    [InlineData(5, true, 60)]
    public void NextDelay_FollowsBackoff(int attempts, bool quota, int expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), AiJobProcessor.NextDelay(attempts, quota));
    }

    private sealed class NoGeminiKeyFactory : NutriTrackApiFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Gemini:ApiKey", null);
        }
    }
}
