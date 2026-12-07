using System.Diagnostics.CodeAnalysis;
using System.Text;
using Atlas.Domain.Common;
using Atlas.Domain.Users;

namespace Atlas.Domain.Notifications;

/// <summary>
/// Token de notification push enregistré pour un device d'un utilisateur (F-020).
/// Un user peut avoir N devices (téléphone Android + iPhone + PC portable + macOS).
/// Le token est fourni par la plateforme (FCM/APNs/WNS) et change parfois — il est mis
/// à jour par un POST /devices (upsert sur le token). Unique globalement, il appartient au compte
/// connecté sur l'appareil : si un autre compte s'y connecte, son enregistrement remplace celui de
/// l'ancien compte (cf. <c>RegisterDeviceHandler</c>).
/// Sa forme dépend de la plateforme (<see cref="IsWellFormedToken"/>, <c>docs/17</c> §14) : le serveur s'en sert
/// pour adresser l'envoi (URL WNS, chemin APNs) avec ses propres identifiants de service push.
/// </summary>
public sealed class DeviceRegistration : Entity<DeviceRegistrationId>
{
    public const int MaxTokenLength = 4096;
    public const int MaxLabelLength = 128;

    /// <summary>
    /// Domaine des ChannelUri WNS. Microsoft (« Windows Push Notification Services (WNS) overview ») : le service doit
    /// vérifier que le ChannelUri utilise le domaine <c>notify.windows.com</c> et ne jamais pousser vers un autre
    /// domaine ; le sous-domaine change et n'entre pas dans la validation.
    /// </summary>
    public const string WnsChannelDomain = "notify.windows.com";

    /// <summary>
    /// Longueur maximale d'un token APNs, en chiffres hexadécimaux (100 octets) : Apple ne fige pas la taille des
    /// tokens (32 octets aujourd'hui), on borne large.
    /// </summary>
    public const int MaxApnsTokenLength = 200;

    private DeviceRegistration()
        : base(default)
    {
        // Réhydratation EF Core.
    }

    private DeviceRegistration(
        DeviceRegistrationId id,
        UserId userId,
        DevicePlatform platform,
        string token,
        string? label,
        DateTimeOffset registeredAt)
        : base(id)
    {
        UserId = userId;
        Platform = platform;
        Token = token;
        Label = label;
        RegisteredAt = registeredAt;
        LastSeenAt = registeredAt;
    }

    public UserId UserId { get; private set; }

    public DevicePlatform Platform { get; private set; }

    public string Token { get; private set; } = null!;

    /// <summary>Étiquette lisible facultative (« iPhone de Morgan »).</summary>
    public string? Label { get; private set; }

    public DateTimeOffset RegisteredAt { get; private set; }

    public DateTimeOffset LastSeenAt { get; private set; }

    public static DeviceRegistration Register(
        UserId userId,
        DevicePlatform platform,
        string token,
        string? label,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        string normalizedToken = token.Trim();
        if (normalizedToken.Length > MaxTokenLength)
        {
            throw new ArgumentException($"Token push trop long (>{MaxTokenLength} caractères).", nameof(token));
        }

        if (!IsWellFormedToken(platform, normalizedToken))
        {
            // Jamais le token dans le message : l'exception finirait dans les journaux.
            throw new ArgumentException($"Token push mal formé pour la plateforme {platform}.", nameof(token));
        }

        string? normalizedLabel = label?.Trim();
        if (!string.IsNullOrEmpty(normalizedLabel) && normalizedLabel.Length > MaxLabelLength)
        {
            normalizedLabel = normalizedLabel[..MaxLabelLength];
        }

        return new DeviceRegistration(
            DeviceRegistrationId.New(),
            userId,
            platform,
            normalizedToken,
            normalizedLabel,
            now);
    }

    /// <summary>Marque le device comme actif (le client a poussé un nouveau token / a rafraîchi).</summary>
    public void Touch(DateTimeOffset now) => LastSeenAt = now;

