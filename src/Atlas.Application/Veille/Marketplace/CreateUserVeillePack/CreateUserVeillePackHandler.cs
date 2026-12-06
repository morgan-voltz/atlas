using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.CreateUserVeillePack;

internal sealed class CreateUserVeillePackHandler(
    IVeillePackRepository packRepository,
    IVeilleSubscriptionRepository subscriptionRepository,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork)
    : IRequestHandler<CreateUserVeillePackCommand, Result<VeillePackMarketplaceDto>>
{
    public async Task<Result<VeillePackMarketplaceDto>> Handle(
        CreateUserVeillePackCommand request,
        CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);

        // 1. Invariants du domaine d'abord (code normalisé, bien formé et dans l'espace « u- », nom, description),
        //    déjà vérifiés par le validateur : en défense en profondeur, un code du catalogue système est refusé comme
        //    invalide avant toute lecture du catalogue, jamais en 409 « code déjà pris ».
        Result<VeillePack> created = VeillePack.CreateUserPack(
            userId,
            request.Code,
            request.Name,
            request.Description ?? string.Empty,
            clock.UtcNow);

        if (created.IsFailure)
        {
            return Result<VeillePackMarketplaceDto>.Fail(created.Error!);
        }

        VeillePack pack = created.Value!;

        // 2. Code unique au catalogue (System + User packs), sur le code normalisé par le domaine.
        if (await packRepository.ExistsByCodeAsync(pack.Code, cancellationToken))
        {
            return Result<VeillePackMarketplaceDto>.Fail(VeilleErrors.VeillePackCodeAlreadyUsed);
        }

        // 3. Résolution des subscriptionIds en FeedSourceIds, restreinte aux abonnements de l'utilisateur.
        IReadOnlyList<VeilleSubscription> userSubscriptions =
            await subscriptionRepository.GetByUserAsync(userId, cancellationToken);

        HashSet<Guid> requestedIds = [.. (request.SubscriptionIds ?? [])];
        var sourceIds = userSubscriptions
            .Where(s => requestedIds.Contains(s.Id.Value))
            .Select(s => s.SourceId)
            .Distinct()
            .ToList();

        if (sourceIds.Count == 0)
        {
            return Result<VeillePackMarketplaceDto>.Fail(
                VeilleErrors.InvalidVeillePack("au moins une source requise (résolue depuis vos abonnements)."));
        }

        pack.SetSources(sourceIds);

        await packRepository.AddAsync(pack, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result<VeillePackMarketplaceDto>.Ok(VeillePackMarketplaceDto.From(pack));
    }
}
