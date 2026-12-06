using System.IO.Compression;
using System.Text;
using Atlas.Application.Companies.Diffusion;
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

/// <summary>
/// Exécution d'un téléchargement en masse (F-014). Pour chaque SIREN, la fiche est lue d'abord : une entreprise hors
/// fiche complète (diffusion restreinte, doc 04 §12.5) ou introuvable est <b>exclue</b> de l'archive, sans liste ni
/// téléchargement, et signalée par une ligne de <c>LISEZMOI.txt</c> à la racine (SIREN seul, jamais un nom).
/// </summary>
internal sealed class RunBulkDownloadHandler(
    IBulkDownloadJobRepository jobs,
    IInpiCredentialsRepository inpiCredentials,
    ICryptoService crypto,
    DiffusableCompanyReader companyReader,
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

                await AppendExclusionNoticeAsync(archive, tally, cancellationToken);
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

        // Fiche d'abord (doc 04 §12.5) : hors fiche complète, aucun document n'est demandé à l'INPI.
        Result<UniteLegaleDiffusable> companyResult;
        try
        {
            companyResult = await companyReader.GetAsync(siren, credentials, ct);
        }
        catch (Exception ex) when (IsNotJobCancellation(ex, ct))
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    ex,
                    "Bulk download : fiche du SIREN {Siren} en échec (exception), SIREN ignoré.",
                    siren.Value);
            }
            tally.RecordFailure(error: null);
            return tally;
        }

        if (companyResult.IsFailure)
        {
            if (companyResult.Error!.Code == "companies.not_found")
            {
                tally.RecordExcluded(siren, BulkExclusion.NotFound);
                return tally;
            }

            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Bulk download : fiche du SIREN {Siren} en échec ({ErrorCode}), SIREN ignoré.",
                    siren.Value, companyResult.Error!.Code);
            }
            tally.RecordFailure(companyResult.Error);
            return tally;
        }

        UniteLegaleDiffusable company = companyResult.Value!;
        if (!company.CanDownloadDocuments)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Bulk download : SIREN {Siren} exclu (diffusion restreinte, niveau {Niveau}).",
                    siren.Value, company.Niveau);
            }
            tally.RecordExcluded(siren, BulkExclusion.DiffusionRestreinte);
            return tally;
        }

        Result<IReadOnlyList<CompanyAttachment>> attachmentsResult;
        try
        {
            attachmentsResult = await companyReader.GetAttachmentsAsync(company, credentials, ct);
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
                contentResult = await companyReader.DownloadAttachmentAsync(company, attachment, credentials, ct);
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

    /// <summary>
    /// <c>LISEZMOI.txt</c> à la racine de l'archive quand au moins un SIREN a été exclu : une ligne par SIREN, avec son
    /// motif. SIREN seul (l'« identifiant au répertoire » que la loi laisse diffuser), jamais une dénomination.
    /// </summary>
    private static async Task AppendExclusionNoticeAsync(
        ZipArchive archive,
        BulkDownloadTally tally,
        CancellationToken ct)
    {
        if (tally.Exclusions.Count == 0)
        {
            return;
        }

        var notice = new StringBuilder();
        notice.AppendLine("Atlas — téléchargement en masse des actes et comptes annuels (F-014)");
        notice.AppendLine();
        notice.AppendLine("Documents non inclus dans cette archive :");
        foreach ((Siren siren, BulkExclusion reason) in tally.Exclusions)
        {
            notice.Append("- ").Append(siren.Value).Append(" : ").AppendLine(reason switch
            {
                BulkExclusion.DiffusionRestreinte =>
                    "diffusion restreinte (statut de diffusion partielle ou non communiqué) ; "
                    + "seul le SIREN est diffusé.",
                _ => "introuvable au Registre national des entreprises.",
            });
        }

        ZipArchiveEntry entry = archive.CreateEntry("LISEZMOI.txt", CompressionLevel.Optimal);
        await using Stream entryStream = entry.Open();
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(notice.ToString());
        await entryStream.WriteAsync(bytes, ct);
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

    private enum BulkExclusion
    {
        DiffusionRestreinte,
        NotFound,
    }

    /// <summary>
    /// Bilan d'exécution (par SIREN, puis cumulé) : pièces archivées, écartées, en échec ; SIREN exclus.
    /// </summary>
    private sealed class BulkDownloadTally
    {
        public int Archived { get; private set; }

        /// <summary>
        /// SIREN exclus de l'archive (diffusion restreinte, introuvable), dans l'ordre de la demande.
        /// </summary>
        public List<(Siren Siren, BulkExclusion Reason)> Exclusions { get; } = [];

        /// <summary>Pièces non publiques écartées (fail-safe F-013).</summary>
        public int Confidential { get; private set; }

        /// <summary>Pièces et SIREN (liste en échec) non archivés à cause d'une erreur.</summary>
        public int Failed { get; private set; }

        /// <summary>Première erreur métier rencontrée ; <c>null</c> si les échecs ne sont que des exceptions.</summary>
        public Error? FirstError { get; private set; }

        public void RecordArchived() => Archived++;

        public void RecordConfidential() => Confidential++;

        public void RecordExcluded(Siren siren, BulkExclusion reason) => Exclusions.Add((siren, reason));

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
            Exclusions.AddRange(other.Exclusions);
        }
    }
}
