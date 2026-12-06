using Atlas.Application.Users.TwoFactor;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Users;

public class TotpCodeVerifierTests
{
    private const long Step = 59_400_000;

    private readonly ITotpProvider _totp = Substitute.For<ITotpProvider>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly UserId _userId = UserId.New();

    [Fact]
    public async Task A_wrong_code_is_rejected_without_consuming_any_step()
    {
        _totp.TryVerifyCode("SECRET", "000000", out Arg.Any<long>()).Returns(false);

        bool verified = await CreateVerifier().VerifyAsync(_userId, "SECRET", "000000", CancellationToken.None);

        verified.Should().BeFalse();
        await _users.DidNotReceive()
            .TryAcceptTwoFactorStepAsync(Arg.Any<UserId>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_matching_code_is_accepted_once_its_time_step_is_consumed()
    {
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(_userId, Step, Arg.Any<CancellationToken>()).Returns(true);

        bool verified = await CreateVerifier().VerifyAsync(_userId, "SECRET", "123456", CancellationToken.None);

        verified.Should().BeTrue();
        await _users.Received(1).TryAcceptTwoFactorStepAsync(_userId, Step, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_matching_code_whose_time_step_was_already_accepted_is_rejected_as_a_replay()
    {
        GivenTotpMatches("123456", Step);
        _users.TryAcceptTwoFactorStepAsync(_userId, Step, Arg.Any<CancellationToken>()).Returns(false);

        bool verified = await CreateVerifier().VerifyAsync(_userId, "SECRET", "123456", CancellationToken.None);

        verified.Should().BeFalse();
    }

    private void GivenTotpMatches(string code, long timeStep) =>
        _totp.TryVerifyCode("SECRET", code, out Arg.Any<long>())
            .Returns(call =>
            {
                call[2] = timeStep;
                return true;
            });

    private TotpCodeVerifier CreateVerifier() => new(_totp, _users, NullLogger<TotpCodeVerifier>.Instance);
}
