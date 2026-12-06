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
/// L'invalidation vaut dès la requête suivante, y compris face à un chargement concurrent : un état lu en base
/// avant l'invalidation n'est pas retenu (cf. <see cref="_invalidations"/>). Seule une requête déjà validée avant la
/// suppression peut encore se terminer (ses écritures sont rattrapées en 401 par le filet
/// <c>RevokedSessionMiddleware</c>). En revanche, l'invalidation ne vaut que pour l'instance courante : tant que
/// l'API tourne en instance unique (préprod, ADR-019), une suppression de compte est prise en compte
/// immédiatement ; en multi-instance, un état « actif » peut survivre ailleurs au plus la durée de rétention. Un
/// adapter partagé (Redis, ou invalidation pub/sub) lèvera cette limite — cf. <c>docs/17-audit-securite-perf.md</c>
/// §10.
/// </remarks>
internal sealed class InMemoryUserStatusCache(IMemoryCache cache, AuthSettings settings) : IUserStatusCache
{
    /// <summary>
    /// Nombre d'invalidations prononcées, tous comptes confondus. Un chargement le relève <em>avant</em> de lire la
    /// base : s'il a changé entre-temps, l'état lu peut précéder le changement qui a motivé l'invalidation
    /// (suppression validée pendant la lecture) et n'est pas retenu. Un compteur global plutôt que par compte :
    /// aucune structure à purger, et les invalidations (suppression, suspension) étant rares, un chevauchement ne
    /// coûte qu'une relecture de plus.
    /// </summary>
    private long _invalidations;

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

        long invalidationsBeforeLoad = Interlocked.Read(ref _invalidations);
        UserStatus? status = await load(ct);

        if (Interlocked.Read(ref _invalidations) == invalidationsBeforeLoad)
        {
            cache.Set(key, new RetainedStatus(status), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = duration,
                // Sans effet tant que l'IMemoryCache partagé n'a pas de SizeLimit ; requis s'il en reçoit un.
                Size = 1,
            });

            // Une invalidation a pu se glisser entre le contrôle et le Set, son retrait passant avant ce dernier :
            // l'entrée tout juste posée est alors retirée (au pire, une relecture de plus).
            if (Interlocked.Read(ref _invalidations) != invalidationsBeforeLoad)
            {
                cache.Remove(key);
            }
        }

        return status;
    }

    public Task InvalidateAsync(UserId userId, CancellationToken ct = default)
    {
        // Compteur d'abord, retrait ensuite : un chargement en vol voit le compteur changer (et ne retient rien), ou
        // a déjà posé son entrée, que ce retrait efface.
        Interlocked.Increment(ref _invalidations);
        cache.Remove(new UserStatusKey(userId));
        return Task.CompletedTask;
    }

    // Clé typée : aucune collision possible avec les clés des autres caches qui partagent l'IMemoryCache (INPI).
    private sealed record UserStatusKey(UserId UserId);

    // Enveloppe : distingue un compte absent retenu (Status = null) d'une entrée absente du cache.
    private sealed record RetainedStatus(UserStatus? Status);
}
