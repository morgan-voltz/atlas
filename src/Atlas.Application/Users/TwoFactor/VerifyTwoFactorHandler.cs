using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Users.TwoFactor;

internal sealed class VerifyTwoFactorHandler(
    ITwoFactorChallengeService challengeService,
    IUserRepository userRepository,
    TotpCodeVerifier totpCodeVerifier,
    RecoveryCodeVerifier recoveryCodeVerifier,
    ICryptoService cryptoService,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork,
    AuthTokenFactory tokenFactory) : IRequestHandler<VerifyTwoFactorCommand, Result<AuthTokensDto>>
{
    public async Task<Result<AuthTokensDto>> Handle(VerifyTwoFactorCommand request, CancellationToken cancellationToken)
    {
        UserId? challengedUserId = await challengeService.ValidateChallengeAsync(request.ChallengeToken, cancellationToken);
        if (challengedUserId is null)
        {
            return Result<AuthTokensDto>.Fail(UserErrors.InvalidTwoFactorChallenge);
        }

        // Le défi (valable quelques minutes) ne vaut plus si, depuis l'étape mot de passe, le compte a été supprimé,
        // n'est plus actif (suspendu : même règle que la validation des sessions) ou a désactivé son 2FA. Contrôlé
        // avant le code : un compte non actif ne consomme ni pas TOTP ni code de secours, et n'obtient aucun jeton.
        User? user = await userRepository.GetByIdAsync(challengedUserId.Value, cancellationToken);
        if (user is null || !user.Status.AllowsSession() || !user.TwoFactorEnabled || user.TwoFactorSecret is null)
        {
            return Result<AuthTokensDto>.Fail(UserErrors.InvalidTwoFactorChallenge);
        }

        // Un code TOTP déjà accepté (même pas de temps ou antérieur) est refusé : le couple défi + code intercepté ne
        // rouvre pas de session, et de deux vérifications simultanées du même code, une seule aboutit. Repli sur un
        // code de secours, consommé de la même façon (compare-and-set en base) : accepté une seule fois, y compris
        // quand plusieurs requêtes le présentent en même temps.
        string secret = cryptoService.Decrypt(user.TwoFactorSecret);
        bool verified = await totpCodeVerifier.VerifyAsync(user.Id, secret, request.Code, cancellationToken)
                        || await recoveryCodeVerifier.VerifyAsync(user.Id, request.Code, cancellationToken);

        if (!verified)
        {
            return Result<AuthTokensDto>.Fail(UserErrors.InvalidTwoFactorCode);
        }

        AuthTokensDto tokens = await tokenFactory.IssueAsync(user, clock.UtcNow, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result<AuthTokensDto>.Ok(tokens);
    }
}
