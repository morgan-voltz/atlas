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
/// F-049 — contrôle d'accès des packs de veille, de bout en bout avec deux comptes réels. Reproduit le défaut
/// corrigé : le brouillon (<c>Private</c>) d'un utilisateur apparaissait au catalogue F-042 de tous les comptes
/// et pouvait être adopté par n'importe qui (apply → 200, subscriptionsAdded = 1). Un pack non visible doit
/// désormais répondre exactement comme un code inconnu (404 <c>veille.veille_pack_not_found</c>).
/// </summary>
/// <remarks>
/// Les abonnements et le pack système sont amorcés directement en base : créer une source par l'API exige un
/// fetch RSS réel (anti-SSRF : WireMock en loopback est refusé), cf. <see cref="VeilleErrorMappingTests"/>.
/// </remarks>
[Collection(ApiCollection.Name)]
public sealed class VeillePackVisibilityTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-f049";

    private const string NotFound = "veille.veille_pack_not_found";

    // Toutes les opérations adressant un pack par son code (F-042 + F-049).
    private static readonly PackOperation[] OperationsByCode =
    [
        new("apply", HttpMethod.Post, code => $"/veille/packs/{code}/apply"),
        new("sync", HttpMethod.Post, code => $"/veille/packs/{code}/sync"),
        new("like", HttpMethod.Post, code => $"/veille/packs/{code}/like"),
        new("unlike", HttpMethod.Delete, code => $"/veille/packs/{code}/like"),
        new("report", HttpMethod.Post, code => $"/veille/packs/{code}/report", new { reason = "Signalement de test" }),
        new("publish", HttpMethod.Patch, code => $"/veille/packs/user/{code}/publish"),
        new("unpublish", HttpMethod.Patch, code => $"/veille/packs/user/{code}/unpublish"),
    ];

    [Fact]
    public async Task Private_draft_of_another_user_is_invisible_and_cannot_be_adopted()
    {
        TestUser author = await RegisterAsync("auteur");
        Subscription seeded = await SeedSubscriptionAsync(author.Id);
        string systemCode = await SeedSystemPackAsync(seeded.SourceId);
        string draftCode = await CreateDraftAsync(author, seeded.SubscriptionId);
        TestUser other = await RegisterAsync("tiers");

        // Catalogue F-042 : packs système uniquement — ni le tiers ni l'auteur n'y voient le brouillon.
        (await GetCodesAsync(other.Client, "/veille/packs")).Should().Contain(systemCode).And.NotContain(draftCode);
        (await GetCodesAsync(author.Client, "/veille/packs")).Should().NotContain(draftCode);
        // Catalogue communautaire F-049 : un brouillon n'est pas publié.
        (await GetCodesAsync(other.Client, "/veille/packs/community?page=1&pageSize=100")).Should().NotContain(draftCode);

        // Toute opération par code sur le brouillon d'autrui répond exactement comme sur un code inconnu.
        string unknownCode = $"inconnu-{Guid.NewGuid():N}";
        foreach (PackOperation operation in OperationsByCode)
        {
            Problem onDraft = await ProblemAsync(await SendAsync(other.Client, operation, draftCode));
            Problem onUnknown = await ProblemAsync(await SendAsync(other.Client, operation, unknownCode));

            onDraft.Status.Should().Be(HttpStatusCode.NotFound, "{0} sur le brouillon d'autrui", operation.Name);
            onDraft.Code.Should().Be(NotFound, "{0} ne doit pas révéler l'existence du brouillon", operation.Name);
            onDraft.Should().Be(onUnknown, "{0} : réponse indiscernable d'un code inconnu", operation.Name);
        }

        // Rien n'a fuité côté tiers : aucune inscription, aucun abonnement créé.
        (await GetCodesAsync(other.Client, "/veille/packs/mine")).Should().BeEmpty();
        (await GetSourceIdsAsync(other.Client)).Should().BeEmpty();

        // Et le brouillon est intact côté auteur (toujours Private, non publié par le PATCH du tiers).
        JsonElement authored = await GetAuthoredAsync(author.Client, draftCode);
        authored.GetProperty("visibility").GetString().Should().Be("Private");
    }

    [Fact]
    public async Task Author_can_apply_and_sync_own_private_draft_but_not_like_or_report_it()
    {
        TestUser author = await RegisterAsync("auteur");
        Subscription seeded = await SeedSubscriptionAsync(author.Id);
        string draftCode = await CreateDraftAsync(author, seeded.SubscriptionId);

        HttpResponseMessage apply = await author.Client.PostAsync($"/veille/packs/{draftCode}/apply", content: null);
        apply.StatusCode.Should().Be(HttpStatusCode.OK);
        (await apply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscriptionsAdded").GetInt32()
            .Should().Be(0, "l'auteur est déjà abonné aux sources de son pack");
        (await GetCodesAsync(author.Client, "/veille/packs/mine")).Should().Contain(draftCode);

        HttpResponseMessage sync = await author.Client.PostAsync($"/veille/packs/{draftCode}/sync", content: null);
        sync.StatusCode.Should().Be(HttpStatusCode.OK);

        // Visible par son auteur mais hors marketplace : « not_public » (et non not_found) est légitime ici.
        Problem like = await ProblemAsync(await author.Client.PostAsync($"/veille/packs/{draftCode}/like", content: null));
        like.Code.Should().Be("veille.veille_pack_not_public");
        Problem report = await ProblemAsync(await author.Client.PostAsJsonAsync(
            $"/veille/packs/{draftCode}/report", new { reason = "Auto-signalement" }));
        report.Code.Should().Be("veille.veille_pack_not_public");
    }

    [Fact]
    public async Task Third_party_adherent_loses_access_when_author_unpublishes_but_keeps_subscriptions()
    {
        TestUser author = await RegisterAsync("auteur");
        Subscription seeded = await SeedSubscriptionAsync(author.Id);
        string code = await CreateDraftAsync(author, seeded.SubscriptionId);
        TestUser adherent = await RegisterAsync("adherent");

        // 1. Publication : le pack devient adoptable par un tiers.
        (await author.Client.PatchAsync($"/veille/packs/user/{code}/publish", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetCodesAsync(adherent.Client, "/veille/packs/community?page=1&pageSize=100")).Should().Contain(code);
        (await GetCodesAsync(adherent.Client, "/veille/packs")).Should().NotContain(code, "le catalogue F-042 reste réservé aux packs système");

        HttpResponseMessage adopted = await adherent.Client.PostAsync($"/veille/packs/{code}/apply", content: null);
        adopted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await adopted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscriptionsAdded").GetInt32().Should().Be(1);
        (await GetCodesAsync(adherent.Client, "/veille/packs/mine")).Should().Contain(code);
        (await adherent.Client.PostAsync($"/veille/packs/{code}/like", content: null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetAuthoredAsync(author.Client, code)).GetProperty("likesCount").GetInt32().Should().Be(1);

        // 2. L'auteur repasse son pack en brouillon.
        (await author.Client.PatchAsync($"/veille/packs/user/{code}/unpublish", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Le pack n'existe plus pour l'adhérent : ni catalogue, ni /mine, ni apply / sync / like.
        (await GetCodesAsync(adherent.Client, "/veille/packs/community?page=1&pageSize=100")).Should().NotContain(code);
        (await GetCodesAsync(adherent.Client, "/veille/packs/mine")).Should().NotContain(code);
        foreach (string path in new[] { $"/veille/packs/{code}/sync", $"/veille/packs/{code}/apply", $"/veille/packs/{code}/like" })
        {
            Problem problem = await ProblemAsync(await adherent.Client.PostAsync(path, content: null));
            problem.Status.Should().Be(HttpStatusCode.NotFound, path);
            problem.Code.Should().Be(NotFound, path);
        }

        // 4. Rien n'est retiré chez lui : son abonnement à la source reste le sien.
        (await GetSourceIdsAsync(adherent.Client)).Should().Contain(seeded.SourceId);

        // 5. Il peut retirer SON like (donnée qui lui appartient) ; une fois retiré, le pack redevient indiscernable.
        (await adherent.Client.DeleteAsync($"/veille/packs/{code}/like")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetAuthoredAsync(author.Client, code)).GetProperty("likesCount").GetInt32().Should().Be(0);
        Problem secondUnlike = await ProblemAsync(await adherent.Client.DeleteAsync($"/veille/packs/{code}/like"));
        secondUnlike.Code.Should().Be(NotFound);
    }

    // ---- Helpers ----

    private async Task<TestUser> RegisterAsync(string label)
    {
        HttpClient client = factory.CreateClient();
        string email = $"f049-{label}-{Guid.NewGuid():N}@example.com";

        HttpResponseMessage register = await client.PostAsJsonAsync("/auth/register", new { email, password = Password });
        register.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;

        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        HttpResponseMessage verify = await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}");
        verify.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return new TestUser(client, userId);
    }

    /// <summary>Amorce en base une source (sans fetch réseau) et l'abonnement de l'utilisateur à celle-ci.</summary>
    private async Task<Subscription> SeedSubscriptionAsync(Guid userId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        FeedSource source = FeedSource.Create(
            "Source F-049", $"https://example.org/f049/{Guid.NewGuid():N}.xml", FeedSourceType.Rss, TimeSpan.FromHours(1), now).Value!;
        var subscription = VeilleSubscription.Create(new UserId(userId), source.Id, now);
        await db.FeedSources.AddAsync(source);
        await db.VeilleSubscriptions.AddAsync(subscription);
        await db.SaveChangesAsync();

        return new Subscription(subscription.Id.Value, source.Id.Value);
    }

    private async Task<string> SeedSystemPackAsync(Guid sourceId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();

        VeillePack pack = VeillePack.Create(
            $"sys-{Guid.NewGuid():N}", "Pack système F-049", "Pack curé de test", DateTimeOffset.UtcNow).Value!;
        pack.SetSources([new FeedSourceId(sourceId)]);
        await db.VeillePacks.AddAsync(pack);
        await db.SaveChangesAsync();

        return pack.Code;
    }

    private static async Task<string> CreateDraftAsync(TestUser author, Guid subscriptionId)
    {
        string code = $"u-brouillon-{Guid.NewGuid():N}";
        HttpResponseMessage created = await author.Client.PostAsJsonAsync(
            "/veille/packs/user",
            new { code, name = "Brouillon F-049", description = "Pack privé de test", subscriptionIds = new[] { subscriptionId } });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("visibility").GetString().Should().Be("Private");
        return code;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, PackOperation operation, string code)
    {
        using var request = new HttpRequestMessage(operation.Method, operation.Path(code));
        if (operation.Body is not null)
        {
            request.Content = JsonContent.Create(operation.Body);
        }

        return await client.SendAsync(request);
    }

    private static async Task<IReadOnlyList<string>> GetCodesAsync(HttpClient client, string path)
    {
        HttpResponseMessage response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);

        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        JsonElement packs = body.ValueKind == JsonValueKind.Array ? body : body.GetProperty("items");
        return packs.EnumerateArray().Select(pack => pack.GetProperty("code").GetString()!).ToList();
    }

    private static async Task<JsonElement> GetAuthoredAsync(HttpClient author, string code)
    {
        HttpResponseMessage response = await author.GetAsync("/veille/packs/mine/authored");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        JsonElement packs = await response.Content.ReadFromJsonAsync<JsonElement>();
        return packs.EnumerateArray().Single(pack => pack.GetProperty("code").GetString() == code);
    }

    private static async Task<IReadOnlyList<Guid>> GetSourceIdsAsync(HttpClient client)
    {
        HttpResponseMessage response = await client.GetAsync("/feed/subscriptions");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        JsonElement subscriptions = await response.Content.ReadFromJsonAsync<JsonElement>();
        return subscriptions.EnumerateArray().Select(subscription => subscription.GetProperty("sourceId").GetGuid()).ToList();
    }

    private static async Task<Problem> ProblemAsync(HttpResponseMessage response)
    {
        // Corps vide (204, 202…) : l'assertion sur le statut échouera lisiblement plutôt qu'au parsing JSON.
        string raw = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Problem(response.StatusCode, Code: null, Detail: null);
        }

        using JsonDocument document = JsonDocument.Parse(raw);
        JsonElement body = document.RootElement;
        return new Problem(
            response.StatusCode,
            body.TryGetProperty("code", out JsonElement code) ? code.GetString() : null,
            body.TryGetProperty("detail", out JsonElement detail) ? detail.GetString() : null);
    }

    private sealed record TestUser(HttpClient Client, Guid Id);

    private sealed record Subscription(Guid SubscriptionId, Guid SourceId);

    private sealed record PackOperation(string Name, HttpMethod Method, Func<string, string> Path, object? Body = null);

    private sealed record Problem(HttpStatusCode Status, string? Code, string? Detail);
}
