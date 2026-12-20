using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NutriTrack.Api.Tests.Infrastructure;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;
using static NutriTrack.Api.Tests.AiJobProcessorTests;

namespace NutriTrack.Api.Tests;

public class AiJobEndpointTests(NutriTrackApiFactory factory) : IClassFixture<NutriTrackApiFactory>
{
    private static string Item(string label, int grams) => $$"""
    { "items": [ { "searchTerm": "{{label}}", "label": "{{label}}", "quantityInGrams": {{grams}},
      "mealType": "Lunch", "productKind": "generic",
      "estimate": { "calories": 100, "protein": 1, "carbohydrates": 1, "fat": 1 } } ] }
    """;

    private async Task ClearJobsAsync()
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().AiMealJobs.ExecuteDeleteAsync();
    }

    private async Task<Guid> EnqueueAsync(HttpClient client, string text, string date = "2026-12-19")
    {
        var response = await client.PostAsJsonAsync("/api/ai/jobs", new { date, text });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.ReadJsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> JobsAsync(HttpClient client) =>
        await client.GetFromJsonAsync<JsonElement>("/api/ai/jobs");

    [Fact]
    public async Task Enqueue_ReturnsAccepted_AndListsPendingJob()
    {
        await ClearJobsAsync();
        var (client, _, _) = await factory.CreateUserAsync();

        var id = await EnqueueAsync(client, "zwei Broetchen");

        var jobs = await JobsAsync(client);
        var job = Assert.Single(jobs.EnumerateArray());
        Assert.Equal(id, job.GetProperty("id").GetGuid());
        Assert.Equal("Pending", job.GetProperty("status").GetString());
        Assert.Equal("zwei Broetchen", job.GetProperty("originalText").GetString());
        Assert.Equal("2026-12-19", job.GetProperty("date").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Enqueue_WithEmptyText_Returns400(string text)
    {
        var (client, _, _) = await factory.CreateUserAsync();
        var response = await client.PostAsJsonAsync("/api/ai/jobs", new { text });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Enqueue_WithTooLongText_Returns400()
    {
        var (client, _, _) = await factory.CreateUserAsync();
        var response = await client.PostAsJsonAsync("/api/ai/jobs", new { text = new string('a', 2001) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Enqueue_WithTwentyOpenJobs_Returns429()
    {
        var (client, _, userId) = await factory.CreateUserAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 20; i++)
            {
                db.AiMealJobs.Add(new AiMealJob
                {
                    Id = Guid.NewGuid(), UserId = userId, OriginalText = "x", MessagesJson = "[]",
                    Status = AiJobStatus.NeedsInput, Date = new DateOnly(2026, 12, 19),
                    QueuedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                });
            }
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync("/api/ai/jobs", new { text = "noch einer" });
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Feedback_RequeuesAndReplacesEntries()
    {
        await ClearJobsAsync();
        var (client, _, _) = await factory.CreateUserAsync();
        var requests = new List<string>();
        factory.GeminiResponder = request =>
        {
            requests.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return StubGeminiHandler.Payload(requests.Count == 1 ? Item("Nudeln", 200) : Item("Nudeln", 350));
        };

        var id = await EnqueueAsync(client, "Nudeln");
        await ProcessAsync(factory);

        var feedback = await client.PostAsJsonAsync($"/api/ai/jobs/{id}/feedback", new { text = "war die grosse Portion" });
        Assert.Equal(HttpStatusCode.OK, feedback.StatusCode);
        Assert.Equal(AiJobStatus.Pending, (await LoadJobAsync(factory, id))!.Status);

        await ProcessAsync(factory);

        var summary = await client.GetFromJsonAsync<JsonElement>("/api/meals/summary?date=2026-12-19");
        var entry = Assert.Single(summary.GetProperty("entries").EnumerateArray());
        Assert.Equal(350m, entry.GetProperty("quantityInGrams").GetDecimal());
        Assert.Contains("Erfasst:", requests[1]);
        // Die Zusammenfassung ist keine Rueckfrage - so beschriftet verwirrte sie das Modell.
        Assert.Contains("Assistent: Erfasst:", requests[1]);
        Assert.DoesNotContain("Rueckfrage: Erfasst:", requests[1]);
        Assert.Contains("grosse Portion", requests[1]);

        var job = Assert.Single((await JobsAsync(client)).EnumerateArray());
        Assert.Single(job.GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task Confirm_ClearsReviewAndHidesJob()
    {
        await ClearJobsAsync();
        var (client, _, _) = await factory.CreateUserAsync();
        factory.GeminiResponder = _ => StubGeminiHandler.Payload(Item("Reis", 150));
        var id = await EnqueueAsync(client, "Reis");
        await ProcessAsync(factory);

        var response = await client.PostAsync($"/api/ai/jobs/{id}/confirm", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Empty((await JobsAsync(client)).EnumerateArray());
        var summary = await client.GetFromJsonAsync<JsonElement>("/api/meals/summary?date=2026-12-19");
        var entry = Assert.Single(summary.GetProperty("entries").EnumerateArray());
        Assert.False(entry.GetProperty("needsReview").GetBoolean());
    }

    [Fact]
    public async Task Delete_RemovesJobAndEntries()
    {
        await ClearJobsAsync();
        var (client, _, _) = await factory.CreateUserAsync();
        factory.GeminiResponder = _ => StubGeminiHandler.Payload(Item("Suppe", 300));
        var id = await EnqueueAsync(client, "Suppe");
        await ProcessAsync(factory);

        var response = await client.DeleteAsync($"/api/ai/jobs/{id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Empty((await JobsAsync(client)).EnumerateArray());
        var summary = await client.GetFromJsonAsync<JsonElement>("/api/meals/summary?date=2026-12-19");
        Assert.Equal(0, summary.GetProperty("totalEntries").GetInt32());
    }

    [Fact]
    public async Task Retry_OnlyForFailed()
    {
        var (client, _, userId) = await factory.CreateUserAsync();
        var failed = await SeedJobAsync(factory, userId, "Apfel", tweak: j => j.Status = AiJobStatus.Failed);

        var ok = await client.PostAsync($"/api/ai/jobs/{failed}/retry", null);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var job = await LoadJobAsync(factory, failed);
        Assert.Equal(AiJobStatus.Pending, job!.Status);
        Assert.Equal(0, job.Attempts);

        var again = await client.PostAsync($"/api/ai/jobs/{failed}/retry", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task OtherUser_Gets404()
    {
        var (owner, _, _) = await factory.CreateUserAsync();
        var (stranger, _, _) = await factory.CreateUserAsync();
        var id = await EnqueueAsync(owner, "Geheimes Essen");

        Assert.Empty((await JobsAsync(stranger)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound,
            (await stranger.PostAsJsonAsync($"/api/ai/jobs/{id}/feedback", new { text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/ai/jobs/{id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/ai/jobs/{id}/retry", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/ai/jobs/{id}")).StatusCode);
    }

    [Fact]
    public async Task Enqueue_WithoutToken_Returns401()
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/ai/jobs", new { text = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
