using System.Data.Common;
using Atlas.Api.Endpoints;
using Atlas.Application.Users.Sessions;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Security;

/// <summary>
/// Filet de sécurité (défense en profondeur) de la révocation de session. La validation du jeton
/// (<see cref="SessionValidationJwtBearerEvents"/>) refuse déjà en 401 le jeton d'un compte supprimé, mais un
/// compte peut disparaître <em>après</em> cette validation : suppression concurrente pendant une requête déjà
/// authentifiée, ou état « actif » encore retenu par le cache d'une autre instance. L'écriture qui suit échoue
/// alors : insertion d'une ligne liée au compte (violation de clé étrangère vers <c>users</c>, SQLSTATE 23503) ou
/// mise à jour / suppression d'une ligne déjà chargée puis effacée en cascade (aucune ligne touchée :
/// <see cref="DbUpdateConcurrencyException"/>). Plutôt qu'un 500, la session est revérifiée en base : si elle est
/// bien révoquée, la requête reçoit le même 401 que si le jeton avait été refusé en amont ; sinon l'exception est
/// relancée telle quelle (vrai défaut : comportement inchangé).
/// </summary>
/// <remarks>
/// Ne couvre que les requêtes authentifiées (il faut le <c>sub</c> pour revérifier la session) : les chemins
/// anonymes d'émission de jetons (login, refresh, vérification 2FA) restent hors filet (cf.
/// <c>docs/17-audit-securite-perf.md</c> §10).
/// </remarks>
internal sealed class RevokedSessionMiddleware(RequestDelegate next, ILogger<RevokedSessionMiddleware> logger)
{
    // SQLSTATE PostgreSQL « foreign_key_violation ».
    private const string ForeignKeyViolation = "23503";

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception exception) when (IsWriteOnVanishedRows(exception)
                                          && !context.Response.HasStarted
                                          && context.User.TryGetUserId(out Guid userId))
        {
            if (!await IsSessionRevokedAsync(context, userId))
            {
                throw;
            }

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Écriture refusée en 401 : session de l'utilisateur {UserId} révoquée pendant la requête.",
                    userId);
            }

            // Mêmes statut et en-tête que le challenge JwtBearer d'un jeton refusé (RFC 6750 §3.1). Les en-têtes
            // déjà posés en amont (sécurité, CORS) sont conservés : la réponse n'a pas commencé.
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
        }
    }

    private static async Task<bool> IsSessionRevokedAsync(HttpContext context, Guid userId)
    {
        IServiceProvider services = context.RequestServices;

        // L'état retenu pour ce compte est suspect (supprimé ailleurs) : on l'oublie pour relire la base, ce qui
        // assainit aussi le cache de cette instance pour les requêtes suivantes.
        await services.GetRequiredService<IUserStatusCache>()
            .InvalidateAsync(new UserId(userId), CancellationToken.None);

        Result session = await services.GetRequiredService<ISender>()
            .Send(new ValidateSessionQuery(userId), context.RequestAborted);
        return session.IsFailure;
    }

    /// <summary>
    /// Échec d'écriture typique d'une ligne disparue entre la lecture et l'enregistrement : clé étrangère violée
    /// (fournisseur, via <see cref="DbException.SqlState"/> pour ne pas dépendre de Npgsql) ou mise à jour qui ne
    /// touche aucune ligne (levée par EF Core lui-même, sans SQLSTATE). Seul symptôme : la cause (compte effacé ou
    /// vrai défaut) est tranchée ensuite par la relecture de la session.
    /// </summary>
    private static bool IsWriteOnVanishedRows(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateConcurrencyException or DbException { SqlState: ForeignKeyViolation })
            {
                return true;
            }
        }

        return false;
    }
}

internal static class RevokedSessionMiddlewareExtensions
{
    /// <summary>
    /// À placer après <c>UseAuthentication</c> / <c>UseAuthorization</c> : lit l'utilisateur authentifié.
    /// </summary>
    public static IApplicationBuilder UseRevokedSessionGuard(this IApplicationBuilder app) =>
        app.UseMiddleware<RevokedSessionMiddleware>();
}
