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
    /// Anti-rejeu TOTP (RFC 6238 §5.2) : enregistre <paramref name="timeStep"/> comme dernier pas de temps TOTP accepté
    /// pour le compte, à la seule condition qu'il soit strictement postérieur au précédent. Compare-and-set atomique en
    /// base, exécuté aussitôt (hors unité de travail) : entre requêtes simultanées, y compris sur plusieurs instances,
    /// une seule consomme un pas donné. Renvoie <c>false</c> — le code doit alors être refusé — si ce pas ou un pas
    /// ultérieur a déjà été accepté (rejeu, ou requête concurrente admise la première) ou si le compte n'existe plus.
    /// </summary>
    Task<bool> TryAcceptTwoFactorStepAsync(UserId id, long timeStep, CancellationToken ct = default);

    /// <summary>Supprime l'utilisateur et, par cascade, toutes ses données liées (droit à l'effacement RGPD).</summary>
    Task DeleteAsync(UserId id, CancellationToken ct = default);
}
