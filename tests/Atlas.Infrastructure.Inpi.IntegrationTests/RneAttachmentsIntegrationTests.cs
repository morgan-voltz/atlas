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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// F-013 — liste et téléchargement des actes et bilans contre un RNE simulé (WireMock). Les routes attendues
/// sont celles de la documentation INPI : <c>/api/actes/{id}/download</c> et <c>/api/bilans/{id}/download</c>
/// (la route <c>/api/companies/{siren}/attachments/{id}/download</c> n'existe pas : 404 constaté en réel).
/// </summary>
public sealed class RneAttachmentsIntegrationTests : IDisposable
{
    private static readonly InpiAccessCredentials Credentials = new("user@inpi.fr", "secret");
    private const string Siren = "552032534";
    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%fake-inpi-document\n%%EOF");

    private static readonly CompanyAttachment Acte = new(
        "6a8c2d0c78bc80869c012039", AttachmentType.Acte, "Copie des statuts mis à jour", new DateOnly(2026, 8, 13), null, false);

    private static readonly CompanyAttachment Bilan = new(
        "6a33a929f9e4b401ad07b51a", AttachmentType.Bilan, "Comptes consolidés", new DateOnly(2026, 5, 27), null, false);

    private readonly WireMockServer _server = WireMockServer.Start();

    private readonly CapturingLogger<RneCompanyProvider> _log = new();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task GetAttachments_maps_the_documented_response()
    {
        StubLogin();
        StubAttachmentList(200, RneAttachmentFixtures.CompanyExample);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Select(a => (a.Id, a.Type, a.Name, a.IsConfidential)).Should().Equal(
            ("6a8c2d0c78bc80869c012039", AttachmentType.Acte, "Copie des statuts mis à jour", false),
            ("acte-typerdd", AttachmentType.Acte, "Statuts mis à jour", false),
            ("6a33a929f9e4b401ad07b51a", AttachmentType.Bilan, "Comptes consolidés — exercice clos le 31/12/2025", false),
            ("bilan-confidentiel", AttachmentType.Bilan, "Comptes annuels simplifiés — exercice clos le 31/12/2024", true));
    }

