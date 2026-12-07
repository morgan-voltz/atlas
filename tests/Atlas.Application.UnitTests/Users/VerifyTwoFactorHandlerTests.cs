using Atlas.Application.Common;
using Atlas.Application.Users;
using Atlas.Application.Users.TwoFactor;
using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Users;

public class VerifyTwoFactorHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 27, 12, 0, 0, TimeSpan.Zero);
    private const long Step = 59_400_000;

    private readonly ITwoFactorChallengeService _challenge = Substitute.For<ITwoFactorChallengeService>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ITwoFactorRecoveryCodeRepository _recoveryCodes = Substitute.For<ITwoFactorRecoveryCodeRepository>();
    private readonly ITotpProvider _totp = Substitute.For<ITotpProvider>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ITokenGenerator _tokens = Substitute.For<ITokenGenerator>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IJwtIssuer _jwt = Substitute.For<IJwtIssuer>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly AuthSettings _settings = new();

    public VerifyTwoFactorHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
        _crypto.Decrypt(Arg.Any<string>()).Returns("SECRET");
        _jwt.Issue(Arg.Any<UserId>(), Arg.Any<EmailAddress>()).Returns(new AccessToken("access-token", Now.AddMinutes(15)));
        _tokens.GenerateUrlSafeToken(Arg.Any<int>()).Returns("raw-refresh");
        _tokens.Hash(Arg.Any<string>()).Returns("code-hash");
    }

    [Fact]
    public async Task Handle_with_valid_totp_issues_tokens()
    {
        User user = EnabledUser();
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>()).Returns(true);

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "123456"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.AccessToken.Should().Be("access-token");
        await _refreshTokens.Received(1).AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _users.Received(1).TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>());
        await _recoveryCodes.DidNotReceive().TryConsumeAsync(
            Arg.Any<UserId>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_a_replayed_totp_issues_no_tokens()
    {
        // Défi + code interceptés, ou deux vérifications simultanées du même code : le pas est déjà consommé, la
        // session ne s'ouvre pas (et ce code à 6 chiffres n'est pas un code de secours).
        User user = EnabledUser();
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>()).Returns(false);
        GivenNoUnusedRecoveryCode();

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "123456"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_code");
        _jwt.DidNotReceive().Issue(Arg.Any<UserId>(), Arg.Any<EmailAddress>());
        await _refreshTokens.DidNotReceive().AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_falls_back_to_recovery_code_and_consumes_it()
    {
        User user = EnabledUser();
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _totp.TryVerifyCode(Arg.Any<string>(), Arg.Any<string>(), out Arg.Any<long>()).Returns(false);
        _recoveryCodes.TryConsumeAsync(user.Id, "code-hash", Now, Arg.Any<CancellationToken>()).Returns(true);

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "recovery"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recoveryCodes.Received(1).TryConsumeAsync(user.Id, "code-hash", Now, Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_an_already_consumed_recovery_code_issues_no_tokens()
    {
        // Code de secours rejoué, ou présenté au même instant par une autre requête qui l'a consommé la première : le
        // compare-and-set ne touche aucune ligne, la session ne s'ouvre pas — même erreur qu'un code faux.
        User user = EnabledUser();
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _totp.TryVerifyCode(Arg.Any<string>(), Arg.Any<string>(), out Arg.Any<long>()).Returns(false);
        _recoveryCodes.TryConsumeAsync(user.Id, "code-hash", Now, Arg.Any<CancellationToken>()).Returns(false);
        _recoveryCodes.GetUsedAtAsync(user.Id, "code-hash", Arg.Any<CancellationToken>()).Returns(Now.AddMinutes(-5));

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "recovery"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_code");
        _jwt.DidNotReceive().Issue(Arg.Any<UserId>(), Arg.Any<EmailAddress>());
        await _refreshTokens.DidNotReceive().AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_invalid_challenge_fails()
    {
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)null);

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("bad", "123456"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_challenge");
    }

    [Fact]
    public async Task Handle_for_an_account_suspended_since_the_login_issues_no_tokens()
    {
        // Compte suspendu entre l'étape mot de passe (défi émis, valable 5 min) et la saisie du code : la session
        // ne s'ouvre pas, même avec un code valide — sinon des jetons aussitôt refusés (401) et une ligne de refresh
        // token inutile seraient émis. Même règle que la validation des sessions (UserStatus.AllowsSession).
        User user = EnabledUser();
        Suspend(user);
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>()).Returns(true);

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "123456"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_challenge");
        _jwt.DidNotReceive().Issue(Arg.Any<UserId>(), Arg.Any<EmailAddress>());
        await _refreshTokens.DidNotReceive().AddAsync(Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _users.DidNotReceive()
            .TryAcceptTwoFactorStepAsync(Arg.Any<UserId>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _recoveryCodes.DidNotReceive().TryConsumeAsync(
            Arg.Any<UserId>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_wrong_code_and_no_recovery_fails()
    {
        User user = EnabledUser();
        _challenge.ValidateChallengeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((UserId?)user.Id);
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _totp.TryVerifyCode(Arg.Any<string>(), Arg.Any<string>(), out Arg.Any<long>()).Returns(false);
        GivenNoUnusedRecoveryCode();

        Result<AuthTokensDto> result = await CreateHandler()
            .Handle(new VerifyTwoFactorCommand("challenge", "000000"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_code");
    }

    private VerifyTwoFactorHandler CreateHandler()
    {
        var factory = new AuthTokenFactory(_jwt, _tokens, _refreshTokens, _settings);
        var totpVerifier = new TotpCodeVerifier(_totp, _users, NullLogger<TotpCodeVerifier>.Instance);
        var recoveryVerifier =
            new RecoveryCodeVerifier(_recoveryCodes, _tokens, _clock, NullLogger<RecoveryCodeVerifier>.Instance);
        return new VerifyTwoFactorHandler(
            _challenge, _users, totpVerifier, recoveryVerifier, _crypto, _clock, _unitOfWork, factory);
    }

    private void GivenNoUnusedRecoveryCode()
    {
        _recoveryCodes.TryConsumeAsync(
                Arg.Any<UserId>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _recoveryCodes.GetUsedAtAsync(Arg.Any<UserId>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((DateTimeOffset?)null);
    }

    private void GivenTotpMatches(string code, long timeStep) =>
        _totp.TryVerifyCode("SECRET", code, out Arg.Any<long>())
            .Returns(call =>
            {
                call[2] = timeStep;
                return true;
            });

    private static User EnabledUser()
    {
        EmailAddress email = EmailAddress.Create("user@example.com").Value!;
        var user = User.Register(UserId.New(), email, PasswordHash.FromHash("stored"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        user.BeginTwoFactorSetup("encrypted-secret");
        user.EnableTwoFactor();
        return user;
    }

    // Aucun use case ne pose encore UserStatus.Suspended (cf. docs/17 §10) : on simule l'action d'administration.
    private static void Suspend(User user) =>
        typeof(User).GetProperty(nameof(User.Status))!.SetValue(user, UserStatus.Suspended);
}
