using System.Buffers;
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
            // Tampon d'une pièce (docs/17 §17) : chaque pièce y est lue en entier avant d'entrer dans l'archive.
            await using FileStream spool = CreateTemporaryFile($"atlas-bulk-{job.Id.Value:N}.part");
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
                    BulkDownloadTally sirenTally = await AppendCompanyDocumentsAsync(
                        archive, spool, parsed.Value, access.Value!, cancellationToken);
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
    /// du provider (hors annulation du job), lecture de la pièce interrompue — n'écarte que la pièce ou le SIREN
    /// concerné, journalisé en Warning. Une erreur d'écriture (tampon ou archive), elle, fait échouer le job (archive
    /// inutilisable).
    /// </summary>
    private async Task<BulkDownloadTally> AppendCompanyDocumentsAsync(
        ZipArchive archive,
        FileStream spool,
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

            // La pièce arrive en flux, borné par le provider (taille, délais) : sa lecture peut échouer en cours
            // de route. Elle est donc lue en entier dans le tampon avant d'entrer dans l'archive — une entrée ZIP ne
            // se retire pas : sans cela, une pièce tronquée y figurerait sous un nom valide.
            AttachmentContent content = contentResult.Value!;
            bool complete;
            await using (content.Stream)
            {
                complete = await TrySpoolAsync(content.Stream, spool, siren, attachment, ct);
            }

            if (!complete)
            {
                tally.RecordFailure(error: null);
                continue;
            }

            string safeName = SanitizeFileName(content.FileName);
            ZipArchiveEntry entry = archive.CreateEntry($"{siren.Value}/{safeName}", CompressionLevel.Optimal);
            await using (Stream entryStream = entry.Open())
            {
                spool.Position = 0;
                await spool.CopyToAsync(entryStream, ct);
            }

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
                    "documents non inclus — diffusion restreinte (statut de diffusion partielle ou non communiqué).",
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

    /// <summary>
    /// Recopie la pièce dans le tampon du job (vidé au préalable). Faux si la lecture de la source a échoué —
    /// coupure, délai ou plafond du provider —, journalisé : la pièce est écartée. Une erreur d'écriture du tampon
    /// (disque plein) remonte, et fait échouer le job comme une erreur d'écriture de l'archive.
    /// </summary>
    private async Task<bool> TrySpoolAsync(
        Stream source,
        FileStream spool,
        Siren siren,
        CompanyAttachment attachment,
        CancellationToken ct)
    {
        spool.SetLength(0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SpoolBufferSize);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(), ct);
                }
                catch (Exception ex) when (IsNotJobCancellation(ex, ct))
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(
                            ex,
                            "Bulk download : pièce {AttachmentId} ({AttachmentType}) du SIREN {Siren} ignorée "
                            + "(lecture interrompue après {BytesRead} octets).",
                            attachment.Id, attachment.Type, siren.Value, spool.Length);
                    }

                    return false;
                }

                if (read == 0)
                {
                    return true;
                }

                await spool.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private const int SpoolBufferSize = 81920;

    /// <summary>Longueur maximale d'un nom d'entrée (hors dossier SIREN) : chemins d'extraction courts.</summary>
    internal const int MaxEntryNameLength = 100;

    private const string FallbackEntryName = "document.pdf";

    /// <summary>
    /// Noms de périphériques réservés par Windows : <c>NUL.pdf</c> ou <c>com1.tar.gz</c> y désignent le périphérique,
    /// pas un fichier, quelle que soit l'extension. Les variantes en exposant (<c>COM¹</c>…) ne passent pas la liste
    /// blanche.
    /// </summary>
    private static readonly HashSet<string> WindowsReservedNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Numbered("COM"), .. Numbered("LPT")],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Nom d'entrée ZIP sûr sur toute plateforme d'extraction, par <b>liste blanche</b> : lettres et chiffres ASCII,
    /// <c>-</c>, <c>_</c> et <c>.</c> ; tout autre caractère devient <c>_</c>.
    /// <see cref="Path.GetInvalidFileNameChars"/> dépend de l'OS qui construit l'archive (sous Linux : seulement
    /// <c>\0</c> et <c>/</c>) : un antislash ou un <c>:</c> passait, séparateur ou lecteur pour un extracteur Windows.
    /// Les points de tête et de queue sont retirés (ni <c>.</c>, ni <c>..</c>, ni fichier caché, ni point final que
    /// Windows supprime) ; un nom de périphérique Windows (<c>CON</c>, <c>NUL</c>, <c>COM1</c>…, avant le premier
    /// point, casse ignorée) est préfixé de <c>_</c> ; un nom vide ou blanc devient <c>document.pdf</c> ; un nom trop
    /// long est tronqué en gardant son extension.
    /// </summary>
    internal static string SanitizeFileName(string name)
    {
        name = name.Trim();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }

        string clean = builder.ToString().Trim('.');
        if (clean.Length == 0)
        {
            return FallbackEntryName;
        }

        // Avant la troncature, qui garde le début du nom : le préfixe y survit.
        int stemEnd = clean.IndexOf('.');
        if (WindowsReservedNames.Contains(stemEnd < 0 ? clean : clean[..stemEnd]))
        {
            clean = "_" + clean;
        }

        if (clean.Length > MaxEntryNameLength)
        {
            // Extension courte (« .pdf ») conservée ; la liste blanche rend Path.GetExtension indépendant de l'OS.
            string extension = Path.GetExtension(clean);
            extension = extension.Length is > 1 and <= 10 ? extension : string.Empty;
            clean = clean[..(MaxEntryNameLength - extension.Length)].TrimEnd('.') + extension;
        }

        return clean;
    }

    /// <summary><c>COM0</c> à <c>COM9</c>, <c>LPT0</c> à <c>LPT9</c>.</summary>
    private static IEnumerable<string> Numbered(string prefix) =>
        Enumerable.Range(0, 10).Select(digit => prefix + digit);

    /// <summary>Fichier temporaire asynchrone, supprimé à sa fermeture (succès comme échec du job).</summary>
    private static FileStream CreateTemporaryFile(string fileName) =>
        new(
            Path.Combine(Path.GetTempPath(), fileName),
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: SpoolBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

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
