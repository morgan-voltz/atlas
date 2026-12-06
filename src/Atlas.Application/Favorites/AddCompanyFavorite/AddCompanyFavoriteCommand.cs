using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.AddCompanyFavorite;

/// <summary>
/// Ajout d'une entreprise favorite (F-017). Aucun nom n'est accepté du client : la dénomination conservée est relue
/// côté serveur et soumise à la politique de diffusion (doc 04 §12.5).
/// </summary>
public sealed record AddCompanyFavoriteCommand(Guid UserId, string SirenValue) : IRequest<Result>;
