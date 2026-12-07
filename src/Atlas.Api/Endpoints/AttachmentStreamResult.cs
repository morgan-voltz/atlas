using Atlas.Domain.Companies.Attachments;

namespace Atlas.Api.Endpoints;

/// <summary>
/// Réponse d'un téléchargement de pièce (F-013) servie en flux, au fil de la lecture INPI : la pièce n'est jamais en
/// mémoire (docs/17 §17).
/// <list type="bullet">
/// <item><b>Durée maximale</b> : le transfert entier — attente de l'INPI comprise, et surtout temps que met le client à
/// lire — est borné par <c>Inpi:MaxDocumentTransferSeconds</c>. Le budget de lecture de la pièce exclut le temps du
/// client, et Kestrel tolère un client à 240 octets/s : sans cette borne, un client qui lit à peine garderait la
/// connexion INPI et la sienne des heures. Au-delà : réponse interrompue, un <c>Warning</c>.</item>
/// <item><b>Coupure</b> : une fois le 200 parti, un 502 n'est plus possible. Une source coupée (INPI muet, trop lent,
/// plafond franchi : déjà journalisé par l'adapter) ou un client parti interrompent la réponse
/// (<see cref="HttpContext.Abort"/>) : jamais d'exception non gérée, ni de fichier tronqué présenté comme complet à un
/// client HTTP/1.1 (<c>chunked</c>) ou HTTP/2.</item>
/// <item><b>Libération</b> : la pièce — et sa connexion INPI — est libérée en fin de requête même si le corps n'est
/// jamais écrit (<c>Results.Stream</c> n'appelle pas son callback pour un HEAD ou une précondition 304/412).</item>
/// </list>
/// </summary>
internal static class AttachmentStreamResult
{
    private const string TransferTooLongTemplate =
        "Téléchargement d'une pièce interrompu : durée maximale de transfert de {MaxTransferSeconds} s atteinte "
        + "(client trop lent) — connexion INPI libérée.";

    public static IResult Create(
        HttpContext httpContext,
        AttachmentContent content,
        TimeSpan maxTransferDuration,
        ILogger logger)
    {
        // Libération garantie en fin de requête ; le callback libère plus tôt, la seconde libération est sans effet.
        httpContext.Response.RegisterForDisposeAsync(content.Stream);
        return Results.Stream(
            body => CopyAsync(content.Stream, body, httpContext, maxTransferDuration, logger),
            content.ContentType,
            content.FileName);
    }

    private static async Task CopyAsync(
        Stream source,
        Stream body,
        HttpContext httpContext,
        TimeSpan maxTransferDuration,
        ILogger logger)
    {
        await using (source)
        {
            CancellationToken requestAborted = httpContext.RequestAborted;
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            transfer.CancelAfter(maxTransferDuration);
            try
            {
                await source.CopyToAsync(body, transfer.Token);
            }
            catch (OperationCanceledException)
                when (transfer.IsCancellationRequested && !requestAborted.IsCancellationRequested)
            {
                // Durée maximale atteinte, en attente de l'INPI ou, bien plus souvent, d'un client qui ne lit pas.
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(TransferTooLongTemplate, maxTransferDuration.TotalSeconds);
                }

                httpContext.Abort();
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                // Source coupée après le premier Kio (INPI muet, trop lent, plafond franchi), déjà journalisée par
                // l'adapter — ou client parti : le 200 est parti, un 502 n'est plus possible. La réponse est
                // interrompue : le client voit un téléchargement incomplet.
                httpContext.Abort();
            }
        }
    }
}