    /// <summary>
    /// Vrai si <paramref name="token"/> a la forme attendue pour <paramref name="platform"/> (<c>docs/17</c> §14) :
    /// <list type="bullet">
    /// <item>WNS : ChannelUri officiel (<see cref="TryParseWnsChannelUri"/>) — le serveur y envoie son jeton d'accès
    /// WNS ;</item>
    /// <item>APNs (iOS, macOS) : token hexadécimal (<see cref="IsApnsDeviceToken"/>) — il est inséré dans le chemin
    /// de l'envoi (<c>/3/device/{token}</c>) ;</item>
    /// <item>FCM : chaîne opaque non vide — transmise dans le corps JSON de l'envoi, jamais dans l'URL.</item>
    /// </list>
    /// Le token est vérifié tel quel : les appelants passent sa forme normalisée (<c>Trim</c>), celle qui est
    /// enregistrée. Une plateforme non définie n'admet aucun token.
    /// </summary>
    public static bool IsWellFormedToken(DevicePlatform platform, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        return platform switch
        {
            DevicePlatform.FcmAndroid => true,
            DevicePlatform.ApnsIos or DevicePlatform.MacOsApns => IsApnsDeviceToken(token),
            DevicePlatform.WindowsWns => TryParseWnsChannelUri(token, out _),
            _ => false,
        };
    }

    /// <summary>
    /// Lit un ChannelUri WNS et ne le rend que s'il désigne bien WNS (<see cref="IsWnsChannelUri"/>). L'appelant
    /// envoie à l'<see cref="Uri"/> rendue, celle qui a été vérifiée — sans relire la chaîne autrement.
    /// </summary>
    public static bool TryParseWnsChannelUri(string? token, [NotNullWhen(true)] out Uri? channelUri)
    {
        channelUri = null;
        if (string.IsNullOrWhiteSpace(token)
            || token.Length > MaxTokenLength
            || !Uri.TryCreate(token, UriKind.Absolute, out Uri? parsed)
            || !IsWnsChannelUri(parsed))
        {
            return false;
        }

        channelUri = parsed;
        return true;
    }

    /// <summary>
    /// Vrai si <paramref name="uri"/> est un ChannelUri WNS : <c>https</c> sur le port par défaut, sans identifiants
    /// ni fragment, hôte DNS (jamais une IP littérale) <b>en ASCII</b>, égal à <see cref="WnsChannelDomain"/> ou à l'un
    /// de ses sous-domaines — comparaison par libellés entiers. Aucune autre destination ne reçoit le jeton d'accès WNS
    /// du serveur : ni adresse interne, ni métadonnées cloud, ni domaine tiers.
    /// <para>
    /// Règle totale : elle répond <c>false</c>, jamais par une exception (<c>docs/17</c> §14). L'hôte est lu tel que
    /// <see cref="Uri"/> l'a analysé (<see cref="Uri.Host"/>), sans conversion IDNA : <see cref="Uri.IdnHost"/> lève une
    /// <see cref="UriFormatException"/> sur des hôtes Unicode que <see cref="Uri"/> accepte pourtant (U+200D, « ／ »,
    /// « ‥ »…), ce qui faisait répondre 500 à <c>POST /devices</c> et bloquait toute la diffusion WNS d'un compte
    /// portant une telle ligne. Les ChannelUri émis par Microsoft sont en ASCII : un hôte Unicode (homographe, piège de
    /// normalisation) est refusé ; en ASCII, la comparaison sans casse ne replie que <c>A</c>–<c>Z</c>.
    /// </para>
    /// </summary>
    public static bool IsWnsChannelUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0
            || uri.Fragment.Length > 0
            || uri.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        string host = uri.Host;
        if (!Ascii.IsValid(host))
        {
            return false;
        }

        return host.Equals(WnsChannelDomain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + WnsChannelDomain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Vrai si <paramref name="token"/> est un token d'appareil APNs : octets en hexadécimal (nombre pair de chiffres,
    /// au plus <see cref="MaxApnsTokenLength"/>), seule forme qu'accepte l'API APNs dans <c>/3/device/{token}</c>.
    /// Exclut donc tout caractère qui réécrirait l'URL de l'envoi (<c>/</c>, <c>?</c>, <c>#</c>, <c>%</c>, <c>.</c>).
    /// </summary>
    public static bool IsApnsDeviceToken(string? token) =>
        !string.IsNullOrEmpty(token)
        && token.Length <= MaxApnsTokenLength
        && token.Length % 2 == 0
        && token.All(char.IsAsciiHexDigit);
}
