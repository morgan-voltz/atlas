using Atlas.Application.Downloads.PurgeExpiredBulkArchives;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Api.Downloads;

/// <summary>
/// Job Hangfire récurrent (F-014) : supprime du stockage les archives de téléchargement en masse expirées
/// (actes et comptes complets, doc 04 §12.5). Public car instancié par Hangfire depuis le conteneur DI.
/// </summary>
public sealed class BulkArchivePurgeJob(ISender sender, ILogger<BulkArchivePurgeJob> logger)
{
    public async Task RunAsync()
    {
        Result<int> result = await sender.Send(new PurgeExpiredBulkArchivesCommand());

        if (result.IsSuccess && result.Value > 0 && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Purge F-014 : {Purged} archive(s) expirée(s) supprimée(s).", result.Value);
        }
    }
}
