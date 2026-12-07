using Atlas.Domain.Notifications;

namespace Atlas.Application.Notifications.RegisterDevice;

/// <summary>
/// Lecture de la plateforme d'un enregistrement d'appareil (F-020) : le <b>nom</b> d'une valeur de
/// <see cref="DevicePlatform"/> (contrat de <c>POST /devices</c>, <c>docs/11</c>), sans distinction de casse, espaces de
/// début et de fin ignorés. <c>Enum.TryParse</c> accepte bien davantage : une valeur numérique, non définie (« 42 ») ou
/// définie (« 3 » = <see cref="DevicePlatform.WindowsWns"/>), et une liste séparée par des virgules, combinée par un OU
/// binaire (« FcmAndroid, ApnsIos » = 1 | 2 = <see cref="DevicePlatform.WindowsWns"/>). Seuls les noms sont acceptés :
/// la forme du token dépend de la plateforme (<see cref="DeviceRegistration.IsWellFormedToken"/>) et la plateforme
/// enregistrée doit être celle que le client a nommée. Partagée par le validateur et le handler.
/// </summary>
internal static class DevicePlatformParser
{
    public static bool TryParse(string? value, out DevicePlatform platform)
    {
        string? candidate = value?.Trim();
        foreach (string name in Enum.GetNames<DevicePlatform>())
        {
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
            {
                platform = Enum.Parse<DevicePlatform>(name);
                return true;
            }
        }

        platform = default;
        return false;
    }
}
