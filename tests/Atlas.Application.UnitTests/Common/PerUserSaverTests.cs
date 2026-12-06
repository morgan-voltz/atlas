using Atlas.Application.Common.Services;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Atlas.Application.UnitTests.Common;

public sealed class PerUserSaverTests
{
    private const string Operation = "bodacc-polling";

    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly CapturingLogger _logger = new();

    private PerUserSaver CreateSaver() => new(_unitOfWork, _users, _logger);

    [Fact]
    public async Task Saves_and_returns_true_when_the_save_succeeds()
    {
        UserId userId = UserId.New();
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(1);

        bool saved = await CreateSaver().TrySaveAsync(userId, Operation, CancellationToken.None);

        saved.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _users.DidNotReceive().GetStatusAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>());
        _unitOfWork.DidNotReceive().DiscardPendingChanges();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Discards_the_writes_and_returns_false_when_the_user_vanished_meanwhile()
    {
        // Compte effacé (cascade) pendant le job : l'écriture qui le concerne échoue (clé étrangère / ligne disparue).
        UserId userId = UserId.New();
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("Écriture refusée par la base.")));
        _users.GetStatusAsync(userId, Arg.Any<CancellationToken>()).Returns((UserStatus?)null);

        bool saved = await CreateSaver().TrySaveAsync(userId, Operation, CancellationToken.None);

        saved.Should().BeFalse();
        _unitOfWork.Received(1).DiscardPendingChanges();

        // La ligne de journal nomme l'étape : sa catégorie (PerUserSaver) est commune aux quatre jobs.
        (LogLevel level, IReadOnlyDictionary<string, object?> properties) =
            _logger.Entries.Should().ContainSingle().Subject;
        level.Should().Be(LogLevel.Information);
        properties["Operation"].Should().Be(Operation);
        properties["UserId"].Should().Be(userId.Value);
        properties["ExceptionType"].Should().Be(nameof(InvalidOperationException));
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Suspended)]
    public async Task Rethrows_the_failure_unchanged_when_the_user_still_exists(UserStatus status)
    {
        // Garde-fou : pour un compte toujours présent, l'échec est un vrai défaut — il n'est ni masqué ni abandonné.
        UserId userId = UserId.New();
        var failure = new InvalidOperationException("Panne de la base.");
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<int>(failure));
        _users.GetStatusAsync(userId, Arg.Any<CancellationToken>()).Returns(status);

        Func<Task> act = () => CreateSaver().TrySaveAsync(userId, Operation, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _unitOfWork.DidNotReceive().DiscardPendingChanges();
    }

    [Fact]
    public async Task Lets_cancellation_through_without_reading_the_user()
    {
        UserId userId = UserId.New();
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new OperationCanceledException()));

        Func<Task> act = () => CreateSaver().TrySaveAsync(userId, Operation, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _users.DidNotReceive().GetStatusAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>());
        _unitOfWork.DidNotReceive().DiscardPendingChanges();
    }

    /// <summary>Journal de test : retient le niveau et les propriétés structurées de chaque entrée.</summary>
    private sealed class CapturingLogger : ILogger<PerUserSaver>
    {
        public List<(LogLevel Level, IReadOnlyDictionary<string, object?> Properties)> Entries { get; } = [];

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
            var properties = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach ((string key, object? value) in pairs)
                {
                    properties[key] = value;
                }
            }

            Entries.Add((logLevel, properties));
        }
    }
}
