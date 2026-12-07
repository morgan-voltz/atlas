using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Messaging.Push;

/// <summary>
/// Clients HTTP du push (F-020, <c>docs/17</c> §14) : noms et durcissement communs.
/// <para>
/// Chaque client porte son <b>propre nom</b>. Enregistrés sans nom
/// (<c>AddHttpClient&lt;IPlatformPushDispatcher, …&gt;</c>), les trois dispatchers prenaient le nom calculé d'après
/// l'interface, « IPlatformPushDispatcher », et partageaient un seul client nommé dont les configurations
/// s'additionnaient : l'adresse de base APNs, posée en dernier, s'appliquait aussi à FCM, dont l'envoi était adressé à
/// <c>api.push.apple.com</c> avec le jeton OAuth Google — aucun push Android n'aboutissait, et une réponse 404 était
/// lue comme un token mort (appareil supprimé).
/// </para>
/// </summary>
internal static class PushHttpClients
{
    public const string Fcm = "push-fcm";
    public const string FcmToken = "push-fcm-token";
    public const string Apns = "push-apns";
    public const string Wns = "push-wns";
    public const string WnsToken = "push-wns-token";

    /// <summary>
    /// Durcit un client HTTP du push (envoi ou échange de jeton) :
    /// <list type="bullet">
    /// <item>aucune redirection suivie : une requête et son corps (toast, assertion signée, secret client) ne repartent
    /// jamais vers une destination non vérifiée — .NET retire l'en-tête <c>Authorization</c> d'une requête redirigée,
    /// mais réémet le corps et les autres en-têtes ; une réponse 3xx est traitée comme un échec ;</item>
    /// <item>pas de cookies ;</item>
    /// <item>journalisation HTTP réduite à l'hôte (<see cref="PushHttpClientLogger"/>) à la place des journaux par
    /// défaut d'IHttpClientFactory, qui écrivent l'URI de chaque requête (niveau Information, portée comprise) — dont
    /// le token d'appareil APNs (<c>/3/device/{token}</c>) et le ChannelUri WNS. Retirés à la source, ils ne dépendent
    /// ni du fournisseur de journaux (Serilog ignore les filtres Microsoft.Extensions.Logging), ni de la configuration,
    /// ni du masquage de la requête que .NET applique par défaut mais qu'un interrupteur global désactive
    /// (<c>System.Net.Http.DisableUriRedaction</c>).</item>
    /// </list>
    /// </summary>
    public static IHttpClientBuilder HardenForPush(this IHttpClientBuilder builder, string platform) =>
        builder
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            })
            .RemoveAllLoggers()
            .AddLogger(provider => new PushHttpClientLogger(
                provider.GetRequiredService<ILogger<PushHttpClientLogger>>(),
                platform));

    /// <summary>
    /// N'émet une requête que vers une destination de la plateforme (<see cref="PushEndpointGuardHandler"/>) : dernier
    /// rempart, au niveau HTTP, contre l'envoi d'un identifiant de service push (jeton OAuth FCM, JWT APNs, jeton WNS)
    /// à un autre hôte, quoi que fasse le code appelant ou la configuration du client.
    /// </summary>
    public static IHttpClientBuilder RestrictToPushEndpoints(
        this IHttpClientBuilder builder,
        string platform,
        Func<Uri, bool> isAllowedEndpoint) =>
        builder.AddHttpMessageHandler(() => new PushEndpointGuardHandler(platform, isAllowedEndpoint));
}
