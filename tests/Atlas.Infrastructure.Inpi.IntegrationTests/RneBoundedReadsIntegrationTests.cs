using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Infrastructure.Inpi.Authentication;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Infrastructure.Inpi.Rne;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using static Atlas.Infrastructure.Inpi.IntegrationTests.StreamedInpiBodies;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// docs/17 §17 — lectures RNE bornées, contre un RNE simulé (WireMock). Le délai du pipeline de résilience ne couvre
/// que l'attente des en-têtes ; avant correctif, HttpClient lisait ensuite le corps sans délai ni limite de taille
/// (<c>ResponseContentRead</c>, <c>Timeout</c> infini, 2 Gio), et chaque PDF était chargé en mémoire avant d'être servi.
/// Désormais : corps JSON lus sous plafond et délai, pièces remises en flux dès leur premier Kio vérifié, bornées en
/// taille, en inactivité et en attente cumulée.
/// </summary>
public sealed class RneBoundedReadsIntegrationTests : IDisposable
{
    private const string Siren = "552032534";

    private static readonly InpiAccessCredentials Credentials = new("user@inpi.fr", "secret");

    private static readonly CompanyAttachment Acte = new(
        "6a8c2d0c78bc80869c012039", AttachmentType.Acte, "Statuts", new DateOnly(2026, 8, 13), null, false);

    private static readonly CompanyAttachment Bilan = new(
        "6a33a929f9e4b401ad07b51a", AttachmentType.Bilan, "Comptes consolidés", new DateOnly(2026, 5, 27), null, false);

    /// <summary>Un bilan réel de RENAULT pèse 6,4 Mo : il doit passer avec les bornes par défaut.</summary>
    private const int RenaultBilanBytes = 6_400_000;

    /// <summary>
    /// Silence de l'INPI simulé, bien au-delà du délai des tests (1 s) — sans quoi le corps arriverait complet (ou
    /// tronqué) et l'issue changerait. Court quand même : WireMock attend la fin du corps simulé pour s'arrêter.
    /// </summary>
    private static readonly TimeSpan LongSilence = TimeSpan.FromSeconds(4);

    /// <summary>Issue attendue d'un délai de 1 s : bien avant la fin du silence simulé.</summary>
    private static readonly TimeSpan WellBeforeTheSilenceEnds = TimeSpan.FromSeconds(3);

    private readonly WireMockServer _server = WireMockServer.Start();

    private readonly CapturingLogger<RneCompanyProvider> _log = new();

    private readonly CapturingLogger<InpiAuthenticationProvider> _authLog = new();

    public void Dispose() => _server.Stop();

    // ── Corps JSON (fiche, recherche, liste des pièces, sso/login) ─────────────────────────────────────────────

    [Fact]
    public async Task A_company_sheet_whose_body_falls_silent_after_its_headers_returns_unavailable()
    {
        // Avant correctif : l'appel attendait indéfiniment (seule l'annulation de l'appelant l'interrompait).
        StubLogin();
        _server.Given(Request.Create().WithPath($"/companies/{Siren}").UsingGet())
            .RespondWith(Create("application/json", Now("""{"siren":"552032534","formality":"""), Silence(LongSilence)));

        var elapsed = Stopwatch.StartNew();
        Result<UniteLegale> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        // Corps JSON : il doit arriver en entier dans TimeoutSeconds — c'est ce budget que le silence épuise.
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies/{siren}");
        warning.Message.Should().Contain("budget de lecture");
        warning.Properties["BytesReceived"].Should().Be(33L);
        warning.AllText.Should().NotContain(Siren).And.NotContain("formality");
    }

    [Fact]
    public async Task A_company_sheet_announced_beyond_the_json_ceiling_is_refused_before_being_read()
    {
        // WireMock répond toujours sans Content-Length : transport de test qui l'annonce.
        StubLogin();
        byte[] sheet = Encoding.UTF8.GetBytes(
            "{\"siren\":\"552032534\",\"formality\":{\"padding\":\"" + new string('x', 4_000) + "\"}}");
        var rne = new AnnouncedLengthHandler(sheet, "application/json");

        Result<UniteLegale> result = await CreateProvider(new InpiOptions { MaxJsonBodyBytes = 1_024 }, rne)
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Message.Should().Contain("au-delà du plafond");
        warning.Properties["ContentLength"].Should().Be((long)sheet.Length);
        warning.Properties["MaxBytes"].Should().Be(1_024L);
        warning.Properties["BytesReceived"].Should().Be(0L, "refusé sur le Content-Length, avant toute lecture");
    }

