using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.FavoriteRefresh;

/// <summary>Déclenche un cycle complet de rafraîchissement des favoris (F-019). Idempotent.</summary>
public sealed record RefreshFavoritesCommand : IRequest<Result<FavoriteRefreshSummary>>;

/// <summary>
/// Bilan d'un cycle, journalisé par le job. Les compteurs mesurent le travail effectué, y compris pour un compte
/// supprimé pendant son traitement (ses alertes sont déjà publiées) ; <paramref name="UsersSkipped"/> compte ces
/// comptes, dont les écritures ont été abandonnées (<c>PerUserSaver</c>, <c>docs/17</c> §12).
/// </summary>
public sealed record FavoriteRefreshSummary(
    int UsersProcessed,
    int FavoritesProcessed,
    int FavoritesWithChanges,
    int FavoritesFailed,
    int UsersSkipped);
