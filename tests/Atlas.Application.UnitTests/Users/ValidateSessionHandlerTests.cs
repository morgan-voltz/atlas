using Atlas.Application.Users.Sessions;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Users;

public class ValidateSessionHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IUserStatusCache _cache = Substitute.For<IUserStatusCache>();

    public ValidateSessionHandlerTests()
    {
        // Par défaut, le cache délègue au chargeur fourni par le handler (cache vide).
        _cache.GetOrLoadAsync(
                Arg.Any<UserId>(), Arg.Any<Func<CancellationToken, Task<UserStatus?>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<UserStatus?>>>()(call.Arg<CancellationToken>()));
    }

    [Fact]
    public async Task Active_account_keeps_its_session()
    {
        Guid userId = Guid.NewGuid();
        _users.GetStatusAsync(new UserId(userId), Arg.Any<CancellationToken>()).Returns(UserStatus.Active);

        Result result = await Handle(userId);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Deleted_account_session_is_revoked()
    {
        _users.GetStatusAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>()).Returns((UserStatus?)null);

        Result result = await Handle(Guid.NewGuid());

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.session_revoked");
    }

    [Theory]
    [InlineData(UserStatus.Suspended)]
    [InlineData(UserStatus.PendingEmailVerification)]
    public async Task Non_active_account_session_is_revoked(UserStatus status)
    {
        _users.GetStatusAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>()).Returns(status);

        Result result = await Handle(Guid.NewGuid());

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("users.session_revoked");
    }

    [Fact]
    public async Task Retained_status_spares_the_database_lookup()
    {
        Guid userId = Guid.NewGuid();
        _cache.GetOrLoadAsync(
                new UserId(userId), Arg.Any<Func<CancellationToken, Task<UserStatus?>>>(), Arg.Any<CancellationToken>())
            .Returns(UserStatus.Active);

        Result result = await Handle(userId);

        result.IsSuccess.Should().BeTrue();
        await _users.DidNotReceive().GetStatusAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>());
    }

    private Task<Result> Handle(Guid userId) =>
        new ValidateSessionHandler(_users, _cache).Handle(new ValidateSessionQuery(userId), CancellationToken.None);
}
