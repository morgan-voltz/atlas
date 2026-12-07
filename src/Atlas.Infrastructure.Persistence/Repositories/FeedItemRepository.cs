using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class FeedItemRepository(AtlasDbContext dbContext) : IFeedItemRepository
{
    public async Task<IReadOnlyCollection<string>> GetExistingHashesAsync(
        FeedSourceId sourceId,
        IReadOnlyCollection<string> hashes,
        CancellationToken ct = default) =>
        await dbContext.FeedItems
            .Where(item => item.SourceId == sourceId && hashes.Contains(item.ContentHash))
            .Select(item => item.ContentHash)
            .ToListAsync(ct);

    public async Task AddRangeAsync(IEnumerable<FeedItem> items, CancellationToken ct = default) =>
        await dbContext.FeedItems.AddRangeAsync(items, ct);

    public async Task<IReadOnlyList<FeedItem>> GetRecentAsync(int page, int pageSize, CancellationToken ct = default) =>
        await dbContext.FeedItems
            .OrderByDescending(item => item.PublishedAt)
            .ThenByDescending(item => item.FetchedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

    public async Task<long> CountAsync(CancellationToken ct = default) =>
        await dbContext.FeedItems.LongCountAsync(ct);

    public async Task<bool> ExistsAsync(FeedItemId id, CancellationToken ct = default) =>
        await dbContext.FeedItems.AnyAsync(item => item.Id == id, ct);

    public async Task<IReadOnlyList<FeedItem>> GetUnclusteredAsync(int max, CancellationToken ct = default) =>
        await dbContext.FeedItems
            .Where(item => item.ClusterId == null)
            .OrderBy(item => item.PublishedAt)
            .ThenBy(item => item.FetchedAt)
            .Take(max)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<FeedItem>> ListFetchedSinceAsync(
        DateTimeOffset since,
        int max,
        CancellationToken ct = default) =>
        await dbContext.FeedItems
            .Where(item => item.FetchedAt > since)
            .OrderBy(item => item.FetchedAt)
            .Take(max)
            .ToListAsync(ct);

    // Comparateur de Guid aligné sur l'ordre des uuid PostgreSQL (big-endian), pour que le départage
    // keyset en mémoire coïncide avec le ORDER BY id côté base.
    private static readonly IComparer<Guid> GuidComparer = Comparer<Guid>.Create(TimelineKeyset.CompareGuid);

    public async Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(
        UserId userId,
        TimelineFilter filter,
        TimelineCursor? cursor,
        int limit,
        CancellationToken ct = default)
    {
        // Items des sources abonnées par l'utilisateur, LEFT JOIN sur son état (lu/favori/archivé).
        var query =
            from item in dbContext.FeedItems
            where dbContext.VeilleSubscriptions.Any(sub => sub.UserId == userId && sub.SourceId == item.SourceId)
            join state in dbContext.FeedItemUserStates.Where(s => s.UserId == userId)
                on item.Id equals state.FeedItemId into stateGroup
            from state in stateGroup.DefaultIfEmpty()
            select new { item, state };

        if (filter.SourceId is { } sourceId)
        {
            query = query.Where(row => row.item.SourceId == sourceId);
        }

        if (filter.PublishedAfter is { } after)
        {
            query = query.Where(row => row.item.PublishedAt >= after);
        }

        if (filter.PublishedBefore is { } before)
        {
            query = query.Where(row => row.item.PublishedAt <= before);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            string pattern = $"%{filter.Keyword}%";
            query = query.Where(row =>
                EF.Functions.ILike(row.item.Title, pattern)
                || (row.item.Summary != null && EF.Functions.ILike(row.item.Summary, pattern)));
        }

        if (filter.UnreadOnly)
        {
            query = query.Where(row => row.state == null || !row.state.IsRead);
        }

        if (filter.FavoritesOnly)
        {
            query = query.Where(row => row.state != null && row.state.IsFavorite);
        }

        if (!filter.IncludeArchived)
        {
            query = query.Where(row => row.state == null || !row.state.IsArchived);
        }

        // F-047 : restriction aux items mentionnant au moins un favori du user. Garde (doc 04 §12.5) : la mention doit
        // viser un favori suivi au nom validé — un article qui nomme une entreprise en diffusion restreinte, ou que
        // l'utilisateur ne suit plus, n'entre pas dans « Mouvements de vos entités suivies ».
        if (filter.MentionsFavoritesOnly)
        {
            query = query.Where(row => dbContext.FeedItemFavoriteMatches
                .Any(m => m.UserId == userId && m.FeedItemId == row.item.Id
                    && dbContext.CompanyFavorites.Any(favorite =>
                        favorite.UserId == userId && favorite.Siren == m.Siren && favorite.NameSnapshot != null)));
        }

        // Collapse de déduplication (F-045) : on n'affiche qu'un représentant par cluster, l'item le plus récent
        // PARMI les sources auxquelles l'utilisateur est abonné (un cluster peut contenir des items de sources
        // non suivies). Départage déterministe sur (PublishedAt, FetchedAt). Les items standalone passent toujours.
        query = query.Where(row =>
            row.item.ClusterId == null
            || !dbContext.FeedItems.Any(sib =>
                sib.ClusterId == row.item.ClusterId
                && sib.Id != row.item.Id
                && dbContext.VeilleSubscriptions.Any(s => s.UserId == userId && s.SourceId == sib.SourceId)
                && (sib.PublishedAt > row.item.PublishedAt
                    || (sib.PublishedAt == row.item.PublishedAt && sib.FetchedAt > row.item.FetchedAt))));

        // Pagination keyset sur (PublishedAt DESC, Id DESC). Le ORDER BY id (uuid) côté SQL et le départage
        // en mémoire (GuidComparer big-endian) utilisent le même ordre, condition d'un keyset sans saut.
        List<TimelineRow> rows;
        if (cursor is null)
        {
            rows = await query
                .OrderByDescending(row => row.item.PublishedAt)
                .ThenByDescending(row => row.item.Id)
                .Take(limit)
                .Select(row => new TimelineRow(row.item, row.state))
                .ToListAsync(ct);
        }
        else
        {
            // Items strictement plus anciens que le curseur : keyset pur, sans départage d'Id nécessaire.
            List<TimelineRow> older = await query
                .Where(row => row.item.PublishedAt < cursor.OccurredAt)
                .OrderByDescending(row => row.item.PublishedAt)
                .ThenByDescending(row => row.item.Id)
                .Take(limit)
                .Select(row => new TimelineRow(row.item, row.state))
                .ToListAsync(ct);

            // Items au même horodatage exact que le curseur (borné par un lot de flux) : départage par Id
            // en mémoire pour ne garder que ceux situés après le curseur, sans dépendre d'une comparaison
            // de Guid côté SQL (que EF ne traduit pas).
            List<TimelineRow> equalTime = await query
                .Where(row => row.item.PublishedAt == cursor.OccurredAt)
                .Select(row => new TimelineRow(row.item, row.state))
                .ToListAsync(ct);

            IEnumerable<TimelineRow> equalAfterCursor = equalTime
                .Where(row => TimelineKeyset.CompareGuid(row.Item.Id.Value, cursor.Id) < 0)
                .OrderByDescending(row => row.Item.Id.Value, GuidComparer);

            rows = equalAfterCursor.Concat(older).Take(limit).ToList();
        }

        // SourceCount (badge « N sources rapportent ») calculé séparément pour les seuls items affichés
        // (audit E5b). Dans la projection paginée, la sous-requête corrélée était évaluée par PostgreSQL pour
        // TOUTES les lignes ordonnées avant l'OFFSET (≈1000 à la page 50 → ~1,8 s) au lieu des 20 retournées.
        // Ici l'ensemble externe est restreint aux items affichés et clusterisés → au plus pageSize sous-requêtes.
        // On réutilise les seules constructions que EF traduit ici : Contains sur FeedItemId (non-nullable, cf.
        // les mentions) et l'égalité ClusterId == ClusterId (nullable, comme la requête d'origine).
        var clusteredDisplayedIds = rows
            .Where(row => row.Item.ClusterId is not null)
            .Select(row => row.Item.Id)
            .ToList();

        Dictionary<FeedItemId, int> sourceCountByItem = clusteredDisplayedIds.Count == 0
            ? []
            : await dbContext.FeedItems
                .Where(representative => clusteredDisplayedIds.Contains(representative.Id))
                .Select(representative => new
                {
                    representative.Id,
                    Count = dbContext.FeedItems
                        .Where(sibling => sibling.ClusterId == representative.ClusterId)
                        .Select(sibling => sibling.SourceId)
                        .Distinct()
                        .Count(),
                })
                .ToDictionaryAsync(row => row.Id, row => row.Count, ct);

        // F-047 : charge en une requête les mentions de favoris pour les items affichés.
        var displayedIds = rows.Select(r => r.Item.Id).ToList();
        var mentionRows = await dbContext.FeedItemFavoriteMatches
            .Where(m => m.UserId == userId && displayedIds.Contains(m.FeedItemId))
            .Where(m => dbContext.CompanyFavorites.Any(favorite =>
                favorite.UserId == userId && favorite.Siren == m.Siren && favorite.NameSnapshot != null))
            .Select(m => new { ItemId = m.FeedItemId.Value, m.Siren, m.MatchedName })
            .ToListAsync(ct);

        // Regroupement en mémoire (audit Lot 3, E5a : remplace un ContinueWith qui bloquait sur .Result).
        var mentionsByItem = mentionRows
            .GroupBy(x => x.ItemId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => new FavoriteMention(x.Siren.Value, x.MatchedName)).ToList());

        return rows
            .Select(row => new TimelineEntry(
                row.Item,
                row.State != null && row.State.IsRead,
                row.State != null && row.State.IsFavorite,
                row.State != null && row.State.IsArchived,
                row.Item.ClusterId is null
                    ? 1
                    : sourceCountByItem.GetValueOrDefault(row.Item.Id, 1),
                mentionsByItem.TryGetValue(row.Item.Id.Value, out List<FavoriteMention>? mentions)
                    ? mentions
                    : []))
            .ToList();
    }

    // Ligne de timeline matérialisée (item + état utilisateur). Type nommé — et non anonyme — pour pouvoir
    // concaténer les sous-requêtes keyset (older / equal-time) dans une même liste.
    private sealed record TimelineRow(FeedItem Item, FeedItemUserState? State);
}
