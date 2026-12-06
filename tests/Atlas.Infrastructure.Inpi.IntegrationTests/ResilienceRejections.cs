using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Rejets du pipeline de résilience Polly (<c>ExecutionRejectedException</c>), tels que les lève le handler
/// standard câblé en DI : délai dépassé, circuit ouvert ou isolé, limiteur saturé. Le pipeline réel n'est exercé
/// que pour le délai (cf. <see cref="InpiResilienceIntegrationTests"/>) ; ouvrir le circuit exigerait des
/// centaines d'appels en échec, d'où ce handler qui lève directement l'exception.
/// </summary>
internal static class ResilienceRejections
{
    public static Exception Create(string kind) => kind switch
    {
        "timeout" => new TimeoutRejectedException(),
        "circuit-ouvert" => new BrokenCircuitException(),
        "circuit-isolé" => new IsolatedCircuitException(),
        "limiteur" => new RateLimiterRejectedException(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Rejet inconnu."),
    };

    /// <summary>Handler HTTP qui rejette chaque requête comme le ferait le pipeline de résilience.</summary>
    public sealed class RejectingHandler(Exception rejection) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<HttpResponseMessage>(rejection);
        }
    }
}
