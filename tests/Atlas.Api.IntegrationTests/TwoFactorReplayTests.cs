using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using OtpNet;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Anti-rejeu TOTP de bout en bout (RFC 6238 §5.2) : un code accepté une fois — activation, défi de connexion ou
/// désactivation — ne l'est plus, même avec un défi encore valide, et de vérifications simultanées du même code une
/// seule ouvre une session. Codes calculés sur l'horloge réelle : un code « du pas suivant » (client en avance de
/// 30 s, toléré par la fenêtre) sert de code neuf sans attendre le pas suivant.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TwoFactorReplayTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-totp";

    [Fact]
    public async Task Activation_code_cannot_be_replayed_on_the_login_challenge()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();
        HttpClient anonymous = CreateHttpsClient();
        string challenge = await LoginChallengeAsync(anonymous, account.Email);

        // Rejeu du code qui vient de servir à l'activation (même pas de temps) : refusé…
        await ShouldBeInvalidTwoFactorCodeAsync(await VerifyAsync(anonymous, challenge, account.ActivationCode));

        // …alors qu'un code neuf passe, une seule fois, bien que le défi (5 min) reste valide.
        string freshCode = account.Totp.ComputeTotp(DateTime.UtcNow.AddSeconds(30));
        (await VerifyAsync(anonymous, challenge, freshCode)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldBeInvalidTwoFactorCodeAsync(await VerifyAsync(anonymous, challenge, freshCode));
    }

    [Fact]
    public async Task Concurrent_verifications_of_the_same_code_open_a_single_session()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();
        HttpClient anonymous = CreateHttpsClient();
        string challenge = await LoginChallengeAsync(anonymous, account.Email);
        string code = account.Totp.ComputeTotp(DateTime.UtcNow.AddSeconds(30));

        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => VerifyAsync(anonymous, challenge, code)));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(1);
        foreach (HttpResponseMessage rejected in responses.Where(response => response.StatusCode != HttpStatusCode.OK))
        {
            await ShouldBeInvalidTwoFactorCodeAsync(rejected);
        }
    }

    [Fact]
    public async Task Disabling_two_factor_requires_a_code_not_used_yet()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();

        HttpResponseMessage replay =
            await account.Client.PostAsJsonAsync("/auth/2fa/disable", new { code = account.ActivationCode });
        await ShouldBeInvalidTwoFactorCodeAsync(replay);

        // Toujours actif : la connexion exige encore le second facteur.
        HttpClient anonymous = CreateHttpsClient();
        (await LoginChallengeAsync(anonymous, account.Email)).Should().NotBeNullOrEmpty();

        string freshCode = account.Totp.ComputeTotp(DateTime.UtcNow.AddSeconds(30));
        HttpResponseMessage disable =
            await account.Client.PostAsJsonAsync("/auth/2fa/disable", new { code = freshCode });
        disable.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private async Task<TwoFactorAccount> CreateAccountWithTwoFactorAsync()
    {
        HttpClient client = CreateHttpsClient();
        string email = $"totp-{Guid.NewGuid():N}@example.com";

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

        HttpResponseMessage setup = await client.PostAsync("/auth/2fa/setup", content: null);
        setup.StatusCode.Should().Be(HttpStatusCode.OK);
        string secret = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;

        var totp = new Totp(Base32Encoding.ToBytes(secret));
        string activationCode = totp.ComputeTotp(DateTime.UtcNow);
        (await client.PostAsJsonAsync("/auth/2fa/enable", new { code = activationCode }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        return new TwoFactorAccount(client, email, totp, activationCode);
    }

    private static async Task<string> LoginChallengeAsync(HttpClient client, string email)
    {
        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonElement body = await login.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("twoFactorRequired").GetBoolean().Should().BeTrue();
        return body.GetProperty("challengeToken").GetString()!;
    }

    private static Task<HttpResponseMessage> VerifyAsync(HttpClient client, string challengeToken, string code) =>
        client.PostAsJsonAsync("/auth/2fa/verify", new { challengeToken, code });

    private static async Task ShouldBeInvalidTwoFactorCodeAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("users.invalid_two_factor_code");
    }

    // Client https : le cookie de refresh est Secure, il n'est rejoué que sur https.
    private HttpClient CreateHttpsClient() =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private sealed record TwoFactorAccount(HttpClient Client, string Email, Totp Totp, string ActivationCode);
}
