using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Users;

public class UserStatusTests
{
    [Fact]
    public void Active_account_can_use_its_sessions()
    {
        UserStatus.Active.AllowsSession().Should().BeTrue();
    }

    [Theory]
    [InlineData(UserStatus.Suspended)]
    [InlineData(UserStatus.PendingEmailVerification)]
    public void Non_active_account_can_no_longer_use_its_sessions(UserStatus status)
    {
        status.AllowsSession().Should().BeFalse();
    }
}
