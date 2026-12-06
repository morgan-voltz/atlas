using Atlas.Application.Users.TwoFactor;
using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Users;

public class DisableTwoFactorHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private const long Step = 59_400_000;

    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ITwoFactorRecoveryCodeRepository _recoveryCodes =
        Substitute.For<ITwoFactorRecoveryCodeRepository>();
    private readonly ITotpProvider _totp = Substitute.For<ITotpProvider>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public DisableTwoFactorHandlerTests()
    {
        _crypto.Decrypt(Arg.Any<string>()).Returns("SECRET");
    }

    [Fact]
    public async Task Handle_with_a_fresh_code_disables_two_factor_and_deletes_recovery_codes()
    {
        User user = EnabledUser();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>()).Returns(true);

        Result result = await CreateHandler()
            .Handle(new DisableTwoFactorCommand(user.Id.Value, "123456"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        user.TwoFactorEnabled.Should().BeFalse();
        await _recoveryCodes.Received(1).DeleteByUserAsync(user.Id, Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_a_code_whose_time_step_was_already_accepted_keeps_two_factor_enabled()
    {
        // Code de connexion rejoué (vu par-dessus l'épaule, intercepté) : il ne suffit pas à désactiver le 2FA.
        User user = EnabledUser();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(user.Id, Step, Arg.Any<CancellationToken>()).Returns(false);

        Result result = await CreateHandler()
            .Handle(new DisableTwoFactorCommand(user.Id.Value, "123456"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_code");
        user.TwoFactorEnabled.Should().BeTrue();
        await _recoveryCodes.DidNotReceive().DeleteByUserAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_a_wrong_code_fails()
    {
        User user = EnabledUser();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _totp.TryVerifyCode(Arg.Any<string>(), Arg.Any<string>(), out Arg.Any<long>()).Returns(false);

        Result result = await CreateHandler()
            .Handle(new DisableTwoFactorCommand(user.Id.Value, "000000"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.invalid_two_factor_code");
        user.TwoFactorEnabled.Should().BeTrue();
        await _users.DidNotReceive()
            .TryAcceptTwoFactorStepAsync(Arg.Any<UserId>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private DisableTwoFactorHandler CreateHandler() =>
        new(_users, _recoveryCodes, new TotpCodeVerifier(_totp, _users, NullLogger<TotpCodeVerifier>.Instance),
            _crypto, _unitOfWork);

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
        PasswordHash hash = PasswordHash.FromHash("stored");
        var user = User.Register(UserId.New(), email, hash, "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        user.BeginTwoFactorSetup("encrypted-secret");
        user.EnableTwoFactor();
        return user;
    }
}
