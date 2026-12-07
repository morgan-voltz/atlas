using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Inpi;
using Atlas.Application.Search;
using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Domain.Search;
using Atlas.Domain.Security;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.GetCompanyBySiren;

/// <summary>
/// Fiche entreprise (F-004) : lue par le lecteur unique, réduite par la politique de diffusion (doc 04 §12.5). Une
/// entité restreinte est renvoyée en 200 avec ses champs masqués (bloc <c>diffusion</c>), jamais refusée : le SIREN
/// et le statut restent communicables.
/// </summary>
internal sealed class GetCompanyBySirenHandler(
    IInpiCredentialsRepository inpiCredentialsRepository,
    ICryptoService cryptoService,
    DiffusableCompanyReader companyReader,
    IPublisher publisher) : IRequestHandler<GetCompanyBySirenQuery, Result<CompanyDto>>
{
    public async Task<Result<CompanyDto>> Handle(GetCompanyBySirenQuery request, CancellationToken cancellationToken)
    {
        Result<Siren> sirenResult = Siren.Create(request.Siren);
        if (sirenResult.IsFailure)
        {
            return Result<CompanyDto>.Fail(sirenResult.Error!);
        }

        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentialsRepository, cryptoService, request.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result<CompanyDto>.Fail(access.Error!);
        }

        Result<UniteLegaleDiffusable> company =
            await companyReader.GetAsync(sirenResult.Value, access.Value!, cancellationToken);
        if (company.IsFailure)
        {
            return Result<CompanyDto>.Fail(company.Error!);
        }

        await publisher.Publish(
            new SearchPerformedNotification(request.UserId, SearchType.CompanyBySiren, sirenResult.Value.Value),
            cancellationToken);

        return Result<CompanyDto>.Ok(CompanyDtoMapper.From(company.Value!));
    }
}
