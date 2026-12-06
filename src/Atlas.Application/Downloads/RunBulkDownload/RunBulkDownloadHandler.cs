using System.IO.Compression;
using Atlas.Application.Inpi;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Downloads;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Storage;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Downloads.RunBulkDownload;

internal sealed class RunBulkDownloadHandler(
    IBulkDownloadJobRepository jobs,
    IInpiCredentialsRepository inpiCredentials,
    ICryptoService crypto,
    ICompanyDataProvider companyProvider,
    IFileStorage storage,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork,
    ILogger<RunBulkDownloadHandler> logger) : IRequestHandler<RunBulkDownloadCommand, Result>
{
    public async Task<Result> Handle(RunBulkDownloadCommand request, CancellationToken cancellationToken)
    {
        BulkDownloadJob? job = await jobs.GetByIdAsync(new BulkDownloadJobId(request.JobId), cancellationToken);
        if (job is null)
        {
            return Result.Fail(BulkDownloadErrors.NotFound);
        }

        // Idempotence : si le job est déjà finalisé, on ne refait rien.
        if (job.Status is BulkDownloadStatus.Ready or BulkDownloadStatus.Failed)
        {
            return Result.Ok();
        }

        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentials, crypto, job.UserId.Value, cancellationToken);
        if (access.IsFailure)
        {
            job.MarkAsFailed(access.Error!.Message, clock.UtcNow);
            jobs.Update(job);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }

        job.MarkAsRunning();
        jobs.Update(job);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        try
        {
            // Construit l'archive ZIP sur un fichier temporaire (audit Lot 3b, M4) plutôt qu'en mémoire :
            // un bulk de plusieurs centaines de SIREN avec pièces volumineuses ne charge plus tout en RAM.
            // FileOptions.DeleteOnClose supprime le fichier dès la fermeture du flux (succès comme échec).
            string tempPath = Path.Combine(Path.GetTempPath(), $"atlas-bulk-{job.Id.Value:N}.zip");
            await using var zipStream = new FileStream(
                tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            var tally = new BulkDownloadTally();
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string rawSiren in job.SirenList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Result<Siren> parsed = Siren.Create(rawSiren);
                    if (parsed.IsFailure)
                    {
                        continue;
                    }
                    BulkDownloadTally sirenTally =
                        await AppendCompanyDocumentsAsync(archive, parsed.Value, access.Value!, cancellationToken);
                    tally.Add(sirenTally);
                }
            }

            // Rien d'archivé alors qu'au moins un SIREN ou une pièce a échoué : une archive vide passerait pour
            // « aucun document » alors que c'est une panne (INPI indisponible, compte non habilité…).
            if (tally.Archived == 0 && tally.Failed > 0)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "Bulk download : job {JobId} en échec, aucune pièce archivée ({Failed} échec(s)).",
                        job.Id.Value, tally.Failed);
                }
                job.MarkAsFailed(NothingArchivedMessage(tally), clock.UtcNow);
                jobs.Update(job);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                return Result.Ok();
            }

            if (tally.Archived == 0 && tally.Confidential > 0 && logger.IsEnabled(LogLevel.Warning))
            {
                // Archive vide légitime (seulement des pièces non publiques), mais à surveiller : c'est aussi la
                // signature d'une valeur de « confidentiality » réelle différente de la doc (règle fail-safe).
                logger.LogWarning(
                    "Bulk download : job {JobId} sans pièce publique "
                    + "({Confidential} pièce(s) confidentielle(s) écartée(s)).",
                    job.Id.Value, tally.Confidential);
            }

            zipStream.Position = 0;
            string archiveKey = $"bulk/{job.Id.Value:N}.zip";
            await storage.SaveAsync(archiveKey, zipStream, "application/zip", cancellationToken);

            job.MarkAsReady(archiveKey, clock.UtcNow);
            jobs.Update(job);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(ex, "Bulk download : echec sur le job {JobId}.", job.Id.Value);
            }
            job.MarkAsFailed(ex.Message, clock.UtcNow);
            jobs.Update(job);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
    }

    /// <summary>
    /// Archive les pièces publiques d'un SIREN, en best-effort : un échec — erreur métier ou exception inattendue
    /// du provider (hors annulation du job) — n'écarte que la pièce ou le SIREN concerné, journalisé en Warning.
    /// Une erreur d'écriture de l'archive, elle, fait échouer le job (archive inutilisable).
    /// </summary>
    private async Task<BulkDownloadTally> AppendCompanyDocumentsAsync(
        ZipArchive archive,
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct)
    {
        var tally = new BulkDownloadTally();

        Result<IReadOnlyList<CompanyAttachment>> attachmentsResult;
        try
        {
            attachmentsResult = await companyProvider.GetAttachmentsAsync(siren, credentials, ct);
        }
        catch (Exception ex) when (IsNotJobCancellation(ex, ct))
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    ex,
                    "Bulk download : liste des pièces du SIREN {Siren} en échec (exception), SIREN ignoré.",
                    siren.Value);
            }
            tally.RecordFailure(error: null);
            return tally;
        }

        if (attachmentsResult.IsFailure)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Bulk download : liste des pièces du SIREN {Siren} en échec ({ErrorCode}), SIREN ignoré.",
                    siren.Value, attachmentsResult.Error!.Code);
            }
            tally.RecordFailure(attachmentsResult.Error);
            return tally;
        }

        foreach (CompanyAttachment attachment in attachmentsResult.Value!)
        {
            ct.ThrowIfCancellationRequested();

            // Fail-safe : une pièce non publique n'entre jamais dans l'archive (le provider la refuserait aussi).
            if (attachment.IsConfidential)
            {
                tally.RecordConfidential();
                continue;
            }

            Result<AttachmentContent> contentResult;
            try
            {
                contentResult = await companyProvider.DownloadAttachmentAsync(siren, attachment, credentials, ct);
            }
            catch (Exception ex) when (IsNotJobCancellation(ex, ct))
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        ex,
                        "Bulk download : pièce {AttachmentId} ({AttachmentType}) du SIREN {Siren} ignorée (exception).",
                        attachment.Id, attachment.Type, siren.Value);
                }
                tally.RecordFailure(error: null);
                continue;
            }

            if (contentResult.IsFailure)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "Bulk download : pièce {AttachmentId} ({AttachmentType}) du SIREN {Siren} ignorée ({ErrorCode}).",
                        attachment.Id, attachment.Type, siren.Value, contentResult.Error!.Code);
                }
                tally.RecordFailure(contentResult.Error);
                continue;
            }

            await using Stream source = contentResult.Value!.Stream;
            string safeName = SanitizeFileName(contentResult.Value!.FileName);
            ZipArchiveEntry entry = archive.CreateEntry($"{siren.Value}/{safeName}", CompressionLevel.Optimal);
            await using Stream entryStream = entry.Open();
            await source.CopyToAsync(entryStream, ct);
            tally.RecordArchived();
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Bulk download : SIREN {Siren} — {Archived} pièce(s) archivée(s), "
                + "{Confidential} confidentielle(s) écartée(s), {Failed} en échec.",
                siren.Value, tally.Archived, tally.Confidential, tally.Failed);
        }
        return tally;
    }

    /// <summary>Seule l'annulation du job interrompt la boucle ; toute autre exception est un échec local.</summary>
    private static bool IsNotJobCancellation(Exception exception, CancellationToken ct) =>
        exception is not OperationCanceledException || !ct.IsCancellationRequested;

    /// <summary>Message du job en échec, complété par la première erreur métier rencontrée.</summary>
    private static string NothingArchivedMessage(BulkDownloadTally tally)
    {
        string summary = $"Aucun document n'a pu être téléchargé depuis l'INPI ({tally.Failed} échec(s)).";
        return tally.FirstError is { } error ? $"{summary} {error.Message}" : summary;
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string clean = builder.ToString().Trim();
        return clean.Length == 0 ? "document.pdf" : clean;
    }

    /// <summary>Bilan d'exécution (par SIREN, puis cumulé) : pièces archivées, écartées, en échec.</summary>
    private sealed class BulkDownloadTally
    {
        public int Archived { get; private set; }

        /// <summary>Pièces non publiques écartées (fail-safe F-013).</summary>
        public int Confidential { get; private set; }

        /// <summary>Pièces et SIREN (liste en échec) non archivés à cause d'une erreur.</summary>
        public int Failed { get; private set; }

        /// <summary>Première erreur métier rencontrée ; <c>null</c> si les échecs ne sont que des exceptions.</summary>
        public Error? FirstError { get; private set; }

        public void RecordArchived() => Archived++;

        public void RecordConfidential() => Confidential++;

        public void RecordFailure(Error? error)
        {
            Failed++;
            FirstError ??= error;
        }

        public void Add(BulkDownloadTally other)
        {
            Archived += other.Archived;
            Confidential += other.Confidential;
            Failed += other.Failed;
            FirstError ??= other.FirstError;
        }
    }
}
