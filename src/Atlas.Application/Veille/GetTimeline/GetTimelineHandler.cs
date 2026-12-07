using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.GetTimeline;

/// <summary>
/// Timeline unifiée (F-044 + F-047 volet 2) : items RSS des sources abonnées du user + événements
/// (changements RNE) sur ses favoris, fusionnés et triés chronologiquement.
/// Pagination keyset (curseur opaque) : chaque flux ne renvoie que <c>pageSize+1</c> entrées situées
/// après le curseur, supprimant l'ancien plafond de fusion et le sur-fetch. L'ordre total est
/// <c>(OccurredAt DESC, Id DESC)</c>, le départage par Id garantissant l'absence de saut entre pages.
/// Garde de lecture (doc 04 §12.5) : un événement d'une entreprise sans nom validé (diffusion restreinte, non évaluée,
/// non réévaluable, ou favori retiré) est affiché neutre — titre au SIREN, extrait BODACC retiré — et le filtre par
/// mot-clé porte sur ce texte affiché ; les mentions de veille sont filtrées par les dépôts. Défense en profondeur de
/// la retenue appliquée au démarrage : un SIREN de la liste d'opposition locale n'a jamais de nom validé ici (événement
/// neutre, mention retirée).
/// </summary>
internal sealed class GetTimelineHandler(
    IFeedItemRepository itemRepository,
    IFavoriteEventRepository eventRepository,
    ICompanyFavoriteRepository favoriteRepository,
    DiffusionPolicy policy)
    : IRequestHandler<GetTimelineQuery, Result<CursorPage<TimelineItemDto>>>
{
    // Départage des ex-aequo d'horodatage, aligné sur l'ordre uuid PostgreSQL utilisé par les repositories.
    private static readonly IComparer<Guid> GuidComparer = Comparer<Guid>.Create(TimelineKeyset.CompareGuid);

    public async Task<Result<CursorPage<TimelineItemDto>>> Handle(
        GetTimelineQuery request,
        CancellationToken cancellationToken)
    {
        var filter = new TimelineFilter(
            request.SourceId is { } sourceId ? new FeedSourceId(sourceId) : null,
            request.After,
            request.Before,
            string.IsNullOrWhiteSpace(request.Keyword) ? null : request.Keyword.Trim(),
            request.UnreadOnly,
            request.FavoritesOnly,
            request.IncludeArchived,
            request.MentionsFavoritesOnly);

        var userId = new UserId(request.UserId);
        TimelineCursor? cursor = TimelineCursorCodec.Decode(request.Cursor);

        // Keyset : on demande pageSize+1 de CHAQUE flux. Le top (pageSize+1) de l'union est forcément
        // inclus dans l'union des deux top-(pageSize+1), donc la fusion est exacte. Le +1 sert à détecter
        // s'il reste une page suivante.
        int take = request.PageSize + 1;

        IReadOnlyList<TimelineEntry> rss = await itemRepository.GetTimelineAsync(
            userId, filter, cursor, take, cancellationToken);

        // Mentions d'un SIREN de la liste d'opposition locale retirées ; « mentions de favoris uniquement » : un
        // article qui ne mentionne plus qu'un tel SIREN n'en fait plus partie. La page peut alors être plus courte,
        // voire clore la pagination trop tôt — cas qui suppose une mention survivant à la retenue du démarrage.
        IEnumerable<TimelineEntry> displayedRss = rss.Select(WithoutLocallyOpposedMentions);
        if (filter.MentionsFavoritesOnly)
        {
            displayedRss = displayedRss.Where(entry => entry.MentionedFavorites.Count > 0);
        }

        // Événements RNE : exclus si l'un des filtres RSS-spécifiques est actif (les events n'ont pas de
        // source RSS ni d'état utilisateur) ou si l'appelant demande le contenu éditorial seul (doc 12 §6).
        IReadOnlyList<FavoriteEvent> events = !request.EditorialOnly && ShouldIncludeEvents(filter)
            ? await eventRepository.GetForUserAsync(
                userId, request.After, request.Before, cursor, take, cancellationToken)
            : [];

        IReadOnlyCollection<Siren> validatedSirens = events.Count == 0
            ? []
            : [.. (await favoriteRepository.GetSirensWithNameAsync(userId, cancellationToken))
                .Where(siren => !policy.IsLocallyOpposed(siren))];
        IEnumerable<TimelineItemDto> displayedEvents =
            events.Select(evt => MapEvent(evt, validatedSirens.Contains(evt.Siren)));

        // Après neutralisation : chercher le nom d'une entreprise restreinte ne révèle pas quel SIREN le porte.
        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            string keyword = filter.Keyword;
            displayedEvents = displayedEvents
                .Where(e =>
                    e.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                    || (e.Summary?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        // Fusion des deux flux selon le même ordre total que les repositories : (OccurredAt DESC, Id DESC).
        var merged = displayedRss.Select(MapRss)
            .Concat(displayedEvents)
            .OrderByDescending(item => item.OccurredAt)
            .ThenByDescending(item => item.Id, GuidComparer)
            .Take(take)
            .ToList();

        bool hasMore = merged.Count > request.PageSize;
        List<TimelineItemDto> page = hasMore ? merged.GetRange(0, request.PageSize) : merged;

        string? nextCursor = hasMore
            ? TimelineCursorCodec.Encode(new TimelineCursor(page[^1].OccurredAt, page[^1].Id))
            : null;

        return Result<CursorPage<TimelineItemDto>>.Ok(new CursorPage<TimelineItemDto>(page, nextCursor));
    }

    /// <summary>
    /// Les events n'ont pas d'<c>IsRead/IsFavorite/IsArchived</c> ni de source RSS, donc on les exclut
    /// si l'un de ces filtres est positionné — sinon ils apparaîtraient toujours, ce qui surprendrait.
    /// </summary>
    private static bool ShouldIncludeEvents(TimelineFilter filter) =>
        filter.SourceId is null
        && !filter.UnreadOnly
        && !filter.FavoritesOnly
        && !filter.MentionsFavoritesOnly;

    private TimelineEntry WithoutLocallyOpposedMentions(TimelineEntry entry) =>
        entry.MentionedFavorites.Any(mention => policy.IsLocallyOpposed(Siren.FromTrustedValue(mention.Siren)))
            ? entry with
            {
                MentionedFavorites = [.. entry.MentionedFavorites
                    .Where(mention => !policy.IsLocallyOpposed(Siren.FromTrustedValue(mention.Siren)))],
            }
            : entry;

    private static TimelineItemDto MapRss(TimelineEntry entry) => new(
        Kind: "RssItem",
        Id: entry.Item.Id.Value,
        Title: entry.Item.Title,
        Url: entry.Item.Url,
        Summary: entry.Item.Summary,
        OccurredAt: entry.Item.PublishedAt,
        IsRead: entry.IsRead,
        IsFavorite: entry.IsFavorite,
        IsArchived: entry.IsArchived,
        SourceId: entry.Item.SourceId.Value,
        Categories: string.IsNullOrEmpty(entry.Item.Categories) ? [] : entry.Item.Categories.Split('\n'),
        SourceCount: entry.SourceCount,
        MentionedFavorites: entry.MentionedFavorites
            .Select(m => new FavoriteMentionDto(m.Siren, m.Name))
            .ToList(),
        EventType: null,
        EventSiren: null);

    private static TimelineItemDto MapEvent(FavoriteEvent evt, bool nameValidated)
    {
        (string title, string? summary) = nameValidated ? (evt.Title, evt.Summary) : FavoriteEventTexts.Neutral(evt);
        return MapEvent(evt, title, summary);
    }

    private static TimelineItemDto MapEvent(FavoriteEvent evt, string title, string? summary) => new(
        Kind: "FavoriteEvent",
        Id: evt.Id.Value,
        Title: title,
        Url: null,
        Summary: summary,
        OccurredAt: evt.OccurredAt,
        IsRead: false,
        IsFavorite: false,
        IsArchived: false,
        SourceId: null,
        Categories: [],
        SourceCount: 1,
        MentionedFavorites: [],
        EventType: evt.Type.ToString(),
        EventSiren: evt.Siren.Value);
}
