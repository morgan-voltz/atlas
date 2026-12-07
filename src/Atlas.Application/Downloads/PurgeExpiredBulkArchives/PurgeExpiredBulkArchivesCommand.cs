using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Downloads.PurgeExpiredBulkArchives;

/// <summary>
/// Supprime du stockage les archives F-014 expirées (job récurrent). Une archive contient des actes et comptes
/// complets : elle ne doit pas survivre à sa durée de vie (24 h), ni à une politique de diffusion qui a changé
/// (doc 04 §12.5). Idempotent.
/// </summary>
public sealed record PurgeExpiredBulkArchivesCommand(int MaxJobs = 500) : IRequest<Result<int>>;
