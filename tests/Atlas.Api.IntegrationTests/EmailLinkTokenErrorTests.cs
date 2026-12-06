using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Lien d'email invalide ou expiré (vérification d'adresse, réinitialisation du mot de passe) : <b>400</b> et code
/// métier stable, comme le documente <c>docs/11</c> — pas 401, réservé à l'authentification HTTP de la requête et lu
/// par les clients comme une session expirée (refresh puis rejeu, code métier perdu).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class EmailLinkTokenErrorTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-links";

    [Fact]
    public async Task Invalid_email_verification_link_is_a_bad_request_with_its_business_code()
    {
        HttpClient client = factory.CreateClient();
        string email = $"links-{Guid.NewGuid():N}@example.com";
        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;

        HttpResponseMessage response = await client.GetAsync($"/auth/verify-email?userId={userId}&token=not-the-token");

        await ShouldBeBadRequestWithCodeAsync(response, "users.invalid_verification_token");
    }

    [Fact]
    public async Task Invalid_password_reset_link_is_a_bad_request_with_its_business_code()
    {
        HttpClient client = factory.CreateClient();
        string email = $"links-{Guid.NewGuid():N}@example.com";
        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string verificationToken = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={verificationToken}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/auth/forgot-password", new { email }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/auth/reset-password",
            new { userId, token = "not-the-token", newPassword = "another-long-password-123" });

        await ShouldBeBadRequestWithCodeAsync(response, "users.invalid_password_reset_token");
    }

    private static async Task ShouldBeBadRequestWithCodeAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.WwwAuthenticate.Should().BeEmpty();
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetInt32().Should().Be(400);
        body.GetProperty("code").GetString().Should().Be(code);
    }
}
