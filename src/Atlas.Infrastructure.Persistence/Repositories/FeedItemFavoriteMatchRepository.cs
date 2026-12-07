using Atlas.Domain.Companies;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class FeedItemFavoriteMatchRepository(AtlasDbContext dbContext)
    : IFeedItemFavoriteMatchRepository
{
    public async Task<IReadOnlyList<FeedItem>> GetCandidatesForUserAsync(
        UserId userId,
        int lookbackDays,
        CancellationToken ct = default)
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-lookbackDays);

        // Lecture seule (job de matching, qui enregistre compte par compte) : sans AsNoTracking, les candidats
        // s'accumuleraient dans le change-tracker et chaque enregistrement referait DetectChanges sur tous.
        return await dbContext.FeedItems
            .AsNoTracking()
            .Where(item => item.PublishedAt >= cutoff)
            .Where(item => !dbContext.FeedItemFavoriteMatches
                .Any(m => m.UserId == userId && m.FeedItemId == item.Id))
            .ToListAsync(ct);
    }

    public async Task AddRangeAsync(IEnumerable<FeedItemFavoriteMatch> matches, CancellationToken ct = default) =>
        await dbContext.FeedItemFavoriteMatches.AddRangeAsync(matches, ct);

    public async Task<IReadOnlyDictionary<FeedItemId, IReadOnlyList<FavoriteMention>>> GetMentionsForUserAsync(
        UserId userId,
        IReadOnlyCollection<FeedItemId> feedItemIds,
        CancellationToken ct = default)
    {
        if (feedItemIds.Count == 0)
        {
            return new Dictionary<FeedItemId, IReadOnlyList<FavoriteMention>>();
        }

        // Garde de lecture (doc 04 §12.5) : seulement les mentions d'un favori suivi au nom validé.
        var rows = await dbContext.FeedItemFavoriteMatches
            .Where(m => m.UserId == userId && feedItemIds.Contains(m.FeedItemId))
            .Where(m => dbContext.CompanyFavorites.Any(favorite =>
                favorite.UserId == m.UserId && favorite.Siren == m.Siren && favorite.NameSnapshot != null))
            .Select(m => new { m.FeedItemId, m.Siren, m.MatchedName })
            .ToListAsync(ct);

        return rows
            .GroupBy(x => x.FeedItemId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<FavoriteMention>)g
                    .Select(x => new FavoriteMention(x.Siren.Value, x.MatchedName))
                    .ToList());
    }

    public async Task<IReadOnlyCollection<FeedItemId>> GetMentionedFeedItemIdsAsync(
        UserId userId,
        CancellationToken ct = default) =>
        await dbContext.FeedItemFavoriteMatches
            .Where(m => m.UserId == userId)
            .Where(m => dbContext.CompanyFavorites.Any(favorite =>
                favorite.UserId == m.UserId && favorite.Siren == m.Siren && favorite.NameSnapshot != null))
            .Select(m => m.FeedItemId)
            .Distinct()
            .ToListAsync(ct);

    public Task<int> RemoveForUserAndSirenAsync(UserId userId, Siren siren, CancellationToken ct = default) =>
        dbContext.FeedItemFavoriteMatches
            .Where(m => m.UserId == userId && m.Siren == siren)
            .ExecuteDeleteAsync(ct);

    public Task<int> RemoveWithoutValidatedNameAsync(CancellationToken ct = default) =>
        dbContext.FeedItemFavoriteMatches
            .Where(m => !dbContext.CompanyFavorites.Any(favorite =>
                favorite.UserId == m.UserId && favorite.Siren == m.Siren && favorite.NameSnapshot != null))
            .ExecuteDeleteAsync(ct);

    public Task<int> RemoveForSirensAsync(IReadOnlyCollection<Siren> sirens, CancellationToken ct = default) =>
        sirens.Count == 0
            ? Task.FromResult(0)
            : dbContext.FeedItemFavoriteMatches
                .Where(m => sirens.Contains(m.Siren))
                .ExecuteDeleteAsync(ct);
}
