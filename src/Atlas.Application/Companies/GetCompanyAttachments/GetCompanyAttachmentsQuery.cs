using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.GetCompanyAttachments;

public sealed record GetCompanyAttachmentsQuery(Guid UserId, string Siren)
    : IRequest<Result<IReadOnlyList<CompanyAttachmentDto>>>;

/// <summary>Pièce déposée au RNE (F-013), telle que la politique de diffusion la laisse voir (doc 04 §12.5).</summary>
/// <param name="Name">Libellé INPI en fiche complète ; libellé neutre (« Acte », « Comptes annuels »…) sinon.</param>
/// <param name="IsDownloadable">
/// Téléchargeable par <c>/companies/{siren}/attachments/{id}/download</c> : pièce publique, de famille connue, d'une
/// entreprise en fiche complète.
/// </param>
public sealed record CompanyAttachmentDto(
    string Id,
    string Type,
    string Name,
    DateOnly? DepositedAt,
    long? SizeBytes,
    bool IsConfidential,
    bool IsDownloadable = false);