    [Fact]
    public async Task A_chunked_search_page_crossing_the_json_ceiling_returns_unavailable()
    {
        // Sans Content-Length, la taille ne se révèle qu'en lisant : lecture arrêtée au plafond.
        StubLogin();
        _server.Given(Request.Create().WithPath("/companies").UsingGet())
            .RespondWith(Create(
                "application/json",
                Now("[{\"siren\":\"552032534\",\"padding\":\""),
                Now(new string('x', 800)),
                Now(new string('x', 800)),
                Now("\"}]")));

        Result<PagedResult<CompanySummary>> result = await CreateProvider(new InpiOptions { MaxJsonBodyBytes = 1_024 })
            .SearchByNameAsync(new CompanySearchQuery("renault", 1, 20), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies?companyName={terme}");
        warning.Properties["ContentLength"].Should().BeNull();
        warning.Message.Should().Contain("au-delà du plafond");
        warning.AllText.Should().NotContain("renault");
    }

    [Fact]
    public async Task An_attachment_list_trickled_beyond_the_body_timeout_returns_unavailable()
    {
        // Un espace toutes les 300 ms : jamais 1 s de silence, mais le corps JSON doit arriver en entier en 1 s.
        StubLogin();
        var segments = new List<(TimeSpan, string)> { Now("""{"actes":[""") };
        segments.AddRange(Enumerable.Repeat(After(TimeSpan.FromMilliseconds(300), " "), 6));
        segments.Add(Now("""],"bilans":[]}"""));
        _server.Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Create("application/json", [.. segments]));

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies/{siren}/attachments");
        warning.Message.Should().Contain("budget de lecture");
    }

