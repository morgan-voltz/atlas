using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Atlas.Domain.Inpi;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Shared.Result;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Polly;

namespace Atlas.Infrastructure.Inpi.Authentication;

/// <summary>
/// Authentification RNE via <c>POST /sso/login</c>. Les identifiants ne sont JAMAIS loggés.
/// Chaque authentification est réellement jouée (jamais servie depuis le cache) ; un succès alimente
/// <see cref="InpiTokenCache"/>, que le client RNE réutilise (un seul <c>sso/login</c> pour la liaison
/// d'un compte puis ses premières requêtes). Une défaillance de transport, y compris un rejet du pipeline de
/// résilience (délai dépassé, circuit ouvert), donne <see cref="InpiErrors.Unavailable"/>.
/// </summary>
internal sealed class InpiAuthenticationProvider(
    HttpClient httpClient,
    IOptions<InpiOptions> options,
    InpiTokenCache tokenCache)
    : IInpiAuthenticationProvider
{
    public async Task<Result<InpiSession>> AuthenticateAsync(
        string username,
        string password,
        CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.PostAsJsonAsync("sso/login", new LoginRequest(username, password), ct);
        }
        catch (HttpRequestException)
        {
            return Result<InpiSession>.Fail(InpiErrors.Unavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<InpiSession>.Fail(InpiErrors.Unavailable);
        }
        catch (ExecutionRejectedException)
        {
            // Rejet du pipeline de résilience (TimeoutRejectedException, BrokenCircuitException…).
            return Result<InpiSession>.Fail(InpiErrors.Unavailable);
        }

        // 401/400 : identifiants rejetés. 403 : compte authentifié mais non habilité à l'API
        // (INPI renvoie connection_type_not_allowed) — cas distinct, message dédié.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            return Result<InpiSession>.Fail(InpiErrors.InvalidCredentials);
        }

        if (response.StatusCode is HttpStatusCode.Forbidden)
        {
            return Result<InpiSession>.Fail(InpiErrors.ApiAccessNotAllowed);
        }

        if (!response.IsSuccessStatusCode)
        {
            return Result<InpiSession>.Fail(InpiErrors.Unavailable);
        }

        LoginResponse? body = await response.Content.ReadFromJsonAsync<LoginResponse>(ct);
        if (body is null || string.IsNullOrWhiteSpace(body.Token))
        {
            return Result<InpiSession>.Fail(InpiErrors.Unavailable);
        }

        DateTimeOffset expiresAt = ReadExpiry(body.Token, options.Value.TokenLifetimeFallback);
        var session = new InpiSession(body.Token, expiresAt);
        tokenCache.Store(username, session);
        return Result<InpiSession>.Ok(session);
    }

    private static DateTimeOffset ReadExpiry(string jwt, TimeSpan fallback)
    {
        try
        {
            var token = new JsonWebToken(jwt);
            return token.ValidTo == DateTime.MinValue
                ? DateTimeOffset.UtcNow.Add(fallback)
                : new DateTimeOffset(token.ValidTo, TimeSpan.Zero);
        }
        catch (ArgumentException)
        {
            return DateTimeOffset.UtcNow.Add(fallback);
        }
    }

    private sealed record LoginRequest(
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("password")] string Password);

    private sealed record LoginResponse(
        [property: JsonPropertyName("token")] string? Token);
}
