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
    public async Task GetAttachments_returns_unavailable_when_the_body_breaks_the_documented_contract(string body)
    {
        StubLogin();
        StubAttachmentList(200, body);

        Result<IReadOnlyList<CompanyAttachment>> result = await CreateProvider()
            .GetAttachmentsAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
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
    public async Task Download_returns_attachment_confidential_when_the_inpi_refuses_access()
    {
        // 403 INPI = « l'utilisateur authentifié n'a pas les habilitations nécessaires » (pièce réservée).
        StubLogin();
        StubDownload($"/bilans/{Bilan.Id}/download", Response.Create().WithStatusCode(403));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Bilan, Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_confidential");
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

    [Fact]
    public async Task Download_normalizes_a_generic_content_type_to_pdf()
    {
        StubLogin();
        StubDownload(
            $"/actes/{Acte.Id}/download",
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/octet-stream").WithBody(PdfBytes));

        Result<AttachmentContent> result = await CreateProvider()
            .DownloadAttachmentAsync(ParseSiren(Siren), Acte, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using Stream stream = result.Value!.Stream;
        result.Value.ContentType.Should().Be("application/pdf");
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

    private RneCompanyProvider CreateProvider()
    {
        var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url! + "/") };
        var tokenCache = new InpiTokenCache(new MemoryCache(new MemoryCacheOptions()));
        var authProvider = new InpiAuthenticationProvider(httpClient, Options.Create(new InpiOptions()), tokenCache);
        return new RneCompanyProvider(httpClient, authProvider, tokenCache);
    }

    private void StubLogin() =>
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"test-rne-token"}"""));

    private void StubAttachmentList(int statusCode, string body) =>
        _server
            .Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(statusCode)
                .WithHeader("Content-Type", "application/json")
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