    [Fact]
    public async Task GetAttachments_returns_an_empty_list_on_404()
    {
        StubLogin();
        StubAttachmentList(404, string.Empty);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""[ { "id": "a1" } ]""")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{ "message": "erreur interne" }""")]
    [InlineData("""{ "comptesAnnuels": [ { "id": "x", "confidentiality": "Public" } ] }""")]
    public async Task GetAttachments_returns_unavailable_when_the_body_breaks_the_documented_contract(string body)
    {
        StubLogin();
        StubAttachmentList(200, body);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        _log.Warnings.Should().ContainSingle()
            .Which.Properties["Operation"].Should().Be("GET companies/{siren}/attachments");
    }

    [Theory]
    [MemberData(nameof(UnreadableInpiBodies.All), MemberType = typeof(UnreadableInpiBodies))]
    public async Task GetAttachments_returns_unavailable_when_the_inpi_body_is_unreadable(
        string contentType,
        string body)
    {
        // Le jeu de caractères inconnu échappait à la capture de JsonException (InvalidOperationException → 500).
        StubLogin();
        StubAttachmentList(200, body, contentType);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies/{siren}/attachments");
        warning.AllText.Should().NotContain(Siren);
    }

    [Theory]
    [MemberData(nameof(UndecodableInpiBodies.Variants), MemberType = typeof(UndecodableInpiBodies))]
    public async Task GetAttachments_returns_unavailable_when_a_string_of_the_list_is_undecodable(string variant)
    {
        // Le libellé n'est décodé qu'au mapping (JsonElement) : avant correctif, InvalidOperationException → 500.
        // Toute la liste est indisponible (fail-safe), plutôt qu'une pièce écartée ou mal libellée.
        (byte[] body, string contentType) = UndecodableInpiBodies.Build(
            variant,
            """{"actes":[{"id":"acte-1","confidentiality":"Public","libelle":"%VALEUR%"}],"bilans":[]}""");
        StubLogin();
        _server
            .Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", contentType).WithBody(body));

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies/{siren}/attachments");
        warning.Exception.Should().BeNull();
        warning.AllText.Should().NotContain(Siren).And.NotContain("acte-1")
            .And.NotContain("Soci").And.NotContain("ACME");
    }

    [Fact]
    public async Task GetAttachments_returns_api_access_not_allowed_on_403()
    {
        // 403 INPI = « l'utilisateur authentifié n'a pas les habilitations nécessaires » : réparable par
        // l'utilisateur, ce n'est pas une indisponibilité (« réessayez plus tard » serait trompeur).
        StubLogin();
        StubAttachmentList(403, string.Empty);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.api_access_not_allowed");
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("circuit-ouvert")]
    [InlineData("circuit-isolé")]
    [InlineData("limiteur")]
    public async Task A_resilience_rejection_becomes_unavailable_for_the_list_and_the_download(string rejection)
    {
        StubLogin();
        var rne = new ResilienceRejections.RejectingHandler(ResilienceRejections.Create(rejection));
        RneCompanyProvider provider = CreateProvider(rne);

        Result<IReadOnlyList<CompanyAttachment>> list =
            await provider.GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);
        Result<AttachmentContent> download =
            await provider.DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        list.Error!.Code.Should().Be("inpi.unavailable");
        download.Error!.Code.Should().Be("inpi.unavailable");
        rne.Calls.Should().Be(2, "une tentative chacun : le rejet n'est pas un 401 et ne relance pas l'authentification");
    }

    [Fact]
    public async Task Download_of_an_acte_uses_the_documented_actes_route()
    {
        StubLogin();
        StubDownload($"/actes/{Acte.Id}/download", PdfResponse());

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        (await ReadAllAsync(stream)).Should().Equal(PdfBytes);
        result.Value.ContentType.Should().Be("application/pdf");
        result.Value.FileName.Should().Be("552032534_acte_2026-08-13_6a8c2d0c78bc80869c012039.pdf");

        RequestedPaths().Should().Equal("/sso/login", $"/actes/{Acte.Id}/download");
        _server.LogEntries.Should().Contain(entry =>
            entry.RequestMessage!.Path == $"/actes/{Acte.Id}/download"
            && entry.RequestMessage.Headers!["Authorization"].Contains("Bearer test-rne-token"));
    }

    [Fact]
    public async Task Download_of_a_bilan_uses_the_documented_bilans_route()
    {
        StubLogin();
        StubDownload($"/bilans/{Bilan.Id}/download", PdfResponse());

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Bilan, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        (await ReadAllAsync(stream)).Should().Equal(PdfBytes);
        result.Value.FileName.Should().Be("552032534_bilan_2026-05-27_6a33a929f9e4b401ad07b51a.pdf");
        RequestedPaths().Should().Equal("/sso/login", $"/bilans/{Bilan.Id}/download");
    }

    [Fact]
    public async Task Download_returns_attachment_not_found_on_404()
    {
        StubLogin();
        StubDownload($"/actes/{Acte.Id}/download", Response.Create().WithStatusCode(404));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_not_found");
    }

    [Fact]
    public async Task Download_returns_api_access_not_allowed_when_the_inpi_refuses_access()
    {
        // 403 INPI = « l'utilisateur authentifié n'a pas les habilitations nécessaires ». La pièce est listée
        // « Public » (sinon Atlas la refuse sans appel) : c'est le compte qui n'est pas habilité, pas la pièce
        // qui est confidentielle.
        StubLogin();
        StubDownload($"/bilans/{Bilan.Id}/download", Response.Create().WithStatusCode(403));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Bilan, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.api_access_not_allowed");
    }

    [Fact]
    public async Task Download_never_calls_the_inpi_for_a_confidential_attachment()
    {
        StubLogin();
        StubDownload($"/bilans/{Bilan.Id}/download", PdfResponse());

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Bilan with { IsConfidential = true }, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_confidential");
        _server.LogEntries.Should().BeEmpty("ni authentification ni téléchargement pour une pièce non publique");
    }

    [Fact]
    public async Task Download_refuses_an_attachment_without_a_known_route()
    {
        StubLogin();

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte with { Type = AttachmentType.Other }, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_not_found");
        _server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task Download_returns_unavailable_on_server_error()
    {
        StubLogin();
        StubDownload($"/actes/{Acte.Id}/download", Response.Create().WithStatusCode(500));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("binary/octet-stream")]
    [InlineData("application/force-download")]
    [InlineData(null)]
    public async Task Download_always_serves_a_pdf_body_as_application_pdf(string? inpiContentType)
    {
        StubLogin();
        IResponseBuilder response = Response.Create().WithStatusCode(200).WithBody(PdfBytes);
        StubDownload(
            $"/actes/{Acte.Id}/download",
            inpiContentType is null ? response : response.WithHeader("Content-Type", inpiContentType));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        result.Value.ContentType.Should().Be("application/pdf");
        (await ReadAllAsync(stream)).Should().Equal(PdfBytes, "le flux est rembobiné après la vérification de signature");
    }

    [Theory]
    [InlineData("text/html; charset=utf-8", "<html><body>The requested URL was rejected.</body></html>")]
    [InlineData("application/json", """{"code":500,"message":"Internal error"}""")]
    [InlineData("application/pdf", "")]
    [InlineData("application/pdf", "JVBERi0xLjcKJSVFT0YK")] // PDF encodé en base64 : pas un binaire PDF
    public async Task Download_returns_unavailable_when_the_body_is_not_a_pdf(string contentType, string body)
    {
        // Les deux routes documentées servent un PDF : une page de WAF ou un JSON d'erreur reçus en 200 ne doivent
        // jamais être relayés sous un nom .pdf (ni archivés en silence par le bulk F-014).
        StubLogin();
        StubDownload(
            $"/actes/{Acte.Id}/download",
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", contentType).WithBody(body));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        // Journalisé avec la route de la famille, sans l'id de la pièce ni le contenu reçu.
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET actes/{id}/download");
        warning.AllText.Should().NotContain(Acte.Id).And.NotContain("rejected").And.NotContain("Internal error");
    }

    [Fact]
    public async Task Download_tolerates_a_short_prefix_before_the_pdf_signature()
    {
        // Les lecteurs PDF tolèrent un préfixe parasite (≤ 1 Kio) avant « %PDF- » : on ne rejette pas ces fichiers.
        byte[] prefixed = [.. Encoding.ASCII.GetBytes("\r\n\r\n"), .. PdfBytes];
        StubLogin();
        StubDownload(
            $"/actes/{Acte.Id}/download",
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf").WithBody(prefixed));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        (await ReadAllAsync(stream)).Should().Equal(prefixed);
    }

    [Fact]
    public async Task Download_re_authenticates_once_on_401_then_succeeds()
    {
        const string scenario = "download-expired-token";
        StubLogin();
        _server
            .Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .InScenario(scenario)
            .WillSetStateTo("token-refreshed")
            .RespondWith(Response.Create().WithStatusCode(401));
        _server
            .Given(Request.Create().WithPath($"/actes/{Acte.Id}/download").UsingGet())
            .InScenario(scenario)
            .WhenStateIs("token-refreshed")
            .RespondWith(PdfResponse());

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        RequestedPaths().Count(path => path == "/sso/login").Should().Be(2);
    }

    [Fact]
    public void FileNameFor_reduces_the_inpi_id_to_safe_characters_and_omits_an_unknown_date()
    {
        CompanyAttachment odd = Acte with { Id = "../a b\\c", DepositedAt = null };

        RneCompanyProvider.FileNameFor(ParseSiren(Siren), odd).Should().Be("552032534_acte____a_b_c.pdf");
    }

    private static Siren ParseSiren(string value) => Atlas.Domain.Companies.Siren.Create(value).Value!;

    /// <summary>
    /// Provider contre le WireMock ; <paramref name="rneHandler"/> remplace le transport RNE (pas sso/login),
    /// <paramref name="options"/> les bornes par défaut.
    /// </summary>
    private RneCompanyProvider CreateProvider(HttpMessageHandler? rneHandler = null, InpiOptions? options = null)
    {
        var baseAddress = new Uri(_server.Url! + "/");
        var authClient = new HttpClient { BaseAddress = baseAddress };
        HttpClient rneClient = rneHandler is null
            ? new HttpClient { BaseAddress = baseAddress }
            : new HttpClient(rneHandler) { BaseAddress = baseAddress };
        var tokenCache = new InpiTokenCache(new MemoryCache(new MemoryCacheOptions()));
        IOptions<InpiOptions> inpiOptions = Options.Create(options ?? new InpiOptions());
        var authProvider = new InpiAuthenticationProvider(
            authClient,
            inpiOptions,
            tokenCache,
            NullLogger<InpiAuthenticationProvider>.Instance);
        return new RneCompanyProvider(rneClient, authProvider, tokenCache, inpiOptions, _log);
    }

    private void StubLogin() =>
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"test-rne-token"}"""));

    private void StubAttachmentList(int statusCode, string body, string contentType = "application/json") =>
        _server
            .Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(statusCode)
                .WithHeader("Content-Type", contentType)
                .WithBody(body));

    private void StubDownload(string path, IResponseBuilder response) =>
        _server.Given(Request.Create().WithPath(path).UsingGet()).RespondWith(response);

    private static IResponseBuilder PdfResponse() =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/pdf").WithBody(PdfBytes);

    private List<string?> RequestedPaths() =>
        _server.LogEntries.Select(entry => entry.RequestMessage?.Path).ToList();

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
