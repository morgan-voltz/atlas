using System.Diagnostics;
using System.Text;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Domain.IntellectualProperty;
using Atlas.Infrastructure.Inpi;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Valide la résilience HTTP câblée via la DI (audit Lot 2) : un appel RNE qui reçoit une erreur
/// transitoire (503) est rejoué automatiquement par le pipeline standard, puis aboutit au rétablissement ;
/// un appel qui dépasse le budget de délai du pipeline devient <c>inpi.unavailable</c> (jamais une exception).
/// Contrairement aux autres tests, on passe par <see cref="DependencyInjection.AddInpiInfrastructure"/>
/// pour exercer le handler de résilience réel (les providers construits « à la main » ne l'ont pas).
/// </summary>
public sealed class InpiResilienceIntegrationTests : IDisposable
{
    private const string Siren = "552032534";

    private static readonly InpiAccessCredentials Credentials = new("u", "p");

    private const string CompanyJson = """
    {
      "siren": "552032534",
      "formality": { "content": { "personneMorale": {
        "identite": { "denomination": "RENAULT" }
      } } }
    }
    """;

    /// <summary>
    /// <c>Inpi:TimeoutSeconds = 1</c> : tentative 1 s, budget total 4 s. La réponse simulée arrive au-delà : le
    /// pipeline lève <c>TimeoutRejectedException</c>, que l'adapter doit convertir.
    /// </summary>
    private const int ShortTimeoutSeconds = 1;

    private static readonly TimeSpan SlowerThanTheTotalBudget = TimeSpan.FromSeconds(8);

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task RneClient_retries_transient_503_then_recovers()
    {
        const string scenario = "fiche-transient";
        StubLogin();

        // 1re réponse : 503 (transitoire) → le pipeline de résilience doit réessayer.
        _server
            .Given(Request.Create().WithPath($"/companies/{Siren}").UsingGet())
            .InScenario(scenario)
            .WillSetStateTo("recovered")
            .RespondWith(Response.Create().WithStatusCode(503));

        // 2e réponse (après transition d'état) : 200 OK.
        _server
            .Given(Request.Create().WithPath($"/companies/{Siren}").UsingGet())
            .InScenario(scenario)
            .WhenStateIs("recovered")
            .RespondWith(JsonResponse(200, CompanyJson));

        ICompanyDataProvider provider = BuildServices(timeoutSeconds: 5).GetRequiredService<ICompanyDataProvider>();

        Result<UniteLegale> result = await provider.GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue("le 503 transitoire doit être réessayé puis aboutir au 200");
        result.Value!.Denomination.Should().Be("RENAULT");
        FicheCallCount().Should().Be(2, "un retry exactement : 503 puis 200");
    }

