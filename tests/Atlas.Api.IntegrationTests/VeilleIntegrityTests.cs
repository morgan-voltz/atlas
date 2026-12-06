using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Intégrité de la veille, de bout en bout avec des comptes réels : format et espace de noms des codes de packs
/// utilisateurs.
/// </summary>
/// <remarks>
/// Abonnements amorcés directement en base : créer une source par l'API exige un fetch RSS réel (cf.
/// <see cref="VeillePackVisibilityTests"/>).
/// </remarks>
[Collection(ApiCollection.Name)]
public sealed class VeilleIntegrityTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-integrite";

    [Theory]
    [InlineData("u-ma veille")]
    [InlineData("u-a/b")]
    [InlineData("u-veille-éco")]
    [InlineData("cabinet-pi")]
    [InlineData("nouveau-metier")]
    public async Task Creating_a_user_pack_with_a_malformed_or_reserved_code_is_rejected(string code)
    {
        TestUser author = await RegisterAsync("auteur");
        Guid subscriptionId = await SeedSubscriptionAsync(author.Id);

        HttpResponseMessage response = await author.Client.PostAsJsonAsync(
            "/veille/packs/user",
            new { code, name = "Pack refusé", description = "desc", subscriptionIds = new[] { subscriptionId } });

        // « cabinet-pi » (catalogue actuel) et « nouveau-metier » (futur pack possible) sont hors de l'espace « u- » :
        // un utilisateur ne peut plus réserver le code d'un pack système.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("validation.failed");
        body.GetProperty("errors").TryGetProperty("Code", out _).Should().BeTrue();
        (await GetAuthoredAsync(author.Client)).Should().BeEmpty();
    }

    // ---- Helpers ----

    private async Task<TestUser> RegisterAsync(string label)
    {
        HttpClient client = factory.CreateClient();
        string email = $"integrite-{label}-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;

        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return new TestUser(client, userId);
    }

    /// <summary>Amorce en base une source (sans fetch réseau) et l'abonnement de l'utilisateur à celle-ci.</summary>
    private async Task<Guid> SeedSubscriptionAsync(Guid userId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        FeedSource source = FeedSource.Create(
            "Source intégrité", $"https://example.org/integrite/{Guid.NewGuid():N}.xml", FeedSourceType.Rss,
            TimeSpan.FromHours(1), now).Value!;
        var subscription = VeilleSubscription.Create(new UserId(userId), source.Id, now);
        await db.FeedSources.AddAsync(source);
        await db.VeilleSubscriptions.AddAsync(subscription);
        await db.SaveChangesAsync();

        return subscription.Id.Value;
    }

    private static async Task<IReadOnlyList<JsonElement>> GetAuthoredAsync(HttpClient client)
    {
        HttpResponseMessage response = await client.GetAsync("/veille/packs/mine/authored");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
    }

    private sealed record TestUser(HttpClient Client, Guid Id);
}
