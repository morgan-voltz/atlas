using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Infrastructure.Inpi.Common;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// docs/17 §17 de bout en bout (API HTTP réelle, INPI PI simulé par WireMock) : <c>GET /trademarks/{n}/image</c> ne sert
/// qu'une image d'un format accepté, sous le type de sa signature ; une page HTML de WAF reçue en 200 donne 502
/// <c>inpi.unavailable</c> (ProblemDetails), jamais un corps <c>text/html</c> servi depuis l'origine de l'API.
/// ⚠️ <c>PiBaseUrl</c> est redirigé vers WireMock : aucun appel ne part vers l'INPI réel.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TrademarkImageEndpointTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-123";

    // Numéros de dépôt propres à ces scénarios (WireMock partagé).
    private const string WafDepositNumber = "4917001";
    private const string PngDepositNumber = "4917002";

    private static readonly byte[] Png =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    [Fact]
    public async Task A_waf_page_received_instead_of_an_image_returns_502_problem_details_not_html()
    {
        await using WebApplicationFactory<Program> api = WithPiOnWireMock();
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubImage(WafDepositNumber, Response.Create().WithStatusCode(200)
            .WithHeader("Content-Type", "text/html; charset=utf-8")
            .WithBody("<html><body>The requested URL was rejected.<script>alert(1)</script></body></html>"));

        HttpResponseMessage response = await client.GetAsync($"/trademarks/{WafDepositNumber}/image");

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        string body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("<script>");
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("inpi.unavailable");
    }

    [Fact]
    public async Task An_accepted_image_is_served_under_the_type_of_its_signature()
    {
        await using WebApplicationFactory<Program> api = WithPiOnWireMock();
        HttpClient client = await CreateClientWithInpiConnectedAsync(api);
        StubImage(PngDepositNumber, Response.Create().WithStatusCode(200)
            .WithHeader("Content-Type", "image/png").WithBody(Png));

        HttpResponseMessage response = await client.GetAsync($"/trademarks/{PngDepositNumber}/image");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(Png);
    }

    /// <summary>API dont le client PI vise WireMock (la factory partagée ne redirige que le RNE).</summary>
    private WebApplicationFactory<Program> WithPiOnWireMock() =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Configure<InpiOptions>(options => options.PiBaseUrl = factory.Inpi.Url + "/")));

    private void StubImage(string depositNumber, IResponseBuilder response)
    {
        // Authentification PI (primer CSRF puis login) : cookies de session simulés.
        factory.Inpi
            .Given(Request.Create().WithPath("/auth/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Set-Cookie", "access_token=pi-token; Path=/; HttpOnly", "XSRF-TOKEN=pi-xsrf; Path=/"));
        factory.Inpi
            .Given(Request.Create().WithPath($"/services/apidiffusion/api/marques/image/{depositNumber}").UsingGet())
            .RespondWith(response);
    }

    /// <summary>Inscription → vérification → connexion → liaison d'un compte INPI (WireMock simule /sso/login).</summary>
    private async Task<HttpClient> CreateClientWithInpiConnectedAsync(WebApplicationFactory<Program> api)
    {
        HttpClient client = api.CreateClient();
        string email = $"f007-{Guid.NewGuid():N}@example.com";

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
        (await client.PostAsJsonAsync("/inpi/connection", new { username = "f007-inpi-user", password = "inpi-pass" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        return client;
    }
}
