using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Inpi;
using Atlas.Application.Search;
using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Domain.Search;
using Atlas.Domain.Security;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Companies.SearchCompaniesByName;

/// <summary>
/// Recherche par nom (F-005) : les résultats que la politique de diffusion exclut (entrepreneurs individuels en
/// diffusion restreinte ; toute entité restreinte en mode strict) sont retirés avant tout mapping (doc 04 §12.5).
/// </summary>
internal sealed class SearchCompaniesByNameHandler(
    IInpiCredentialsRepository inpiCredentialsRepository,
    ICryptoService cryptoService,
    DiffusableCompanyReader companyReader,
    IPublisher publisher)
    : IRequestHandler<SearchCompaniesByNameQuery, Result<PagedResult<CompanySummaryDto>>>
{
    public async Task<Result<PagedResult<CompanySummaryDto>>> Handle(
        SearchCompaniesByNameQuery request,
        CancellationToken cancellationToken)
    {
        Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
            inpiCredentialsRepository, cryptoService, request.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result<PagedResult<CompanySummaryDto>>.Fail(access.Error!);
        }

        var query = new CompanySearchQuery(request.Term, request.Page, request.PageSize);

        Result<PagedResult<CompanySummaryDiffusable>> search =
            await companyReader.SearchAsync(query, access.Value!, cancellationToken);
        if (search.IsFailure)
        {
            return Result<PagedResult<CompanySummaryDto>>.Fail(search.Error!);
        }

        PagedResult<CompanySummaryDiffusable> page = search.Value!;
        IReadOnlyList<CompanySummaryDto> items = [.. page.Items.Select(CompanyDtoMapper.From)];

        await publisher.Publish(
            new SearchPerformedNotification(request.UserId, SearchType.CompanyByName, request.Term),
            cancellationToken);

        var dto = new PagedResult<CompanySummaryDto>(items, page.Page, page.PageSize, page.TotalCount);
        return Result<PagedResult<CompanySummaryDto>>.Ok(dto);
    }
}
