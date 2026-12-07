using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Domain.Companies;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.ApplyLocalOppositionList;

internal sealed class ApplyLocalOppositionListHandler(
    DiffusionSettings settings,
    StoredIdentityWithholder withholder)
    : IRequestHandler<ApplyLocalOppositionListCommand, Result<LocalOppositionListSummary>>
{
    public async Task<Result<LocalOppositionListSummary>> Handle(
        ApplyLocalOppositionListCommand request,
        CancellationToken cancellationToken)
    {
        List<Siren> sirens = [.. settings.SirensRestreints];
        StoredIdentityWithholding withheld = await withholder.WithholdAsync(sirens, cancellationToken);

        return Result<LocalOppositionListSummary>.Ok(new LocalOppositionListSummary(
            sirens.Count,
            withheld.FavoritesWithheld,
            withheld.EventsNeutralized,
            withheld.MentionsRemoved,
            withheld.UsersSkipped));
    }
}
