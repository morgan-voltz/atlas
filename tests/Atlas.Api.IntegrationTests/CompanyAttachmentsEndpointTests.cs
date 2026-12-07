using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Application.Downloads.RunBulkDownload;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using static Atlas.Api.IntegrationTests.StreamedInpiBodies;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// F-013 de bout en bout sur l'API HTTP réelle (INPI simulé par WireMock) : le client ne transmet que l'id
/// d'une pièce ; l'API résout sa famille dans la liste INPI pour appeler la route documentée
/// (<c>/actes/{id}/download</c> ou <c>/bilans/{id}/download</c>), refuse les pièces non publiques (403) et
/// les ids absents de la liste du SIREN (404) ; un INPI trop lent donne 502, jamais 500. Lectures bornées
/// (docs/17 §17) : la pièce est servie en flux, 502 tant que rien n'est servi, téléchargement interrompu au-delà —
/// sans exception non gérée — comme à la durée maximale de transfert ; le bulk F-014 n'archive que des pièces
/// complètes.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class CompanyAttachmentsEndpointTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-123";

    // SIREN distincts des autres scénarios de la collection (WireMock partagé).
    private const string Siren = "652014051";
    private const string SlowInpiSiren = "420495178";
    private const string ActeId = "acte-0001";
    private const string BilanId = "bilan-0001";
    private const string ConfidentialBilanId = "bilan-0002";
    private const string SlowActeId = "acte-lent-0001";

    // docs/17 §17 — un SIREN par scénario (WireMock partagé ; une réponse en flux ne sert qu'une requête).
    private const string StreamedSiren = "855886859";
    private const string BulkSiren = "707248126";
    private const string RenaultSizedBilanId = "bilan-6-4-mo";
    private const string OversizedActeId = "acte-trop-gros";
    private const string SilentActeId = "acte-muet";
    private const string MidwaySilentActeId = "acte-muet-en-route";
    private const string SlowClientActeId = "acte-client-lent";
    private const string BulkCompleteActeId = "bulk-acte-complet";
    private const string BulkMidwaySilentActeId = "bulk-acte-muet-en-route";
    private const string BulkOversizedActeId = "bulk-acte-trop-gros";
    private const string BulkHtmlActeId = "bulk-acte-html";

    /// <summary>Silence de l'INPI simulé, bien au-delà du délai de 1 s des scénarios lents.</summary>
    private static readonly TimeSpan LongSilence = TimeSpan.FromSeconds(4);

    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%atlas-test\n%%EOF");

    private const string AttachmentsJson = """
    {
      "actes": [
        { "id": "acte-0001", "siren": "652014051", "dateDepot": "2026-08-13", "confidentiality": "Public",
          "deleted": false, "typeDocument": "PJ_25", "libelle": "Copie des statuts mis à jour" }
      ],
      "bilans": [
        { "id": "bilan-0001", "siren": "652014051", "dateDepot": "2026-05-27", "confidentiality": "Public",
          "deleted": false, "dateCloture": "2025-12-31", "typeBilan": "C" },
        { "id": "bilan-0002", "siren": "652014051", "dateDepot": "2025-06-30", "confidentiality": "Confidentiel",
          "deleted": false, "dateCloture": "2024-12-31", "typeBilan": "S" }
      ],
      "bilansSaisis": []
    }
    """;

    [Fact]
    public async Task Attachments_are_listed_then_downloaded_through_the_documented_inpi_routes()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        // Liste : libellés et confidentialité issus des champs documentés (libelle, typeBilan, confidentiality).
        JsonElement list = await client.GetFromJsonAsync<JsonElement>($"/companies/{Siren}/attachments");
        list.EnumerateArray().Select(item => (
                item.GetProperty("id").GetString(),
                item.GetProperty("type").GetString(),
                item.GetProperty("name").GetString(),
                item.GetProperty("isConfidential").GetBoolean()))
            .Should().Equal(
                (ActeId, "Acte", "Copie des statuts mis à jour", false),
                (BilanId, "Bilan", "Comptes annuels complets — exercice clos le 31/12/2025", false),
                (ConfidentialBilanId, "Bilan", "Comptes annuels simplifiés — exercice clos le 31/12/2024", true));

        // Acte → /actes/{id}/download ; bilan → /bilans/{id}/download.
        await AssertPdfDownloadAsync(client, ActeId, $"{Siren}_acte_2026-08-13_{ActeId}.pdf");
        await AssertPdfDownloadAsync(client, BilanId, $"{Siren}_bilan_2026-05-27_{BilanId}.pdf");
        InpiRequestCount($"/actes/{ActeId}/download").Should().Be(1);
        InpiRequestCount($"/bilans/{BilanId}/download").Should().Be(1);
        // La route companies/<siren>/attachments/<id>/download n'existe pas côté INPI (404 constaté en réel).
        factory.Inpi.LogEntries.Should().NotContain(entry =>
            entry.RequestMessage!.Path.StartsWith($"/companies/{Siren}/attachments/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_confidential_attachment_is_refused_with_403_and_never_requested_from_the_inpi()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        HttpResponseMessage response =
            await client.GetAsync($"/companies/{Siren}/attachments/{ConfidentialBilanId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("companies.attachment_confidential");
        InpiRequestCount($"/bilans/{ConfidentialBilanId}/download").Should().Be(0);
    }

    [Fact]
    public async Task An_id_absent_from_the_company_list_is_refused_with_404()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        HttpResponseMessage response = await client.GetAsync($"/companies/{Siren}/attachments/not-listed/download");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("companies.attachment_not_found");
        InpiRequestCount("/actes/not-listed/download").Should().Be(0);
        InpiRequestCount("/bilans/not-listed/download").Should().Be(0);
    }

    [Fact]
    public async Task A_download_slower_than_the_inpi_resilience_budget_returns_502_not_500()
    {
        // Pipeline de résilience à 1 s par tentative (4 s au total) ; la pièce répond en 8 s. Avant correctif, la
        // TimeoutRejectedException de Polly traversait le handler : HTTP 500 au lieu du 502 documenté.
        await using WebApplicationFactory<Program> slowInpiApi = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.Configure<InpiOptions>(options => options.TimeoutSeconds = 1)));
        HttpClient client = await CreateClientWithInpiConnectedAsync(slowInpiApi);
        StubDiffusibleSheet(SlowInpiSiren);
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{SlowInpiSiren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody($$"""
                {
                  "actes": [ { "id": "{{SlowActeId}}", "siren": "{{SlowInpiSiren}}", "dateDepot": "2026-08-13",
                               "confidentiality": "Public", "deleted": false, "libelle": "Statuts" } ],
                  "bilans": [],
                  "bilansSaisis": []
                }
                """));
        factory.Inpi
            .Given(Request.Create().WithPath($"/actes/{SlowActeId}/download").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf")
                .WithBody(PdfBytes)
                .WithDelay(TimeSpan.FromSeconds(8)));

        HttpResponseMessage response =
            await client.GetAsync($"/companies/{SlowInpiSiren}/attachments/{SlowActeId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("inpi.unavailable");
    }

    [Fact]
    public async Task A_real_size_bilan_is_streamed_to_the_client_with_the_default_limits()
    {
        // Un bilan réel de RENAULT pèse 6,4 Mo : il passe, servi en flux (plus chargé en mémoire avant Results.Stream).
        byte[] pdf = Pdf(6_400_000);
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubStreamedSirenList();
        factory.Inpi.Given(Request.Create().WithPath($"/bilans/{RenaultSizedBilanId}/download").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf").WithBody(pdf));

        HttpResponseMessage response =
            await client.GetAsync($"/companies/{StreamedSiren}/attachments/{RenaultSizedBilanId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(pdf);
    }

    [Fact]
    public async Task A_pdf_crossing_its_ceiling_before_anything_is_served_returns_502()
    {
        // Plafond franchi avant le premier Kio (ou Content-Length annoncé au-delà) : rien n'est encore servi, 502 propre.
        await using WebApplicationFactory<Program> api = WithInpiOptions(options => options.MaxDocumentBytes = 512);
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubStreamedSirenList();
        factory.Inpi.Given(Request.Create().WithPath($"/actes/{OversizedActeId}/download").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf")
                .WithBody(Pdf(4_096)));

        HttpResponseMessage response =
            await client.GetAsync($"/companies/{StreamedSiren}/attachments/{OversizedActeId}/download");

        await AssertInpiUnavailableAsync(response);
    }

    [Fact]
    public async Task A_pdf_silent_before_its_first_kilobyte_returns_502_instead_of_hanging()
    {
        await using WebApplicationFactory<Program> api = WithInpiOptions(options => options.TimeoutSeconds = 1);
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubStreamedSirenList();
        factory.Inpi.Given(Request.Create().WithPath($"/actes/{SilentActeId}/download").UsingGet())
            .RespondWith(Create("application/pdf", Now("%PDF-1."), Silence(LongSilence)));

        var elapsed = Stopwatch.StartNew();
        HttpResponseMessage response =
            await client.GetAsync($"/companies/{StreamedSiren}/attachments/{SilentActeId}/download");

        await AssertInpiUnavailableAsync(response);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task A_pdf_falling_silent_after_its_first_kilobyte_interrupts_the_download_instead_of_hanging()
    {
        // La réponse 200 est partie (en-têtes, premier Kio) : un 502 n'est plus possible. Le téléchargement est
        // interrompu — le client voit une erreur, jamais un fichier tronqué présenté comme complet. Côté serveur, une
        // seule ligne : le Warning de l'adapter. Results.Stream sur le flux brut laissait l'IOException traverser le
        // pipeline : « An unhandled exception has occurred… » en Error et un journal de requête en 500.
        var logs = new RecordingLoggerProvider();
        await using WebApplicationFactory<Program> api = WithInpiOptions(options => options.TimeoutSeconds = 1, logs);
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubStreamedSirenList();
        factory.Inpi.Given(Request.Create().WithPath($"/actes/{MidwaySilentActeId}/download").UsingGet())
            .RespondWith(Create("application/pdf", Now("%PDF-1.7\n" + new string('a', 2_000)), Silence(LongSilence)));
        string path = $"/companies/{StreamedSiren}/attachments/{MidwaySilentActeId}/download";

        var elapsed = Stopwatch.StartNew();
        HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Func<Task> download = () => response.Content.ReadAsByteArrayAsync();
        await download.Should().ThrowAsync<Exception>("la source s'est tue : réponse interrompue");
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        IReadOnlyList<RecordedLog> served = await logs.WaitForRequestAsync(path);
        served.Should().NotContain(entry => entry.Level >= LogLevel.Error, "l'interruption n'est pas une exception non gérée");
        RecordedLog warning = served.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Category.Should().Be("Atlas.Infrastructure.Inpi.Rne.RneCompanyProvider");
        warning.Message.Should().Contain("aucun octet du corps de réponse reçu").And.NotContain(MidwaySilentActeId);
    }

    [Fact]
    public async Task A_client_that_stops_reading_is_cut_at_the_maximum_transfer_duration()
    {
        // Le budget de lecture d'une pièce exclut le temps du client, et Kestrel tolère 240 octets/s : sans durée
        // maximale, un client qui ne lit plus gardait la connexion INPI ouverte des heures. Durée maximale ici de 1 s ;
        // le client ne lit qu'après 2,5 s — le serveur, lui, attend qu'il lise (contre-pression du TestServer).
        var logs = new RecordingLoggerProvider();
        await using WebApplicationFactory<Program> api =
            WithInpiOptions(options => options.MaxDocumentTransferSeconds = 1, logs);
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubStreamedSirenList();
        factory.Inpi.Given(Request.Create().WithPath($"/actes/{SlowClientActeId}/download").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf")
                .WithBody(Pdf(2_000_000)));
        string path = $"/companies/{StreamedSiren}/attachments/{SlowClientActeId}/download";

        HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await Task.Delay(TimeSpan.FromSeconds(2.5));

        Func<Task> download = () => response.Content.ReadAsByteArrayAsync();
        await download.Should().ThrowAsync<Exception>("transfert interrompu à la durée maximale");
        IReadOnlyList<RecordedLog> served = await logs.WaitForRequestAsync(path);
        served.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        RecordedLog warning = served.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Category.Should().Be("Atlas.Api.Endpoints.AttachmentStreamResult");
        warning.Message.Should().Contain("durée maximale de transfert de 1 s");
    }

    [Fact]
    public async Task The_bulk_archive_holds_only_complete_pdfs_when_pieces_fall_silent_exceed_the_ceiling_or_are_not_pdfs()
    {
        // F-014 de bout en bout (pipeline réel : provider INPI, job, stockage) : chaque pièce est lue en entier avant
        // d'entrer dans l'archive. Une pièce qui se tait en route, dépasse le plafond en cours de lecture ou n'est pas
        // un PDF est écartée ; l'archive reste lisible, la pièce complète y est intacte.
        string storageRoot = Path.Combine(Path.GetTempPath(), $"atlas-bornes-tests-{Guid.NewGuid():N}");
        try
        {
            await using WebApplicationFactory<Program> api = factory.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Storage:Local:RootPath", storageRoot);
                builder.ConfigureTestServices(services => services.Configure<InpiOptions>(options =>
                {
                    options.TimeoutSeconds = 1;
                    options.MaxDocumentBytes = 64 * 1024;
                }));
            });
            HttpClient client = await CreateClientWithInpiConnectedAsync(api);
            byte[] completePdf = Pdf(40_000);
            StubSirenList(
                BulkSiren,
                (BulkCompleteActeId, "actes"),
                (BulkMidwaySilentActeId, "actes"),
                (BulkOversizedActeId, "actes"),
                (BulkHtmlActeId, "actes"));
            StubActe(BulkCompleteActeId, Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf").WithBody(completePdf));
            StubActe(BulkMidwaySilentActeId, Create(
                "application/pdf", Now("%PDF-1.7\n" + new string('a', 2_000)), Silence(LongSilence)));
            StubActe(BulkOversizedActeId, Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf").WithBody(Pdf(100_000)));
            StubActe(BulkHtmlActeId, Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "text/html").WithBody("<html><body>Request rejected</body></html>"));

            HttpResponseMessage requested = await client.PostAsJsonAsync("/downloads/bulk", new { sirens = new[] { BulkSiren } });
            requested.StatusCode.Should().Be(HttpStatusCode.Accepted);
            Guid jobId = (await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
            using (IServiceScope scope = api.Services.CreateScope())
            {
                // Comme Hangfire : le job s'exécute dans sa propre portée DI.
                Result run = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RunBulkDownloadCommand(jobId));
                run.IsSuccess.Should().BeTrue();
            }

            JsonElement status = await client.GetFromJsonAsync<JsonElement>($"/downloads/bulk/{jobId}");
            status.GetProperty("status").GetString().Should().Be("Ready");
            byte[] archive = await client.GetByteArrayAsync($"/downloads/bulk/{jobId}/archive");
            using var zip = new ZipArchive(new MemoryStream(archive));
            ZipArchiveEntry entry = zip.Entries.Should().ContainSingle().Subject;
            entry.FullName.Should().Be($"{BulkSiren}/{BulkSiren}_acte_2026-08-13_{BulkCompleteActeId}.pdf");
            await using Stream content = entry.Open();
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            copy.ToArray().Should().Equal(completePdf);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("/companies/{siren}/attachments")]
    [InlineData("/companies/{siren}/attachments/{attachmentId}/download")]
    [InlineData("/companies/{siren}/report.pdf")]
    public void Endpoints_that_spend_the_inpi_quota_carry_the_expensive_rate_limiting_policy(string route)
    {
        // M3 (docs/17) : la fiche est lue d'abord (politique de diffusion, doc 04 §12.5) — liste = 2 appels INPI,
        // téléchargement unitaire = 3 appels (fiche, liste, pièce), pièce servie en flux (docs/17 §17).
        RouteEndpoint endpoint = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(candidate => candidate.RoutePattern.RawText == route);

        EnableRateLimitingAttribute? rateLimiting = endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>();
        rateLimiting.Should().NotBeNull("sinon seule la limite globale (100 req/min/compte) s'applique");
        rateLimiting!.PolicyName.Should().Be("expensive");
    }

    private static async Task AssertPdfDownloadAsync(HttpClient client, string attachmentId, string expectedFileName)
    {
        HttpResponseMessage response = await client.GetAsync($"/companies/{Siren}/attachments/{attachmentId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.FileName.Should().Be(expectedFileName);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(PdfBytes);
    }

    /// <summary>Fiche diffusible (statut « O ») : la liste et le téléchargement des pièces la lisent d'abord.</summary>
    private void StubDiffusibleSheet(string siren) =>
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{siren}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody($$"""
                {
                  "siren": "{{siren}}",
                  "formality": { "diffusionINSEE": "O", "typePersonne": "M", "content": { "personneMorale": {
                    "identite": { "entreprise": { "denomination": "SOCIETE DE TEST", "formeJuridique": "5710" } } } } }
                }
                """));

    private void StubInpiAttachments()
    {
        StubDiffusibleSheet(Siren);
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(AttachmentsJson));

        foreach (string path in new[] { $"/actes/{ActeId}/download", $"/bilans/{BilanId}/download", $"/bilans/{ConfidentialBilanId}/download" })
        {
            factory.Inpi
                .Given(Request.Create().WithPath(path).UsingGet())
                .RespondWith(Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/pdf")
                    .WithBody(PdfBytes));
        }
    }

    private int InpiRequestCount(string path) =>
        factory.Inpi.LogEntries.Count(entry => entry.RequestMessage?.Path == path);

    private WebApplicationFactory<Program> WithInpiOptions(
        Action<InpiOptions> configure,
        RecordingLoggerProvider? logs = null) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.Configure(configure);
                logs?.InstallIn(services);
            }));

    private static async Task AssertInpiUnavailableAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("inpi.unavailable");
    }

    /// <summary>
    /// Liste du SIREN des scénarios de téléchargement en flux : la même pour tous (WireMock partagé, mappings
    /// concurrents sur la même route), avec chacune de leurs pièces.
    /// </summary>
    private void StubStreamedSirenList() =>
        StubSirenList(
            StreamedSiren,
            (RenaultSizedBilanId, "bilans"),
            (OversizedActeId, "actes"),
            (SilentActeId, "actes"),
            (MidwaySilentActeId, "actes"),
            (SlowClientActeId, "actes"));

    /// <summary>
    /// Fiche diffusible et liste INPI du SIREN : pièces publiques, déposées le 13/08/2026, rangées dans leur collection
    /// (la liste et le téléchargement lisent la fiche d'abord, doc 04 §12.5).
    /// </summary>
    private void StubSirenList(string siren, params (string Id, string Collection)[] pieces)
    {
        StubDiffusibleSheet(siren);
        string Items(string collection) => string.Join(",", pieces
            .Where(piece => piece.Collection == collection)
            .Select(piece => $$"""
                { "id": "{{piece.Id}}", "siren": "{{siren}}", "dateDepot": "2026-08-13", "confidentiality": "Public",
                  "deleted": false, "libelle": "Statuts", "dateCloture": "2025-12-31", "typeBilan": "C" }
                """));
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{siren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody($$"""{ "actes": [{{Items("actes")}}], "bilans": [{{Items("bilans")}}], "bilansSaisis": [] }"""));
    }

    private void StubActe(string acteId, IResponseBuilder response) =>
        factory.Inpi.Given(Request.Create().WithPath($"/actes/{acteId}/download").UsingGet()).RespondWith(response);

    /// <summary>PDF factice de <paramref name="length"/> octets (signature puis remplissage).</summary>
    private static byte[] Pdf(int length)
    {
        byte[] pdf = new byte[length];
        Array.Fill(pdf, (byte)'x');
        "%PDF-1.7\n"u8.CopyTo(pdf);
        return pdf;
    }

    /// <summary>Inscription → vérification → connexion → liaison d'un compte INPI (WireMock simule /sso/login).</summary>
    private async Task<HttpClient> CreateClientWithInpiConnectedAsync(WebApplicationFactory<Program>? api = null)
    {
        HttpClient client = (api ?? factory).CreateClient();
        string email = $"f013-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={factory.Emails.LastUserId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        factory.Inpi
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"rne-token"}"""));
        (await client.PostAsJsonAsync("/inpi/connection", new { username = "f013-inpi-user", password = "inpi-pass" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        return client;
    }
}
