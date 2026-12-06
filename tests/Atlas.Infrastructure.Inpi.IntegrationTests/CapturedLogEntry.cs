using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>Entrée capturée par <see cref="CapturingLogger{T}"/>.</summary>
internal sealed record CapturedLogEntry(
    LogLevel Level,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?> Properties)
{
    /// <summary>Tout ce qui part vers un sink : message formaté et valeur de chaque propriété structurée.</summary>
    public string AllText =>
        string.Join(" | ", Properties.Values.Select(value => value?.ToString()).Prepend(Message));
}
