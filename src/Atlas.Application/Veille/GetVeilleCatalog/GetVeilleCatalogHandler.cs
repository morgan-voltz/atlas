using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.GetVeilleCatalog;

internal sealed class GetVeilleCatalogHandler(IVeillePackRepository packRepository)
    : IRequestHandler<GetVeilleCatalogQuery, Result<IReadOnlyList<VeillePackDto>>>
{
    public async Task<Result<IReadOnlyList<VeillePackDto>>> Handle(
        GetVeilleCatalogQuery request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<VeillePack> packs = await packRepository.GetActiveSystemPacksAsync(cancellationToken);

        // Défense en profondeur : le catalogue F-042 n'expose que les packs système actifs, même si le
        // repository en renvoyait d'autres. Les packs utilisateurs publiés ont leur propre catalogue
        // (GET /veille/packs/community) et un brouillon n'est visible que de son auteur (/mine/authored).
        IReadOnlyList<VeillePackDto> dtos = packs
            .Where(pack => pack.IsSystemPack && pack.IsActive)
            .Select(pack => new VeillePackDto(pack.Code, pack.Name, pack.Description, pack.Version, pack.SourceIds.Count))
            .ToList();

        return Result<IReadOnlyList<VeillePackDto>>.Ok(dtos);
    }
}
