using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Users.Sessions;

/// <summary>
/// Vérifie que la session portée par un access token (JWT signé et non expiré) peut encore être honorée :
/// le compte doit exister et être actif. Envoyée à chaque requête authentifiée par la validation du jeton
/// (<c>Atlas.Api</c>) ; échec <c>users.session_revoked</c> sinon.
/// </summary>
public sealed record ValidateSessionQuery(Guid UserId) : IRequest<Result>;
