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
        // refresh tokens compris ; le repository maintient dans la même transaction les compteurs dénormalisés que
        // la cascade ne couvre pas (likes des packs de veille).
        await userRepository.DeleteAsync(userId, cancellationToken);

        // Révocation des access tokens encore valides : l'état « actif » retenu pour valider les sessions est
        // oublié, la requête suivante relit la base (compte absent → 401). Après la suppression : invalider avant
        // laisserait une requête concurrente relire « actif » entre les deux et le re-retenir ; une lecture commencée
        // avant l'invalidation, elle, n'est pas retenue (contrat d'IUserStatusCache.GetOrLoadAsync). Sans
        // annulation : la suppression est déjà effective.
        await statusCache.InvalidateAsync(userId, CancellationToken.None);

        // Idempotent : si le compte n'existe plus, la demande est considérée satisfaite.
        return Result.Ok();
    }
}
