using Atlas.Domain.Common;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Notifications.RegisterDevice;

internal sealed class RegisterDeviceHandler(
    IDeviceRegistrationRepository devices,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork) : IRequestHandler<RegisterDeviceCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(RegisterDeviceCommand request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return Result<Guid>.Fail(DeviceRegistrationErrors.InvalidToken);
        }

        if (!DevicePlatformParser.TryParse(request.Platform, out DevicePlatform platform))
        {
            return Result<Guid>.Fail(DeviceRegistrationErrors.InvalidPlatform(request.Platform ?? string.Empty));
        }

        // Forme du token selon la plateforme (docs/17 §14) : déjà refusée par le validateur (400 validation.failed) ;
        // ce filet évite qu'un appel sans validateur ne lève l'ArgumentException de DeviceRegistration.Register (500).
        string token = request.Token.Trim();
        if (!DeviceRegistration.IsWellFormedToken(platform, token))
        {
            return Result<Guid>.Fail(DeviceRegistrationErrors.InvalidToken);
        }

        var userId = new UserId(request.UserId);
        DateTimeOffset now = clock.UtcNow;

        Guid id = await RegisterAsync(request, token, userId, platform, now, cancellationToken);

        // Course : le même token enregistré au même instant (requête envoyée deux fois, deux comptes sur le même
        // appareil) a passé la même lecture ; l'index unique garde l'enregistrement validé le premier. On rejoue une
        // fois sur l'état relu : simple « touch » s'il est à ce compte, transfert sinon (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.DeviceRegistrationToken], cancellationToken)
            is not null)
        {
            id = await RegisterAsync(request, token, userId, platform, now, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result<Guid>.Ok(id);
    }

    /// <summary>
    /// Prépare, sans enregistrer, l'enregistrement du token (normalisé par l'appelant) pour le compte (relu à
    /// chaque appel) ; rend son identifiant.
    /// </summary>
    private async Task<Guid> RegisterAsync(
        RegisterDeviceCommand request,
        string token,
        UserId userId,
        DevicePlatform platform,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Upsert sur le token : si le client renvoie le même token (refresh, re-install), on touche au lieu de doublonner.
        DeviceRegistration? existing = await devices.GetByTokenAsync(token, cancellationToken);
        if (existing is not null && existing.UserId == userId)
        {
            existing.Touch(now);
            return existing.Id.Value;
        }

        if (existing is not null)
        {
            // Token encore enregistré par un AUTRE compte : un autre compte s'est connecté sur cet appareil depuis.
            // Le token appartient au compte connecté (unicité globale) : l'ancien enregistrement est retiré —
            // l'appareil ne reçoit plus les notifications de l'ancien compte — et un enregistrement neuf est créé,
            // sans rien reprendre de l'ancien (identifiant, étiquette, dates). Réponse identique à un premier
            // enregistrement : rien ne révèle au compte courant que ce token était connu, ni de quel compte.
            // Suppression ensembliste, pas celle de l'entité lue : si l'enregistrement a disparu entre-temps (compte
            // effacé, appareil retiré, token mort nettoyé), il n'y a plus rien à supprimer, et pas d'erreur 500.
            await devices.DeleteByTokenOfOtherUsersAsync(token, userId, cancellationToken);
        }

        var registration = DeviceRegistration.Register(userId, platform, request.Token, request.Label, now);
        await devices.AddAsync(registration, cancellationToken);
        return registration.Id.Value;
    }
}
