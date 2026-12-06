using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Users.Privacy;

internal sealed class DeleteAccountHandler(IUserRepository userRepository, IUserStatusCache statusCache)
    : IRequestHandler<DeleteAccountCommand, Result>
{
    public async Task<Result> Handle(DeleteAccountCommand request, CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);

        // Effacement (RGPD art. 17) : la suppression de l'utilisateur cascade sur toutes ses données liées,
        // refresh tokens compris.
        await userRepository.DeleteAsync(userId, cancellationToken);

        // Révocation des access tokens encore valides : l'état « actif » retenu pour valider les sessions est
        // oublié, la requête suivante relit la base (compte absent → 401). Après la suppression (sinon une requête
        // concurrente pourrait re-retenir l'état actif) et sans annulation : la suppression est déjà effective.
        await statusCache.InvalidateAsync(userId, CancellationToken.None);

        // Idempotent : si le compte n'existe plus, la demande est considérée satisfaite.
        return Result.Ok();
    }
}
