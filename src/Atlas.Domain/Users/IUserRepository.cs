namespace Atlas.Domain.Users;

public interface IUserRepository
{
    Task<User?> GetByIdAsync(UserId id, CancellationToken ct = default);

    Task<User?> GetByEmailAsync(EmailAddress email, CancellationToken ct = default);

    /// <summary>
    /// Lit le seul état du compte (<c>null</c> si le compte n'existe pas ou plus), sans matérialiser ni suivre
    /// l'entité : appelé pour valider la session des requêtes authentifiées, il ne doit charger ni le hash du
    /// mot de passe ni le secret TOTP.
    /// </summary>
    Task<UserStatus?> GetStatusAsync(UserId id, CancellationToken ct = default);

    Task<bool> ExistsByEmailAsync(EmailAddress email, CancellationToken ct = default);

    Task AddAsync(User user, CancellationToken ct = default);

    void Update(User user);

    /// <summary>
    /// Supprime l'utilisateur et, par cascade, toutes ses données liées (droit à l'effacement RGPD). Dans la même
    /// transaction, maintient les compteurs dénormalisés que la cascade ne couvre pas : le <c>LikesCount</c> des packs
    /// de veille aimés par l'utilisateur est décrémenté (F-049).
    /// </summary>
    Task DeleteAsync(UserId id, CancellationToken ct = default);
}
