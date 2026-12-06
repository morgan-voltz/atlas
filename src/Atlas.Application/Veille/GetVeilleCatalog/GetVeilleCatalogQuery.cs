using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.GetVeilleCatalog;

/// <summary>
/// Catalogue des VeillePacks <b>système</b> proposés à l'utilisateur (F-042). Les packs utilisateurs (F-049)
/// n'y figurent jamais : les packs publiés sont listés par <c>ListPublicMarketplaceQuery</c>.
/// </summary>
public sealed record GetVeilleCatalogQuery : IRequest<Result<IReadOnlyList<VeillePackDto>>>;

public sealed record VeillePackDto(string Code, string Name, string Description, int Version, int SourceCount);
