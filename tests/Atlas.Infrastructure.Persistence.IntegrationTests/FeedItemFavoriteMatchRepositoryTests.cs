using Atlas.Domain.Companies;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Candidats du matching favoris ↔ veille (F-047). Le job enregistre compte par compte sur un même contexte : les
/// candidats, relus pour chaque compte, ne doivent pas s'accumuler dans le change-tracker (chaque enregistrement y
/// referait DetectChanges, soit un coût en comptes × items).
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class FeedItemFavoriteMatchRepositoryTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Candidates_are_returned_without_being_tracked_and_exclude_the_items_already_matched()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        User user = NewUser(now);
        FeedSource source = FeedSource.Create(
            "Source", $"https://match.test/{Guid.NewGuid():N}/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), now)
            .Value!;
        FeedItem matched = NewItem(source, "Déjà mentionné", now);
        FeedItem candidate = NewItem(source, "À examiner", now);
        await using (AtlasDbContext seed = fixture.CreateContext())
        {
            await seed.Users.AddAsync(user);
            await seed.FeedSources.AddAsync(source);
            await seed.FeedItems.AddRangeAsync(matched, candidate);
            await seed.FeedItemFavoriteMatches.AddAsync(FeedItemFavoriteMatch.Create(
                matched.Id, user.Id, Siren.Create("552032534").Value, "Renault", now));
            await seed.SaveChangesAsync();
        }

        await using AtlasDbContext context = fixture.CreateContext();
        IReadOnlyList<FeedItem> candidates =
            await new FeedItemFavoriteMatchRepository(context).GetCandidatesForUserAsync(user.Id, lookbackDays: 30);

        candidates.Select(item => item.Id).Should().Contain(candidate.Id).And.NotContain(matched.Id);
        context.ChangeTracker.Entries<FeedItem>().Should().BeEmpty();
    }

    private static User NewUser(DateTimeOffset now)
    {
        EmailAddress email = EmailAddress.Create($"match-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(
            UserId.New(), email, PasswordHash.FromHash("hash"), "tok", now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", now);
        return user;
    }

    private static FeedItem NewItem(FeedSource source, string title, DateTimeOffset now) =>
        FeedItem.Create(source.Id, title, $"https://match.test/{Guid.NewGuid():N}", null, now, null, now);
}
