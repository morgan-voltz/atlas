using System.Text;
using Atlas.Domain.Notifications;

namespace Atlas.Infrastructure.Messaging.Push;

/// <summary>
/// Destinations autorisées des envois push, par plateforme (F-020, <c>docs/17</c> §14). Hôtes fixes pour FCM et APNs ;
/// pour WNS, chaque appareil a son ChannelUri, restreint au domaine <c>notify.windows.com</c>
/// (<see cref="DeviceRegistration.IsWnsChannelUri"/>). Toujours <c>https</c>, port par défaut, sans identifiants.
/// </summary>
internal static class PushEndpoints
{
    public const string FcmHost = "fcm.googleapis.com";
    public const string ApnsHost = "api.push.apple.com";
    public const string ApnsSandboxHost = "api.sandbox.push.apple.com";

    public static readonly Uri FcmBaseAddress = new($"https://{FcmHost}");
    public static readonly Uri ApnsBaseAddress = new($"https://{ApnsHost}");
    public static readonly Uri ApnsSandboxBaseAddress = new($"https://{ApnsSandboxHost}");

    public static bool IsFcm(Uri uri) => IsHttpsHost(uri, FcmHost);

    public static bool IsApns(Uri uri) => IsHttpsHost(uri, ApnsHost) || IsHttpsHost(uri, ApnsSandboxHost);

    public static bool IsWns(Uri uri) => DeviceRegistration.IsWnsChannelUri(uri);

    /// <summary>
    /// Hôte lu sans conversion IDNA (<see cref="Uri.Host"/>, en ASCII seulement), comme pour WNS : <see cref="Uri.IdnHost"/>
    /// lève une <see cref="UriFormatException"/> sur certains hôtes Unicode, et la garde doit refuser, pas lever.
    /// </summary>
    private static bool IsHttpsHost(Uri uri, string host) =>
        uri.IsAbsoluteUri
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && Ascii.IsValid(uri.Host)
        && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
}
