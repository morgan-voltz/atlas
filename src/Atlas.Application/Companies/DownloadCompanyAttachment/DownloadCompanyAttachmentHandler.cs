using Atlas.Application.Inpi;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.DownloadCompanyAttachment;

/// <summary>
/// Téléchargement unitaire d'une pièce (F-013). L'identifiant reçu est <b>résolu côté serveur</b> dans la liste
/// des pièces de l'entreprise avant tout téléchargement :
/// <list type="bullet">
/// <item>la famille (acte / bilan), qui choisit la route INPI, vient de la source et non du client ;</item>
/// <item>la règle de confidentialité (fail-safe) s'applique à l'identique à la liste et au téléchargement ;</item>
/// <item>une pièce absente de la liste du SIREN demandé (inconnue, supprimée, ou d'une autre entreprise) est
/// refusée en 404 — l'API n'est pas un proxy vers n'importe quel document INPI.</item>
/// </list>
/// Coût : un appel INPI de liste en plus par téléchargement unitaire.
/// </summary>
internal sealed class DownloadCompanyAttachmentHandler(
    IInpiCredentialsRepository inpiCredentialsRepository,
    ICryptoService cryptoService,
    ICompanyDataProvider companyDataProvider)
    : IRequestHandler<DownloadCompanyAttachmentQuery, Result<AttachmentContent>>
{
    public async Task<Result<AttachmentContent>> Handle(
        DownloadCompanyAttachmentQuery request,
        CancellationToken cancellationToken)
    {
        Result<Siren> sirenResult = Siren.Create(request.Siren);
        if (sirenResult.IsFailure)
        {
            return Result<AttachmentContent>.Fail(sirenResult.Error!);
        }

        if (string.IsNullOrWhiteSpace(request.AttachmentId))
        {
            return Result<AttachmentContent>.Fail(AttachmentErrors.NotFound);
        }

        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentialsRepository, cryptoService, request.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result<AttachmentContent>.Fail(access.Error!);
        }

        Result<IReadOnlyList<CompanyAttachment>> attachments =
            await companyDataProvider.GetAttachmentsAsync(sirenResult.Value, access.Value!, cancellationToken);
        if (attachments.IsFailure)
        {
            return Result<AttachmentContent>.Fail(attachments.Error!);
        }

        string attachmentId = request.AttachmentId.Trim();
        CompanyAttachment? attachment = attachments.Value!
            .FirstOrDefault(candidate => string.Equals(candidate.Id, attachmentId, StringComparison.Ordinal));
        if (attachment is null)
        {
            return Result<AttachmentContent>.Fail(AttachmentErrors.NotFound);
        }

        if (attachment.IsConfidential)
        {
            return Result<AttachmentContent>.Fail(AttachmentErrors.Confidential);
        }

        return await companyDataProvider.DownloadAttachmentAsync(
            sirenResult.Value, attachment, access.Value!, cancellationToken);
    }
}
