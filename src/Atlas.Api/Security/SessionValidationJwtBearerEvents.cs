using Atlas.Api.Endpoints;
using Atlas.Application.Users.Sessions;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Atlas.Api.Security;

/// <summary>
/// Événements JwtBearer : une fois l'access token validé cryptographiquement (signature, émetteur, audience,
/// durée de vie), vérifie que la session qu'il porte est toujours honorée — compte existant et actif
/// (<see cref="ValidateSessionQuery"/>). Sans ce contrôle, le jeton d'un compte supprimé (RGPD art. 17) ou
/// suspendu restait accepté jusqu'à son expiration (15 min), et toute écriture liée à l'utilisateur échouait
/// en 500 (violation de clé étrangère vers <c>users</c>). En cas de refus, le challenge JwtBearer standard
/// répond 401 avec <c>WWW-Authenticate: Bearer error="invalid_token"</c> (RFC 6750).
/// </summary>
/// <remarks>
/// Résolu par requête via <see cref="JwtBearerOptions.EventsType"/> (enregistré en scoped) pour accéder aux
/// services de la requête (MediatR, <c>DbContext</c>).
/// </remarks>
internal sealed class SessionValidationJwtBearerEvents(
    ISender sender,
    ILogger<SessionValidationJwtBearerEvents> logger) : JwtBearerEvents
{
    public override async Task TokenValidated(TokenValidatedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Tous les jetons émis portent un `sub` (JwtIssuer) ; un jeton signé sans sujet exploitable ne doit
        // pas atteindre un endpoint (le binder CurrentUser suppose ce claim présent).
        if (context.Principal is null || !context.Principal.TryGetUserId(out Guid userId))
        {
            context.Fail("Jeton d'accès sans sujet exploitable.");
            return;
        }

        Result session = await sender.Send(new ValidateSessionQuery(userId), context.HttpContext.RequestAborted);
        if (session.IsFailure)
        {
            // Debug : un client qui rejoue un jeton révoqué (jusqu'à son expiration) le fait à chaque requête, déjà
            // tracée en 401 par le journal des requêtes ; comme pour un jeton expiré, pas de ligne par requête en prod.
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Access token refusé : session révoquée (utilisateur {UserId}).", userId);
            }

            context.Fail(session.Error!.Code);
        }
    }
}
