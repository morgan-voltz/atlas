using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.MatchFavoritesInFeedItems;

/// <summary>
/// Calcule les mentions des entreprises favorites dans les FeedItems récents (F-047).
/// Exécuté en fin de polling, après le clustering. Idempotent.
/// </summary>
public sealed record MatchFavoritesInFeedItemsCommand(int LookbackDays = 30)
    : IRequest<Result<FavoriteMatchSummary>>;

/// <summary>
/// Bilan d'un passage, journalisé par <c>FeedPollingJob</c>. <paramref name="UsersScanned"/> et
/// <paramref name="ItemsScanned"/> mesurent le travail effectué, y compris pour un compte supprimé pendant le passage ;
/// <paramref name="MatchesCreated"/> ne compte que les mentions enregistrées ; <paramref name="UsersSkipped"/> compte
/// les comptes dont les mentions ont été abandonnées (<c>PerUserSaver</c>, <c>docs/17</c> §11).
/// </summary>
public sealed record FavoriteMatchSummary(int UsersScanned, int ItemsScanned, int MatchesCreated, int UsersSkipped);
