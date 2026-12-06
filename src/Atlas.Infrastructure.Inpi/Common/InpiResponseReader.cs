using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Inpi.Common;

/// <summary>
/// Lecture défensive des corps de réponse 2xx de l'INPI (RNE, <c>sso/login</c>, PI). L'INPI — ou un équipement placé
/// devant lui (WAF, passerelle) — peut répondre 200 avec un corps inexploitable : vide, page HTML, JSON tronqué,
/// valeur JSON d'un autre type que le contrat, jeu de caractères inconnu ou non pris en charge, chaîne non décodable
/// (UTF-8 invalide, surrogate UTF-16 isolé). Ce n'est jamais une exception (HTTP 500) : l'appelant en fait
/// <c>InpiErrors.Unavailable</c> (502), comme pour une panne de l'INPI.
/// <para>
/// Chaque rejet est journalisé en <c>Warning</c> avec de quoi diagnostiquer — opération (route sans aucune valeur :
/// ni SIREN, ni terme recherché, ni identifiant), statut, type, jeu de caractères et taille du contenu, position de
/// l'erreur JSON — mais <b>jamais une valeur du corps</b> (jeton de <c>sso/login</c>, données personnelles des
/// dirigeants) <b>ni l'exception</b>, dont le message peut citer un extrait du corps. Seule nuance : le chemin de
/// l'erreur JSON (<c>JsonPath</c>) est fait de noms de propriétés et d'index — ceux du contrat, ou le nom d'une
/// propriété inconnue d'un DTO typé quand l'erreur survient dans sa valeur. Les identifiants INPI ne transitent pas
/// par ici.
/// </para>
/// </summary>
internal static class InpiResponseReader
{
    private const string UnreadableTemplate =
        "INPI {Operation} : corps de réponse illisible (HTTP {StatusCode}, {MediaType}, {ContentLength} octets ; "
        + "JSON invalide à {JsonPath}, ligne {LineNumber}, octet {BytePositionInLine}) "
        + "— INPI traité comme indisponible.";

    private const string UnknownCharSetTemplate =
        "INPI {Operation} : corps de réponse illisible (HTTP {StatusCode}, {MediaType}, jeu de caractères inconnu "
        + "ou non pris en charge {CharSet}) — INPI traité comme indisponible.";

    private const string UndecodableStringTemplate =
        "INPI {Operation} : corps de réponse illisible (HTTP {StatusCode}, {MediaType}, jeu de caractères {CharSet}, "
        + "{ContentLength} octets ; chaîne JSON non décodable : UTF-8 invalide ou surrogate UTF-16 isolé) "
        + "— INPI traité comme indisponible.";

    private const string UnexpectedBodyTemplate =
        "INPI {Operation} : réponse hors contrat (HTTP {StatusCode}, {MediaType}, {ContentLength} octets ; "
        + "attendu : {Expected}) — INPI traité comme indisponible.";

