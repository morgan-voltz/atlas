namespace Atlas.Infrastructure.Messaging.Push;

/// <summary>
/// Refuse, avant toute connexion, une requête dont la destination n'est pas une destination de la plateforme
/// (<see cref="PushEndpoints"/>) : un identifiant de service push n'est jamais émis vers un autre hôte. Les
/// redirections n'étant pas suivies (<see cref="PushHttpClients.HardenForPush"/>), la destination vérifiée est la
/// seule contactée.
/// </summary>
internal sealed class PushEndpointGuardHandler(string platform, Func<Uri, bool> isAllowedEndpoint) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        EnsureAllowed(request);
        return base.SendAsync(request, cancellationToken);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        EnsureAllowed(request);
        return base.Send(request, cancellationToken);
    }

    private void EnsureAllowed(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RequestUri is not { IsAbsoluteUri: true } destination || !isAllowedEndpoint(destination))
        {
            // Ni l'URL ni l'hôte dans le message : l'exception est journalisée par le dispatcher.
            throw new HttpRequestException(
                $"Envoi {platform} refusé : destination hors des services push autorisés.");
        }
    }
}
