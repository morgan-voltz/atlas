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

        if (!Enum.TryParse<DevicePlatform>(request.Platform, ignoreCase: true, out DevicePlatform platform))
        {
            return Result<Guid>.Fail(DeviceRegistrationErrors.InvalidPlatform(request.Platform ?? string.Empty));
        }

        var userId = new UserId(request.UserId);
        DateTimeOffset now = clock.UtcNow;

        // Upsert sur le token : si le client renvoie le même token (refresh, re-install), on touche au lieu de doublonner.
        string token = request.Token.Trim();
        DeviceRegistration? existing = await devices.GetByTokenAsync(token, cancellationToken);
        if (existing is not null && existing.UserId == userId)
        {
            existing.Touch(now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<Guid>.Ok(existing.Id.Value);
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
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result<Guid>.Ok(registration.Id.Value);
    }
}
