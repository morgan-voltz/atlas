using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Users.TwoFactor;

/// <summary>
/// Point unique de vérification d'un code TOTP — activation, défi de connexion et désactivation du 2FA : correspondance
/// cryptographique avec le secret (RFC 6238, fenêtre ±1 pas), puis consommation du pas de temps du code. Un code n'est
/// accepté qu'une fois (RFC 6238 §5.2) : un pas égal ou antérieur au dernier pas accepté pour le compte est refusé,
/// y compris entre requêtes simultanées (cf. <see cref="IUserRepository.TryAcceptTwoFactorStepAsync"/>). Les codes de
/// secours ont leur propre point unique, <see cref="RecoveryCodeVerifier"/>, à usage unique selon le même principe
/// (compare-and-set en base, docs/17 §15).
/// </summary>
internal sealed class TotpCodeVerifier(
    ITotpProvider totpProvider,
    IUserRepository userRepository,
    ILogger<TotpCodeVerifier> logger)
{
    public async Task<bool> VerifyAsync(UserId userId, string secret, string code, CancellationToken ct)
    {
        if (!totpProvider.TryVerifyCode(secret, code, out long timeStep))
        {
            return false;
        }

        if (await userRepository.TryAcceptTwoFactorStepAsync(userId, timeStep, ct))
        {
            return true;
        }

        // Code exact mais pas non consommable : un pas égal ou ultérieur a déjà été accepté — rejeu (copie interceptée,
        // double soumission) ou requête concurrente admise la première —, ou le compte a disparu depuis sa lecture par
        // le handler (suppression concurrente). Même refus qu'un code faux pour le client ; tracé pour la détection,
        // jamais le code.
        logger.LogWarning(
            "Code TOTP refusé (utilisateur {UserId}) : pas {TimeStep} déjà consommé ou dépassé "
            + "(rejeu, requête concurrente), ou compte introuvable.",
            userId.Value,
            timeStep);
        return false;
    }
}
