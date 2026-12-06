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

    /// <summary>Supprime l'utilisateur et, par cascade, toutes ses données liées (droit à l'effacement RGPD).</summary>
    Task DeleteAsync(UserId id, CancellationToken ct = default);
}
