using Atlas.Application.Common;
using Atlas.Domain.Users;
using Microsoft.Extensions.Caching.Memory;

namespace Atlas.Infrastructure.Cache.InMemory;

/// <summary>
/// Adapter mémoire de <see cref="IUserStatusCache"/>, propre à chaque instance de l'API : retient l'état d'un
/// compte — y compris son absence — pendant <see cref="AuthSettings.UserStatusCacheDuration"/>. Une durée nulle
/// ou négative désactive la rétention (relecture en base à chaque requête : mode strict).
/// </summary>
/// <remarks>
/// L'invalidation ne vaut que pour l'instance courante. Tant que l'API tourne en instance unique (préprod,
/// ADR-019), une suppression de compte est donc prise en compte immédiatement ; en multi-instance, un état
/// « actif » peut survivre ailleurs au plus la durée de rétention (écritures rattrapées en 401 par le filet
/// <c>RevokedSessionMiddleware</c>, lectures servant des données déjà effacées). Un adapter partagé (Redis, ou
/// invalidation pub/sub) lèvera cette limite — cf. <c>docs/17-audit-securite-perf.md</c> §10.
/// </remarks>
internal sealed class InMemoryUserStatusCache(IMemoryCache cache, AuthSettings settings) : IUserStatusCache
{
    public async Task<UserStatus?> GetOrLoadAsync(
        UserId userId,
        Func<CancellationToken, Task<UserStatus?>> load,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(load);

        TimeSpan duration = settings.UserStatusCacheDuration;
        if (duration <= TimeSpan.Zero)
        {
            return await load(ct);
        }

        var key = new UserStatusKey(userId);
        if (cache.TryGetValue(key, out RetainedStatus? retained) && retained is not null)
        {
            return retained.Status;
        }

        UserStatus? status = await load(ct);
        cache.Set(key, new RetainedStatus(status), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = duration,
            // Sans effet tant que l'IMemoryCache partagé n'a pas de SizeLimit ; requis s'il en reçoit un.
            Size = 1,
        });

        return status;
    }

    public Task InvalidateAsync(UserId userId, CancellationToken ct = default)
    {
        cache.Remove(new UserStatusKey(userId));
        return Task.CompletedTask;
    }

    // Clé typée : aucune collision possible avec les clés des autres caches qui partagent l'IMemoryCache (INPI).
    private sealed record UserStatusKey(UserId UserId);

    // Enveloppe : distingue un compte absent retenu (Status = null) d'une entrée absente du cache.
    private sealed record RetainedStatus(UserStatus? Status);
}
