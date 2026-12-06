using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Logger de test : capture niveau, message formaté, exception et propriétés structurées de chaque entrée, pour
/// vérifier ce que les adapters INPI journalisent — et surtout ce qu'ils ne journalisent pas.
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<CapturedLogEntry> Entries { get; } = [];

    public IReadOnlyList<CapturedLogEntry> Warnings =>
        Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();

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
        Dictionary<string, object?> properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value)
            : new Dictionary<string, object?>();
        Entries.Add(new CapturedLogEntry(logLevel, formatter(state, exception), exception, properties));
    }
}
