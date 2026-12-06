using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Messaging.Push;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Infrastructure.Messaging.UnitTests.Push;

public sealed class CompositeNotificationDispatcherTests
{
    private static readonly NotificationPayload Payload =
        new("Title", "Body", new Dictionary<string, string> { ["k"] = "v" });

    [Fact]
    public async Task Dispatch_fans_out_to_all_registered_platforms()
    {
        IPlatformPushDispatcher fcm = Substitute.For<IPlatformPushDispatcher>();
        IPlatformPushDispatcher apns = Substitute.For<IPlatformPushDispatcher>();
        var composite = new CompositeNotificationDispatcher(
            new[] { fcm, apns },
            NullLogger<CompositeNotificationDispatcher>.Instance);

        UserId userId = UserId.New();
        await composite.DispatchAsync(userId, Payload, CancellationToken.None);

        await fcm.Received(1).DispatchAsync(userId, Payload, Arg.Any<CancellationToken>());
        await apns.Received(1).DispatchAsync(userId, Payload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_calls_the_platforms_one_after_the_other_never_concurrently()
    {
        // docs/17 §14 : chaque dispatcher lit les appareils puis nettoie les tokens morts sur le DbContext de la
        // portée, qui n'admet qu'une opération à la fois. Lancés ensemble (Task.WhenAll), le second démarrait pendant
        // la lecture du premier et levait l'exception de concurrence d'EF Core : seule la première plateforme était
        // servie.
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPlatformPushDispatcher first = Substitute.For<IPlatformPushDispatcher>();
        IPlatformPushDispatcher second = Substitute.For<IPlatformPushDispatcher>();
        first.DispatchAsync(Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            });
        var composite = new CompositeNotificationDispatcher(
            new[] { first, second },
            NullLogger<CompositeNotificationDispatcher>.Instance);
        UserId userId = UserId.New();

        Task dispatch = composite.DispatchAsync(userId, Payload, CancellationToken.None);
        await firstStarted.Task;

        await second.DidNotReceive().DispatchAsync(
            Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>());
        releaseFirst.SetResult();
        await dispatch;
        await second.Received(1).DispatchAsync(userId, Payload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_never_runs_two_platforms_at_the_same_time()
    {
        // Garantie du détecteur de concurrence d'EF Core, sur trois plateformes qui rendent la main pendant l'envoi.
        int running = 0;
        int maxRunning = 0;
        IPlatformPushDispatcher[] dispatchers = Enumerable.Range(0, 3).Select(_ =>
        {
            IPlatformPushDispatcher dispatcher = Substitute.For<IPlatformPushDispatcher>();
            dispatcher.DispatchAsync(Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    int current = Interlocked.Increment(ref running);
                    InterlockedMax(ref maxRunning, current);
                    await Task.Delay(20);
                    Interlocked.Decrement(ref running);
                });
            return dispatcher;
        }).ToArray();
        var composite = new CompositeNotificationDispatcher(
            dispatchers,
            NullLogger<CompositeNotificationDispatcher>.Instance);

        await composite.DispatchAsync(UserId.New(), Payload, CancellationToken.None);

        maxRunning.Should().Be(1);
        foreach (IPlatformPushDispatcher dispatcher in dispatchers)
        {
            await dispatcher.Received(1).DispatchAsync(
                Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task Dispatch_isolates_failures_between_platforms()
    {
        IPlatformPushDispatcher failing = Substitute.For<IPlatformPushDispatcher>();
        IPlatformPushDispatcher working = Substitute.For<IPlatformPushDispatcher>();
        failing.DispatchAsync(Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new HttpRequestException("FCM down")));

        var composite = new CompositeNotificationDispatcher(
            new[] { failing, working },
            NullLogger<CompositeNotificationDispatcher>.Instance);

        UserId userId = UserId.New();

        // Le composite ne doit pas relever l'exception ; working doit avoir été appelé malgré l'échec.
        Func<Task> act = () => composite.DispatchAsync(userId, Payload, CancellationToken.None);
        await act.Should().NotThrowAsync();
        await working.Received(1).DispatchAsync(userId, Payload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_stops_between_platforms_once_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        IPlatformPushDispatcher first = Substitute.For<IPlatformPushDispatcher>();
        IPlatformPushDispatcher second = Substitute.For<IPlatformPushDispatcher>();
        first.DispatchAsync(Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        var composite = new CompositeNotificationDispatcher(
            new[] { first, second },
            NullLogger<CompositeNotificationDispatcher>.Instance);

        Func<Task> act = () => composite.DispatchAsync(UserId.New(), Payload, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await second.DidNotReceive().DispatchAsync(
            Arg.Any<UserId>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_no_op_when_no_platform_registered()
    {
        var composite = new CompositeNotificationDispatcher(
            Array.Empty<IPlatformPushDispatcher>(),
            NullLogger<CompositeNotificationDispatcher>.Instance);

        Func<Task> act = () => composite.DispatchAsync(UserId.New(), Payload, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
