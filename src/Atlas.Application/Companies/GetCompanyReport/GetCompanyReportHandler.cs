using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Companies.GetCompanyAttachments;
using Atlas.Application.Inpi;
using Atlas.Application.Search;
using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Domain.Search;
using Atlas.Domain.Security;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.GetCompanyReport;

/// <summary>
/// Rapport PDF (F-022) : refusé en <c>companies.diffusion_restreinte</c> quand la vue ne l'autorise pas (mode strict,
/// entité restreinte) ; sinon fiche masquée selon son niveau et pièces listées en best-effort (une liste en échec
/// donne une liste vide, comme avant). Enregistre la consultation dans l'historique comme la fiche (parité).
/// </summary>
internal sealed class GetCompanyReportHandler(
    IInpiCredentialsRepository inpiCredentialsRepository,
    ICryptoService cryptoService,
    DiffusableCompanyReader companyReader,
    IPublisher publisher) : IRequestHandler<GetCompanyReportQuery, Result<CompanyReportDto>>
{
    public async Task<Result<CompanyReportDto>> Handle(
        GetCompanyReportQuery request,
        CancellationToken cancellationToken)
    {
        Result<Siren> sirenResult = Siren.Create(request.Siren);
        if (sirenResult.IsFailure)
        {
            return Result<CompanyReportDto>.Fail(sirenResult.Error!);
        }

        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentialsRepository, cryptoService, request.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result<CompanyReportDto>.Fail(access.Error!);
        }

        Result<UniteLegaleDiffusable> company =
            await companyReader.GetAsync(sirenResult.Value, access.Value!, cancellationToken);
        if (company.IsFailure)
        {
            return Result<CompanyReportDto>.Fail(company.Error!);
        }

        UniteLegaleDiffusable view = company.Value!;
        if (!view.CanRenderReport)
        {
            return Result<CompanyReportDto>.Fail(CompanyErrors.DiffusionRestreinte(view.Siren));
        }

        await publisher.Publish(
            new SearchPerformedNotification(request.UserId, SearchType.CompanyBySiren, sirenResult.Value.Value),
            cancellationToken);

        Result<IReadOnlyList<CompanyAttachmentDto>> attachments = await GetCompanyAttachmentsHandler.ListAsync(
            companyReader, view, access.Value!, cancellationToken);

        return Result<CompanyReportDto>.Ok(new CompanyReportDto(
            CompanyDtoMapper.From(view),
            attachments.IsSuccess ? attachments.Value! : []));
    }
}
