using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.ApplyVeillePack;

/// <summary>
/// Applique un VeillePack à l'utilisateur : s'abonne à toutes ses sources (F-042). Idempotent. Seul un pack
/// <b>visible</b> par l'appelant est applicable (système, publié, ou brouillon dont il est l'auteur — F-049) ;
/// sinon <c>veille.veille_pack_not_found</c>, comme pour un code inconnu.
/// </summary>
public sealed record ApplyVeillePackCommand(Guid UserId, string PackCode) : IRequest<Result<ApplyVeillePackResult>>;

public sealed record ApplyVeillePackResult(string Code, string Name, int SubscriptionsAdded, int Version);
