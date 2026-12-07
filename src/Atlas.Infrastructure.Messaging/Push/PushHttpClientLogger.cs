using Microsoft.Extensions.Http.Logging;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Messaging.Push;

/// <summary>
/// Journalisation HTTP des clients du push (F-020, <c>docs/17</c> §14), à la place des journaux par défaut
/// d'IHttpClientFactory : méthode, <b>hôte seul</b>, statut et durée. Jamais le chemin ni la requête de l'URL — le
/// chemin APNs contient le token d'appareil (<c>/3/device/{token}</c>), l'URL WNS est le ChannelUri, secret porteur —,
/// ni les en-têtes, ni le message d'une exception (le dispatcher journalise lui-même ses échecs, par appareil).
/// </summary>
internal sealed class PushHttpClientLogger(ILogger<PushHttpClientLogger> logger, string platform) : IHttpClientLogger
{
    public object? LogRequestStart(HttpRequestMessage request) => null;

    public void LogRequestStop(
        object? context,
        HttpRequestMessage request,
        HttpResponseMessage response,
        TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Push {Platform} : {HttpMethod} {Host} → {StatusCode} en {ElapsedMilliseconds} ms.",
                platform,
                request.Method.Method,
                HostOf(request),
                (int)response.StatusCode,
                (long)elapsed.TotalMilliseconds);
        }
    }

    public void LogRequestFailed(
        object? context,
        HttpRequestMessage request,
        HttpResponseMessage? response,
        Exception exception,
        TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(exception);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Push {Platform} : {HttpMethod} {Host} en échec après {ElapsedMilliseconds} ms ({ExceptionType}).",
                platform,
                request.Method.Method,
                HostOf(request),
                (long)elapsed.TotalMilliseconds,
                exception.GetType().Name);
        }
    }

    private static string HostOf(HttpRequestMessage request) =>
        request.RequestUri is { IsAbsoluteUri: true } uri ? uri.IdnHost : "(destination relative)";
}
