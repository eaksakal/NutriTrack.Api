using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using NutriTrack.Api.Tests.Infrastructure;

namespace NutriTrack.Api.Tests;

public class AutoLoginEndpointTests
{
    /// <summary>Eigene Instanz je Test, weil Auth:AutoLoginEmail pro Instanz gesetzt wird.</summary>
    private sealed class AutoLoginFactory(string? email) : NutriTrackApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Auth:AutoLoginEmail", email ?? string.Empty);
        }
    }

    [Fact]
    public async Task Auto_WithoutSetting_ReturnsNotFound()
    {
        using var f = new AutoLoginFactory(null);
        await f.ResetDatabaseAsync();

        var response = await f.CreateClient().PostAsync("/api/auth/auto", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Auto_WithSetting_CreatesUserAndTokenWorks()
    {
        using var f = new AutoLoginFactory("ich@nutritrack.test");
        await f.ResetDatabaseAsync();
        var client = f.CreateClient();

        var response = await client.PostAsync("/api/auth/auto", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var auth = await response.Content.ReadFromJsonAsync<AuthResponseDto>();
        Assert.Equal("ich@nutritrack.test", auth!.Email);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var me = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task Auto_WithExistingAccount_ReusesSameUser()
    {
        using var f = new AutoLoginFactory("bestand@nutritrack.test");
        await f.ResetDatabaseAsync();
        var (_, _, userId) = await f.CreateUserAsync("bestand@nutritrack.test");
        var client = f.CreateClient();

        var auth = await (await client.PostAsync("/api/auth/auto", null)).Content.ReadFromJsonAsync<AuthResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
        var me = await client.GetFromJsonAsync<MeDto>("/api/auth/me");

        Assert.Equal(userId, me!.UserId);
    }

    private sealed record MeDto(string UserId, string Email);
}
