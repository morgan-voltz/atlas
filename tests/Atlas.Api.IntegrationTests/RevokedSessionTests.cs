using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Atlas.Application.Favorites.AddCompanyFavorite;
using Atlas.Application.Users.Privacy;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence;
using Atlas.Infrastructure.Security.Jwt;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Révocation des sessions d'un compte supprimé : l'access token (JWT, 15 min) d'un compte effacé
/// (RGPD art. 17) ne doit plus être honoré. Régression du triage Bruno <c>09-Flows</c> →
/// <c>11-Favorites</c> : <c>POST /favorites/companies</c> avec le jeton restant renvoyait un 500
/// (violation de clé étrangère <c>FK_company_favorites_users_user_id</c>) au lieu d'un 401.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RevokedSessionTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-revoked";

    /// <summary>
    /// Échantillon représentatif des endpoints protégés : écritures qui insèrent une ligne liée à
    /// l'utilisateur (le motif du 500), lectures, et opérations de compte. Les endpoints PI
    /// (<c>/trademarks</c>, <c>/patents</c>) et <c>POST /inpi/connection</c> sont volontairement absents
    /// (aucun appel INPI depuis les tests de ce chantier) : ils passent par la même validation de jeton.
    /// </summary>
    public static readonly (HttpMethod Method, string Url, object? Body)[] ProtectedEndpoints =
    [
        (HttpMethod.Post, "/favorites/companies", new { siren = "552032534", name = "Renault" }),
        (HttpMethod.Post, "/favorites/trademarks", new { depositNumber = "4074462", name = "Atlas" }),
        (HttpMethod.Post, "/favorites/patents", new { publicationNumber = "EP2937234A1", title = "Atlas" }),
        (HttpMethod.Get, "/favorites/companies", null),
        (HttpMethod.Get, "/favorites/companies/export", null),
        (HttpMethod.Delete, "/favorites/companies/552032534", null),
        (HttpMethod.Post, "/devices", new { platform = "FcmAndroid", token = "tok-revoked-session", label = "Pixel" }),
        (HttpMethod.Get, "/devices", null),
        (HttpMethod.Post, "/downloads/bulk", new { sirens = new[] { "552032534" } }),
        (HttpMethod.Get, $"/downloads/bulk/{Guid.NewGuid()}", null),
        (HttpMethod.Post, "/feed/rules", new { name = "Règle", keywordPattern = "atlas", notifyEmail = true }),
        (HttpMethod.Get, "/feed/rules", null),
        (HttpMethod.Get, "/feed/subscriptions", null),
        (HttpMethod.Get, "/feed/timeline", null),
        (HttpMethod.Patch, $"/feed/items/{Guid.NewGuid()}/state", new { isRead = true }),
        (HttpMethod.Post, "/veille/packs/cabinet-pi/apply", null),
        (HttpMethod.Post, "/veille/packs/cabinet-pi/like", null),
        (HttpMethod.Post, "/veille/packs/cabinet-pi/report", new { reason = "Contenu inapproprié" }),
        (HttpMethod.Get, "/veille/packs/mine", null),
        (HttpMethod.Put, "/user/preferences/accessibility", new { highContrast = true, fontPreference = "Default" }),
        (HttpMethod.Get, "/user/preferences/accessibility", null),
        (HttpMethod.Get, "/search-history", null),
        (HttpMethod.Get, "/inpi/connection", null),
        (HttpMethod.Get, "/companies/552032534", null),
        (HttpMethod.Post, "/auth/2fa/setup", null),
        (HttpMethod.Get, "/account/export", null),
        (HttpMethod.Delete, "/account", null),
    ];

    [Fact]
    public async Task Access_token_of_deleted_account_is_rejected_with_401_on_every_protected_endpoint()
    {
        Session session = await RegisterAndLoginAsync();

        // Une première requête authentifiée fait retenir l'état « actif » du compte par le cache de l'instance…
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage delete = await session.Client.DeleteAsync("/account");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // … que la suppression invalide : une simple lecture est refusée sur-le-champ, sans attendre ni
        // l'expiration du cache ni une écriture (qui, elle, serait aussi rattrapée par le filet FK).
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        List<string> unexpected = [];
        foreach ((HttpMethod method, string url, object? body) in ProtectedEndpoints)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Content = body is null ? null : JsonContent.Create(body);
            using HttpResponseMessage response = await session.Client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                unexpected.Add($"{method} {url} → {(int)response.StatusCode}");
            }
        }

        unexpected.Should().BeEmpty(
            "le jeton d'un compte supprimé doit être refusé en 401 par tous les endpoints protégés "
            + "(jamais 500 ni 2xx) ; écarts : " + string.Join(" ; ", unexpected));
    }

    [Fact]
    public async Task Rejection_of_a_revoked_session_is_a_standard_bearer_challenge()
    {
        Session session = await RegisterAndLoginAsync();
        (await session.Client.DeleteAsync("/account")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        HttpResponseMessage response = await session.Client.PostAsJsonAsync(
            "/favorites/companies", new { siren = "552032534", name = "Renault" });

        // RFC 6750 §3.1 : jeton présenté mais plus valide → error="invalid_token". Les clients (Atlas.App,
        // client web) tentent alors un refresh, qui échoue à son tour, puis renvoient vers la connexion.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().ContainSingle(header =>
            header.Scheme == "Bearer" && header.Parameter != null && header.Parameter.Contains("invalid_token"));
    }

    [Fact]
    public async Task Refresh_token_of_deleted_account_is_rejected()
    {
        Session session = await RegisterAndLoginAsync();
        (await session.Client.DeleteAsync("/account")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Le cookie atlas_refresh (HttpOnly/Secure) est rejoué par le client https de test.
        HttpResponseMessage refresh = await session.Client.PostAsync("/auth/refresh", content: null);

        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Active_account_keeps_its_session_and_can_refresh()
    {
        Session session = await RegisterAndLoginAsync();

        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage refresh = await session.Client.PostAsync("/auth/refresh", content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Suspended_account_can_neither_use_its_access_token_nor_refresh()
    {
        Session session = await RegisterAndLoginAsync();

        // Aucune suspension n'est encore exposée par un use case : on simule l'action d'administration en base.
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
            var userId = new UserId(session.UserId);
            await db.Users.Where(user => user.Id == userId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.Status, UserStatus.Suspended));
        }

        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Le refresh est refusé lui aussi : sinon le client obtiendrait un access token aussitôt rejeté (boucle).
        HttpResponseMessage refresh = await session.Client.PostAsync("/auth/refresh", content: null);
        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Temporary_lockout_does_not_revoke_existing_sessions()
    {
        Session session = await RegisterAndLoginAsync();

        // Cinq mots de passe faux verrouillent la connexion par mot de passe (anti force brute)…
        using HttpClient attacker = factory.CreateClient();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            HttpResponseMessage failed = await attacker.PostAsJsonAsync(
                "/auth/login", new { email = session.Email, password = "wrong-password-123456" });
            failed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await attacker.PostAsJsonAsync("/auth/login", new { email = session.Email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.Locked);

        // … mais ne coupent pas les sessions déjà ouvertes : sinon quiconque connaît l'email d'un utilisateur
        // pourrait le déconnecter de tous ses appareils (déni de service).
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await session.Client.PostAsync("/auth/refresh", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Account_deleted_outside_this_instance_never_yields_500()
    {
        Session session = await RegisterAndLoginAsync();

        // L'état « actif » du compte est désormais retenu par le cache de cette instance…
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.OK);

        // … puis le compte est supprimé sans passer par cette instance (autre instance de l'API, script
        // d'administration) : aucune invalidation n'a lieu ici.
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
            var userId = new UserId(session.UserId);
            await db.Users.Where(user => user.Id == userId).ExecuteDeleteAsync();
        }

        // L'écriture viole la clé étrangère vers users : le filet la convertit en 401 (et non 500)…
        HttpResponseMessage write = await session.Client.PostAsJsonAsync(
            "/favorites/companies", new { siren = "552032534", name = "Renault" });
        write.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        write.Headers.WwwAuthenticate.Should().ContainSingle(header =>
            header.Scheme == "Bearer" && header.Parameter != null && header.Parameter.Contains("invalid_token"));

        // … et assainit le cache de l'instance : les requêtes suivantes sont refusées dès la validation du jeton.
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Account_deleted_while_a_request_is_in_flight_yields_401_not_500()
    {
        // Course : la suppression survient APRÈS la validation du jeton et AVANT l'écriture (effacement lancé
        // depuis un autre appareil pendant une requête). Reste possible même sans cache (mode strict).
        await using WebApplicationFactory<Program> racingHost = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddTransient<IPipelineBehavior<AddCompanyFavoriteCommand, Result>,
                    DeleteAccountBeforeHandlingBehavior>()));
        Session session = await RegisterAndLoginAsync(racingHost);

        HttpResponseMessage response = await session.Client.PostAsJsonAsync(
            "/favorites/companies", new { siren = "552032534", name = "Renault" });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Account_deleted_before_an_update_of_its_row_is_saved_yields_401_not_500()
    {
        // Course sur une MISE À JOUR : le handler a chargé (et suit) la ligne users, puis le compte est effacé
        // avant le SaveChanges (DELETE /account depuis un autre appareil, même instance). L'UPDATE ne touche
        // aucune ligne → DbUpdateConcurrencyException, que le filet doit traduire en 401 comme une violation de FK.
        var trigger = new AccountDeletionTrigger();
        await using WebApplicationFactory<Program> racingHost = HostDeletingAccountBeforeNextSave(trigger);
        Session session = await RegisterAndLoginAsync(racingHost);

        trigger.Arm(session.UserId);
        HttpResponseMessage response = await session.Client.PutAsJsonAsync(
            "/user/preferences/accessibility",
            new { highContrast = true, reduceMotion = false, fontPreference = "Default" });

        trigger.Consumed.Should().BeTrue("le compte doit avoir été effacé pendant la requête");
        ShouldBeRevokedSessionChallenge(response);
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Account_deleted_before_a_child_row_update_is_saved_yields_401_not_500()
    {
        // Même course sur une ligne fille effacée en cascade : POST /devices avec un token déjà enregistré
        // « touche » l'enregistrement existant (UPDATE device_registrations) au lieu d'en insérer un.
        var trigger = new AccountDeletionTrigger();
        await using WebApplicationFactory<Program> racingHost = HostDeletingAccountBeforeNextSave(trigger);
        Session session = await RegisterAndLoginAsync(racingHost);
        var device = new { platform = "FcmAndroid", token = $"tok-race-{Guid.NewGuid():N}", label = "Pixel" };
        (await session.Client.PostAsJsonAsync("/devices", device)).StatusCode.Should().Be(HttpStatusCode.OK);

        trigger.Arm(session.UserId);
        HttpResponseMessage response = await session.Client.PostAsJsonAsync("/devices", device);

        trigger.Consumed.Should().BeTrue("le compte doit avoir été effacé pendant la requête");
        ShouldBeRevokedSessionChallenge(response);
    }

    [Theory]
    [InlineData(SimulatedWriteFailure.ForeignKeyViolation)]
    [InlineData(SimulatedWriteFailure.RowVanished)]
    public async Task Write_failure_of_an_active_account_is_not_masked_as_401(SimulatedWriteFailure failure)
    {
        // Garde-fou du filet : il ne convertit en 401 que si la session s'avère révoquée. Pour un compte actif,
        // la même exception est un vrai défaut et doit rester un 500 (sinon un bug serait maquillé en déconnexion).
        await using WebApplicationFactory<Program> failingHost = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddTransient<IPipelineBehavior<AddCompanyFavoriteCommand, Result>>(
                    _ => new FailingWriteBehavior(failure))));
        Session session = await RegisterAndLoginAsync(failingHost);

        HttpResponseMessage response = await session.Client.PostAsJsonAsync(
            "/favorites/companies", new { siren = "552032534", name = "Renault" });

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await session.Client.GetAsync("/favorites/companies")).StatusCode.Should().Be(
            HttpStatusCode.OK, "la session d'un compte actif n'est pas révoquée par un échec d'écriture");
    }

    [Fact]
    public async Task Signed_access_token_without_a_usable_subject_is_rejected_with_401()
    {
        Session session = await RegisterAndLoginAsync();
        ISigningKeyProvider keys = factory.Services.GetRequiredService<ISigningKeyProvider>();

        // Témoin : un jeton forgé de la même façon, portant le sub d'un compte actif, est honoré…
        using HttpClient control =
            CreateClient(factory, MintAccessToken(keys, new Claim("sub", session.UserId.ToString())));
        (await control.GetAsync("/favorites/companies")).StatusCode.Should().Be(HttpStatusCode.OK);

        // … mais un jeton bien signé sans sujet exploitable (sub absent ou non GUID) est refusé dès la validation,
        // au lieu d'atteindre l'endpoint (ancien comportement : 400 au binding de CurrentUser).
        Claim[][] withoutUsableSubject =
        [
            [new Claim("email", session.Email)],
            [new Claim("sub", "not-a-guid"), new Claim("email", session.Email)],
        ];
        foreach (Claim[] claims in withoutUsableSubject)
        {
            using HttpClient client = CreateClient(factory, MintAccessToken(keys, claims));
            ShouldBeRevokedSessionChallenge(await client.GetAsync("/favorites/companies"));
        }
    }

    public enum SimulatedWriteFailure
    {
        /// <summary>Insertion d'une ligne liée à un compte absent (SQLSTATE 23503).</summary>
        ForeignKeyViolation,

        /// <summary>Mise à jour d'une ligne suivie qui n'existe plus (0 ligne touchée).</summary>
        RowVanished,
    }

    private static void ShouldBeRevokedSessionChallenge(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Should().ContainSingle(header =>
            header.Scheme == "Bearer" && header.Parameter != null && header.Parameter.Contains("invalid_token"));
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> host, string accessToken)
    {
        HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static string MintAccessToken(ISigningKeyProvider keys, params Claim[] claims)
    {
        DateTime now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = keys.Issuer,
            Audience = keys.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(keys.SigningKey, keys.Algorithm),
        });
    }

    private WebApplicationFactory<Program> HostDeletingAccountBeforeNextSave(AccountDeletionTrigger trigger) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IUnitOfWork>();
                services.AddScoped<IUnitOfWork>(provider => new DeletingUnitOfWork(
                    provider.GetRequiredService<AtlasDbContext>(),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    trigger));
            }));

    private Task<Session> RegisterAndLoginAsync() => RegisterAndLoginAsync(factory);

    private async Task<Session> RegisterAndLoginAsync(WebApplicationFactory<Program> host)
    {
        // Client https : le cookie de refresh est Secure, il n'est rejoué que sur https.
        HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
        });
        string email = $"revoked-{Guid.NewGuid():N}@example.com";

        HttpResponseMessage register =
            await client.PostAsJsonAsync("/auth/register", new { email, password = Password });
        register.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;

        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        HttpResponseMessage verify = await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}");
        verify.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return new Session(client, userId, email);
    }

    private sealed record Session(HttpClient Client, Guid UserId, string Email);

    /// <summary>
    /// Double de test : supprime le compte (comme une requête concurrente, dans sa propre portée) juste avant le
    /// handler d'ajout de favori, c'est-à-dire après la validation du jeton de la requête en cours.
    /// </summary>
    private sealed class DeleteAccountBeforeHandlingBehavior(IServiceScopeFactory scopes)
        : IPipelineBehavior<AddCompanyFavoriteCommand, Result>
    {
        public async Task<Result> Handle(
            AddCompanyFavoriteCommand request,
            RequestHandlerDelegate<Result> next,
            CancellationToken cancellationToken)
        {
            await using (AsyncServiceScope scope = scopes.CreateAsyncScope())
            {
                AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
                var userId = new UserId(request.UserId);
                await db.Users.Where(user => user.Id == userId).ExecuteDeleteAsync(cancellationToken);
            }

            return await next(cancellationToken);
        }
    }

    /// <summary>
    /// Déclencheur à un coup : le prochain <c>SaveChanges</c> de l'hôte efface d'abord le compte armé.
    /// </summary>
    private sealed class AccountDeletionTrigger
    {
        private readonly ConcurrentQueue<Guid> _armed = new();

        public bool Consumed { get; private set; }

        public void Arm(Guid userId) => _armed.Enqueue(userId);

        public bool TryConsume(out Guid userId)
        {
            Consumed |= _armed.TryDequeue(out userId);
            return userId != Guid.Empty;
        }
    }

    /// <summary>
    /// Double de test d'<see cref="IUnitOfWork"/> : juste avant d'enregistrer les changements de la requête en cours
    /// (entités déjà chargées et suivies), efface le compte armé par une vraie <see cref="DeleteAccountCommand"/>
    /// dans sa propre portée — suppression en cascade puis invalidation du cache d'état, comme un
    /// <c>DELETE /account</c> concurrent traité par la même instance.
    /// </summary>
    private sealed class DeletingUnitOfWork(
        AtlasDbContext context,
        IServiceScopeFactory scopes,
        AccountDeletionTrigger trigger) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            await DeleteArmedAccountAsync(ct);
            return await context.SaveChangesAsync(ct);
        }

        // Même déclencheur sur l'enregistrement qui traduit les courses d'insertion (docs/17 §16), emprunté par
        // certains endpoints (POST /devices…).
        public async Task<UniqueConstraint?> TrySaveChangesAsync(
            IReadOnlyCollection<UniqueConstraint> expected,
            CancellationToken ct = default)
        {
            await DeleteArmedAccountAsync(ct);
            return await context.TrySaveChangesAsync(expected, ct);
        }

        public void DiscardPendingChanges() => context.DiscardPendingChanges();

        private async Task DeleteArmedAccountAsync(CancellationToken ct)
        {
            if (trigger.TryConsume(out Guid userId))
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                Result deleted = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new DeleteAccountCommand(userId), ct);
                deleted.IsSuccess.Should().BeTrue();
            }
        }
    }

    /// <summary>Double de test : fait échouer l'écriture d'un favori comme le ferait la base.</summary>
    private sealed class FailingWriteBehavior(SimulatedWriteFailure failure)
        : IPipelineBehavior<AddCompanyFavoriteCommand, Result>
    {
        public Task<Result> Handle(
            AddCompanyFavoriteCommand request,
            RequestHandlerDelegate<Result> next,
            CancellationToken cancellationToken) =>
            Task.FromException<Result>(failure == SimulatedWriteFailure.ForeignKeyViolation
                ? new DbUpdateException("Échec simulé.", new ForeignKeyViolationException())
                : new DbUpdateConcurrencyException(
                    "The database operation was expected to affect 1 row(s), but actually affected 0 row(s)."));
    }

    private sealed class ForeignKeyViolationException()
        : DbException("insert or update on table violates foreign key constraint")
    {
        public override string? SqlState => "23503";
    }
}
