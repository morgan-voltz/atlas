using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.ApplyVeillePack;

internal sealed class ApplyVeillePackHandler(
    IVeillePackRepository packRepository,
    IVeillePackEnrollmentRepository enrollmentRepository,
    VeillePackEnroller enroller,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ApplyVeillePackCommand, Result<ApplyVeillePackResult>>
{
    public async Task<Result<ApplyVeillePackResult>> Handle(
        ApplyVeillePackCommand request,
        CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string code = VeillePack.NormalizeCode(request.PackCode);

        // Applicable : pack système, pack publié, ou brouillon dont l'appelant est l'auteur (F-049). Le brouillon
        // d'un autre utilisateur ou un pack désactivé reçoit la même réponse qu'un code inconnu.
        VeillePack? pack = await packRepository.GetByCodeAsync(code, cancellationToken);
        if (pack is null || !pack.IsVisibleTo(userId))
        {
            return Result<ApplyVeillePackResult>.Fail(VeilleErrors.VeillePackNotFound);
        }

        int added = await EnrollAsync(userId, pack, cancellationToken);

        // Course : une application simultanée du même pack (double clic) — ou un abonnement simultané à l'une de ses
        // sources — a passé les mêmes lectures ; l'index unique garde l'inscription ou l'abonnement validé le premier.
        // Application idempotente : on la rejoue une fois sur l'état relu, qui inclut ces lignes ; un second conflit,
        // qui exigerait une troisième requête au même instant, reste une erreur (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync(
                [UniqueConstraint.VeillePackEnrollmentUserPack, UniqueConstraint.VeilleSubscriptionUserSource],
                cancellationToken) is not null)
        {
            added = await EnrollAsync(userId, pack, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result<ApplyVeillePackResult>.Ok(new ApplyVeillePackResult(pack.Code, pack.Name, added, pack.Version));
    }

    /// <summary>
    /// Prépare, sans enregistrer, l'inscription au pack (créée ou synchronisée) et les abonnements manquants ; rend le
    /// nombre d'abonnements ajoutés. Relit l'inscription à chaque appel.
    /// </summary>
    private async Task<int> EnrollAsync(UserId userId, VeillePack pack, CancellationToken cancellationToken)
    {
        VeillePackEnrollment? enrollment = await enrollmentRepository.GetAsync(userId, pack.Id, cancellationToken);
        bool isNew = enrollment is null;
        enrollment ??= VeillePackEnrollment.Create(userId, pack.Id, pack.Version, clock.UtcNow);

        int added = await enroller.BringUpToDateAsync(userId, pack, enrollment, cancellationToken);

        if (isNew)
        {
            await enrollmentRepository.AddAsync(enrollment, cancellationToken);
        }
        else
        {
            enrollmentRepository.Update(enrollment);
        }

        return added;
    }
}
