using System.Diagnostics.CodeAnalysis;
using Atlas.Domain.Inpi;
using Microsoft.Extensions.Caching.Memory;

namespace Atlas.Infrastructure.Inpi.Authentication;

/// <summary>
/// Cache mémoire des jetons RNE par compte INPI (clé <c>inpi:token:{username}</c>), conservés jusqu'à une minute
/// avant leur expiration. Alimenté par <b>chaque</b> authentification réussie de
/// <see cref="InpiAuthenticationProvider"/> — y compris le test de connexion de <c>POST /inpi/connection</c> — et lu
/// par <c>RneCompanyProvider</c> : la première requête RNE qui suit la liaison d'un compte réutilise ce jeton au
/// lieu de refaire un <c>sso/login</c>. L'authentification elle-même ne lit jamais ce cache (un test de connexion
/// vérifie toujours réellement les identifiants). Jetons jamais loggés.
/// </summary>
internal sealed class InpiTokenCache(IMemoryCache cache)
{
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    public bool TryGet(string username, [NotNullWhen(true)] out string? accessToken) =>
        cache.TryGetValue(KeyFor(username), out accessToken) && !string.IsNullOrEmpty(accessToken);

    public void Store(string username, InpiSession session)
    {
        TimeSpan ttl = session.ExpiresAt - DateTimeOffset.UtcNow - ExpiryMargin;
        if (ttl > TimeSpan.Zero)
        {
            cache.Set(KeyFor(username), session.AccessToken, ttl);
        }
    }

    private static string KeyFor(string username) => "inpi:token:" + username;
}
