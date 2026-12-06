namespace Atlas.Domain.Users;

/// <summary>
/// Règles métier portées par <see cref="UserStatus"/>.
/// </summary>
public static class UserStatusExtensions
{
    /// <summary>
    /// Indique si un compte dans cet état peut encore utiliser une <c>Session</c> déjà ouverte (access token
    /// en cours de validité, refresh token). Seul un compte <see cref="UserStatus.Active"/> le peut : un compte
    /// suspendu (ou dont l'email n'est pas vérifié) ne l'est plus, et un compte supprimé n'a plus d'état du tout.
    /// </summary>
    /// <remarks>
    /// Le verrouillage temporaire (<see cref="User.LockoutEndsAt"/>) n'entre volontairement pas en compte : il ne
    /// protège que la <em>saisie du mot de passe</em> contre la force brute. S'il révoquait aussi les sessions,
    /// n'importe qui connaissant l'email d'un utilisateur pourrait le déconnecter de tous ses appareils en
    /// échouant cinq connexions (déni de service). Cf. <c>docs/04-securite-rgpd.md</c> §5.4.3.
    /// </remarks>
    public static bool AllowsSession(this UserStatus status) => status == UserStatus.Active;
}
