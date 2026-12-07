using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Favorites.PollBodacc;

internal sealed class PollBodaccForFavoritesHandler(
    ICompanyFavoriteRepository favorites,
    IFavoriteEventRepository events,
    IBodaccProvider bodacc,
    IDateTimeProvider clock,
    PerUserSaver userSaver,
    ILogger<PollBodaccForFavoritesHandler> logger,
    DiffusionPolicy policy)
    : IRequestHandler<PollBodaccForFavoritesCommand, Result<BodaccPollSummary>>
{
    /// <summary>Étape nommée dans la journalisation d'un compte ignoré (<see cref="PerUserSaver"/>).</summary>
    private const string Operation = "bodacc-polling";

    public async Task<Result<BodaccPollSummary>> Handle(
        PollBodaccForFavoritesCommand request,
        CancellationToken cancellationToken)
    {
        DateTimeOffset since = clock.UtcNow.AddDays(-request.LookbackDays);

        IReadOnlyList<CompanyFavorite> all = await favorites.GetAllAsync(cancellationToken);

        // Déduplique les appels BODACC : un SIREN suivi par plusieurs users → un seul appel API.
        var bySiren = all
            .GroupBy(f => f.Siren)
            .ToList();

        int sirensQueried = 0;
        int sirensFailed = 0;
        int eventsCreated = 0;
        int usersSkipped = 0;

        // Événements à créer, regroupés par utilisateur : chaque compte est enregistré séparément, pour qu'un compte
        // supprimé pendant le polling (appels BODACC entre-temps) n'empêche pas d'enregistrer ceux des autres.
        var newEventsByUser = new Dictionary<UserId, List<FavoriteEvent>>();

        // Une même annonce peut remonter pour plusieurs SIREN suivis par un même utilisateur : elle ne lui est créée
        // qu'une fois (sinon l'index unique (user_id, external_id) ferait échouer l'enregistrement de ce compte).
        var plannedEvents = new HashSet<(UserId UserId, string ExternalId)>();

        foreach (IGrouping<Siren, CompanyFavorite> group in bySiren)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Siren siren = group.Key;

            Result<IReadOnlyList<BodaccAnnouncement>> announcementsResult =
                await bodacc.GetAnnouncementsAsync(siren, since, request.MaxResultsPerSiren, cancellationToken);

            if (announcementsResult.IsFailure)
            {
                sirensFailed++;
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "BODACC : échec sur SIREN {Siren} ({Code}).",
                        siren.Value,
                        announcementsResult.Error!.Code);
                }
                continue;
            }

            sirensQueried++;
            IReadOnlyList<BodaccAnnouncement> announcements = announcementsResult.Value!;
            if (announcements.Count == 0)
            {
                continue;
            }

            string[] candidateIds = announcements.Select(a => a.AnnouncementId).ToArray();

            // Audit Lot 3b (E4c) : un seul appel pour tous les users qui suivent ce SIREN (au lieu d'un
            // GetKnownExternalIdsAsync par favori), puis lookup en mémoire.
            var userIds = group.Select(favorite => favorite.UserId).Distinct().ToArray();
            IReadOnlyDictionary<UserId, IReadOnlyCollection<string>> knownByUser =
                await events.GetKnownExternalIdsForUsersAsync(userIds, candidateIds, cancellationToken);

            // Pour chaque user qui suit ce SIREN, préparer les events manquants.
            foreach (CompanyFavorite favorite in group)
            {
                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyCollection<string> known =
                    knownByUser.TryGetValue(favorite.UserId, out IReadOnlyCollection<string>? ids) ? ids : [];

                foreach (BodaccAnnouncement announcement in announcements)
                {
                    if (known.Contains(announcement.AnnouncementId))
                    {
                        continue;
                    }

                    // Nom validé (invariant de NameSnapshot, doc 04 §12.5) : sans lui — entreprise en diffusion
                    // restreinte, non évaluée, non réévaluable ou de la liste d'opposition locale — le titre ne cite
                    // que le SIREN et l'extrait, qui nomme le commerçant, n'est pas conservé.
                    string? validatedName = policy.ValidatedName(favorite);
                    var favoriteEvent = FavoriteEvent.Record(
                        favorite.UserId,
                        favorite.Siren,
                        FavoriteEventType.BodaccPublished,
                        title: FavoriteEventTexts.BodaccTitle(
                            announcement.TypeLabel, validatedName ?? favorite.Siren.Value),
                        summary: validatedName is null ? null : announcement.Excerpt,
                        now: announcement.PublishedAt,
                        externalId: announcement.AnnouncementId);

                    // Clé normalisée par le domaine (celle de l'index unique).
                    if (!plannedEvents.Add((favorite.UserId, favoriteEvent.ExternalId!)))
                    {
                        continue;
                    }

                    if (!newEventsByUser.TryGetValue(favorite.UserId, out List<FavoriteEvent>? userEvents))
                    {
                        userEvents = [];
                        newEventsByUser.Add(favorite.UserId, userEvents);
                    }

                    userEvents.Add(favoriteEvent);
                }
            }
        }

        foreach ((UserId userId, List<FavoriteEvent> userEvents) in newEventsByUser)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (FavoriteEvent favoriteEvent in userEvents)
            {
                await events.AddAsync(favoriteEvent, cancellationToken);
            }

            // Compte supprimé entre-temps : ses événements sont abandonnés, ceux des autres comptes enregistrés.
            if (await userSaver.TrySaveAsync(userId, Operation, cancellationToken))
            {
                eventsCreated += userEvents.Count;
            }
            else
            {
                usersSkipped++;
            }
        }

        return Result<BodaccPollSummary>.Ok(
            new BodaccPollSummary(sirensQueried, sirensFailed, eventsCreated, usersSkipped));
    }
}
