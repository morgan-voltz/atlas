using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.UnpublishVeillePack;

internal sealed class UnpublishVeillePackHandler(
    IVeillePackRepository packRepository,
    IUnitOfWork unitOfWork)
    : IRequestHandler<UnpublishVeillePackCommand, Result<VeillePackMarketplaceDto>>
{
    public async Task<Result<VeillePackMarketplaceDto>> Handle(
        UnpublishVeillePackCommand request,
        CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string normalizedCode = (request.Code ?? string.Empty).Trim().ToLowerInvariant();

        VeillePack? pack = await packRepository.GetByCodeAsync(normalizedCode, cancellationToken);
        if (pack is null)
        {
            return Result<VeillePackMarketplaceDto>.Fail(VeilleErrors.VeillePackNotFound);
        }

        // Réservé à l'auteur : 403 sur un pack visible d'autrui (système, publié), 404 sur un brouillon
        // d'autrui ou un pack désactivé pour ne pas en révéler l'existence (F-049).
        Result authorized = pack.EnsureAuthoredBy(userId);
        if (authorized.IsFailure)
        {
            return Result<VeillePackMarketplaceDto>.Fail(authorized.Error!);
        }

        // Effet sur les adhérents tiers : le pack sort du catalogue communautaire et de leur GET /mine ;
        // Apply / Sync leur répondent 404. Leurs abonnements déjà créés et leur inscription (dormante) sont
        // conservés — rien n'est supprimé chez eux, et une republication rétablit l'accès.
        Result unpublished = pack.Unpublish();
        if (unpublished.IsFailure)
        {
            return Result<VeillePackMarketplaceDto>.Fail(unpublished.Error!);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result<VeillePackMarketplaceDto>.Ok(VeillePackMarketplaceDto.From(pack));
    }
}
