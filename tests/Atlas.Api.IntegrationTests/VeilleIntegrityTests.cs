using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Intégrité de la veille, de bout en bout avec des comptes réels : format et espace de noms des codes de packs
/// utilisateurs, en-tête <c>Location</c> de leur création, règles de surveillance d'autrui traitées comme inexistantes
/// (principe F-049) et compteur de likes maintenu à la suppression d'un compte.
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

    [Fact]
    public async Task Created_user_pack_location_points_to_an_existing_resource_that_lists_it()
    {
        TestUser author = await RegisterAsync("auteur");
        Guid subscriptionId = await SeedSubscriptionAsync(author.Id);

        (string code, HttpResponseMessage created) = await CreatePackAsync(author, subscriptionId);

        Uri location = created.Headers.Location!;
        location.OriginalString.Should().Be("/veille/packs/mine/authored");
        HttpResponseMessage followed = await author.Client.GetAsync(location);
        followed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await followed.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Select(pack => pack.GetProperty("code").GetString())
            .Should().Contain(code);
    }

    [Fact]
    public async Task Feed_rule_of_another_user_is_indistinguishable_from_an_unknown_one()
    {
        TestUser owner = await RegisterAsync("proprietaire");
        TestUser other = await RegisterAsync("tiers");
        HttpResponseMessage created = await owner.Client.PostAsJsonAsync(
            "/feed/rules",
            new { name = "Règle privée", keywordPattern = "atlas", notifyEmail = true, notifyPush = false });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        Guid ruleId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Guid unknownId = Guid.NewGuid();
        var update = new { name = "Détournée", keywordPattern = "x", notifyEmail = true, notifyPush = false, isActive = false };

        Problem patchOwned = await ProblemAsync(await other.Client.PatchAsJsonAsync($"/feed/rules/{ruleId}", update));
        Problem patchUnknown = await ProblemAsync(await other.Client.PatchAsJsonAsync($"/feed/rules/{unknownId}", update));
        Problem deleteOwned = await ProblemAsync(await other.Client.DeleteAsync($"/feed/rules/{ruleId}"));
        Problem deleteUnknown = await ProblemAsync(await other.Client.DeleteAsync($"/feed/rules/{unknownId}"));

        // 404 identique à un identifiant inconnu (statut, code, message) : plus de 403 révélant que l'id existe.
        patchOwned.Status.Should().Be(HttpStatusCode.NotFound);
        patchOwned.Code.Should().Be("veille.feed_rule_not_found");
        patchOwned.Should().Be(patchUnknown);
        deleteOwned.Status.Should().Be(HttpStatusCode.NotFound);
        deleteOwned.Should().Be(deleteUnknown);

        // La règle du propriétaire est intacte.
        JsonElement rules = await (await owner.Client.GetAsync("/feed/rules")).Content.ReadFromJsonAsync<JsonElement>();
        JsonElement rule = rules.EnumerateArray().Single(candidate => candidate.GetProperty("id").GetGuid() == ruleId);
        rule.GetProperty("name").GetString().Should().Be("Règle privée");
        rule.GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_an_account_decrements_the_likes_count_of_the_packs_it_liked()
    {
        TestUser author = await RegisterAsync("auteur");
        Guid subscriptionId = await SeedSubscriptionAsync(author.Id);
        (string code, _) = await CreatePackAsync(author, subscriptionId);
        (await author.Client.PatchAsync($"/veille/packs/user/{code}/publish", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        TestUser liker = await RegisterAsync("fan");
        (await liker.Client.PostAsync($"/veille/packs/{code}/like", content: null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await LikesCountAsync(author.Client, code)).Should().Be(1);

        (await liker.Client.DeleteAsync("/account")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await LikesCountAsync(author.Client, code)).Should().Be(0, "le like du compte supprimé ne compte plus");
        JsonElement community = await (await author.Client.GetAsync("/veille/packs/community?page=1&pageSize=100"))
            .Content.ReadFromJsonAsync<JsonElement>();
        community.GetProperty("items").EnumerateArray()
            .Single(pack => pack.GetProperty("code").GetString() == code)
            .GetProperty("likesCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_deletions_of_an_account_answer_204_and_remove_its_like_only_once()
    {
        TestUser author = await RegisterAsync("auteur");
        Guid subscriptionId = await SeedSubscriptionAsync(author.Id);
        (string code, _) = await CreatePackAsync(author, subscriptionId);
        (await author.Client.PatchAsync($"/veille/packs/user/{code}/publish", content: null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        TestUser leaver = await RegisterAsync("double-clic");
        TestUser stayer = await RegisterAsync("fan");
        foreach (TestUser liker in new[] { leaver, stayer })
        {
            (await liker.Client.PostAsync($"/veille/packs/{code}/like", content: null))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await LikesCountAsync(author.Client, code)).Should().Be(2);

        // Double clic sur « supprimer mon compte » : deux DELETE /account du même compte, authentifiés tous deux avant
        // l'effacement. Une transaction tierce tient la ligne du pack (comme un like concurrent d'un autre compte)
        // pour que les deux suppressions se chevauchent.
        using IServiceScope lockScope = factory.Services.CreateScope();
        AtlasDbContext lockHolder = lockScope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        await using IDbContextTransaction packLock = await lockHolder.Database.BeginTransactionAsync();
        await lockHolder.VeillePacks
            .Where(pack => pack.Code == code)
            .ExecuteUpdateAsync(setters => setters.SetProperty(held => held.LikesCount, held => held.LikesCount));

        Task<HttpResponseMessage>[] deletions =
            [leaver.Client.DeleteAsync("/account"), leaver.Client.DeleteAsync("/account")];
        (await WaitForLockWaitersAsync(deletions.Length))
            .Should().BeTrue("les deux suppressions doivent attendre un verrou avant la libération du pack");
        await packLock.CommitAsync();
        HttpResponseMessage[] responses = await Task.WhenAll(deletions);

        responses.Select(response => response.StatusCode)
            .Should().AllBeEquivalentTo(HttpStatusCode.NoContent, "la suppression de compte est idempotente");
        (await LikesCountAsync(author.Client, code))
            .Should().Be(1, "le compte supprimé deux fois ne retire que son propre like, pas celui du compte restant");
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

    private static async Task<(string Code, HttpResponseMessage Created)> CreatePackAsync(TestUser author, Guid subscriptionId)
    {
        string code = $"u-integrite-{Guid.NewGuid():N}";
        HttpResponseMessage created = await author.Client.PostAsJsonAsync(
            "/veille/packs/user",
            new { code, name = "Pack intégrité", description = "desc", subscriptionIds = new[] { subscriptionId } });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (code, created);
    }

    private static async Task<IReadOnlyList<JsonElement>> GetAuthoredAsync(HttpClient client)
    {
        HttpResponseMessage response = await client.GetAsync("/veille/packs/mine/authored");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
    }

    private static async Task<int> LikesCountAsync(HttpClient author, string code) =>
        (await GetAuthoredAsync(author))
            .Single(pack => pack.GetProperty("code").GetString() == code)
            .GetProperty("likesCount").GetInt32();

    /// <summary>
    /// Attend (10 s au plus) qu'au moins <paramref name="expected"/> sessions de la base de test soient bloquées sur un
    /// verrou.
    /// </summary>
    private async Task<bool> WaitForLockWaitersAsync(int expected)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AtlasDbContext probe = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int waiting = await probe.Database
                .SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity "
                    + "WHERE wait_event_type = 'Lock' AND datname = current_database()")
                .SingleAsync();
            if (waiting >= expected)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    private static async Task<Problem> ProblemAsync(HttpResponseMessage response)
    {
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

    private sealed record Problem(HttpStatusCode Status, string? Code, string? Detail);
}
