using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Fournisseur de journaux de test : enregistre la catégorie, le niveau et le message formaté de chaque entrée. L'API
/// journalise par Serilog (<c>UseSerilog</c>), qui remplace <see cref="ILoggerFactory"/> et ignore les fournisseurs
/// enregistrés : <see cref="InstallIn"/> remplace donc la fabrique de l'hôte de test par une fabrique qui n'écrit
/// qu'ici. Le journal de requête Serilog (<c>UseSerilogRequestLogging</c>), écrit directement par Serilog, n'y figure
/// pas ; celui de l'hébergement ASP.NET Core (« Request starting / finished ») si.
/// </summary>
internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    private const string HostingCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    private readonly ConcurrentQueue<RecordedLog> _entries = new();

    public IReadOnlyList<RecordedLog> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    /// <summary>Fabrique de journaux de l'hôte de test : ce seul fournisseur, à partir du niveau Information.</summary>
    public void InstallIn(IServiceCollection services) =>
        services.AddSingleton<ILoggerFactory>(_ =>
            new LoggerFactory([this], new LoggerFilterOptions { MinLevel = LogLevel.Information }));

    /// <summary>
    /// Entrées journalisées pendant la dernière requête sur <paramref name="path"/>, de « Request starting » à
    /// « Request finished ». Attend la fin de son traitement côté serveur, qui peut suivre l'interruption vue par le
    /// client.
    /// </summary>
    public async Task<IReadOnlyList<RecordedLog>> WaitForRequestAsync(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            IReadOnlyList<RecordedLog> entries = Entries;
            int finished = LastHostingIndex(entries, "Request finished", path);
            if (finished >= 0)
            {
                int starting = Math.Max(0, LastHostingIndex(entries, "Request starting", path));
                return entries.Skip(starting).Take(finished - starting + 1).ToList();
            }

            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException($"Requête sur {path} jamais terminée côté serveur.");
            }

            await Task.Delay(50);
        }
    }

    private static int LastHostingIndex(IReadOnlyList<RecordedLog> entries, string prefix, string path)
    {
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            RecordedLog entry = entries[index];
            if (entry.Category == HostingCategory
                && entry.Message.StartsWith(prefix, StringComparison.Ordinal)
                && entry.Message.Contains(path, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private sealed class RecordingLogger(string category, ConcurrentQueue<RecordedLog> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new RecordedLog(category, logLevel, formatter(state, exception)));
    }
}

/// <summary>Entrée enregistrée par <see cref="RecordingLoggerProvider"/>.</summary>
internal sealed record RecordedLog(string Category, LogLevel Level, string Message);
