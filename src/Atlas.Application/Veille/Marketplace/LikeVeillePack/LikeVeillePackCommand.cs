using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.LikeVeillePack;

/// <summary>
/// Ajoute un like communautaire sur un pack public (F-049). Idempotent : si le user a déjà
/// liké, retourne succès sans incrémenter à nouveau. Pack invisible (brouillon d'autrui, désactivé) :
/// <c>veille.veille_pack_not_found</c> ; pack visible mais non publié : <c>veille.veille_pack_not_public</c>.
/// </summary>
public sealed record LikeVeillePackCommand(Guid UserId, string Code) : IRequest<Result>;
