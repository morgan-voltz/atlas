using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.UnlikeVeillePack;

internal sealed class UnlikeVeillePackHandler(
    IVeillePackRepository packRepository,
    IVeillePackLikeRepository likeRepository,
    IUnitOfWork unitOfWork)
    : IRequestHandler<UnlikeVeillePackCommand, Result>
{
    public async Task<Result> Handle(UnlikeVeillePackCommand request, CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string normalizedCode = (request.Code ?? string.Empty).Trim().ToLowerInvariant();

        VeillePack? pack = await packRepository.GetByCodeAsync(normalizedCode, cancellationToken);
        if (pack is null)
        {
            return Result.Fail(VeilleErrors.VeillePackNotFound);
        }

        VeillePackLike? like = await likeRepository.GetAsync(userId, pack.Id, cancellationToken);
        if (like is null)
        {
            // Idempotent (pas liké → succès silencieux) pour un pack visible seulement : un pack invisible
            // (brouillon d'un autre utilisateur, pack désactivé) reste indiscernable d'un code inconnu (F-049).
            return pack.IsVisibleTo(userId) ? Result.Ok() : Result.Fail(VeilleErrors.VeillePackNotFound);
        }

        // Retirer SON like reste possible même si le pack a été dépublié depuis : la ligne appartient à
        // l'appelant et l'opération ne révèle rien qu'il ne sache déjà (il a liké le pack quand il était public).
        await likeRepository.RemoveAsync(like, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Décrément atomique borné à 0 (audit Lot 3, M7), après suppression effective du like.
        await packRepository.DecrementLikesAsync(pack.Id, cancellationToken);
        return Result.Ok();
    }
}
