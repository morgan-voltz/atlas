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

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Valide les adapters INPI (auth RNE + lecture entreprise) contre un serveur HTTP simulé (WireMock).
/// ⚠️ Les payloads reproduisent la structure RNE *supposée* : ces tests valident le pipeline HTTP
/// (auth, cache de token, retry 401) et le parsing/mapping ; la conformité au schéma RNE réel reste
/// à confirmer avec un compte INPI.
/// </summary>
public sealed class RneAdaptersIntegrationTests : IDisposable
{
    private static readonly InpiAccessCredentials Credentials = new("user@inpi.fr", "secret");
    private const string Siren = "552032534";

    private const string CompanyJson = """
    {
      "siren": "552032534",
      "formality": {
        "content": {
          "personneMorale": {
            "identite": {
              "denomination": "RENAULT",
              "formeJuridique": "5710",
              "dateImmatriculation": "1990-01-15"
            },
            "entreprise": {
              "activitePrincipale": { "codeNAF": "2910Z" },
              "adresseEntreprise": {
                "numVoie": "122", "typeVoie": "AV", "voie": "du General Leclerc",
                "codePostal": "92100", "commune": "Boulogne-Billancourt", "pays": "France"
              }
            },
            "composition": {
              "pouvoirs": [
                { "individu": { "descriptionPersonne": { "nom": "Dupont" } }, "roleEntreprise": "Président" }
              ]
            },
            "indicateurDiffusionINSEE": "O"
          }
        }
      }
    }
    """;

    private const string SearchJson = """
    [
      { "siren": "552032534", "formality": { "content": { "personneMorale": {
          "identite": { "denomination": "RENAULT" },
          "entreprise": { "activitePrincipale": { "codeNAF": "2910Z" }, "adresseEntreprise": { "commune": "Boulogne-Billancourt" } } } } } },
      { "siren": "775665011", "formality": { "content": { "personneMorale": {
          "identite": { "denomination": "RENAULT TRUCKS" },
          "entreprise": { "adresseEntreprise": { "commune": "Saint-Priest" } } } } } }
    ]
    """;

    // Fiche minimale dont la dénomination, lue par le mapper, est remplacée par une chaîne non décodable
    // (cf. UndecodableInpiBodies).
    private const string SheetTemplate =
        """{"siren":"552032534","formality":{"content":{"personneMorale":{"identite":{"denomination":"%VALEUR%"}}}}}""";

    private readonly WireMockServer _server = WireMockServer.Start();

    // Un cache de jetons par test (xUnit instancie la classe pour chaque test), partagé comme en DI.
    private readonly InpiTokenCache _tokenCache = new(new MemoryCache(new MemoryCacheOptions()));

    private readonly CapturingLogger<InpiAuthenticationProvider> _authLog = new();
    private readonly CapturingLogger<RneCompanyProvider> _rneLog = new();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task Authenticate_with_valid_credentials_returns_session()
    {
        StubLogin();

        Result<InpiSession> result = await CreateAuthProvider().AuthenticateAsync("u", "p", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.AccessToken.Should().Be("test-rne-token");
        _authLog.Warnings.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(UnreadableInpiBodies.All), MemberType = typeof(UnreadableInpiBodies))]
    public async Task Authenticate_returns_unavailable_when_the_sso_login_body_is_unreadable(
        string contentType,
        string body)
    {
        // Sans capture, l'exception du parsing remontait de POST /inpi/connection en HTTP 500 (et de chaque appel
        // RNE à authentifier) au lieu du 502 inpi.unavailable documenté.
        StubLogin(body: body, contentType: contentType);

        Result<InpiSession> result = await CreateAuthProvider()
            .AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        _tokenCache.TryGet(Credentials.Username, out _).Should().BeFalse();
        _authLog.Warnings.Should().ContainSingle()
            .Which.Properties["Operation"].Should().Be("POST sso/login");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"token":""}""")]
    public async Task Authenticate_returns_unavailable_and_logs_when_the_sso_login_response_has_no_token(string body)
    {
        StubLogin(body: body);

        Result<InpiSession> result = await CreateAuthProvider()
            .AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        _authLog.Warnings.Should().ContainSingle()
            .Which.Message.Should().Contain("POST sso/login").And.Contain("hors contrat");
    }

    [Fact]
    public async Task An_unreadable_sso_login_body_is_logged_without_the_token_nor_the_credentials()
    {
        // Réponse coupée en plein jeton : le log doit suffire au diagnostic (opération, statut, type et taille du
        // contenu, position de l'erreur) sans jamais reprendre le corps ni les identifiants envoyés à l'INPI.
        const string tokenFragment = "eyJhbGciOiJSUzI1NiJ9.fragment-de-jeton-confidentiel";
        StubLogin(body: $$"""{"token":"{{tokenFragment}}""");

