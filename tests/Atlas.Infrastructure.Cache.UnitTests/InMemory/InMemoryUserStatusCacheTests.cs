using Atlas.Application.Common;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Cache.InMemory;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace Atlas.Infrastructure.Cache.UnitTests.InMemory;

public sealed class InMemoryUserStatusCacheTests : IDisposable
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);

    private readonly FakeClock _clock = new() { UtcNow = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero) };
    private readonly MemoryCache _memory;
    private int _loads;

    public InMemoryUserStatusCacheTests() => _memory = new MemoryCache(new MemoryCacheOptions { Clock = _clock });

    public void Dispose() => _memory.Dispose();

    [Fact]
    public async Task Retains_the_status_and_spares_the_loader_within_the_duration()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);
        UserId userId = UserId.New();

        UserStatus? first = await cache.GetOrLoadAsync(userId, Load(UserStatus.Active));
        _clock.UtcNow += Duration - TimeSpan.FromSeconds(1);
        UserStatus? second = await cache.GetOrLoadAsync(userId, Load(UserStatus.Suspended));

        first.Should().Be(UserStatus.Active);
        second.Should().Be(UserStatus.Active, "l'état retenu est servi tant que la durée n'est pas écoulée");
        _loads.Should().Be(1);
    }

    [Fact]
    public async Task Retains_an_absent_account_too()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);
        UserId userId = UserId.New();

        await cache.GetOrLoadAsync(userId, Load(null));
        UserStatus? second = await cache.GetOrLoadAsync(userId, Load(UserStatus.Active));

        second.Should().BeNull("un compte supprimé est retenu comme absent, sans relire la base");
        _loads.Should().Be(1);
    }

    [Fact]
    public async Task Invalidation_forces_a_fresh_load()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);
        UserId userId = UserId.New();
        await cache.GetOrLoadAsync(userId, Load(UserStatus.Active));

        await cache.InvalidateAsync(userId);
        UserStatus? afterDeletion = await cache.GetOrLoadAsync(userId, Load(null));

        afterDeletion.Should().BeNull();
        _loads.Should().Be(2);
    }

    [Fact]
    public async Task Retained_status_expires_after_the_duration()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);
        UserId userId = UserId.New();
        await cache.GetOrLoadAsync(userId, Load(UserStatus.Active));

        _clock.UtcNow += Duration + TimeSpan.FromSeconds(1);
        UserStatus? reloaded = await cache.GetOrLoadAsync(userId, Load(UserStatus.Suspended));

        reloaded.Should().Be(UserStatus.Suspended);
        _loads.Should().Be(2);
    }

    [Fact]
    public async Task Zero_duration_reads_the_database_on_every_request()
    {
        InMemoryUserStatusCache cache = CreateCache(TimeSpan.Zero);
        UserId userId = UserId.New();

        await cache.GetOrLoadAsync(userId, Load(UserStatus.Active));
        UserStatus? second = await cache.GetOrLoadAsync(userId, Load(UserStatus.Suspended));

        second.Should().Be(UserStatus.Suspended);
        _loads.Should().Be(2);
    }

    [Fact]
    public async Task Each_account_has_its_own_entry()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);

        UserStatus? first = await cache.GetOrLoadAsync(UserId.New(), Load(UserStatus.Active));
        UserStatus? second = await cache.GetOrLoadAsync(UserId.New(), Load(UserStatus.Suspended));

        first.Should().Be(UserStatus.Active);
        second.Should().Be(UserStatus.Suspended);
        _loads.Should().Be(2);
    }

    private InMemoryUserStatusCache CreateCache(TimeSpan duration) =>
        new(_memory, new AuthSettings { UserStatusCacheDuration = duration });

    private Func<CancellationToken, Task<UserStatus?>> Load(UserStatus? status) => _ =>
    {
        _loads++;
        return Task.FromResult(status);
    };

    private sealed class FakeClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }
}
