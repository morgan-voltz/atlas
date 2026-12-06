using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Inpi;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.GetCompanyAttachments;

/// <summary>
/// Liste des pièces (F-013). La fiche est lue d'abord (2 appels INPI) pour appliquer la politique de diffusion
/// (doc 04 §12.5) : libellés neutres hors fiche complète, refus en mode strict pour une entité restreinte
/// (<c>companies.diffusion_restreinte</c>), SIREN inconnu en <c>companies.not_found</c>. Une fiche en échec bloque la
/// liste (fail-closed).
/// </summary>
internal sealed class GetCompanyAttachmentsHandler(
    IInpiCredentialsRepository inpiCredentialsRepository,
    ICryptoService cryptoService,
    DiffusableCompanyReader companyReader)
    : IRequestHandler<GetCompanyAttachmentsQuery, Result<IReadOnlyList<CompanyAttachmentDto>>>
{
    public async Task<Result<IReadOnlyList<CompanyAttachmentDto>>> Handle(
        GetCompanyAttachmentsQuery request,
        CancellationToken cancellationToken)
    {
        Result<Siren> sirenResult = Siren.Create(request.Siren);
        if (sirenResult.IsFailure)
        {
            return Result<IReadOnlyList<CompanyAttachmentDto>>.Fail(sirenResult.Error!);
        }

        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentialsRepository, cryptoService, request.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result<IReadOnlyList<CompanyAttachmentDto>>.Fail(access.Error!);
        }

        Result<UniteLegaleDiffusable> company =
            await companyReader.GetAsync(sirenResult.Value, access.Value!, cancellationToken);
        if (company.IsFailure)
        {
            return Result<IReadOnlyList<CompanyAttachmentDto>>.Fail(company.Error!);
        }

        return await ListAsync(companyReader, company.Value!, access.Value!, cancellationToken);
    }

    /// <summary>Pièces d'une fiche déjà lue, mappées en DTO (partagé avec le rapport PDF).</summary>
    internal static async Task<Result<IReadOnlyList<CompanyAttachmentDto>>> ListAsync(
        DiffusableCompanyReader companyReader,
        UniteLegaleDiffusable company,
        InpiAccessCredentials access,
        CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<CompanyAttachment>> attachments =
            await companyReader.GetAttachmentsAsync(company, access, cancellationToken);
        if (attachments.IsFailure)
        {
            return Result<IReadOnlyList<CompanyAttachmentDto>>.Fail(attachments.Error!);
        }

        IReadOnlyList<CompanyAttachmentDto> dto = [.. attachments.Value!
            .Select(a => new CompanyAttachmentDto(
                a.Id,
                a.Type.ToString(),
                a.Name,
                a.DepositedAt,
                a.SizeBytes,
                a.IsConfidential,
                IsDownloadable: company.CanDownloadDocuments && !a.IsConfidential && a.Type != AttachmentType.Other))];

        return Result<IReadOnlyList<CompanyAttachmentDto>>.Ok(dto);
    }
}
