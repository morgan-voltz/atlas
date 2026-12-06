using Atlas.Domain.Favorites;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Messaging.Email;
using Atlas.Infrastructure.Messaging.Push;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Atlas.Infrastructure.Messaging.UnitTests;

/// <summary>
/// Adaptateurs de repli qui journalisent au lieu d'envoyer (actifs en production si Brevo ou les canaux push ne sont pas
/// configurés) : aucune dénomination, aucun titre ni corps de notification dans les journaux (doc 04 §5.7).
/// </summary>
public sealed class LoggingAdaptersTests
{
    private const string Sentinel = "ZZSENTINELLE";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmailAddress Recipient = EmailAddress.Create("user@example.test").Value!;

    [Fact]
    public async Task The_logging_email_sender_never_logs_a_denomination_or_a_value()
    {
        var logger = new RecordingLogger<LoggingEmailSender>();
        var sender = new LoggingEmailSender(logger, Options.Create(new EmailOptions()));

        await sender.SendFavoriteChangeAsync(
            Recipient, "000000018", Sentinel, [new CompanyFavoriteChange("Denomination", Sentinel, "ZZAUTRE")]);

        logger.Text.Should().Contain("000000018").And.Contain("Denomination")
            .And.NotContain(Sentinel).And.NotContain("ZZAUTRE");
    }

    [Fact]
    public async Task The_logging_email_sender_never_logs_an_article_title_of_a_feed_rule()
    {
        var logger = new RecordingLogger<LoggingEmailSender>();
        var sender = new LoggingEmailSender(logger, Options.Create(new EmailOptions()));
        var match = new FeedRuleMatch(
            new FeedItemId(Guid.NewGuid()), $"{Sentinel} ouvre un commerce", "https://x.test/1", null, "Source", Now);

        await sender.SendFeedRuleMatchedAsync(Recipient, "Ma règle", [match]);

        logger.Text.Should().Contain("1 match").And.NotContain(Sentinel);
    }

    [Fact]
    public async Task The_logging_push_dispatcher_logs_the_kind_and_siren_but_not_the_title_or_body()
    {
        var logger = new RecordingLogger<LoggingNotificationDispatcher>();
        var devices = Substitute.For<IDeviceRegistrationRepository>();
        UserId userId = UserId.New();
        devices.GetByUserAsync(userId, Arg.Any<CancellationToken>()).Returns(new List<DeviceRegistration>
        {
            DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, "push-token", "Pixel", Now),
        });
        var payload = new NotificationPayload(
            $"Mise à jour de {Sentinel}",
            $"1 nouveau item : {Sentinel}.",
            new Dictionary<string, string> { ["type"] = "favorite-change", ["siren"] = "000000018" });

        await new LoggingNotificationDispatcher(devices, logger).DispatchAsync(userId, payload);

        logger.Text.Should().Contain("favorite-change").And.Contain("000000018").And.NotContain(Sentinel);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<string> _lines = [];

        public string Text => string.Join("\n", _lines);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" | ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            _lines.Add($"{formatter(state, exception)} || {properties}");
        }
    }
}
