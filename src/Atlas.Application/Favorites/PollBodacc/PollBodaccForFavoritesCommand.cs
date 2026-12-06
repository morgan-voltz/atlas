using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Favorites.PollBodacc;

/// <summary>Récupère les annonces BODACC publiées récemment pour les SIREN favoris (F-048). Idempotent.</summary>
public sealed record PollBodaccForFavoritesCommand(int LookbackDays = 30, int MaxResultsPerSiren = 50)
    : IRequest<Result<BodaccPollSummary>>;

/// <summary>
/// Bilan d'un passage, journalisé par le job. <paramref name="EventsCreated"/> ne compte que les événements
/// enregistrés ; <paramref name="UsersSkipped"/> compte les comptes supprimés pendant le passage, dont les événements
/// ont été abandonnés (<c>PerUserSaver</c>, <c>docs/17</c> §11).
/// </summary>
public sealed record BodaccPollSummary(int SirensQueried, int SirensFailed, int EventsCreated, int UsersSkipped);
