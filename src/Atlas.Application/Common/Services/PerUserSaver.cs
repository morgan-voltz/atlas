using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Common.Services;

/// <summary>
/// Enregistre les écritures d'UN utilisateur dans un job de fond qui traite plusieurs comptes à la suite
/// (rafraîchissement des favoris F-019, polling BODACC F-048, matching F-047 et règles F-046 de la veille).
/// Un compte peut être supprimé (RGPD art. 17, effacement en cascade) pendant que le job le traite : l'enregistrement
/// de ses écritures échoue alors — ligne liée au compte (clé étrangère vers <c>users</c>) ou ligne déjà effacée en
/// cascade (aucune ligne touchée). Plutôt que d'interrompre tout le job jusqu'au retry Hangfire, ce compte est ignoré :
/// ses écritures sont abandonnées, une ligne de journal le signale et le job passe aux comptes suivants.
/// </summary>
/// <remarks>
/// Le type d'exception n'est qu'un symptôme : la cause est tranchée en relisant le compte. S'il existe toujours,
/// l'échec est un vrai défaut et l'exception est relancée telle quelle (comportement inchangé : le job échoue, Hangfire
/// le relance). Même principe que le filet <c>RevokedSessionMiddleware</c> des requêtes HTTP (<c>docs/17</c> §10-11).
/// </remarks>
internal sealed class PerUserSaver(IUnitOfWork unitOfWork, IUserRepository users, ILogger<PerUserSaver> logger)
{
    /// <summary>Enregistre les écritures en attente, qui doivent toutes concerner <paramref name="userId"/>.</summary>
    /// <param name="userId">Compte dont les écritures sont en attente.</param>
    /// <param name="operation">
    /// Étape de job qui enregistre (<c>favorite-refresh</c>, <c>bodacc-polling</c>, <c>favorite-matching</c>,
    /// <c>feed-rules</c>) : nommée dans la ligne de journal d'un compte ignoré, la catégorie de journal étant commune.
    /// </param>
    /// <param name="cancellationToken">Annulation du job.</param>
    /// <returns>
    /// <c>true</c> si elles sont enregistrées ; <c>false</c> si le compte a disparu entre-temps (écritures
    /// abandonnées) : à compter comme compte ignoré dans le résumé du job.
    /// </returns>
    public async Task<bool> TrySaveAsync(UserId userId, string operation, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (await users.GetStatusAsync(userId, cancellationToken) is not null)
            {
                throw;
            }

            // Sans cet abandon, l'enregistrement du compte suivant retenterait ces écritures (et échouerait).
            unitOfWork.DiscardPendingChanges();

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Job de fond {Operation} : utilisateur {UserId} supprimé pendant son traitement, "
                    + "ses écritures sont abandonnées ({ExceptionType}).",
                    operation,
                    userId.Value,
                    exception.GetType().Name);
            }

            return false;
        }
    }
}
