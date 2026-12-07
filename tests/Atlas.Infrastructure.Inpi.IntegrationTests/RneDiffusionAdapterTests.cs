using Atlas.Domain.Companies;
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
using static Atlas.Infrastructure.Inpi.IntegrationTests.RneDiffusionFixtures;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Statut de diffusion de bout en bout à travers l'adaptateur HTTP (INPI simulé par WireMock) : fiche et page de
/// recherche portent le statut lu fail-closed, élément par élément.
/// </summary>
public sealed class RneDiffusionAdapterTests : IDisposable
{
    private static readonly InpiAccessCredentials Credentials = new("user@inpi.fr", "secret");

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly InpiTokenCache _tokenCache = new(new MemoryCache(new MemoryCacheOptions()));
    private readonly CapturingLogger<RneCompanyProvider> _rneLog = new();

    public void Dispose() => _server.Stop();

    [Theory]
    [InlineData("P", StatutDiffusion.Partielle)]
    [InlineData("N", StatutDiffusion.Partielle)]
    [InlineData(Absent, StatutDiffusion.Inconnu)]
    [InlineData("O", StatutDiffusion.Diffusible)]
    public async Task The_company_sheet_carries_the_fail_closed_status(string? rawStatut, StatutDiffusion expected)
    {
        StubLogin();
        _server
            .Given(Request.Create().WithPath($"/companies/{EiSiren}").UsingGet())
            .RespondWith(Json(EntrepreneurIndividuel(rawStatut)));

        Result<UniteLegale> result = await CreateProvider()
            .GetBySirenAsync(Siren.Create(EiSiren).Value, Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.StatutDiffusion.Should().Be(expected);
        result.Value!.TypePersonne.Should().Be(TypePersonne.Physique);
        result.Value!.OppositionProspection.Should().BeTrue();
        _rneLog.Entries.Should().NotContain(
            entry => entry.Message.Contains("ZZSENTINELLE", StringComparison.Ordinal),
            "l'adaptateur ne journalise jamais une identité lue dans le RNE");
    }

    [Fact]
    public async Task Each_search_result_carries_its_own_status()
    {
        StubLogin();
        _server.Given(Request.Create().WithPath("/companies").UsingGet()).RespondWith(Json(SearchPage));

        Result<PagedResult<CompanySummary>> result = await CreateProvider()
            .SearchByNameAsync(new CompanySearchQuery("zz", 1, 20), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Select(item => item.StatutDiffusion).Should().Equal(
            StatutDiffusion.Diffusible, StatutDiffusion.Partielle, StatutDiffusion.Inconnu);
    }

    private RneCompanyProvider CreateProvider()
    {
        var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url! + "/") };
        IOptions<InpiOptions> inpiOptions = Options.Create(new InpiOptions());
        var authProvider = new InpiAuthenticationProvider(
            new HttpClient { BaseAddress = new Uri(_server.Url! + "/") },
            inpiOptions,
            _tokenCache,
            new CapturingLogger<InpiAuthenticationProvider>());
        return new RneCompanyProvider(httpClient, authProvider, _tokenCache, inpiOptions, _rneLog);
    }

    private void StubLogin() =>
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Json("""{"token":"test-rne-token"}"""));

    private static IResponseBuilder Json(string body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body);
}
