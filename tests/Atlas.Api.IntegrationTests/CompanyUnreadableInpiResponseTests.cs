using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Domain.Common;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Audit M10 de bout en bout (API HTTP réelle, INPI simulé par WireMock) : une fiche RNE servie en 200 mais illisible
/// répond 502 <c>inpi.unavailable</c> — chaîne endpoint → handler → <c>ErrorHttpMapping</c> —, jamais 500. Les cas
/// détaillés (corps vide, JSON tronqué, Latin-1, charsets…) sont couverts au niveau de l'adapter.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class CompanyUnreadableInpiResponseTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-123";

    // SIREN distincts des autres scénarios de la collection (WireMock partagé).
    private const string HtmlSheetSiren = "732829320";
    private const string UndecodableSheetSiren = "732829338";

    [Theory]
    [InlineData(HtmlSheetSiren, "text/html; charset=utf-8", "<html><body>Request rejected.</body></html>")]
    [InlineData(
        UndecodableSheetSiren,
        "application/json",
        """{"formality":{"content":{"personneMorale":{"identite":{"denomination":"ACME \ud83d"}}}}}""")]
    public async Task An_unreadable_company_sheet_returns_502_not_500(string siren, string contentType, string body)
    {
        // HTML d'un WAF : JsonException à la lecture. Surrogate isolé : JSON valide, mais GetString levait une
        // InvalidOperationException dans le mapper — 500 avant correctif.
        HttpClient client = await CreateClientWithLinkedInpiAccountAsync();
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{siren}").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", contentType).WithBody(body));

        HttpResponseMessage response = await client.GetAsync($"/companies/{siren}");

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("inpi.unavailable");
    }

    /// <summary>
    /// Inscription → vérification → connexion, puis compte INPI lié directement en base, comme le fait
    /// <c>ConnectInpiAccountHandler</c> après un test <c>/sso/login</c> réussi : ces scénarios ne portent que sur la
    /// lecture de la fiche. Le client RNE s'authentifie ensuite auprès du <c>/sso/login</c> simulé.
    /// </summary>
    private async Task<HttpClient> CreateClientWithLinkedInpiAccountAsync()
    {
        HttpClient client = factory.CreateClient();
        string email = $"m10-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            ICryptoService crypto = scope.ServiceProvider.GetRequiredService<ICryptoService>();
            InpiCredentials credentials = InpiCredentials.Create(
                new UserId(userId),
                crypto.Encrypt($"m10-inpi-{Guid.NewGuid():N}"),
                crypto.Encrypt("inpi-pass"),
                DateTimeOffset.UtcNow);
            await scope.ServiceProvider.GetRequiredService<IInpiCredentialsRepository>().AddAsync(credentials);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        }

        factory.Inpi
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"rne-token"}"""));

        return client;
    }
}