    [Fact]
    public async Task A_not_found_whose_body_falls_silent_is_answered_without_waiting_for_it()
    {
        // Le corps d'un 404 n'est jamais lu : seuls les en-têtes sont attendus. En ResponseContentRead, HttpClient
        // l'attendait en entier, sans délai ni plafond. WireMock ne sert un corps en flux qu'en 200 : transport de test.
        StubLogin();
        var rne = new NotFoundWithSlowBodyHandler(LongSilence);

        var elapsed = Stopwatch.StartNew();
        Result<UniteLegale> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 }, rne)
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("companies.not_found");
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        rne.Calls.Should().Be(1);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_login_whose_body_falls_silent_returns_unavailable_without_logging_the_token()
    {
        _server.Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Create("application/json", Now("""{"token":"jeton-secret-"""), Silence(LongSilence)));
        var authentication = new InpiAuthenticationProvider(
            HttpClient(), Options.Create(new InpiOptions { TimeoutSeconds = 1 }), TokenCache(), _authLog);

        var elapsed = Stopwatch.StartNew();
        Result<InpiSession> result = await authentication.AuthenticateAsync("u", "p", CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        CapturedLogEntry warning = _authLog.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("POST sso/login");
        warning.Message.Should().Contain("budget de lecture");
        warning.AllText.Should().NotContain("jeton-secret");
    }

    // ── Pièces PDF : vrai streaming borné ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_real_size_bilan_is_handed_over_as_a_stream_and_read_entirely_with_the_default_limits()
    {
        byte[] pdf = Pdf(RenaultBilanBytes);
        StubLogin();
        _server.Given(Request.Create().WithPath($"/bilans/{Bilan.Id}/download").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf").WithBody(pdf));

        Result<AttachmentContent> result = await CreateProvider(new InpiOptions())
            .DownloadAttachmentAsync(ParseSiren(Siren), Bilan, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        stream.CanSeek.Should().BeFalse("la pièce n'est plus chargée en mémoire avant d'être servie");
        (await ReadAllAsync(stream)).Should().Equal(pdf);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pdf_is_handed_over_once_its_first_kilobyte_is_checked_while_the_inpi_is_still_sending()
    {
        // Preuve du streaming : avant correctif, l'appel ne rendait la main qu'une fois tout le corps reçu.
        string head = "%PDF-1.7\n" + new string('a', 2_000);
        string tail = new('b', 3_000);
        StubLogin();
        _server.Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .RespondWith(Create("application/pdf", Now(head), After(TimeSpan.FromSeconds(3), tail)));

        var elapsed = Stopwatch.StartNew();
        Result<AttachmentContent> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 10 })
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);
        TimeSpan handedOverAfter = elapsed.Elapsed;

        result.IsSuccess.Should().BeTrue();
        handedOverAfter.Should().BeLessThan(TimeSpan.FromSeconds(2.5), "la fin de la pièce n'arrive qu'après 3 s");
        await using Stream stream = result.Value!.Stream;
        Encoding.ASCII.GetString(await ReadAllAsync(stream)).Should().Be(head + tail);
    }

    [Fact]
    public async Task A_pdf_announced_beyond_the_document_ceiling_returns_unavailable()
    {
        // Rien n'est servi : 502 propre, sans lire la pièce.
        StubLogin();
        var rne = new AnnouncedLengthHandler(Pdf(100_000), "application/pdf");

        Result<AttachmentContent> result = await CreateProvider(new InpiOptions { MaxDocumentBytes = 64 * 1024 }, rne)
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET actes/{id}/download");
        warning.Properties["ContentLength"].Should().Be(100_000L);
        warning.AllText.Should().NotContain(Acte.Id);
    }

    [Fact]
    public async Task A_pdf_silent_before_its_first_kilobyte_returns_unavailable()
    {
        // Rien n'est encore servi tant que la signature n'est pas vérifiée : 502 propre.
        StubLogin();
        _server.Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .RespondWith(Create("application/pdf", Now("%PDF-1."), Silence(LongSilence)));

        var elapsed = Stopwatch.StartNew();
        Result<AttachmentContent> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        _log.Warnings.Should().ContainSingle().Which.Message.Should().Contain("aucun octet du corps de réponse reçu");
    }

    [Fact]
    public async Task A_pdf_that_falls_silent_after_its_first_kilobyte_breaks_the_reading_of_the_stream()
    {
        // Le premier Kio est vérifié : la pièce est remise. La suite cale : la lecture échoue (IOException) au lieu
        // d'attendre sans fin — le consommateur (réponse HTTP, archive F-014) voit une coupure, jamais une pièce
        // tronquée présentée comme complète.
        StubLogin();
        _server.Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .RespondWith(Create("application/pdf", Now("%PDF-1.7\n" + new string('a', 2_000)), Silence(LongSilence)));

        Result<AttachmentContent> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        var elapsed = Stopwatch.StartNew();
        Func<Task> read = () => ReadAllAsync(stream);
        (await read.Should().ThrowAsync<IOException>()).Which.Should().BeOfType<InpiBodyReadException>()
            .Which.Failure.Should().Be(InpiBodyReadFailure.Stalled);
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        _log.Warnings.Should().ContainSingle().Which.Properties["BytesReceived"].Should().Be(2_009L);
    }

    [Fact]
    public async Task A_chunked_pdf_crossing_the_document_ceiling_breaks_the_reading_of_the_stream()
    {
        StubLogin();
        _server.Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .RespondWith(Create(
                "application/pdf",
                Now("%PDF-1.7\n" + new string('a', 1_500)),
                Now(new string('b', 1_500)),
                Now(new string('c', 1_500)),
                Now(new string('d', 1_500))));

        Result<AttachmentContent> result = await CreateProvider(new InpiOptions { MaxDocumentBytes = 4_096 })
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue("la taille, non annoncée, n'est connue qu'en lisant");
        await using Stream stream = result.Value!.Stream;
        Func<Task> read = () => ReadAllAsync(stream);
        (await read.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.TooLarge);
        _log.Warnings.Should().ContainSingle().Which.Properties["MaxBytes"].Should().Be(4_096L);
    }

    [Fact]
    public async Task A_trickled_pdf_is_cut_by_the_document_budget()
    {
        // Un octet toutes les 200 ms après le premier Kio : jamais 1 s de silence, mais 2 s d'attente cumulée au plus.
        StubLogin();
        var segments = new List<(TimeSpan, string)> { Now("%PDF-1.7\n" + new string('a', 1_100)) };
        segments.AddRange(Enumerable.Repeat(After(TimeSpan.FromMilliseconds(200), "z"), 20));
        _server.Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .RespondWith(Create("application/pdf", [.. segments]));

        Result<AttachmentContent> result =
            await CreateProvider(new InpiOptions { TimeoutSeconds = 1, DocumentTimeoutSeconds = 2 })
                .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        var elapsed = Stopwatch.StartNew();
        Func<Task> read = () => ReadAllAsync(stream);
        (await read.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.TooSlow);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3.5), "le corps simulé durerait 4 s");
    }

    /// <summary>Provider contre le WireMock ; <paramref name="rne"/> remplace le transport RNE (pas sso/login).</summary>
    private RneCompanyProvider CreateProvider(InpiOptions options, HttpMessageHandler? rne = null)
    {
        InpiTokenCache tokenCache = TokenCache();
        IOptions<InpiOptions> inpiOptions = Options.Create(options);
        var authentication = new InpiAuthenticationProvider(HttpClient(), inpiOptions, tokenCache, _authLog);
        HttpClient rneClient = rne is null
            ? HttpClient()
            : new HttpClient(rne) { BaseAddress = new Uri(_server.Url! + "/") };
        return new RneCompanyProvider(rneClient, authentication, tokenCache, inpiOptions, _log);
    }

    private HttpClient HttpClient() => new() { BaseAddress = new Uri(_server.Url! + "/") };

    private static InpiTokenCache TokenCache() => new(new MemoryCache(new MemoryCacheOptions()));

    private static Siren ParseSiren(string value) => Atlas.Domain.Companies.Siren.Create(value).Value!;

    private void StubLogin() =>
        _server.Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"test-rne-token"}"""));

    /// <summary>PDF factice de <paramref name="length"/> octets (signature puis remplissage).</summary>
    private static byte[] Pdf(int length)
    {
        byte[] pdf = new byte[length];
        Array.Fill(pdf, (byte)'x');
        "%PDF-1.7\n"u8.CopyTo(pdf);
        return pdf;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// Transport RNE de test : 404 aux en-têtes immédiats, dont le corps JSON ne s'achève qu'après
    /// <paramref name="silence"/>.
    /// </summary>
    private sealed class NotFoundWithSlowBodyHandler(TimeSpan silence) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            var body = new ScriptedBodyStream(
            [
                (TimeSpan.Zero, Encoding.UTF8.GetBytes("""{"code":404,"message":""")),
                (silence, Encoding.UTF8.GetBytes("\"Entreprise inconnue\"}")),
            ]);
            var response = new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StreamContent(body),
                RequestMessage = request,
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(response);
        }
    }
}
