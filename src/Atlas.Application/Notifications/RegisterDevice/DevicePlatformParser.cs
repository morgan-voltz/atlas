using Atlas.Domain.Notifications;

namespace Atlas.Application.Notifications.RegisterDevice;

/// <summary>
/// Lecture de la plateforme d'un enregistrement d'appareil (F-020) : valeur de <see cref="DevicePlatform"/>, sans
/// distinction de casse. Une valeur numérique non définie (« 42 », que <c>Enum.TryParse</c> accepte) est refusée : la
/// forme du token dépend de la plateforme et ne se vérifie que pour une plateforme connue
/// (<see cref="DeviceRegistration.IsWellFormedToken"/>). Partagée par le validateur et le handler.
/// </summary>
internal static class DevicePlatformParser
{
    public static bool TryParse(string? value, out DevicePlatform platform) =>
        Enum.TryParse(value, ignoreCase: true, out platform) && Enum.IsDefined(platform);
}
