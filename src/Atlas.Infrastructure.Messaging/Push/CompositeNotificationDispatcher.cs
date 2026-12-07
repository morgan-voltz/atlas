using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Messaging.Push;

/// <summary>
/// <see cref="INotificationDispatcher"/> qui fan-out vers tous les <see cref="IPlatformPushDispatcher"/>
/// enregistrés (FCM, APNs, WNS…). Chaque sous-dispatcher filtre par plateforme — pas de double envoi.
/// Une exception dans un sous-dispatcher n'invalide pas les autres (isolation par try/catch + log), <b>délai dépassé
/// compris</b> : un <c>HttpClient.Timeout</c> expiré lève une <see cref="TaskCanceledException"/> alors que l'appelant
/// n'a rien annulé. Seule l'annulation demandée par l'appelant interrompt la diffusion (<c>docs/17</c> §14, P8).
/// <para>
/// Les sous-dispatchers sont appelés <b>l'un après l'autre</b>, jamais en parallèle (<c>docs/17</c> §14) : chacun lit
/// les appareils du compte puis supprime les tokens morts par le dépôt et l'unité de travail de la portée courante —
/// le même <c>DbContext</c> (requête ou job de fond), qui n'admet qu'une opération à la fois. Lancés ensemble
/// (<c>Task.WhenAll</c>), ils levaient l'exception de concurrence d'EF Core dès que deux plateformes étaient
/// configurées : seule la première recevait la notification. Séquentiel plutôt qu'une portée DI (donc un
/// <c>DbContext</c>) par plateforme : la diffusion se fait en arrière-plan (alertes des jobs), sur trois plateformes
/// au plus qui envoient déjà appareil par appareil ; le nettoyage des tokens morts reste dans l'unité de travail de
/// l'appelant, sans ouvrir jusqu'à trois connexions de plus par notification.
/// </para>
/// </summary>
internal sealed class CompositeNotificationDispatcher(
    IEnumerable<IPlatformPushDispatcher> dispatchers,
    ILogger<CompositeNotificationDispatcher> logger) : INotificationDispatcher
{
    private readonly IPlatformPushDispatcher[] _dispatchers = dispatchers.ToArray();

    public async Task DispatchAsync(UserId userId, NotificationPayload payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        foreach (IPlatformPushDispatcher dispatcher in _dispatchers)
        {
            ct.ThrowIfCancellationRequested();
            await DispatchSafelyAsync(dispatcher, userId, payload, ct);
        }
    }

    private async Task DispatchSafelyAsync(
        IPlatformPushDispatcher dispatcher,
        UserId userId,
        NotificationPayload payload,
        CancellationToken ct)
    {
        try
        {
            await dispatcher.DispatchAsync(userId, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Un délai dépassé (échange de jeton, envoi) est un échec de la plateforme, pas une annulation : sans ce
            // filtre, les plateformes suivantes étaient sautées et l'exception interrompait le job appelant.
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    ex,
                    "Push : échec du dispatcher {Dispatcher} pour {UserId}.",
                    dispatcher.GetType().Name,
                    userId.Value);
            }
        }
    }
}
