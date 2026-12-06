using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.RemoveCompanyFavorite;

/// <summary>
/// Retrait d'un favori (F-017) avec ses <b>données dérivées</b> (doc 04 §12.5) : cliché F-019, événements de la
/// timeline et mentions de veille. Aucune n'a de raison d'être conservée quand l'utilisateur ne suit plus l'entreprise
/// (orphelines, elles restaient stockées sans limite et alimentaient l'Accueil et les règles F-046).
/// </summary>
internal sealed class RemoveCompanyFavoriteHandler(
    ICompanyFavoriteRepository favorites,
    ICompanyFavoriteSnapshotRepository snapshots,
    IFavoriteEventRepository events,
    IFeedItemFavoriteMatchRepository mentions,
    IUnitOfWork unitOfWork) : IRequestHandler<RemoveCompanyFavoriteCommand, Result>
{
    public async Task<Result> Handle(RemoveCompanyFavoriteCommand request, CancellationToken cancellationToken)
    {
        Result<Siren> parsed = Siren.Create(request.SirenValue);
        if (parsed.IsFailure)
        {
            return Result.Fail(CompanyFavoriteErrors.InvalidSiren(request.SirenValue));
        }

        Siren siren = parsed.Value;
        var userId = new UserId(request.UserId);

        CompanyFavorite? favorite = await favorites.GetByUserAndSirenAsync(userId, siren, cancellationToken);
        if (favorite is null)
        {
            return Result.Fail(CompanyFavoriteErrors.NotFavorite(siren.Value));
        }

        // Suppressions ensemblistes immédiates (idempotentes), puis favori et cliché dans l'unité de travail.
        await mentions.RemoveForUserAndSirenAsync(userId, siren, cancellationToken);
        await events.RemoveForUserAndSirenAsync(userId, siren, cancellationToken);

        CompanyFavoriteSnapshot? snapshot = await snapshots.GetCurrentAsync(userId, siren, cancellationToken);
        if (snapshot is not null)
        {
            await snapshots.RemoveAsync(snapshot, cancellationToken);
        }

        await favorites.RemoveAsync(favorite, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Ok();
    }
}
