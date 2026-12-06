using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Application.Favorites.PollBodacc;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Non-fuite d'une entreprise en diffusion partielle sur l'API réelle (PostgreSQL, INPI simulé, BODACC simulé), doc 04
/// §12.5. Les identités des fixtures sont des <b>sentinelles</b> (<c>ZZSENTINELLE</c>, <c>ZZRUE</c>, <c>ZZDIRIGEANT</c>)
/// recherchées partout : réponses HTTP, CSV, tables conservées, emails et journaux (sink Serilog branché par
/// <c>ReadFrom.Services</c>). SIREN fictifs (préfixe 000) : jamais un SIREN réel d'entrepreneur individuel.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class DiffusionPartielleNoLeakTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-123";
    private const string Ei = "000000018";
    private const string Pm = "000000026";
    private const string Diffusible = "000000034";
    private const string EiActeId = "acte-zz-1";
    private static readonly string[] Sentinels = ["ZZSENTINELLE", "ZZRUE", "ZZDIRIGEANT"];
    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%atlas-test\n%%EOF");

    [Fact]
    public async Task Minimal_mode_masks_a_restricted_sole_trader_everywhere_and_stores_nothing_identifying()
    {
        var logs = new CapturingLogSink();
        await using WebApplicationFactory<Program> host = Host(logs);
        StubRegistry(eiNaf: "4322A");
        (HttpClient client, Guid userId) = await ConnectedClientAsync(host);

        // Fiche : 200, identité, adresse précise et dirigeants masqués ; commune, forme, activité conservées.
        HttpResponseMessage sheet = await client.GetAsync($"/companies/{Ei}");
        sheet.StatusCode.Should().Be(HttpStatusCode.OK);
        sheet.Headers.CacheControl!.NoStore.Should().BeTrue();
        string sheetJson = await sheet.Content.ReadAsStringAsync();
        AssertNoSentinel(sheetJson);
        JsonElement company = JsonDocument.Parse(sheetJson).RootElement;
        company.GetProperty("denomination").ValueKind.Should().Be(JsonValueKind.Null);
        company.GetProperty("adresse").GetProperty("city").GetString().Should().Be("Lyon");
        company.GetProperty("formeJuridique").GetString().Should().Be("1000");
        company.GetProperty("diffusion").GetProperty("statut").GetString().Should().Be("Partielle");
        company.GetProperty("diffusion").GetProperty("niveau").GetString().Should().Be("IdentiteMasquee");
        company.GetProperty("diffusion").GetProperty("maskedFields").EnumerateArray().Select(field => field.GetString())
            .Should().Contain(["denomination", "adresse.line", "dirigeants"]);

        // Personne morale restreinte : seule l'adresse précise est masquée.
        JsonElement pm = await client.GetFromJsonAsync<JsonElement>($"/companies/{Pm}");
        pm.GetProperty("denomination").GetString().Should().Be("ZZSOCIETE");
        pm.GetRawText().Should().NotContain("ZZRUE");

        // Recherche : l'entrepreneur individuel restreint (et celui sans statut) n'apparaît pas ; la PM est listée.
        string search = await client.GetStringAsync("/companies?name=zz");
        search.Should().Contain(Diffusible).And.Contain(Pm).And.NotContain(Ei).And.NotContain("000000042");
        AssertNoSentinel(search);

        // Pièces : libellés neutres, non téléchargeables ; le téléchargement est refusé sans appel INPI.
        string attachments = await client.GetStringAsync($"/companies/{Ei}/attachments");
        AssertNoSentinel(attachments);
        JsonDocument.Parse(attachments).RootElement.EnumerateArray()
            .Should().OnlyContain(item => !item.GetProperty("isDownloadable").GetBoolean());
        HttpResponseMessage download = await client.GetAsync($"/companies/{Ei}/attachments/{EiActeId}/download");
        download.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await download.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("companies.diffusion_restreinte");
        factory.Inpi.LogEntries.Should().NotContain(entry => entry.RequestMessage!.Path == $"/actes/{EiActeId}/download");

        // Rapport PDF : disponible en mode minimal (contenu = vue masquée, vérifiée par les tests du handler).
        HttpResponseMessage report = await client.GetAsync($"/companies/{Ei}/report.pdf");
        report.StatusCode.Should().Be(HttpStatusCode.OK);
        report.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");

        // Favori : le nom envoyé par le client est ignoré ; liste et CSV sans nom.
        (await client.PostAsJsonAsync("/favorites/companies", new { siren = Ei, name = "ZZSENTINELLE" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertNoSentinel(await client.GetStringAsync("/favorites/companies"));
        AssertNoSentinel(await client.GetStringAsync("/favorites/companies/export"));

        // Données héritées d'avant le correctif : nom envoyé par le client, mention et événement nominatifs.
        await SeedLegacyAsync(host, new UserId(userId));

        // Rafraîchissement nocturne (capture initiale, neutralisation), puis évolution de l'activité, puis BODACC.
        await SendAsync(host, new RefreshFavoritesCommand());
        StubRegistry(eiNaf: "4321A");
        Result<FavoriteRefreshSummary> refreshed = await SendAsync(host, new RefreshFavoritesCommand());
        refreshed.IsSuccess.Should().BeTrue();
        await SendAsync(host, new PollBodaccForFavoritesCommand());

        // Alerte : SIREN pour libellé, champ modifié sans valeurs.
        SentFavoriteChange alert =
            factory.Emails.FavoriteChanges.Should().ContainSingle(email => email.Siren == Ei).Subject;
        alert.Denomination.Should().BeNull();
        alert.Changes.Should().ContainSingle().Which.Should().Match<CompanyFavoriteChange>(change =>
            change.Field == "NafCode" && change.ValuesWithheld && change.OldValue == null && change.NewValue == null);

        // Tables conservées, emails et journaux : aucune sentinelle.
        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
            var userKey = new UserId(userId);
            (await db.CompanyFavorites.Where(f => f.UserId == userKey).Select(f => f.NameSnapshot).ToListAsync())
                .Should().Equal([null]);
            List<CompanyFavoriteSnapshot> snapshots =
                await db.CompanyFavoriteSnapshots.Where(s => s.UserId == userKey).ToListAsync();
            snapshots.Should().ContainSingle().Which.IdentityWithheld.Should().BeTrue();
            AssertNoSentinel(JsonSerializer.Serialize(snapshots.Select(s => new { s.Denomination, s.AdresseLine })));
            List<FavoriteEvent> events = await db.FavoriteEvents.Where(e => e.UserId == userKey).ToListAsync();
            events.Should().Contain(e => e.Type == FavoriteEventType.BodaccPublished && e.Summary == null)
                .And.Contain(e => e.Type == FavoriteEventType.RneChanged && e.Title == $"Mise à jour de {Ei}");
            AssertNoSentinel(JsonSerializer.Serialize(events.Select(e => new { e.Title, e.Summary })));
            (await db.FeedItemFavoriteMatches.CountAsync(m => m.UserId == userKey)).Should().Be(0);
        }

        AssertNoSentinel(JsonSerializer.Serialize(factory.Emails.FavoriteChanges.Select(e => new { e.Denomination, e.Changes })));
        logs.Events.Should().NotBeEmpty("témoin : le sink de capture reçoit bien les journaux de l'API");
        AssertNoSentinel(logs.Text);

        // Timeline : événements neutres, recherche par nom sans résultat.
        AssertNoSentinel(await client.GetStringAsync("/feed/timeline?pageSize=50"));
        JsonElement byName = await client.GetFromJsonAsync<JsonElement>("/feed/timeline?keyword=ZZSENTINELLE");
        byName.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Strict_mode_reduces_a_restricted_company_to_its_siren()
    {
        await using WebApplicationFactory<Program> host = Host(new CapturingLogSink(), mode: "Stricte");
        StubRegistry(eiNaf: "4322A");
        (HttpClient client, _) = await ConnectedClientAsync(host);

        JsonElement pm = await client.GetFromJsonAsync<JsonElement>($"/companies/{Pm}");
        pm.GetProperty("denomination").ValueKind.Should().Be(JsonValueKind.Null);
        pm.GetProperty("diffusion").GetProperty("niveau").GetString().Should().Be("SirenSeul");
        pm.GetRawText().Should().NotContainAny("ZZSOCIETE", "ZZRUE", "Paris", "5499");

        foreach (string path in new[] { $"/companies/{Pm}/attachments", $"/companies/{Pm}/report.pdf" })
        {
            HttpResponseMessage refused = await client.GetAsync(path);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
                .Should().Be("companies.diffusion_restreinte");
        }

        string search = await client.GetStringAsync("/companies?name=zz");
        search.Should().Contain(Diffusible).And.NotContain(Pm).And.NotContain(Ei);
    }

    [Fact]
    public async Task The_local_opposition_list_masks_a_siren_the_registry_says_diffusible()
    {
        // Relais RNE en retard sur Sirene (« O » partout) ou opposition adressée directement à Atlas.
        await using WebApplicationFactory<Program> host = Host(
            new CapturingLogSink(), configure: builder => builder.UseSetting("Diffusion:SirensRestreints:0", Diffusible));
        StubRegistry(eiNaf: "4322A");
        (HttpClient client, _) = await ConnectedClientAsync(host);

        JsonElement company = await client.GetFromJsonAsync<JsonElement>($"/companies/{Diffusible}");

        company.GetProperty("denomination").ValueKind.Should().Be(JsonValueKind.Null);
        company.GetProperty("diffusion").GetProperty("statut").GetString().Should().Be("Partielle");
        company.GetRawText().Should().NotContain("ZZDIFFUSIBLE");
        (await client.GetStringAsync("/companies?name=zz")).Should().NotContain(Diffusible);
    }

    [Theory]
    [InlineData("Diffusion:Mode", "Strcte")]
    [InlineData("Diffusion:Mode", "")]
    [InlineData("Diffusion:Mode", "2")]
    [InlineData("Diffusion:Mode", "-1")]
    [InlineData("Diffusion:Mode", "Minimale,Stricte")]
    [InlineData("Diffusion:SirensRestreints:0", "123456789")]
    public void An_invalid_diffusion_configuration_prevents_the_api_from_starting(string key, string value)
    {
        // Jamais de repli silencieux vers un mode moins protecteur (le binder .NET aurait accepté « 2 » ou « -1 »).
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Action start = () => host.CreateClient();

        start.Should().Throw<Exception>().Which.ToString().Should().Contain("Diffusion");
    }

    private WebApplicationFactory<Program> Host(
        CapturingLogSink logs,
        string? mode = null,
        Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            if (mode is not null)
            {
                builder.UseSetting("Diffusion:Mode", mode);
            }

            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(logs);
                services.RemoveAll<IBodaccProvider>();
                services.AddSingleton<IBodaccProvider>(new SentinelBodacc());
            });
        });

    /// <summary>INPI simulé : EI « P », PM « P », entreprise « O », page de recherche, pièces et PDF.</summary>
    private void StubRegistry(string eiNaf)
    {
        Json($"/companies/{Ei}", $$"""
            {
              "siren": "{{Ei}}",
              "formality": {
                "diffusionINSEE": "P", "typePersonne": "P",
                "content": {
                  "personneMorale": null,
                  "personnePhysique": {
                    "identite": {
                      "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE", "prenoms": ["ZZPRENOM"] } },
                      "entreprise": { "formeJuridique": "1000", "dateImmatriculation": "2019-03-01" }
                    },
                    "entreprise": {
                      "activitePrincipale": { "codeNAF": "{{eiNaf}}" },
                      "adresseEntreprise": { "numVoie": "12", "typeVoie": "RUE", "voie": "ZZRUE",
                                             "codePostal": "69001", "commune": "Lyon", "pays": "France" }
                    },
                    "composition": { "pouvoirs": [ { "individu": { "descriptionPersonne": { "nom": "ZZDIRIGEANT" } } } ] }
                  }
                }
              }
            }
            """);
        Json($"/companies/{Pm}", $$"""
            {
              "siren": "{{Pm}}",
              "formality": { "diffusionINSEE": "P", "typePersonne": "M", "content": { "personneMorale": {
                "identite": { "entreprise": { "denomination": "ZZSOCIETE", "formeJuridique": "5499", "codeApe": "6201Z" } },
                "adresseEntreprise": { "adresse": { "numVoie": "3", "voie": "ZZRUE", "codePostal": "75001", "commune": "Paris" } }
              } } }
            }
            """);
        Json($"/companies/{Diffusible}", $$"""
            {
              "siren": "{{Diffusible}}",
              "formality": { "diffusionINSEE": "O", "typePersonne": "M", "content": { "personneMorale": {
                "identite": { "entreprise": { "denomination": "ZZDIFFUSIBLE", "formeJuridique": "5710" } } } } }
            }
            """);
        Json("/companies", $$"""
            [
              { "siren": "{{Diffusible}}", "formality": { "diffusionINSEE": "O", "typePersonne": "M", "content": {
                  "personneMorale": { "identite": { "denomination": "ZZDIFFUSIBLE" } } } } },
              { "siren": "{{Pm}}", "formality": { "diffusionINSEE": "P", "typePersonne": "M", "content": {
                  "personneMorale": { "identite": { "denomination": "ZZSOCIETE" } } } } },
              { "siren": "{{Ei}}", "formality": { "diffusionINSEE": "P", "typePersonne": "P", "content": {
                  "personnePhysique": { "identite": { "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE" } } } } } } },
              { "siren": "000000042", "formality": { "content": {
                  "personnePhysique": { "identite": { "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE" } } } } } } }
            ]
            """);
        Json($"/companies/{Ei}/attachments", $$"""
            {
              "actes": [ { "id": "{{EiActeId}}", "siren": "{{Ei}}", "dateDepot": "2026-08-13", "confidentiality": "Public",
                           "deleted": false, "libelle": "Statuts de ZZSENTINELLE", "nomDocument": "ZZSENTINELLE_statuts.pdf" } ],
              "bilans": [],
              "bilansSaisis": []
            }
            """);
        factory.Inpi
            .Given(Request.Create().WithPath($"/actes/{EiActeId}/download").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf").WithBody(PdfBytes));
    }

    private void Json(string path, string body) =>
        factory.Inpi
            .Given(Request.Create().WithPath(path).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body));

    /// <summary>Données écrites avant le correctif : nom envoyé par le client, mention et événement nominatifs.</summary>
    private static async Task SeedLegacyAsync(WebApplicationFactory<Program> host, UserId userId)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync(
            $"UPDATE company_favorites SET name_snapshot = 'ZZSENTINELLE' WHERE user_id = {userId.Value}");
        FeedSource source = FeedSource.Create(
            "Source", $"https://leak.test/{Guid.NewGuid():N}/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), now).Value!;
        FeedItem item = FeedItem.Create(source.Id, "ZZSENTINELLE ouvre un commerce", $"https://leak.test/{Guid.NewGuid():N}", null, now, null, now);
        await db.FeedSources.AddAsync(source);
        await db.FeedItems.AddAsync(item);
        await db.FeedItemFavoriteMatches.AddAsync(
            FeedItemFavoriteMatch.Create(item.Id, userId, Siren.Create(Ei).Value, "ZZSENTINELLE", now));
        await db.FavoriteEvents.AddAsync(FavoriteEvent.Record(
            userId, Siren.Create(Ei).Value, FavoriteEventType.RneChanged, "Mise à jour de ZZSENTINELLE",
            "Champ modifié : Denomination.", now.AddDays(-10)));
        await db.SaveChangesAsync();
    }

    private static async Task<TResponse> SendAsync<TResponse>(WebApplicationFactory<Program> host, IRequest<TResponse> command)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(command);
    }

    private async Task<(HttpClient Client, Guid UserId)> ConnectedClientAsync(WebApplicationFactory<Program> host)
    {
        HttpClient client = host.CreateClient();
        string email = $"diffusion-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        factory.Inpi
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"rne-token"}"""));
        (await client.PostAsJsonAsync("/inpi/connection", new { username = "diffusion-inpi", password = "inpi-pass" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        return (client, userId);
    }

    private static void AssertNoSentinel(string text) =>
        text.Should().NotContainAny(Sentinels, "aucune identité d'une entreprise en diffusion partielle ne doit sortir");

    /// <summary>BODACC simulé : une annonce par SIREN de test, dont l'extrait nomme le commerçant.</summary>
    private sealed class SentinelBodacc : IBodaccProvider
    {
        public Task<Result<IReadOnlyList<BodaccAnnouncement>>> GetAnnouncementsAsync(
            Siren siren,
            DateTimeOffset since,
            int limit,
            CancellationToken ct = default)
        {
            IReadOnlyList<BodaccAnnouncement> announcements = siren.Value == Ei
                ? [new BodaccAnnouncement($"ZZ-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddDays(-1), "Vente", null,
                    "Commerçant : ZZSENTINELLE ZZPRENOM, 12 RUE ZZRUE, Lyon")]
                : [];
            return Task.FromResult(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(announcements));
        }
    }

    /// <summary>Sink Serilog de capture (branché par <c>ReadFrom.Services</c>) : messages rendus et propriétés.</summary>
    private sealed class CapturingLogSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public string Text => string.Join("\n", Events.Select(logEvent =>
            logEvent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture) + " | " + string.Join(" | ", logEvent.Properties.Select(p => $"{p.Key}={p.Value}"))
            + (logEvent.Exception is null ? string.Empty : " | " + logEvent.Exception)));

        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }
}