    /// <summary>
    /// Désérialise le corps JSON d'une réponse INPI. <c>Readable</c> vaut <c>false</c> si le corps est illisible (rejet
    /// déjà journalisé) ; sinon <c>Body</c> porte la valeur lue — <c>null</c> pour un JSON <c>null</c>, que l'appelant
    /// juge selon son contrat. Un <see cref="JsonElement"/> n'a pas encore décodé ses chaînes : son mapping passe par
    /// <see cref="TryMap{TResult}"/>.
    /// </summary>
    public static async Task<(bool Readable, T? Body)> TryReadJsonAsync<T>(
        HttpResponseMessage response,
        ILogger logger,
        string operation,
        CancellationToken ct)
    {
        if (!HasDecodableCharSet(response))
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    UnknownCharSetTemplate,
                    operation,
                    (int)response.StatusCode,
                    MediaType(response),
                    CharSet(response));
            }

            return (false, default);
        }

        try
        {
            return (true, await response.Content.ReadFromJsonAsync<T>(ct));
        }
        catch (JsonException exception)
        {
            // Corps vide, page HTML, JSON tronqué, valeur JSON d'un autre type que T, ou chaîne non décodable lue par
            // un DTO typé (le désérialiseur la signale lui-même en JsonException).
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    UnreadableTemplate,
                    operation,
                    (int)response.StatusCode,
                    MediaType(response),
                    response.Content.Headers.ContentLength,
                    exception.Path,
                    exception.LineNumber,
                    exception.BytePositionInLine);
            }

            return (false, default);
        }
    }

    /// <summary>
    /// Applique <paramref name="map"/> — lecture d'un corps obtenu par <see cref="TryReadJsonAsync{T}"/> en
    /// <see cref="JsonElement"/> — en traitant comme illisible une chaîne que System.Text.Json ne sait pas décoder.
    /// Le désérialiseur valide la structure du JSON, pas ses chaînes : il ne les décode qu'à la lecture
    /// (<see cref="JsonElement.GetString"/>, nom de propriété échappé comparé par
    /// <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/>). Des octets UTF-8 invalides (texte Latin-1
    /// servi sans charset ou sous <c>charset=utf-8</c>) ou un surrogate UTF-16 isolé (<c>\ud800</c>, emoji tronqué)
    /// lèvent alors une <see cref="InvalidOperationException"/> en plein mapping. <c>Mapped</c> vaut dans ce cas
    /// <c>false</c>, et le rejet est journalisé comme les autres (jamais le corps ni l'exception).
    /// <para>
    /// Seules les exceptions levées par System.Text.Json sont capturées. Les mappers ne lisent un
    /// <see cref="JsonElement"/> qu'après contrôle de son type : c'est le décodage d'une chaîne qui a échoué. Une autre
    /// <see cref="InvalidOperationException"/> levée pendant le mapping (LINQ, domaine…) reste un bug visible.
    /// </para>
    /// </summary>
    public static (bool Mapped, TResult? Value) TryMap<TResult>(
        HttpResponseMessage response,
        ILogger logger,
        string operation,
        Func<TResult> map)
    {
        try
        {
            return (true, map());
        }
        catch (InvalidOperationException exception) when (IsRaisedBySystemTextJson(exception))
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    UndecodableStringTemplate,
                    operation,
                    (int)response.StatusCode,
                    MediaType(response),
                    CharSet(response),
                    response.Content.Headers.ContentLength);
            }

            return (false, default);
        }
    }

    /// <summary>
    /// Journalise un corps lisible mais hors du contrat attendu (<paramref name="expected"/>), que l'appelant traite en
    /// indisponibilité de l'INPI. Même discipline que <see cref="TryReadJsonAsync{T}"/> : jamais le contenu du corps.
    /// </summary>
    public static void LogUnexpectedBody(
        ILogger logger,
        string operation,
        HttpResponseMessage response,
        string expected)
    {
        if (logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                UnexpectedBodyTemplate,
                operation,
                (int)response.StatusCode,
                MediaType(response),
                response.Content.Headers.ContentLength,
                expected);
        }
    }

    /// <summary>
    /// Vrai si le Content-Type n'annonce aucun jeu de caractères, ou un jeu que .NET sait décoder. Même résolution que
    /// System.Net.Http.Json — au plus une paire de guillemets retirée, puis
    /// <see cref="Encoding.GetEncoding(string)"/> —, qui lèverait sinon en pleine lecture : une
    /// <see cref="InvalidOperationException"/> pour un nom inconnu (<c>x-inconnu</c>, <c>windows-1252</c> sans
    /// fournisseur de pages de codes), une <see cref="NotSupportedException"/> pour UTF-7 (désactivé depuis .NET 5).
    /// Le contrôle préalable évite de capturer ces exceptions autour de la désérialisation, où elles pourraient
    /// signaler un bug.
    /// </summary>
    private static bool HasDecodableCharSet(HttpResponseMessage response)
    {
        string? charSet = CharSet(response);
        if (charSet is null)
        {
            return true;
        }

        string name = charSet.Length > 2 && charSet[0] == '"' && charSet[^1] == '"'
            ? charSet[1..^1]
            : charSet;
        try
        {
            _ = Encoding.GetEncoding(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Vrai si l'exception vient de System.Text.Json (décodage d'une chaîne, lecture d'un <see cref="JsonElement"/>),
    /// et non d'un autre code appelé pendant le mapping.
    /// </summary>
    private static bool IsRaisedBySystemTextJson(InvalidOperationException exception) =>
        exception.TargetSite?.Module.Assembly == typeof(JsonElement).Assembly;

    private static string? MediaType(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType;

    private static string? CharSet(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.CharSet;
}
