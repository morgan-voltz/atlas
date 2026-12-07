using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.LikeVeillePack;

internal sealed class LikeVeillePackHandler(
    IVeillePackRepository packRepository,
    IVeillePackLikeRepository likeRepository,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork)
    : IRequestHandler<LikeVeillePackCommand, Result>
{
    public async Task<Result> Handle(LikeVeillePackCommand request, CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string normalizedCode = VeillePack.NormalizeCode(request.Code);

        // Visibilité d'abord (F-049) : le brouillon d'un autre utilisateur doit être indiscernable d'un code
        // inconnu — répondre « not_public » révélerait son existence.
        VeillePack? pack = await packRepository.GetByCodeAsync(normalizedCode, cancellationToken);
        if (pack is null || !pack.IsVisibleTo(userId))
        {
            return Result.Fail(VeilleErrors.VeillePackNotFound);
        }

        // Pack visible mais hors marketplace (pack système, ou brouillon de l'appelant) : non likable.
        if (pack.Visibility != VeillePackVisibility.Public)
        {
            return Result.Fail(VeilleErrors.VeillePackNotPublic);
        }

        if (await likeRepository.ExistsAsync(userId, pack.Id, cancellationToken))
        {
            // Idempotent : déjà liké → succès sans double-comptage.
            return Result.Ok();
        }

        var like = VeillePackLike.Create(pack.Id, userId, clock.UtcNow);
        await likeRepository.AddAsync(like, cancellationToken);

        // Course (double clic) : un like simultané du même compte a passé le même contrôle. L'index unique n'en garde
        // qu'un, et seule la requête qui l'a enregistré incrémente → même succès idempotent (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.VeillePackLikeUserPack], cancellationToken)
            is not null)
        {
            return Result.Ok();
        }

        // Incrément atomique APRÈS la persistance du like (audit Lot 3, M7) : le compteur ne bouge que
        // si la ligne de like a bien été créée, et sans lost update entre likes concurrents.
        await packRepository.IncrementLikesAsync(pack.Id, cancellationToken);
        return Result.Ok();
    }
}
