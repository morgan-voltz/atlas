using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using OtpNet;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Codes de secours 2FA à usage unique, de bout en bout (docs/17 §15) : un code de secours ouvre une session une seule
/// fois — rejoué, même avec un défi encore valide, il reçoit exactement la réponse d'un code faux —, de vérifications
/// simultanées du même code une seule aboutit, et seul le défi de connexion en accepte un : la désactivation du 2FA le
/// refuse sans le consommer.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RecoveryCodeSingleUseTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-recovery";
    private const int Contenders = 8;

    [Fact]
    public async Task A_recovery_code_opens_one_session_then_gets_the_response_of_a_wrong_code()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();
        HttpClient anonymous = CreateHttpsClient();
        string challenge = await LoginChallengeAsync(anonymous, account.Email);
        string recoveryCode = account.RecoveryCodes[0];

        (await VerifyAsync(anonymous, challenge, recoveryCode)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Rejoué avec le même défi (valable 5 min), puis avec un défi neuf : réponse identique à celle d'un code de
        // secours jamais émis — rien ne distingue « déjà utilisé » de « faux ».
        ProblemSignature wrong = await RefusalAsync(await VerifyAsync(anonymous, challenge, "AAAAAAAAAAA"));
        (await RefusalAsync(await VerifyAsync(anonymous, challenge, recoveryCode))).Should().Be(wrong);
        string freshChallenge = await LoginChallengeAsync(anonymous, account.Email);
        (await RefusalAsync(await VerifyAsync(anonymous, freshChallenge, recoveryCode))).Should().Be(wrong);

        // Les autres codes de secours restent valables, chacun une fois.
        (await VerifyAsync(anonymous, freshChallenge, account.RecoveryCodes[1])).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RefusalAsync(await VerifyAsync(anonymous, freshChallenge, account.RecoveryCodes[1]))).Should().Be(wrong);
    }

    [Fact]
    public async Task Concurrent_verifications_of_the_same_recovery_code_open_a_single_session()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();
        HttpClient anonymous = CreateHttpsClient();
        string challenge = await LoginChallengeAsync(anonymous, account.Email);
        string recoveryCode = account.RecoveryCodes[0];

        // Pool de connexions chaud, comme en production : sans ce préchauffage, la première requête prend la seule
        // connexion libre et termine avant que les autres aient ouvert la leur — elles ne se recouvrent plus.
        HttpResponseMessage[] warmUp = await Task.WhenAll(
            Enumerable.Range(0, Contenders).Select(_ => VerifyAsync(anonymous, challenge, "AAAAAAAAAAA")));
        ProblemSignature wrong = await RefusalAsync(warmUp[0]);

        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, Contenders).Select(_ => VerifyAsync(anonymous, challenge, recoveryCode)));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(1);
        foreach (HttpResponseMessage rejected in responses.Where(response => response.StatusCode != HttpStatusCode.OK))
        {
            (await RefusalAsync(rejected)).Should().Be(wrong);
        }
    }

    [Fact]
    public async Task Disabling_two_factor_neither_accepts_nor_consumes_a_recovery_code()
    {
        TwoFactorAccount account = await CreateAccountWithTwoFactorAsync();
        string recoveryCode = account.RecoveryCodes[0];

        HttpResponseMessage disable =
            await account.Client.PostAsJsonAsync("/auth/2fa/disable", new { code = recoveryCode });
        (await RefusalAsync(disable)).Code.Should().Be("users.invalid_two_factor_code");

        // Le 2FA reste actif (la connexion exige le second facteur) et le code de secours, intact, ouvre une session.
        HttpClient anonymous = CreateHttpsClient();
        string challenge = await LoginChallengeAsync(anonymous, account.Email);
        (await VerifyAsync(anonymous, challenge, recoveryCode)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<TwoFactorAccount> CreateAccountWithTwoFactorAsync()
    {
        HttpClient client = CreateHttpsClient();
        string email = $"recovery-{Guid.NewGuid():N}@example.com";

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

        string activationCode = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp(DateTime.UtcNow);
        HttpResponseMessage enable = await client.PostAsJsonAsync("/auth/2fa/enable", new { code = activationCode });
        enable.StatusCode.Should().Be(HttpStatusCode.OK);
        string[] recoveryCodes = (await enable.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("recoveryCodes").EnumerateArray().Select(code => code.GetString()!).ToArray();
        recoveryCodes.Should().HaveCountGreaterThanOrEqualTo(2);

        return new TwoFactorAccount(client, email, recoveryCodes);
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

    /// <summary>Ce que le client voit d'un refus : statut et champs du ProblemDetails (hors identifiant de trace).</summary>
    private static async Task<ProblemSignature> RefusalAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var signature = new ProblemSignature(
            response.StatusCode,
            Field(body, "type"),
            Field(body, "title"),
            Field(body, "detail"),
            Field(body, "code"));
        signature.Code.Should().Be("users.invalid_two_factor_code");
        return signature;
    }

    private static string? Field(JsonElement body, string name) =>
        body.TryGetProperty(name, out JsonElement value) ? value.GetString() : null;

    // Client https : le cookie de refresh est Secure, il n'est rejoué que sur https.
    private HttpClient CreateHttpsClient() =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private sealed record TwoFactorAccount(HttpClient Client, string Email, string[] RecoveryCodes);

    private sealed record ProblemSignature(HttpStatusCode Status, string? Type, string? Title, string? Detail, string? Code);
}
