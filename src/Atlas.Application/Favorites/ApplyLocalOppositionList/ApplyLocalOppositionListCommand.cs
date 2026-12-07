using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.ApplyLocalOppositionList;

/// <summary>
/// Applique la <b>liste d'opposition locale</b> (<c>Diffusion:SirensRestreints</c>) aux données conservées (doc 04
/// §12.5.5) : pour chaque SIREN listé et pour tous ses suiveurs, nom de favori retiré, identité des clichés retenue,
/// événements neutralisés, mentions de veille supprimées. Envoyée par l'API à son démarrage, avant toute requête et
/// tout job : une opposition ajoutée à la liste prend effet au redémarrage, sans attendre le rafraîchissement nocturne.
/// Idempotente.
/// </summary>
public sealed record ApplyLocalOppositionListCommand : IRequest<Result<LocalOppositionListSummary>>;

/// <summary>
/// Bilan journalisé au démarrage : compteurs seulement, jamais un SIREN de la liste (son appartenance révélerait une
/// opposition adressée à Atlas).
/// </summary>
/// <param name="Sirens">SIREN de la liste.</param>
/// <param name="FavoritesWithheld">Favoris dont le nom ou l'identité du cliché ont été retirés.</param>
/// <param name="EventsNeutralized">Événements réécrits en libellés neutres.</param>
/// <param name="MentionsRemoved">Mentions de veille supprimées.</param>
/// <param name="UsersSkipped">Suiveurs supprimés pendant l'opération (écritures abandonnées).</param>
public sealed record LocalOppositionListSummary(
    int Sirens,
    int FavoritesWithheld,
    int EventsNeutralized,
    int MentionsRemoved,
    int UsersSkipped);
