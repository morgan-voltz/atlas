using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Users.TwoFactor;

/// <summary>
/// Point unique d'acceptation d'un code de secours 2FA — aujourd'hui le seul repli du défi de connexion
/// (<c>/auth/2fa/verify</c>) ; l'activation et la désactivation n'acceptent qu'un code TOTP. Le code est consommé par
/// compare-and-set atomique en base (<see cref="ITwoFactorRecoveryCodeRepository.TryConsumeAsync"/>) : il n'est accepté
/// qu'une fois, y compris entre requêtes simultanées et entre instances. Un code déjà consommé reçoit la réponse d'un
/// code faux (<c>false</c>) et laisse une trace <c>Warning</c>, jamais le code ni son hash (docs/17 §15). Seul
/// appelant de la consommation : règle verrouillée par les tests d'architecture.
/// </summary>
internal sealed class RecoveryCodeVerifier(
    ITwoFactorRecoveryCodeRepository recoveryCodeRepository,
    ITokenGenerator tokenGenerator,
    IDateTimeProvider clock,
    ILogger<RecoveryCodeVerifier> logger)
{
    /// <summary>
    /// <c>true</c> si <paramref name="code"/> est un code de secours inutilisé du compte : il est alors consommé, en base,
    /// avant le retour (hors unité de travail : si l'opération qui suit échoue, le code reste consommé).
    /// </summary>
    public async Task<bool> VerifyAsync(UserId userId, string code, CancellationToken ct)
    {
        string codeHash = tokenGenerator.Hash(code);
        if (await recoveryCodeRepository.TryConsumeAsync(userId, codeHash, clock.UtcNow, ct))
        {
            return true;
        }

        // Rien de consommé : code faux (rien à tracer, comme un code TOTP faux), ou code exact déjà consommé — rejeu
        // (copie interceptée ou regardée, double soumission) ou requête concurrente admise la première. Même refus
        // pour le client ; le second cas est tracé pour la détection, avec la date de la première consommation (une
        // requête concurrente la précède de quelques millisecondes, un rejeu de bien plus).
        DateTimeOffset? usedAt = await recoveryCodeRepository.GetUsedAtAsync(userId, codeHash, ct);
        if (usedAt is not null)
        {
            logger.LogWarning(
                "Code de secours 2FA refusé (utilisateur {UserId}) : déjà consommé le {UsedAt:O} "
                + "(rejeu ou requête concurrente).",
                userId.Value,
                usedAt.Value);
        }

        return false;
    }
}
