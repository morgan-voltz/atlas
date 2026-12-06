using Atlas.Application.Common;
using Atlas.Shared.Result;

namespace Atlas.Api.Endpoints;

/// <summary>
/// Traduit un <see cref="Error"/> métier en réponse HTTP (ProblemDetails) avec le statut approprié.
/// </summary>
internal static class ErrorHttpMapping
{
    public static IResult ToProblem(this Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        // Le code métier est exposé de façon stable et uniforme via l'extension `code` du
        // ProblemDetails (RFC 9457), quel que soit le type d'erreur. Les clients (MAUI, API
        // publique F-028) peuvent s'y fier plutôt que de parser `title`/`type`.
        if (error is ValidationError validation)
        {
            var errors = validation.Failures
                .GroupBy(failure => failure.PropertyName)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(failure => failure.Message).ToArray());

            return Results.ValidationProblem(
                errors,
                detail: error.Message,
                type: error.Code,
                extensions: CodeExtension(error.Code));
        }

        int status = StatusCodeFor(error.Code);
        return Results.Problem(
            detail: error.Message,
            statusCode: status,
            title: error.Code,
            extensions: CodeExtension(error.Code));
    }

    private static Dictionary<string, object?> CodeExtension(string code) =>
        new() { ["code"] = code };

    private static int StatusCodeFor(string code) => code switch
    {
        "users.email_already_in_use" => StatusCodes.Status409Conflict,
        "users.invalid_credentials" => StatusCodes.Status401Unauthorized,
        "users.email_not_verified" => StatusCodes.Status403Forbidden,
        "users.account_locked" => StatusCodes.Status423Locked,
        "users.invalid_refresh_token" => StatusCodes.Status401Unauthorized,
        // Défensif : aujourd'hui jamais renvoyé en corps (une session révoquée est refusée par le challenge JwtBearer,
        // sans ProblemDetails) ; un endpoint qui le renverrait un jour répondrait 401, pas le 400 par défaut.
        "users.session_revoked" => StatusCodes.Status401Unauthorized,
        "users.not_found" => StatusCodes.Status404NotFound,
        "users.two_factor_already_enabled" => StatusCodes.Status409Conflict,
        "users.two_factor_not_enabled" => StatusCodes.Status409Conflict,
        "users.two_factor_setup_not_started" => StatusCodes.Status409Conflict,
        "users.invalid_two_factor_code" => StatusCodes.Status401Unauthorized,
        "users.invalid_two_factor_challenge" => StatusCodes.Status401Unauthorized,
        // Lien d'email (vérification, réinitialisation) invalide ou expiré : 400 délibéré, pas 401. Le jeton est une
        // donnée de la requête, pas une authentification HTTP de son émetteur (endpoints anonymes, aucun défi
        // WWW-Authenticate possible, RFC 9110 §15.5.2), et les clients lisent 401 comme « session expirée » : le client
        // web relance alors un refresh, rejoue la requête puis rend « unauthorized » au lieu du code métier.
        "users.invalid_verification_token" => StatusCodes.Status400BadRequest,
        "users.invalid_password_reset_token" => StatusCodes.Status400BadRequest,
        "inpi.invalid_credentials" => StatusCodes.Status400BadRequest,
        "inpi.api_access_not_allowed" => StatusCodes.Status403Forbidden,
        "inpi.unavailable" => StatusCodes.Status502BadGateway,
        "inpi.not_connected" => StatusCodes.Status409Conflict,
        "inpi.credentials_unreadable" => StatusCodes.Status409Conflict,
        "companies.invalid_siren" => StatusCodes.Status400BadRequest,
        "companies.not_found" => StatusCodes.Status404NotFound,
        "companies.attachment_not_found" => StatusCodes.Status404NotFound,
        "companies.attachment_confidential" => StatusCodes.Status403Forbidden,
        "companies.diffusion_restreinte" => StatusCodes.Status403Forbidden,
        "trademarks.not_found" => StatusCodes.Status404NotFound,
        "trademarks.image_not_found" => StatusCodes.Status404NotFound,
        "patents.invalid_publication_number" => StatusCodes.Status400BadRequest,
        "patents.not_found" => StatusCodes.Status404NotFound,
        "patents.empty_search" => StatusCodes.Status400BadRequest,
        "veille.subscription_not_found" => StatusCodes.Status404NotFound,
        "veille.veille_pack_not_found" => StatusCodes.Status404NotFound,
        "veille.feed_item_not_found" => StatusCodes.Status404NotFound,
        "veille.feed_rule_not_found" => StatusCodes.Status404NotFound,
        "veille.veille_pack_not_public" => StatusCodes.Status404NotFound,
        "veille.already_subscribed" => StatusCodes.Status409Conflict,
        "veille.veille_pack_not_enrolled" => StatusCodes.Status409Conflict,
        "veille.subscription_limit_reached" => StatusCodes.Status409Conflict,
        "veille.veille_pack_immutable" => StatusCodes.Status409Conflict,
        "veille.veille_pack_code_already_used" => StatusCodes.Status409Conflict,
        "veille.source_blocked" => StatusCodes.Status403Forbidden,
        "veille.veille_pack_forbidden" => StatusCodes.Status403Forbidden,
        "veille.fetch_failed" => StatusCodes.Status502BadGateway,
        "favorites.company_already_favorite" => StatusCodes.Status409Conflict,
        "favorites.company_not_favorite" => StatusCodes.Status404NotFound,
        "favorites.invalid_siren" => StatusCodes.Status400BadRequest,
        "favorites.trademark_already_favorite" => StatusCodes.Status409Conflict,
        "favorites.trademark_not_favorite" => StatusCodes.Status404NotFound,
        "favorites.invalid_deposit_number" => StatusCodes.Status400BadRequest,
        "favorites.patent_already_favorite" => StatusCodes.Status409Conflict,
        "favorites.patent_not_favorite" => StatusCodes.Status404NotFound,
        "favorites.invalid_publication_number" => StatusCodes.Status400BadRequest,
        "devices.not_found" => StatusCodes.Status404NotFound,
        "devices.invalid_token" => StatusCodes.Status400BadRequest,
        "devices.invalid_platform" => StatusCodes.Status400BadRequest,
        "downloads.empty_sirens" => StatusCodes.Status400BadRequest,
        "downloads.too_many_sirens" => StatusCodes.Status400BadRequest,
        "downloads.invalid_siren" => StatusCodes.Status400BadRequest,
        "downloads.not_found" => StatusCodes.Status404NotFound,
        "downloads.not_ready" => StatusCodes.Status409Conflict,
        "downloads.expired" => StatusCodes.Status410Gone,
        // veille.feed_unreachable / veille.invalid_feed_source / veille.invalid_veille_pack
        // restent en 400 (URL/saisie utilisateur invalide) via le défaut.
        _ => StatusCodes.Status400BadRequest,
    };
}
