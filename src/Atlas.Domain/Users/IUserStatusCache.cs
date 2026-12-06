namespace Atlas.Domain.Users;

/// <summary>
/// Cache court de l'état des comptes (<see cref="UserStatus"/>), consulté à chaque requête authentifiée pour
/// valider la session portée par l'access token sans relire la base à chaque appel. Un compte inexistant
/// (supprimé, RGPD art. 17) est retenu comme tel (<c>null</c>).
/// </summary>
/// <remarks>
/// Tout changement d'état d'un compte (suppression, suspension, réactivation) appelle <see cref="InvalidateAsync"/>
/// <b>après</b> sa persistance ; à défaut, il ne prend effet qu'à l'expiration de l'entrée. Selon l'adapter,
/// l'invalidation peut ne valoir que pour l'instance courante : en multi-instance, un état peut alors rester
/// périmé ailleurs au plus la durée de rétention (<c>Auth:UserStatusCacheDuration</c>) — cf.
/// <c>docs/17-audit-securite-perf.md</c> §10.
/// </remarks>
public interface IUserStatusCache
{
    /// <summary>
    /// Renvoie l'état retenu pour <paramref name="userId"/>, ou le charge via <paramref name="load"/> puis le retient.
    /// Contrat pour tout adapter : un état chargé <em>avant</em> une invalidation concurrente n'est pas retenu après
    /// elle — sinon une suppression validée pendant une lecture à cache froid laisserait l'état « actif » en place
    /// jusqu'à l'expiration de l'entrée.
    /// </summary>
    Task<UserStatus?> GetOrLoadAsync(
        UserId userId,
        Func<CancellationToken, Task<UserStatus?>> load,
        CancellationToken ct = default);

    /// <summary>Oublie l'état retenu pour <paramref name="userId"/> : la prochaine lecture repart de la base.</summary>
    Task InvalidateAsync(UserId userId, CancellationToken ct = default);
}
