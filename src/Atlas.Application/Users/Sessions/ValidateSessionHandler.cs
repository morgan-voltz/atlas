using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Users.Sessions;

internal sealed class ValidateSessionHandler(IUserRepository userRepository, IUserStatusCache statusCache)
    : IRequestHandler<ValidateSessionQuery, Result>
{
    public async Task<Result> Handle(ValidateSessionQuery request, CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);

        // Appelé à chaque requête authentifiée : l'état du compte est retenu brièvement (cache court invalidé à la
        // suppression du compte) plutôt que relu en base à chaque appel.
        UserStatus? status = await statusCache.GetOrLoadAsync(
            userId,
            ct => userRepository.GetStatusAsync(userId, ct),
            cancellationToken);

        // Compte absent (effacé, RGPD art. 17) ou plus actif (suspendu…) : un jeton encore valide
        // cryptographiquement ne suffit plus, la session est révoquée.
        return status is { } current && current.AllowsSession()
            ? Result.Ok()
            : Result.Fail(UserErrors.SessionRevoked);
    }
}
