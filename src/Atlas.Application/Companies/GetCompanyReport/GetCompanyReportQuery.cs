using Atlas.Application.Companies.GetCompanyAttachments;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.GetCompanyReport;

/// <summary>Données du rapport PDF d'une fiche entreprise (F-022), soumises à la politique de diffusion.</summary>
public sealed record GetCompanyReportQuery(Guid UserId, string Siren) : IRequest<Result<CompanyReportDto>>;

/// <summary>
/// Fiche (vue de la politique de diffusion) et pièces listées (best-effort, libellés neutres si restreinte).
/// </summary>
public sealed record CompanyReportDto(CompanyDto Company, IReadOnlyList<CompanyAttachmentDto> Attachments);
