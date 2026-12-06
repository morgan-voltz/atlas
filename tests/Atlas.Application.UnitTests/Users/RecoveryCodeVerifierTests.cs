using Atlas.Application.Users.TwoFactor;
using Atlas.Domain.Common;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Users;

public class RecoveryCodeVerifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FirstUse = new(2026, 12, 6, 11, 58, 30, TimeSpan.Zero);
    private const string Code = "Zk3pQ8wLx2A";
    private const string CodeHash = "C0DE-HASH";

    private readonly ITwoFactorRecoveryCodeRepository _recoveryCodes = Substitute.For<ITwoFactorRecoveryCodeRepository>();
    private readonly ITokenGenerator _tokens = Substitute.For<ITokenGenerator>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly UserId _userId = UserId.New();

    public RecoveryCodeVerifierTests()
    {
        _clock.UtcNow.Returns(Now);
        _tokens.Hash(Code).Returns(CodeHash);
    }

    [Fact]
    public async Task An_unused_code_is_accepted_once_consumed_by_its_hash_at_the_current_time()
    {
        _recoveryCodes.TryConsumeAsync(_userId, CodeHash, Now, Arg.Any<CancellationToken>()).Returns(true);

        bool verified = await CreateVerifier().VerifyAsync(_userId, Code, CancellationToken.None);

        verified.Should().BeTrue();
        await _recoveryCodes.Received(1).TryConsumeAsync(_userId, CodeHash, Now, Arg.Any<CancellationToken>());
        await _recoveryCodes.DidNotReceive()
            .GetUsedAtAsync(Arg.Any<UserId>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wrong_code_is_refused_without_trace()
    {
        _recoveryCodes.TryConsumeAsync(_userId, CodeHash, Now, Arg.Any<CancellationToken>()).Returns(false);
        _recoveryCodes.GetUsedAtAsync(_userId, CodeHash, Arg.Any<CancellationToken>()).Returns((DateTimeOffset?)null);
        var logger = new CapturingLogger<RecoveryCodeVerifier>();

        bool verified = await CreateVerifier(logger).VerifyAsync(_userId, Code, CancellationToken.None);

        verified.Should().BeFalse();
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task An_already_consumed_code_is_refused_like_a_wrong_code_and_logged_without_the_code()
    {
        // Rejeu (copie interceptée, double soumission) ou requête concurrente admise la première : refus identique à
        // un code faux pour le client, trace Warning pour la détection — utilisateur et date de la première
        // consommation, jamais le code (secret à usage unique, mais d'autres codes du même lot restent valables) ni
        // son hash.
        _recoveryCodes.TryConsumeAsync(_userId, CodeHash, Now, Arg.Any<CancellationToken>()).Returns(false);
        _recoveryCodes.GetUsedAtAsync(_userId, CodeHash, Arg.Any<CancellationToken>()).Returns(FirstUse);
        var logger = new CapturingLogger<RecoveryCodeVerifier>();

        bool verified = await CreateVerifier(logger).VerifyAsync(_userId, Code, CancellationToken.None);

        verified.Should().BeFalse();
        (LogLevel level, string message) = logger.Entries.Should().ContainSingle().Subject;
        level.Should().Be(LogLevel.Warning);
        message.Should().Contain(_userId.Value.ToString()).And.Contain("2026-12-06T11:58:30")
            .And.Contain("déjà consommé")
            .And.NotContain(Code).And.NotContain(CodeHash);
    }

    private RecoveryCodeVerifier CreateVerifier(ILogger<RecoveryCodeVerifier>? logger = null) =>
        new(_recoveryCodes, _tokens, _clock, logger ?? NullLogger<RecoveryCodeVerifier>.Instance);

    /// <summary>Logger de test : capture le niveau et le message formaté.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
