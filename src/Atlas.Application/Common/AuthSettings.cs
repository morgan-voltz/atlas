namespace Atlas.Application.Common;

/// <summary>
/// Politique d'authentification (durées de vie des jetons, verrouillage). Bindée depuis la configuration.
/// </summary>
public sealed class AuthSettings
{
    public TimeSpan EmailVerificationTokenLifetime { get; init; } = TimeSpan.FromHours(24);

    public TimeSpan PasswordResetTokenLifetime { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan AccessTokenLifetime { get; init; } = TimeSpan.FromMinutes(15);

    public int MaxFailedLoginAttempts { get; init; } = 5;

    public TimeSpan LockoutDuration { get; init; } = TimeSpan.FromMinutes(15);

    public int RecoveryCodeCount { get; init; } = 10;

    /// <summary>
    /// Durée pendant laquelle l'état d'un compte (actif, suspendu, supprimé) est retenu pour valider la session
    /// des requêtes authentifiées sans relire la base à chaque appel. La suppression du compte l'invalide
    /// aussitôt sur l'instance qui la traite ; entre instances (cache par instance), c'est le délai maximal de
    /// prise en compte d'une révocation. <see cref="TimeSpan.Zero"/> = relecture à chaque requête (mode strict).
    /// </summary>
    public TimeSpan UserStatusCacheDuration { get; init; } = TimeSpan.FromSeconds(30);
}
