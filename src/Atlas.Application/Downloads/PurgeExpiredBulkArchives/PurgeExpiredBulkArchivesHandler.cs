using Atlas.Domain.Common;
using Atlas.Domain.Downloads;
using Atlas.Domain.Storage;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Downloads.PurgeExpiredBulkArchives;

/// <summary>
/// Purge F-014 : pour chaque job à l'archive expirée, supprime le fichier du stockage puis oublie sa clé. Un échec de
/// suppression laisse la clé (réessai au passage suivant) sans interrompre la purge des autres archives.
/// </summary>
internal sealed class PurgeExpiredBulkArchivesHandler(
    IBulkDownloadJobRepository jobs,
    IFileStorage storage,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork,
    ILogger<PurgeExpiredBulkArchivesHandler> logger) : IRequestHandler<PurgeExpiredBulkArchivesCommand, Result<int>>
{
    public async Task<Result<int>> Handle(PurgeExpiredBulkArchivesCommand request, CancellationToken cancellationToken)
    {
        IReadOnlyList<BulkDownloadJob> expired =
            await jobs.GetExpiredWithArchiveAsync(clock.UtcNow, request.MaxJobs, cancellationToken);

        int purged = 0;
        foreach (BulkDownloadJob job in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string key = job.ArchiveKey!;
            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        ex,
                        "Purge F-014 : archive du job {JobId} non supprimée, réessai au prochain passage.",
                        job.Id.Value);
                }

                continue;
            }

            job.ForgetArchive();
            jobs.Update(job);
            purged++;
        }

        if (purged > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result<int>.Ok(purged);
    }
}
