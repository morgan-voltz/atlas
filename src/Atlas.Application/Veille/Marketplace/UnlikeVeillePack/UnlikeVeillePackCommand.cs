using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.UnlikeVeillePack;

/// <summary>
/// Retire un like communautaire (F-049). Idempotent sur un pack visible. L'appelant peut toujours retirer
/// <b>son</b> like, même si le pack a été repassé en brouillon depuis ; sans like, un pack invisible répond
/// <c>veille.veille_pack_not_found</c> comme un code inconnu.
/// </summary>
public sealed record UnlikeVeillePackCommand(Guid UserId, string Code) : IRequest<Result>;
