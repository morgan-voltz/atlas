using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Domain.Inpi;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Courses « vérifier puis insérer » (<c>docs/17</c> §16) : des requêtes concurrentes passent toutes le contrôle
/// préalable (aucune ligne encore) puis insèrent la même valeur unique, et l'index unique tranche. Avant correctif, la
/// perdante répondait <b>500</b> (violation d'unicité, SQLSTATE 23505) ; elle reçoit désormais la réponse de son
/// contrôle préalable : le 409 existant, un succès idempotent, ou un nouvel essai sur l'état relu (la ligne gagnante
/// est validée avant que la violation ne soit levée). Chaque course est forcée à chaque exécution par
/// <see cref="SaveRendezvous"/> — écritures réelles et simultanées sur PostgreSQL —, et chaque test vérifie qu'elle a
/// bien eu lieu.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class CheckThenInsertRaceTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-races";

    [Fact]
    public async Task Concurrent_registrations_with_the_same_email_create_one_account_and_answer_409_to_the_other()
    {
        await using RacingHost host = CreateHost();
        HttpClient anonymous = host.CreateClient();
        string email = $"course-{Guid.NewGuid():N}@example.com";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => anonymous.PostAsJsonAsync("/auth/register", new { email, password = Password }),
            () => anonymous.PostAsJsonAsync("/auth/register", new { email, password = Password }));

        await ShouldBeOneSuccessAndConflictsAsync(responses, HttpStatusCode.OK, "users.email_already_in_use");
        EmailAddress address = EmailAddress.Create(email).Value!;
        (await QueryAsync(db => db.Users.CountAsync(user => user.Email == address))).Should().Be(1);
    }

    [Theory]
    [InlineData("/favorites/companies", """{ "siren": "652014051", "name": "Carrefour" }""",
        "favorites.company_already_favorite")]
    [InlineData("/favorites/trademarks", """{ "depositNumber": "4123456", "name": "Atlas" }""",
        "favorites.trademark_already_favorite")]
    [InlineData("/favorites/patents", """{ "publicationNumber": "EP2937234A1", "title": "Atlas" }""",
        "favorites.patent_already_favorite")]
    public async Task Concurrent_additions_of_the_same_favorite_keep_one_and_answer_409_to_the_other(
        string path,
        string body,
        string conflictCode)
    {
        // Double clic : deux ajouts du même favori par le même compte.
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsync(path, Json(body)),
            () => user.Client.PostAsync(path, Json(body)));

        await ShouldBeOneSuccessAndConflictsAsync(responses, HttpStatusCode.NoContent, conflictCode);
        (await GetArrayAsync(user.Client, path)).Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_creations_of_user_packs_with_the_same_code_keep_one_and_answer_409_to_the_other()
    {
        // Constat d'origine : deux POST /veille/packs/user simultanés au même code → 201 et 500 (IX_veille_pack_code).
        await using RacingHost host = CreateHost();
        TestUser alice = await RegisterAsync(host);
        TestUser bob = await RegisterAsync(host);
        Guid source = await SeedSourceAsync();
        Guid aliceSubscription = await SeedSubscriptionAsync(alice.Id, source);
        Guid bobSubscription = await SeedSubscriptionAsync(bob.Id, source);
        string code = $"u-course-{Guid.NewGuid():N}";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => alice.Client.PostAsJsonAsync("/veille/packs/user", NewPack(code, aliceSubscription)),
            () => bob.Client.PostAsJsonAsync("/veille/packs/user", NewPack(code, bobSubscription)));

        await ShouldBeOneSuccessAndConflictsAsync(
            responses, HttpStatusCode.Created, "veille.veille_pack_code_already_used");
        (await QueryAsync(db => db.VeillePacks.CountAsync(pack => pack.Code == code))).Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_likes_of_a_pack_by_the_same_account_all_succeed_and_count_once()
    {
        await using RacingHost host = CreateHost();
        TestUser author = await RegisterAsync(host);
        TestUser fan = await RegisterAsync(host);
        Guid source = await SeedSourceAsync();
        string code = await CreatePublishedPackAsync(author, await SeedSubscriptionAsync(author.Id, source));

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => fan.Client.PostAsync($"/veille/packs/{code}/like", content: null),
            () => fan.Client.PostAsync($"/veille/packs/{code}/like", content: null),
            () => fan.Client.PostAsync($"/veille/packs/{code}/like", content: null));

        // Like idempotent : chaque requête réussit, un seul like est enregistré et compté.
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.NoContent);
        (await GetAuthoredPackAsync(author.Client, code)).GetProperty("likesCount").GetInt32().Should().Be(1);
        var fanId = new UserId(fan.Id);
        (await QueryAsync(db => db.VeillePackLikes.CountAsync(like => like.UserId == fanId))).Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_applications_of_the_same_pack_enroll_once_and_both_succeed()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        string code = await SeedSystemPackAsync(await SeedSourceAsync(), await SeedSourceAsync());

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsync($"/veille/packs/{code}/apply", content: null),
            () => user.Client.PostAsync($"/veille/packs/{code}/apply", content: null));

        // Idempotent : la seconde, rejouée sur l'inscription gagnante, n'ajoute rien.
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        (await SumAsync(responses, "subscriptionsAdded")).Should().Be(2);
        var userId = new UserId(user.Id);
        (await QueryAsync(db => db.VeillePackEnrollments.CountAsync(enrollment => enrollment.UserId == userId)))
            .Should().Be(1);
        (await QueryAsync(db => db.VeilleSubscriptions.CountAsync(subscription => subscription.UserId == userId)))
            .Should().Be(2);
    }

    [Fact]
    public async Task Concurrent_synchronisations_of_a_pack_subscribe_once_to_its_new_source()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        Guid first = await SeedSourceAsync();
        string code = await SeedSystemPackAsync(first);
        (await user.Client.PostAsync($"/veille/packs/{code}/apply", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid added = await SeedSourceAsync();
        await AddSourceToPackAsync(code, first, added);

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsync($"/veille/packs/{code}/sync", content: null),
            () => user.Client.PostAsync($"/veille/packs/{code}/sync", content: null));

        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        (await SumAsync(responses, "subscriptionsAdded")).Should().Be(1);
        var userId = new UserId(user.Id);
        var addedId = new FeedSourceId(added);
        (await QueryAsync(db => db.VeilleSubscriptions
                .CountAsync(subscription => subscription.UserId == userId && subscription.SourceId == addedId)))
            .Should().Be(1);
        (await QueryAsync(db => db.VeillePackEnrollments
                .Where(enrollment => enrollment.UserId == userId)
                .Select(enrollment => enrollment.AppliedVersion)
                .SingleAsync()))
            .Should().Be(2, "l'inscription est synchronisée sur la nouvelle version du pack");
    }

    [Fact]
    public async Task Same_new_feed_url_added_concurrently_by_two_accounts_is_stored_once_and_subscribed_by_both()
    {
        // Sources partagées entre comptes : la requête qui perd la course d'insertion de la source s'abonne à celle
        // enregistrée par l'autre.
        await using RacingHost host = CreateHost();
        TestUser alice = await RegisterAsync(host);
        TestUser bob = await RegisterAsync(host);
        string url = $"https://example.org/course/{Guid.NewGuid():N}.xml";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => alice.Client.PostAsJsonAsync("/feed/sources", new { url }),
            () => bob.Client.PostAsJsonAsync("/feed/sources", new { url }));

        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Created);
        Guid[] sourceIds = await Task.WhenAll(responses.Select(async response =>
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sourceId").GetGuid()));
        sourceIds.Distinct().Should().ContainSingle("les deux comptes sont abonnés à la même source");
        var sourceId = new FeedSourceId(sourceIds[0]);
        (await QueryAsync(db => db.FeedSources.CountAsync(source => source.Url == url))).Should().Be(1);
        (await QueryAsync(db => db.VeilleSubscriptions.CountAsync(subscription => subscription.SourceId == sourceId)))
            .Should().Be(2);
    }

    [Fact]
    public async Task Same_new_feed_url_added_twice_concurrently_by_one_account_answers_409_to_the_second()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        string url = $"https://example.org/course/{Guid.NewGuid():N}.xml";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsJsonAsync("/feed/sources", new { url }),
            () => user.Client.PostAsJsonAsync("/feed/sources", new { url }));

        await ShouldBeOneSuccessAndConflictsAsync(responses, HttpStatusCode.Created, "veille.already_subscribed");
        (await QueryAsync(db => db.FeedSources.CountAsync(source => source.Url == url))).Should().Be(1);
        (await GetArrayAsync(user.Client, "/feed/subscriptions")).Should().ContainSingle();
    }

    [Fact]
    public async Task Existing_feed_source_subscribed_twice_concurrently_by_one_account_answers_409_to_the_second()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        string url = $"https://example.org/course/{Guid.NewGuid():N}.xml";
        await SeedSourceAsync(url);

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsJsonAsync("/feed/sources", new { url }),
            () => user.Client.PostAsJsonAsync("/feed/sources", new { url }));

        await ShouldBeOneSuccessAndConflictsAsync(responses, HttpStatusCode.Created, "veille.already_subscribed");
        (await GetArrayAsync(user.Client, "/feed/subscriptions")).Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_first_state_changes_of_an_item_are_both_applied_to_a_single_state()
    {
        // Deux PATCH simultanés sur un item encore sans état : l'un crée l'état, l'autre — rejoué sur l'état relu —
        // y applique son propre drapeau au lieu de répondre 500.
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        Guid item = await SeedFeedItemAsync(await SeedSourceAsync());

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PatchAsJsonAsync($"/feed/items/{item}/state", new { isRead = true }),
            () => user.Client.PatchAsJsonAsync($"/feed/items/{item}/state", new { isFavorite = true }));

        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        FeedItemUserState state = (await StatesAsync(user, item)).Should().ContainSingle().Subject;
        state.IsRead.Should().BeTrue();
        state.IsFavorite.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_first_state_changes_with_distinct_flags_keep_every_acknowledged_flag()
    {
        // Constat de revue : dès trois premiers PATCH simultanés, les perdants — relâchés ensemble par la validation de
        // la gagnante — relisaient le même état puis l'enregistraient en entier : le dernier enregistré effaçait le
        // drapeau de l'autre, pourtant acquitté par un 200. Les nouveaux essais sont retenus ici jusqu'à ce que chacun
        // ait relu l'état : si l'enregistrement réécrit les drapeaux non modifiés, l'un manque à chaque exécution.
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        Guid item = await SeedFeedItemAsync(await SeedSourceAsync());
        string[] flags = ["isRead", "isFavorite", "isArchived"];

        HttpResponseMessage[] responses = await host.RaceWithRetriesAsync(
            2,
            [.. flags.Select(flag => (Func<Task<HttpResponseMessage>>)(() => PatchStateAsync(user, item, flag)))]);

        await ShouldAllAcknowledgeTheirFlagAsync(responses, flags);
        FeedItemUserState state = (await StatesAsync(user, item)).Should().ContainSingle().Subject;
        state.IsRead.Should().BeTrue();
        state.IsFavorite.Should().BeTrue();
        state.IsArchived.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_changes_of_an_existing_state_with_distinct_flags_keep_both_flags()
    {
        // Même mécanisme sans course d'insertion : deux PATCH simultanés lisent le même état existant ; enregistré en
        // entier, le dernier effaçait le drapeau posé par l'autre (lost update préexistant, docs/17 §16).
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        Guid item = await SeedFeedItemAsync(await SeedSourceAsync());
        (await PatchStateAsync(user, item, "isRead")).StatusCode.Should().Be(HttpStatusCode.OK);
        string[] flags = ["isFavorite", "isArchived"];

        HttpResponseMessage[] responses = await host.RaceAsync(
            [.. flags.Select(flag => (Func<Task<HttpResponseMessage>>)(() => PatchStateAsync(user, item, flag)))]);

        await ShouldAllAcknowledgeTheirFlagAsync(responses, flags);
        FeedItemUserState state = (await StatesAsync(user, item)).Should().ContainSingle().Subject;
        state.IsRead.Should().BeTrue();
        state.IsFavorite.Should().BeTrue();
        state.IsArchived.Should().BeTrue();
    }

    [Fact]
    public async Task Same_push_token_registered_twice_concurrently_by_one_account_is_registered_once()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);
        string token = $"fcm-course-{Guid.NewGuid():N}";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token, label = "Pixel" }),
            () => user.Client.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token, label = "Pixel" }));

        // La seconde, rejouée sur l'enregistrement gagnant, n'en est qu'un « touch » : même identifiant.
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        Guid[] ids = await ReadIdsAsync(responses);
        ids.Distinct().Should().ContainSingle();
        (await QueryAsync(db => db.DeviceRegistrations.CountAsync(device => device.Token == token))).Should().Be(1);
    }

    [Fact]
    public async Task Same_push_token_registered_concurrently_by_two_accounts_ends_with_a_single_owner()
    {
        // Deux comptes sur le même appareil au même instant : le token reste unique et appartient à l'un d'eux —
        // celui dont la requête, rejouée après la course, l'a transféré à son compte.
        await using RacingHost host = CreateHost();
        TestUser alice = await RegisterAsync(host);
        TestUser bob = await RegisterAsync(host);
        string token = $"fcm-course-{Guid.NewGuid():N}";

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => alice.Client.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token }),
            () => bob.Client.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token }));

        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        Guid[] ids = await ReadIdsAsync(responses);
        var registrations = await QueryAsync(db => db.DeviceRegistrations
            .Where(device => device.Token == token)
            .Select(device => new { device.Id, device.UserId })
            .ToListAsync());
        registrations.Should().ContainSingle();
        TestUser owner = registrations[0].UserId == new UserId(alice.Id) ? alice : bob;
        TestUser other = owner == alice ? bob : alice;
        registrations[0].Id.Value.Should().Be(owner == alice ? ids[0] : ids[1]);
        (await GetArrayAsync(owner.Client, "/devices")).Should().ContainSingle();
        (await GetArrayAsync(other.Client, "/devices")).Should().BeEmpty();
    }

    [Fact]
    public async Task Concurrent_first_inpi_connections_of_an_account_store_a_single_set_of_credentials()
    {
        await using RacingHost host = CreateHost();
        TestUser user = await RegisterAsync(host);

        HttpResponseMessage[] responses = await host.RaceAsync(
            () => user.Client.PostAsJsonAsync("/inpi/connection", new { username = "inpi-a", password = "secret-a" }),
            () => user.Client.PostAsJsonAsync("/inpi/connection", new { username = "inpi-b", password = "secret-b" }));

        // Connexion = remplacement des identifiants : la seconde, rejouée, met à jour ceux de la première.
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.NoContent);
        var userId = new UserId(user.Id);
        (await QueryAsync(db => db.InpiCredentials.CountAsync(credentials => credentials.UserId == userId)))
            .Should().Be(1);
    }

    // ---- Hôte et requêtes ----

    /// <summary>
    /// Hôte de test dont les enregistrements passent par un <see cref="SaveRendezvous"/>, sans aucun appel réseau : le
    /// fetch RSS de <c>POST /feed/sources</c> et l'authentification INPI de <c>POST /inpi/connection</c> sont simulés.
    /// </summary>
    private RacingHost CreateHost()
    {
        var rendezvous = new SaveRendezvous();
        WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureDbContext<AtlasDbContext>(options => options.AddInterceptors(rendezvous));

                services.RemoveAll<IExternalContentSource>();
                services.AddSingleton<IExternalContentSource, ReachableFeed>();
                services.RemoveAll<IInpiAuthenticationProvider>();
                services.AddSingleton<IInpiAuthenticationProvider, AcceptingInpi>();
            }));

        return new RacingHost(host, rendezvous);
    }

    private async Task<TestUser> RegisterAsync(RacingHost host)
    {
        HttpClient client = host.CreateClient();
        string email = $"course-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return new TestUser(client, userId);
    }

    private static object NewPack(string code, Guid subscriptionId) => new
    {
        code,
        name = "Pack de course",
        description = "Pack de test",
        subscriptionIds = new[] { subscriptionId },
    };

    private static async Task<string> CreatePublishedPackAsync(TestUser author, Guid subscriptionId)
    {
        string code = $"u-course-{Guid.NewGuid():N}";
        (await author.Client.PostAsJsonAsync("/veille/packs/user", NewPack(code, subscriptionId)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await author.Client.PatchAsync($"/veille/packs/user/{code}/publish", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return code;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>
    /// <c>PATCH /feed/items/{id}/state</c> qui pose un seul drapeau (<c>isRead</c>, <c>isFavorite</c>…).
    /// </summary>
    private static Task<HttpResponseMessage> PatchStateAsync(TestUser user, Guid item, string flag) =>
        user.Client.PatchAsJsonAsync($"/feed/items/{item}/state", new Dictionary<string, bool> { [flag] = true });

    // ---- Assertions ----

    /// <summary>
    /// Exactement une réponse de succès ; toutes les autres sont le conflit attendu (ProblemDetails avec son code
    /// métier), jamais un 500.
    /// </summary>
    private static async Task ShouldBeOneSuccessAndConflictsAsync(
        HttpResponseMessage[] responses,
        HttpStatusCode success,
        string conflictCode)
    {
        HttpStatusCode[] statuses = [.. responses.Select(response => response.StatusCode)];
        statuses.Count(status => status == success).Should().Be(1, "statuts reçus : {0}", string.Join(", ", statuses));

        foreach (HttpResponseMessage conflict in responses.Where(response => response.StatusCode != success))
        {
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict, await conflict.Content.ReadAsStringAsync());
            (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
                .Should().Be(conflictCode);
        }
    }

    /// <summary>Chaque PATCH d'état répond 200 et son corps confirme le drapeau qu'il a posé (même rang).</summary>
    private static async Task ShouldAllAcknowledgeTheirFlagAsync(HttpResponseMessage[] responses, string[] flags)
    {
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        for (int rank = 0; rank < responses.Length; rank++)
        {
            (await responses[rank].Content.ReadFromJsonAsync<JsonElement>()).GetProperty(flags[rank]).GetBoolean()
                .Should().BeTrue(flags[rank]);
        }
    }

    private static async Task<int> SumAsync(IEnumerable<HttpResponseMessage> responses, string property)
    {
        int[] values = await Task.WhenAll(responses.Select(async response =>
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty(property).GetInt32()));
        return values.Sum();
    }

    private static async Task<Guid[]> ReadIdsAsync(IEnumerable<HttpResponseMessage> responses) =>
        await Task.WhenAll(responses.Select(async response =>
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid()));

    private static async Task<JsonElement[]> GetArrayAsync(HttpClient client, string path)
    {
        HttpResponseMessage response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()];
    }

    private static async Task<JsonElement> GetAuthoredPackAsync(HttpClient author, string code) =>
        (await GetArrayAsync(author, "/veille/packs/mine/authored"))
            .Single(pack => pack.GetProperty("code").GetString() == code);

    // ---- Données amorcées en base (sans fetch réseau) ----

    private async Task<T> QueryAsync<T>(Func<AtlasDbContext, Task<T>> query)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AtlasDbContext>());
    }

    private async Task<Guid> SeedSourceAsync(string? url = null)
    {
        FeedSource source = FeedSource.Create(
            "Source de course",
            url ?? $"https://example.org/course/{Guid.NewGuid():N}.xml",
            FeedSourceType.Rss,
            TimeSpan.FromHours(1),
            DateTimeOffset.UtcNow).Value!;

        return await QueryAsync(async db =>
        {
            await db.FeedSources.AddAsync(source);
            await db.SaveChangesAsync();
            return source.Id.Value;
        });
    }

    private Task<Guid> SeedSubscriptionAsync(Guid userId, Guid sourceId) => QueryAsync(async db =>
    {
        var subscription = VeilleSubscription.Create(
            new UserId(userId), new FeedSourceId(sourceId), DateTimeOffset.UtcNow);
        await db.VeilleSubscriptions.AddAsync(subscription);
        await db.SaveChangesAsync();
        return subscription.Id.Value;
    });

    private Task<string> SeedSystemPackAsync(params Guid[] sourceIds) => QueryAsync(async db =>
    {
        VeillePack pack = VeillePack.Create(
            $"course-{Guid.NewGuid():N}", "Pack système de course", "Pack de test", DateTimeOffset.UtcNow).Value!;
        pack.SetSources(sourceIds.Select(id => new FeedSourceId(id)));
        await db.VeillePacks.AddAsync(pack);
        await db.SaveChangesAsync();
        return pack.Code;
    });

    /// <summary>Nouvelle version du pack : une source de plus (ce que fait l'amorçage du catalogue).</summary>
    private Task<int> AddSourceToPackAsync(string code, Guid existing, Guid added) => QueryAsync(async db =>
    {
        VeillePack pack = await db.VeillePacks.SingleAsync(candidate => candidate.Code == code);
        pack.SetSources([new FeedSourceId(existing), new FeedSourceId(added)]);
        pack.BumpVersion();
        await db.SaveChangesAsync();
        return pack.Version;
    });

    private Task<Guid> SeedFeedItemAsync(Guid sourceId) => QueryAsync(async db =>
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var item = FeedItem.Create(
            new FeedSourceId(sourceId), "Item de course", $"https://example.org/item/{Guid.NewGuid():N}", null, now,
            null, now);
        await db.FeedItems.AddAsync(item);
        await db.SaveChangesAsync();
        return item.Id.Value;
    });

    /// <summary>États enregistrés du compte sur l'item (au plus un : index unique compte × item).</summary>
    private Task<FeedItemUserState[]> StatesAsync(TestUser user, Guid item)
    {
        var userId = new UserId(user.Id);
        var itemId = new FeedItemId(item);
        return QueryAsync(db => db.FeedItemUserStates
            .Where(state => state.UserId == userId && state.FeedItemId == itemId)
            .ToArrayAsync());
    }

    private sealed record TestUser(HttpClient Client, Guid Id);

    /// <summary>Hôte de test et son point de rendez-vous ; libère l'hôte en fin de test.</summary>
    private sealed class RacingHost(WebApplicationFactory<Program> host, SaveRendezvous rendezvous) : IAsyncDisposable
    {
        public HttpClient CreateClient() => host.CreateClient();

        /// <summary>
        /// Envoie les requêtes en parallèle, chacune retenue juste avant son écriture jusqu'à ce que toutes y soient,
        /// et vérifie que la course a bien eu lieu.
        /// </summary>
        public Task<HttpResponseMessage[]> RaceAsync(params Func<Task<HttpResponseMessage>>[] requests) =>
            RaceInStagesAsync([requests.Length], requests);

        /// <summary>
        /// Comme <see cref="RaceAsync"/>, puis retient de même les <paramref name="retries"/> enregistrements suivants
        /// — les nouveaux essais des requêtes perdantes — jusqu'à ce que tous y soient : chacune a relu l'état laissé
        /// par la gagnante et préparé son écriture avant que la première ne l'enregistre.
        /// </summary>
        public Task<HttpResponseMessage[]> RaceWithRetriesAsync(
            int retries,
            params Func<Task<HttpResponseMessage>>[] requests) =>
            RaceInStagesAsync([requests.Length, retries], requests);

        private async Task<HttpResponseMessage[]> RaceInStagesAsync(
            int[] stages,
            Func<Task<HttpResponseMessage>>[] requests)
        {
            rendezvous.Arm(stages);
            HttpResponseMessage[] responses = await Task.WhenAll(requests.Select(send => Task.Run(send)));
            rendezvous.AllArrived.Should().BeTrue(
                "chaque requête doit avoir passé son contrôle préalable avant la première écriture (et chaque nouvel "
                + "essai, relu l'état avant le premier d'entre eux), sinon la course n'est pas reproduite");
            return responses;
        }

        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    /// <summary>Flux RSS toujours joignable, sans appel réseau : <c>POST /feed/sources</c> sans fetch réel.</summary>
    private sealed class ReachableFeed : IExternalContentSource
    {
        public bool CanHandle(FeedSourceType type) => type == FeedSourceType.Rss;

        public Task<Result<IReadOnlyList<FeedItemDraft>>> FetchAsync(
            FeedSource source,
            DateTimeOffset? since,
            CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<FeedItemDraft>>.Ok([]));
    }

    /// <summary>INPI qui accepte tout identifiant, sans appel réseau (même simulé).</summary>
    private sealed class AcceptingInpi : IInpiAuthenticationProvider
    {
        public Task<Result<InpiSession>> AuthenticateAsync(
            string username,
            string password,
            CancellationToken ct = default) =>
            Task.FromResult(
                Result<InpiSession>.Ok(new InpiSession("jeton-factice", DateTimeOffset.UtcNow.AddHours(1))));
    }
}
