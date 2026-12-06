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
    public async Task Status_loaded_before_an_invalidation_is_not_retained()
    {
        InMemoryUserStatusCache cache = CreateCache(Duration);
        UserId userId = UserId.New();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource<UserStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Requête concurrente, cache froid : elle a lu « actif » en base juste avant que la suppression soit validée…
        Task<UserStatus?> inFlight = cache.GetOrLoadAsync(userId, _ =>
        {
            _loads++;
            loading.SetResult();
            return loaded.Task;
        });
        await loading.Task;

        // … la suppression invalide l'entrée pendant que cette lecture est encore en vol, puis la lecture aboutit.
        await cache.InvalidateAsync(userId);
        loaded.SetResult(UserStatus.Active);
        (await inFlight).Should().Be(UserStatus.Active, "la requête en vol a été validée avant la suppression");

        // L'état lu avant la suppression n'est pas retenu : la requête suivante relit la base (compte absent).
        UserStatus? next = await cache.GetOrLoadAsync(userId, Load(null));

        next.Should().BeNull("sinon le jeton du compte supprimé resterait accepté jusqu'à l'expiration de l'entrée");
        _loads.Should().Be(2);
    }

    [Fact]
    public async Task Invalidation_landing_just_before_the_loaded_status_is_written_is_not_lost()
    {
        // Fenêtre la plus étroite : la lecture « actif » est terminée et va être retenue quand l'invalidation passe,
        // son retrait précédant l'écriture de l'entrée (interception de l'écriture dans l'IMemoryCache).
        var memory = new WriteInterceptingMemoryCache(_memory);
        var cache = new InMemoryUserStatusCache(memory, new AuthSettings { UserStatusCacheDuration = Duration });
        UserId userId = UserId.New();
        memory.BeforeNextWrite = () => cache.InvalidateAsync(userId);

        (await cache.GetOrLoadAsync(userId, Load(UserStatus.Active))).Should().Be(UserStatus.Active);
        UserStatus? next = await cache.GetOrLoadAsync(userId, Load(null));

        memory.BeforeNextWrite.Should().BeNull("l'invalidation doit avoir été déclenchée pendant l'écriture");
        next.Should().BeNull("l'entrée posée après le retrait de l'invalidation ne doit pas survivre");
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

    /// <summary>
    /// Décorateur d'<see cref="IMemoryCache"/> qui exécute une action juste avant la prochaine écriture d'entrée
    /// (<see cref="IMemoryCache.CreateEntry"/>, appelé par <c>Set</c>), pour rejouer une course de façon déterministe.
    /// </summary>
    private sealed class WriteInterceptingMemoryCache(IMemoryCache inner) : IMemoryCache
    {
        public Func<Task>? BeforeNextWrite { get; set; }

        public ICacheEntry CreateEntry(object key)
        {
            Func<Task>? beforeWrite = BeforeNextWrite;
            BeforeNextWrite = null;
            beforeWrite?.Invoke().GetAwaiter().GetResult();
            return inner.CreateEntry(key);
        }

        public void Remove(object key) => inner.Remove(key);

        public bool TryGetValue(object key, out object? value) => inner.TryGetValue(key, out value);

        public void Dispose() => inner.Dispose();
    }
}