    [Fact]
    public async Task A_download_slower_than_the_resilience_budget_returns_unavailable_instead_of_throwing()
    {
        // F-013/F-014 : sans conversion, la TimeoutRejectedException remontait jusqu'à l'API (HTTP 500) ou
        // faisait échouer tout le job de téléchargement en masse.
        StubLogin();
        _server
            .Given(Request.Create().WithPath("/actes/acte-lent/download").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf")
                .WithBody(Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF"))
                .WithDelay(SlowerThanTheTotalBudget));
        ICompanyDataProvider provider =
            BuildServices(ShortTimeoutSeconds).GetRequiredService<ICompanyDataProvider>();
        var acte = new CompanyAttachment("acte-lent", AttachmentType.Acte, "Statuts", null, null, IsConfidential: false);

        var elapsed = Stopwatch.StartNew();
        Result<AttachmentContent> result =
            await provider.DownloadAttachmentAsync(ParseSiren(Siren), acte, Credentials, CancellationToken.None);
        elapsed.Stop();

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(SlowerThanTheTotalBudget, "c'est le budget du pipeline qui coupe l'appel");
    }

    [Fact]
    public async Task An_authentication_slower_than_the_resilience_budget_returns_unavailable_instead_of_throwing()
    {
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(JsonResponse(200, """{"token":"test-rne-token"}""").WithDelay(SlowerThanTheTotalBudget));
        IInpiAuthenticationProvider authentication =
            BuildServices(ShortTimeoutSeconds).GetRequiredService<IInpiAuthenticationProvider>();

        Result<InpiSession> result =
            await authentication.AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
    }

    [Fact]
    public async Task A_pi_search_slower_than_the_resilience_budget_returns_unavailable_instead_of_throwing()
    {
        // docs/17 §17 : côté PI, la TimeoutRejectedException du pipeline n'était pas capturée — HTTP 500 sur
        // GET /trademarks et /patents au lieu du 502 documenté.
        _server
            .Given(Request.Create().WithPath("/auth/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Set-Cookie", "access_token=abc-token; Path=/; HttpOnly", "XSRF-TOKEN=xsrf-123; Path=/"));
        _server
            .Given(Request.Create().WithPath("/services/apidiffusion/api/marques/search").UsingPost())
            .RespondWith(JsonResponse(200, """{"results":[],"total":0}""").WithDelay(SlowerThanTheTotalBudget));
        IIntellectualPropertyProvider provider =
            BuildServices(ShortTimeoutSeconds).GetRequiredService<IIntellectualPropertyProvider>();

        var elapsed = Stopwatch.StartNew();
        Result<PagedResult<TrademarkSummary>> result = await provider.SearchTrademarksAsync(
            new TrademarkSearchQuery("nike", 1, 20), Credentials, CancellationToken.None);
        elapsed.Stop();

        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(SlowerThanTheTotalBudget, "c'est le budget du pipeline qui coupe l'appel");
    }

    [Fact]
    public void Read_limits_that_are_not_strictly_positive_are_refused_by_the_options_validation()
    {
        // Un plafond ou un délai nul couperait toutes les lectures INPI : refusé dès la résolution des options
        // (ValidateOnStart le fait au démarrage de l'API).
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Inpi:MaxDocumentBytes"] = "0" })
            .Build();
        ServiceProvider services = new ServiceCollection().AddInpiInfrastructure(configuration).BuildServiceProvider();

        Action resolve = () => _ = services.GetRequiredService<IOptions<InpiOptions>>().Value;

        resolve.Should().Throw<OptionsValidationException>().WithMessage("*MaxDocumentBytes*");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("86401")]
    public void A_document_transfer_duration_outside_one_second_to_a_day_is_refused_by_the_options_validation(
        string seconds)
    {
        // Nulle, elle couperait tout téléchargement ; démesurée, elle ne bornerait plus rien (et au-delà de 49 jours,
        // le minuteur du transfert lèverait une exception à chaque téléchargement).
        Action resolve = () => _ = ResolveOptions(new() { ["Inpi:MaxDocumentTransferSeconds"] = seconds });

        resolve.Should().Throw<OptionsValidationException>().WithMessage("*MaxDocumentTransferSeconds*");
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("86400", 86_400)]
    public void A_document_transfer_duration_of_one_second_to_a_day_is_accepted(string seconds, int expected)
    {
        ResolveOptions(new() { ["Inpi:MaxDocumentTransferSeconds"] = seconds }).MaxDocumentTransfer
            .Should().Be(TimeSpan.FromSeconds(expected));
    }

    [Fact]
    public void The_document_transfer_duration_defaults_to_thirty_minutes()
    {
        ResolveOptions([]).MaxDocumentTransfer.Should().Be(TimeSpan.FromMinutes(30));
    }

    private static InpiOptions ResolveOptions(Dictionary<string, string?> settings)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        using ServiceProvider services =
            new ServiceCollection().AddInpiInfrastructure(configuration).BuildServiceProvider();
        return services.GetRequiredService<IOptions<InpiOptions>>().Value;
    }

    private ServiceProvider BuildServices(int timeoutSeconds)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Inpi:RneBaseUrl"] = _server.Url! + "/",
                ["Inpi:PiBaseUrl"] = _server.Url! + "/",
                // Budget : tentative N s, total 4N s, échantillonnage du circuit 2N s — garde les tests rapides.
                ["Inpi:TimeoutSeconds"] = timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            .Build();

        return new ServiceCollection()
            .AddInpiInfrastructure(configuration)
            .BuildServiceProvider();
    }

    private static Siren ParseSiren(string value) => Atlas.Domain.Companies.Siren.Create(value).Value!;

    private void StubLogin() =>
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(JsonResponse(200, """{"token":"test-rne-token"}"""));

    private int FicheCallCount() =>
        _server.LogEntries.Count(entry => entry.RequestMessage?.Path == $"/companies/{Siren}");

    private static IResponseBuilder JsonResponse(int statusCode, string body) =>
        Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", "application/json")
            .WithBody(body);
}