        await CreateAuthProvider()
            .AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        CapturedLogEntry warning = _authLog.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("POST sso/login");
        warning.Properties["StatusCode"].Should().Be(200);
        warning.Properties["MediaType"].Should().Be("application/json");
        warning.Properties["JsonPath"].Should().Be("$.token");
        warning.Exception.Should().BeNull("le message d'une JsonException peut citer un extrait du corps");
        warning.AllText.Should().NotContain("fragment-de-jeton")
            .And.NotContain("eyJ")
            .And.NotContain(Credentials.Username)
            .And.NotContain(Credentials.Password);
    }

    [Theory]
    [MemberData(nameof(UndecodableInpiBodies.Variants), MemberType = typeof(UndecodableInpiBodies))]
    public async Task Authenticate_returns_unavailable_when_the_sso_login_token_is_undecodable(string variant)
    {
        // DTO typé : le désérialiseur signale lui-même la chaîne non décodable (JsonException) — même issue que le RNE.
        StubUndecodable(Request.Create().WithPath("/sso/login").UsingPost(), variant, """{"token":"%VALEUR%"}""");

        Result<InpiSession> result = await CreateAuthProvider()
            .AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        _tokenCache.TryGet(Credentials.Username, out _).Should().BeFalse();
        AssertSingleWarningWithoutContent(_authLog, "POST sso/login")
            .AllText.Should().NotContain(Credentials.Username).And.NotContain(Credentials.Password);
    }

    [Fact]
    public async Task Authenticate_with_unauthorized_returns_invalid_credentials()
    {
        StubLogin(statusCode: 401);

        Result<InpiSession> result = await CreateAuthProvider().AuthenticateAsync("u", "p", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.invalid_credentials");
    }

    [Fact]
    public async Task Authenticate_with_forbidden_returns_api_access_not_allowed()
    {
        StubLogin(statusCode: 403);

        Result<InpiSession> result = await CreateAuthProvider().AuthenticateAsync("u", "p", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.api_access_not_allowed");
    }

    [Fact]
    public async Task Authenticate_with_server_error_returns_unavailable()
    {
        StubLogin(statusCode: 500);

        Result<InpiSession> result = await CreateAuthProvider().AuthenticateAsync("u", "p", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("circuit-ouvert")]
    [InlineData("circuit-isolé")]
    [InlineData("limiteur")]
    public async Task Authenticate_returns_unavailable_when_the_resilience_pipeline_rejects_the_call(string rejection)
    {
        // Sans conversion, le rejet Polly remontait de POST /inpi/connection (HTTP 500) et de chaque appel RNE
        // à authentifier (job F-014 entier en échec).
        var httpClient = new HttpClient(new ResilienceRejections.RejectingHandler(ResilienceRejections.Create(rejection)))
        {
            BaseAddress = new Uri(_server.Url! + "/"),
        };
        var authProvider = new InpiAuthenticationProvider(
            httpClient, Options.Create(new InpiOptions()), _tokenCache, _authLog);

        Result<InpiSession> result = await authProvider.AuthenticateAsync("u", "p", CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        _tokenCache.TryGet("u", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetBySiren_maps_the_company_sheet()
    {
        StubLogin();
        StubFiche(Siren, 200, CompanyJson);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        UniteLegale company = result.Value!;
        company.Denomination.Should().Be("RENAULT");
        company.FormeJuridique.Should().Be("5710");
        company.ActivitePrincipale!.Value.Code.Should().Be("2910Z");
        company.Adresse!.City.Should().Be("Boulogne-Billancourt");
        company.Adresse!.Line.Should().Be("122 AV du General Leclerc");
        company.DateCreation.Should().Be(new DateOnly(1990, 1, 15));
        company.StatutDiffusion.Should().Be(StatutDiffusion.Diffusible);
        company.TypePersonne.Should().Be(TypePersonne.Morale);
        company.Dirigeants.Should().ContainSingle(dirigeant => dirigeant.Nom == "Dupont");
        _rneLog.Warnings.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(UnreadableInpiBodies.All), MemberType = typeof(UnreadableInpiBodies))]
    public async Task GetBySiren_returns_unavailable_when_the_inpi_body_is_unreadable(string contentType, string body)
    {
        // Avant correctif, ReadFromJsonAsync levait (JsonException…) : l'API répondait 500 au lieu de 502, et le job
        // de rafraîchissement des favoris s'arrêtait pour tous les utilisateurs.
        StubLogin();
        StubFiche(Siren, 200, body, contentType);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        _rneLog.Warnings.Should().ContainSingle()
            .Which.Properties["Operation"].Should().Be("GET companies/{siren}");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"RENAULT\"")]
    public async Task GetBySiren_returns_unavailable_and_logs_when_the_body_is_not_an_object(string body)
    {
        StubLogin();
        StubFiche(Siren, 200, body);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        _rneLog.Warnings.Should().ContainSingle()
            .Which.Message.Should().Contain("GET companies/{siren}").And.Contain("hors contrat");
    }

    [Fact]
    public async Task An_unreadable_company_sheet_is_logged_without_its_content_nor_the_siren()
    {
        // Les dirigeants sont des données personnelles (RGPD) : jamais repris dans les logs, même d'un corps tronqué.
        // L'opération journalisée est la route RNE, sans le SIREN demandé.
        const string truncatedSheet = """
            {"siren":"552032534","formality":{"content":{"personneMorale":{"composition":{"pouvoirs":[
              {"individu":{"descriptionPersonne":{"nom":"Dupont
            """;
        StubLogin();
        StubFiche(Siren, 200, truncatedSheet);

        await CreateCompanyProvider().GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        CapturedLogEntry warning = _rneLog.Warnings.Should().ContainSingle().Subject;
        warning.Exception.Should().BeNull();
        warning.AllText.Should().NotContain("Dupont").And.NotContain(Siren);
    }

    [Theory]
    [MemberData(nameof(UndecodableInpiBodies.Variants), MemberType = typeof(UndecodableInpiBodies))]
    public async Task GetBySiren_returns_unavailable_when_a_string_of_the_sheet_is_undecodable(string variant)
    {
        // Un JsonElement ne décode ses chaînes qu'au mapping : avant correctif, GetString levait une
        // InvalidOperationException hors de toute capture (500, job de rafraîchissement des favoris interrompu).
        StubLogin();
        StubUndecodable(Request.Create().WithPath($"/companies/{Siren}").UsingGet(), variant, SheetTemplate);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        AssertSingleWarningWithoutContent(_rneLog, "GET companies/{siren}")
            .Message.Should().Contain("non décodable");
    }

    [Fact]
    public async Task GetBySiren_returns_unavailable_when_a_property_name_of_the_sheet_is_undecodable()
    {
        // Un nom échappé n'est décodé que lorsque TryGetProperty le compare à « denomination » : l'échec survient
        // hors de GetString, d'où une capture autour de tout le mapping.
        StubLogin();
        const string sheet = """
            {"siren":"552032534","formality":{"content":{"personneMorale":{"identite":{"denominatio\ud800":"X"}}}}}
            """;
        StubFiche(Siren, 200, sheet);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        AssertSingleWarningWithoutContent(_rneLog, "GET companies/{siren}");
    }

    [Fact]
    public async Task GetBySiren_returns_not_found_on_404()
    {
        StubLogin();
        StubFiche(Siren, 404, body: string.Empty);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.not_found");
    }

    [Fact]
    public async Task GetBySiren_caches_the_token_across_calls()
    {
        StubLogin();
        StubFiche(Siren, 200, CompanyJson);
        RneCompanyProvider provider = CreateCompanyProvider();

        await provider.GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);
        await provider.GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        LoginCallCount().Should().Be(1);
    }

    [Fact]
    public async Task GetBySiren_re_authenticates_once_on_401()
    {
        StubLogin();
        StubFiche(Siren, 401, body: string.Empty);

        Result<UniteLegale> result = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        LoginCallCount().Should().Be(2);
    }

    [Fact]
    public async Task Connection_test_primes_the_token_cache_for_the_next_rne_call()
    {
        // POST /inpi/connection authentifie le compte (ConnectInpiAccountHandler) : le jeton obtenu doit
        // servir à la requête RNE suivante, sans second sso/login.
        StubLogin();
        StubFiche(Siren, 200, CompanyJson);

        Result<InpiSession> connection = await CreateAuthProvider()
            .AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);
        Result<UniteLegale> company = await CreateCompanyProvider()
            .GetBySirenAsync(ParseSiren(Siren), Credentials, CancellationToken.None);

        connection.IsSuccess.Should().BeTrue();
        company.IsSuccess.Should().BeTrue();
        LoginCallCount().Should().Be(1);
    }

    [Fact]
    public async Task Authentication_always_hits_the_inpi_even_when_a_token_is_cached()
    {
        // Le test de connexion doit vérifier réellement les identifiants : jamais servi depuis le cache.
        StubLogin();
        InpiAuthenticationProvider authProvider = CreateAuthProvider();

        await authProvider.AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);
        await authProvider.AuthenticateAsync(Credentials.Username, Credentials.Password, CancellationToken.None);

        LoginCallCount().Should().Be(2);
    }

    [Fact]
    public async Task Failed_authentication_does_not_cache_any_token()
    {
        StubLogin(statusCode: 401);

        await CreateAuthProvider().AuthenticateAsync(Credentials.Username, "wrong", CancellationToken.None);

        _tokenCache.TryGet(Credentials.Username, out _).Should().BeFalse();
    }

    [Fact]
    public async Task SearchByName_maps_the_result_page()
    {
        StubLogin();
        _server
            .Given(Request.Create().WithPath("/companies").UsingGet())
            .RespondWith(JsonResponse(200, SearchJson));

        Result<PagedResult<CompanySummary>> result = await CreateCompanyProvider()
            .SearchByNameAsync(new CompanySearchQuery("renault", 1, 20), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Should().HaveCount(2);
        result.Value!.Items[0].Siren.Value.Should().Be("552032534");
        result.Value!.Items[0].Ville.Should().Be("Boulogne-Billancourt");
        result.Value!.Items[1].Denomination.Should().Be("RENAULT TRUCKS");
    }

    [Theory]
    [MemberData(nameof(UnreadableInpiBodies.All), MemberType = typeof(UnreadableInpiBodies))]
    public async Task SearchByName_returns_unavailable_when_the_inpi_body_is_unreadable(string contentType, string body)
    {
        // Une page vide (« 0 résultat ») serait trompeuse et l'exception donnait un 500 : c'est une indisponibilité.
        StubLogin();
        _server
            .Given(Request.Create().WithPath("/companies").UsingGet())
            .RespondWith(JsonResponse(200, body, contentType));

        Result<PagedResult<CompanySummary>> result = await CreateCompanyProvider()
            .SearchByNameAsync(new CompanySearchQuery("renault", 1, 20), Credentials, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _rneLog.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET companies?companyName={terme}");
        warning.AllText.Should().NotContain("renault", "le terme recherché peut être le nom d'une personne");
    }

    [Theory]
    [MemberData(nameof(UndecodableInpiBodies.Variants), MemberType = typeof(UndecodableInpiBodies))]
    public async Task SearchByName_returns_unavailable_when_a_string_of_a_result_is_undecodable(string variant)
    {
        // Toute la page est indisponible, comme pour la recherche PI (DTO typé), plutôt qu'un résultat écarté.
        StubLogin();
        StubUndecodable(Request.Create().WithPath("/companies").UsingGet(), variant, $"[{SheetTemplate}]");

        Result<PagedResult<CompanySummary>> result = await CreateCompanyProvider()
            .SearchByNameAsync(new CompanySearchQuery("renault", 1, 20), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        AssertSingleWarningWithoutContent(_rneLog, "GET companies?companyName={terme}")
            .AllText.Should().NotContain("renault");
    }

    /// <summary>Un seul Warning, sur l'opération attendue, sans exception, contenu du corps ni SIREN.</summary>
    private static CapturedLogEntry AssertSingleWarningWithoutContent<T>(CapturingLogger<T> log, string operation)
    {
        CapturedLogEntry warning = log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be(operation);
        warning.Exception.Should().BeNull("le message de l'exception peut citer un extrait du corps");
        warning.AllText.Should().NotContain("Soci").And.NotContain("ACME").And.NotContain(Siren);
        return warning;
    }

    /// <summary>Réponse 200 dont une chaîne n'est pas décodable (cf. <see cref="UndecodableInpiBodies"/>).</summary>
    private void StubUndecodable(IRequestBuilder request, string variant, string jsonTemplate)
    {
        (byte[] body, string contentType) = UndecodableInpiBodies.Build(variant, jsonTemplate);
        _server
            .Given(request)
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", contentType).WithBody(body));
    }

    private static Siren ParseSiren(string value) => Atlas.Domain.Companies.Siren.Create(value).Value!;

    private HttpClient CreateHttpClient() => new() { BaseAddress = new Uri(_server.Url! + "/") };

    private InpiAuthenticationProvider CreateAuthProvider() =>
        new(CreateHttpClient(), Options.Create(new InpiOptions()), _tokenCache, _authLog);

    private RneCompanyProvider CreateCompanyProvider() =>
        new(CreateHttpClient(), CreateAuthProvider(), _tokenCache, Options.Create(new InpiOptions()), _rneLog);

    private void StubLogin(
        int statusCode = 200,
        string body = """{"token":"test-rne-token"}""",
        string contentType = "application/json") =>
        _server
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(JsonResponse(statusCode, body, contentType));

    private void StubFiche(string siren, int statusCode, string body, string contentType = "application/json") =>
        _server
            .Given(Request.Create().WithPath($"/companies/{siren}").UsingGet())
            .RespondWith(JsonResponse(statusCode, body, contentType));

    private static IResponseBuilder JsonResponse(
        int statusCode,
        string body,
        string contentType = "application/json") =>
        Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", contentType)
            .WithBody(body);

    private int LoginCallCount() =>
        _server.LogEntries.Count(entry => entry.RequestMessage?.Path == "/sso/login");
}
