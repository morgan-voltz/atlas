using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Inpi.Common;

/// <summary>
/// Lecture défensive des corps de réponse 2xx de l'INPI (RNE, <c>sso/login</c>, PI). L'INPI — ou un équipement placé
/// devant lui (WAF, passerelle) — peut répondre 200 avec un corps inexploitable : vide, page HTML, JSON tronqué,
/// valeur JSON d'un autre type que le contrat, jeu de caractères inconnu. Ce n'est jamais une exception (HTTP 500) :
/// l'appelant en fait <c>InpiErrors.Unavailable</c> (502), comme pour une panne de l'INPI.
/// <para>
/// Chaque rejet est journalisé en <c>Warning</c> avec de quoi diagnostiquer — opération (route sans aucune valeur :
/// ni SIREN, ni terme recherché, ni identifiant), statut, type et taille du contenu, position de l'erreur JSON — mais
/// <b>jamais le corps</b> (jeton de <c>sso/login</c>, données personnelles des dirigeants) <b>ni l'exception</b>, dont
/// le message peut citer un extrait du corps. Les identifiants INPI ne transitent pas par ici.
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
        + "{CharSet}) — INPI traité comme indisponible.";

    private const string UnexpectedBodyTemplate =
        "INPI {Operation} : réponse hors contrat (HTTP {StatusCode}, {MediaType}, {ContentLength} octets ; "
        + "attendu : {Expected}) — INPI traité comme indisponible.";

    /// <summary>
    /// Désérialise le corps JSON d'une réponse INPI. <c>Readable</c> vaut <c>false</c> si le corps est illisible (rejet
    /// déjà journalisé) ; sinon <c>Body</c> porte la valeur lue — <c>null</c> pour un JSON <c>null</c>, que l'appelant
    /// juge selon son contrat.
    /// </summary>
    public static async Task<(bool Readable, T? Body)> TryReadJsonAsync<T>(
        HttpResponseMessage response,
        ILogger logger,
        string operation,
        CancellationToken ct)
    {
        try
        {
            return (true, await response.Content.ReadFromJsonAsync<T>(ct));
        }
        catch (JsonException exception)
        {
            // Corps vide, page HTML, JSON tronqué, ou valeur JSON d'un autre type que T.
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
        catch (InvalidOperationException exception) when (exception.InnerException is ArgumentException)
        {
            // System.Net.Http.Json ne décode pas un charset de Content-Type inconnu de .NET : il lève une
            // InvalidOperationException (« The character set provided in ContentType is invalid ») causée par une
            // ArgumentException — seul ce cas est capturé, toute autre InvalidOperationException reste un bug à voir.
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    UnknownCharSetTemplate,
                    operation,
                    (int)response.StatusCode,
                    MediaType(response),
                    response.Content.Headers.ContentType?.CharSet);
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

    private static string? MediaType(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType;
}
