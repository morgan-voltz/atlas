using Atlas.Application.Veille.ApplyVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.SyncVeillePack;

internal sealed class SyncVeillePackHandler(
    IVeillePackRepository packRepository,
    IVeillePackEnrollmentRepository enrollmentRepository,
    VeillePackEnroller enroller,
    IUnitOfWork unitOfWork)
    : IRequestHandler<SyncVeillePackCommand, Result<ApplyVeillePackResult>>
{
    public async Task<Result<ApplyVeillePackResult>> Handle(
        SyncVeillePackCommand request,
        CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string code = VeillePack.NormalizeCode(request.PackCode);

        // Même règle de visibilité qu'Apply, vérifiée AVANT l'inscription : un adhérent dont le pack a été
        // repassé en brouillon par son auteur (Unpublish) ne peut plus en tirer l'état courant (404, comme un
        // code inconnu) ; ses abonnements déjà créés lui restent.
        VeillePack? pack = await packRepository.GetByCodeAsync(code, cancellationToken);
        if (pack is null || !pack.IsVisibleTo(userId))
        {
            return Result<ApplyVeillePackResult>.Fail(VeilleErrors.VeillePackNotFound);
        }

        VeillePackEnrollment? enrollment = await enrollmentRepository.GetAsync(userId, pack.Id, cancellationToken);
        if (enrollment is null)
        {
            return Result<ApplyVeillePackResult>.Fail(VeilleErrors.VeillePackNotEnrolled);
        }

        int added = await enroller.BringUpToDateAsync(userId, pack, enrollment, cancellationToken);
        enrollmentRepository.Update(enrollment);

        // Course : une synchronisation (ou application) simultanée du même pack — ou un abonnement simultané à l'une
        // de ses sources — a passé les mêmes lectures ; l'index unique garde l'abonnement validé le premier.
        // Synchronisation idempotente : on la rejoue une fois sur l'état relu — inscription comprise, abandonnée avec
        // les écritures en échec (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.VeilleSubscriptionUserSource], cancellationToken)
            is not null)
        {
            enrollment = await enrollmentRepository.GetAsync(userId, pack.Id, cancellationToken);
            if (enrollment is null)
            {
                // Inscription effacée entre-temps (suppression du compte ou du pack, en cascade).
                return Result<ApplyVeillePackResult>.Fail(VeilleErrors.VeillePackNotEnrolled);
            }

            added = await enroller.BringUpToDateAsync(userId, pack, enrollment, cancellationToken);
            enrollmentRepository.Update(enrollment);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result<ApplyVeillePackResult>.Ok(new ApplyVeillePackResult(pack.Code, pack.Name, added, pack.Version));
    }
}
