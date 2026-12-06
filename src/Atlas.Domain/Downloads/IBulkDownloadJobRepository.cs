using Atlas.Domain.Users;

namespace Atlas.Domain.Downloads;

public interface IBulkDownloadJobRepository
{
    Task<BulkDownloadJob?> GetByIdAsync(BulkDownloadJobId id, CancellationToken ct = default);

    Task AddAsync(BulkDownloadJob job, CancellationToken ct = default);

    /// <summary>Mise à jour explicite (status, ArchiveKey, ErrorMessage…).</summary>
    void Update(BulkDownloadJob job);

    Task<IReadOnlyList<BulkDownloadJob>> GetByUserAsync(UserId userId, CancellationToken ct = default);

    /// <summary>
    /// Jobs (suivis) dont l'archive a expiré à <paramref name="now"/> mais est encore référencée : à supprimer du
    /// stockage (purge F-014). Au plus <paramref name="max"/>, les plus anciennes expirations d'abord.
    /// </summary>
    Task<IReadOnlyList<BulkDownloadJob>> GetExpiredWithArchiveAsync(
        DateTimeOffset now,
        int max,
        CancellationToken ct = default);
}
