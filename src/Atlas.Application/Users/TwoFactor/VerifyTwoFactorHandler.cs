using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Users.TwoFactor;

internal sealed class VerifyTwoFactorHandler(
    ITwoFactorChallengeService challengeService,
    IUserRepository userRepository,
    ITwoFactorRecoveryCodeRepository recoveryCodeRepository,
    TotpCodeVerifier totpCodeVerifier,
    ICryptoService cryptoService,
    ITokenGenerator tokenGenerator,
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

        DateTimeOffset now = clock.UtcNow;

        // Un code TOTP déjà accepté (même pas de temps ou antérieur) est refusé : le couple défi + code intercepté ne
        // rouvre pas de session, et de deux vérifications simultanées du même code, une seule aboutit.
        string secret = cryptoService.Decrypt(user.TwoFactorSecret);
        bool verified = await totpCodeVerifier.VerifyAsync(user.Id, secret, request.Code, cancellationToken);

        if (!verified)
        {
            // Repli sur un code de secours à usage unique.
            string codeHash = tokenGenerator.Hash(request.Code);
            TwoFactorRecoveryCode? recoveryCode =
                await recoveryCodeRepository.GetActiveByHashAsync(user.Id, codeHash, cancellationToken);

            if (recoveryCode is not null)
            {
                recoveryCode.MarkUsed(now);
                recoveryCodeRepository.Update(recoveryCode);
                verified = true;
            }
        }

        if (!verified)
        {
            return Result<AuthTokensDto>.Fail(UserErrors.InvalidTwoFactorCode);
        }

        AuthTokensDto tokens = await tokenFactory.IssueAsync(user, now, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result<AuthTokensDto>.Ok(tokens);
    }
}
