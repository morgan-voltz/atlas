using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.GetMyCompanyFavorites;

/// <summary>
/// Liste des favoris entreprises (F-017), source aussi de l'export CSV (F-021). Nom servi = nom validé par la politique
/// de diffusion (<see cref="DiffusionPolicy.ValidatedName"/>) : jamais celui d'un SIREN de la liste d'opposition locale
/// (doc 04 §12.5.4).
/// </summary>
internal sealed class GetMyCompanyFavoritesHandler(ICompanyFavoriteRepository favorites, DiffusionPolicy policy)
    : IRequestHandler<GetMyCompanyFavoritesQuery, Result<IReadOnlyList<CompanyFavoriteDto>>>
{
    public async Task<Result<IReadOnlyList<CompanyFavoriteDto>>> Handle(
        GetMyCompanyFavoritesQuery request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CompanyFavorite> items =
            await favorites.GetByUserAsync(new UserId(request.UserId), cancellationToken);

        IReadOnlyList<CompanyFavoriteDto> dto = items
            .OrderByDescending(favorite => favorite.AddedAt)
            .Select(favorite => new CompanyFavoriteDto(
                favorite.Siren.Value,
                policy.ValidatedName(favorite),
                favorite.AddedAt))
            .ToList();

        return Result<IReadOnlyList<CompanyFavoriteDto>>.Ok(dto);
    }
}
