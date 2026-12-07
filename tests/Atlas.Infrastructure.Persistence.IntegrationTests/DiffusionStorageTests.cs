using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Données conservées et gardes de lecture de la politique de diffusion (doc 04 §12.5), sur PostgreSQL réel : nom
/// validé, mentions et événements d'un favori retiré ou sans nom validé, cliché à identité retenue.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DiffusionStorageTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    // SIREN distincts des autres tests de la collection (base partagée) : 000000018 restreint, 552032534 diffusible.
    private static readonly Siren Restricted = Siren.Create("000000018").Value;
    private static readonly Siren Diffusible = Siren.Create("552032534").Value;

    [Fact]
    public async Task Only_favorites_with_a_validated_name_are_listed_as_named()
    {
        User user = NewUser();
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(user.Id, Diffusible, "RENAULT", Now),
                CompanyFavorite.Mark(user.Id, Restricted, null, Now));
        });

        await using AtlasDbContext context = fixture.CreateContext();
        IReadOnlyCollection<Siren> named =
            await new CompanyFavoriteRepository(context).GetSirensWithNameAsync(user.Id);

        named.Should().Equal(Diffusible);
    }

    [Fact]
    public async Task Mentions_are_read_only_for_followed_favorites_with_a_validated_name()
    {
        // Garde des règles F-046 et de l'Accueil : mention d'un favori restreint (nom nul) ou retiré → invisible.
        User user = NewUser();
        (FeedSource source, FeedItem item) = NewItem("Article ZZSENTINELLE et RENAULT");
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.VeilleSubscriptions.AddAsync(VeilleSubscription.Create(user.Id, source.Id, Now));
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(user.Id, Diffusible, "RENAULT", Now),
                CompanyFavorite.Mark(user.Id, Restricted, null, Now));
            await db.FeedItemFavoriteMatches.AddRangeAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Diffusible, "RENAULT", Now),
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Restricted, "ZZSENTINELLE", Now),
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Siren.Create("000000026").Value, "ZZRETIRE", Now));
        });

        await using AtlasDbContext context = fixture.CreateContext();
        var mentions = new FeedItemFavoriteMatchRepository(context);
        IReadOnlyDictionary<FeedItemId, IReadOnlyList<FavoriteMention>> byItem =
            await mentions.GetMentionsForUserAsync(user.Id, [item.Id]);
        IReadOnlyList<TimelineEntry> timeline = await new FeedItemRepository(context).GetTimelineAsync(
            user.Id, new TimelineFilter(MentionsFavoritesOnly: true), cursor: null, limit: 20);

        byItem[item.Id].Should().ContainSingle().Which.Name.Should().Be("RENAULT");
        timeline.Should().ContainSingle().Which.MentionedFavorites.Should().ContainSingle()
            .Which.Name.Should().Be("RENAULT");
        (await mentions.GetMentionedFeedItemIdsAsync(user.Id)).Should().Equal(item.Id);
    }

    [Fact]
    public async Task An_article_mentioning_only_a_restricted_favorite_is_not_in_the_favorites_timeline()
    {
        User user = NewUser();
        (FeedSource source, FeedItem item) = NewItem("Article ZZSENTINELLE");
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.VeilleSubscriptions.AddAsync(VeilleSubscription.Create(user.Id, source.Id, Now));
            await db.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Restricted, null, Now));
            await db.FeedItemFavoriteMatches.AddAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Restricted, "ZZSENTINELLE", Now));
        });

        await using AtlasDbContext context = fixture.CreateContext();
        IReadOnlyList<TimelineEntry> timeline = await new FeedItemRepository(context).GetTimelineAsync(
            user.Id, new TimelineFilter(MentionsFavoritesOnly: true), cursor: null, limit: 20);

        timeline.Should().BeEmpty();
    }

    [Fact]
    public async Task Purge_removes_mentions_without_a_validated_name_and_keeps_the_others()
    {
        User user = NewUser();
        User other = NewUser();
        (FeedSource source, FeedItem item) = NewItem("Article");
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(user, other);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(user.Id, Diffusible, "RENAULT", Now),
                CompanyFavorite.Mark(user.Id, Restricted, null, Now),
                CompanyFavorite.Mark(other.Id, Restricted, "ANCIEN NOM VALIDÉ", Now));
            await db.FeedItemFavoriteMatches.AddRangeAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Diffusible, "RENAULT", Now),
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Restricted, "ZZSENTINELLE", Now),
                FeedItemFavoriteMatch.Create(item.Id, other.Id, Restricted, "ANCIEN NOM VALIDÉ", Now));
        });

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await new FeedItemFavoriteMatchRepository(context).RemoveWithoutValidatedNameAsync())
                .Should().BeGreaterThanOrEqualTo(1);
        }

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.FeedItemFavoriteMatches.Where(m => m.FeedItemId == item.Id).Select(m => m.MatchedName).ToListAsync())
            .Should().BeEquivalentTo("RENAULT", "ANCIEN NOM VALIDÉ");
    }

    [Fact]
    public async Task Removing_a_favorite_deletes_its_events_and_mentions_only()
    {
        User user = NewUser();
        User other = NewUser();
        (FeedSource source, FeedItem item) = NewItem("Article");
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(user, other);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.FavoriteEvents.AddRangeAsync(
                Event(user.Id, Restricted, "A-1"),
                Event(user.Id, Diffusible, "A-2"),
                Event(other.Id, Restricted, "A-3"));
            await db.FeedItemFavoriteMatches.AddRangeAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Restricted, "ZZSENTINELLE", Now),
                FeedItemFavoriteMatch.Create(item.Id, user.Id, Diffusible, "RENAULT", Now),
                FeedItemFavoriteMatch.Create(item.Id, other.Id, Restricted, "ZZSENTINELLE", Now));
        });

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await new FavoriteEventRepository(context).RemoveForUserAndSirenAsync(user.Id, Restricted)).Should().Be(1);
            (await new FeedItemFavoriteMatchRepository(context).RemoveForUserAndSirenAsync(user.Id, Restricted)).Should().Be(1);
            (await new FavoriteEventRepository(context).RemoveForUserAndSirenAsync(user.Id, Restricted)).Should().Be(0);
        }

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.FavoriteEvents.CountAsync(e => e.UserId == user.Id)).Should().Be(1);
        (await check.FavoriteEvents.CountAsync(e => e.UserId == other.Id)).Should().Be(1);
        (await check.FeedItemFavoriteMatches.CountAsync(m => m.FeedItemId == item.Id)).Should().Be(2);
    }

    [Fact]
    public async Task Events_loaded_by_user_and_siren_are_tracked_so_that_their_neutralization_is_saved()
    {
        User user = NewUser();
        FavoriteEvent bodacc = Event(user.Id, Restricted, "A-9", "BODACC : Vente — ZZSENTINELLE", "Commerçant : ZZSENTINELLE");
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.FavoriteEvents.AddAsync(bodacc);
        });

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            IReadOnlyList<FavoriteEvent> events =
                await new FavoriteEventRepository(context).GetForUserAndSirenAsync(user.Id, Restricted);
            events.Should().ContainSingle().Subject.Neutralize("BODACC : Vente — 000000018", null).Should().BeTrue();
            await context.SaveChangesAsync();
        }

        await using AtlasDbContext check = fixture.CreateContext();
        FavoriteEvent saved = await check.FavoriteEvents.SingleAsync(e => e.Id == bodacc.Id);
        saved.Title.Should().Be("BODACC : Vente — 000000018");
        saved.Summary.Should().BeNull();
    }

    [Fact]
    public async Task Withholding_reads_every_follower_of_the_sirens_and_saves_their_changes()
    {
        // Retenue de l'identité conservée pour tous les suiveurs (doc 04 §12.5.4) : favoris, clichés et événements de
        // ces SIREN, tous utilisateurs confondus, suivis par l'unité de travail ; mentions supprimées hors unité.
        Siren observed = Siren.Create("000000117").Value;
        Siren untouched = Siren.Create("000000125").Value;
        User alice = NewUser();
        User bob = NewUser();
        (FeedSource source, FeedItem item) = NewItem("Article ZZOBSERVE");
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(alice, bob);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(alice.Id, observed, "ZZOBSERVE", Now),
                CompanyFavorite.Mark(bob.Id, observed, "ZZOBSERVE", Now),
                CompanyFavorite.Mark(bob.Id, untouched, "AUTRE", Now));
            await db.CompanyFavoriteSnapshots.AddRangeAsync(
                CompanyFavoriteSnapshot.Capture(
                    alice.Id,
                    observed,
                    CompanyFavoriteSnapshotValues.Complete("ZZOBSERVE", "5710", "6201Z", "1 RUE ZZ", []),
                    Now),
                CompanyFavoriteSnapshot.Capture(
                    bob.Id, untouched, CompanyFavoriteSnapshotValues.Complete("AUTRE", "5710", "6201Z", null, []), Now));
            await db.FavoriteEvents.AddRangeAsync(
                Event(bob.Id, observed, "W-1", "BODACC : Vente — ZZOBSERVE", "Commerçant : ZZOBSERVE"),
                Event(bob.Id, untouched, "W-2", "BODACC : Vente — AUTRE", "Extrait"));
            await db.FeedItemFavoriteMatches.AddRangeAsync(
                FeedItemFavoriteMatch.Create(item.Id, alice.Id, observed, "ZZOBSERVE", Now),
                FeedItemFavoriteMatch.Create(item.Id, bob.Id, observed, "ZZOBSERVE", Now),
                FeedItemFavoriteMatch.Create(item.Id, bob.Id, untouched, "AUTRE", Now));
        });

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            IReadOnlyList<CompanyFavorite> favorites =
                await new CompanyFavoriteRepository(context).GetBySirensAsync([observed]);
            IReadOnlyList<CompanyFavoriteSnapshot> snapshots =
                await new CompanyFavoriteSnapshotRepository(context).GetBySirensAsync([observed]);
            IReadOnlyList<FavoriteEvent> events =
                await new FavoriteEventRepository(context).GetBySirensAsync([observed]);

            favorites.Select(favorite => favorite.UserId).Should().BeEquivalentTo([alice.Id, bob.Id]);
            snapshots.Should().ContainSingle().Which.UserId.Should().Be(alice.Id);
            events.Should().ContainSingle().Which.UserId.Should().Be(bob.Id);
            foreach (CompanyFavorite favorite in favorites)
            {
                favorite.RefreshNameSnapshot(null).Should().BeTrue();
            }

            snapshots[0].WithholdIdentity().Should().BeTrue();
            events[0].Neutralize("BODACC : Vente — 000000117", null).Should().BeTrue();
            await context.SaveChangesAsync();

            (await new FeedItemFavoriteMatchRepository(context).RemoveForSirensAsync([observed])).Should().Be(2);
            (await new CompanyFavoriteRepository(context).GetBySirensAsync([])).Should().BeEmpty();
        }

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.CompanyFavorites.Where(f => f.Siren == observed).Select(f => f.NameSnapshot).ToListAsync())
            .Should().Equal([null, null]);
        (await check.CompanyFavorites.SingleAsync(f => f.Siren == untouched)).NameSnapshot.Should().Be("AUTRE");
        (await check.CompanyFavoriteSnapshots.SingleAsync(s => s.Siren == observed)).Denomination.Should().BeNull();
        (await check.CompanyFavoriteSnapshots.SingleAsync(s => s.Siren == untouched)).Denomination.Should().Be("AUTRE");
        (await check.FavoriteEvents.SingleAsync(e => e.Siren == observed)).Summary.Should().BeNull();
        (await check.FeedItemFavoriteMatches.Where(m => m.FeedItemId == item.Id)
                .Select(m => m.MatchedName).ToListAsync())
            .Should().Equal("AUTRE");
    }

    [Fact]
    public async Task A_snapshot_round_trips_its_withheld_identity_and_evaluation_date()
    {
        User user = NewUser();
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(
            user.Id, Restricted, CompanyFavoriteSnapshotValues.WithIdentityWithheld("1000", "4322A"), Now.AddDays(-2));
        snapshot.ConfirmEvaluated(Now);
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.CompanyFavoriteSnapshots.AddAsync(snapshot);
        });

        await using AtlasDbContext check = fixture.CreateContext();
        CompanyFavoriteSnapshot saved = await check.CompanyFavoriteSnapshots.SingleAsync(s => s.Id == snapshot.Id);
        saved.IdentityWithheld.Should().BeTrue();
        saved.Denomination.Should().BeNull();
        saved.EvaluatedAt.Should().Be(Now);
        saved.CapturedAt.Should().Be(Now.AddDays(-2));
    }

    private async Task SeedAsync(Func<AtlasDbContext, Task> seed)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        await seed(context);
        await context.SaveChangesAsync();
    }

    private static FavoriteEvent Event(
        UserId userId, Siren siren, string externalId, string title = "Titre", string? summary = "Résumé") =>
        FavoriteEvent.Record(userId, siren, FavoriteEventType.BodaccPublished, title, summary, Now, externalId);

    private static (FeedSource Source, FeedItem Item) NewItem(string title)
    {
        FeedSource source = FeedSource.Create(
            "Source", $"https://diffusion.test/{Guid.NewGuid():N}/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now)
            .Value!;
        FeedItem item = FeedItem.Create(source.Id, title, $"https://diffusion.test/{Guid.NewGuid():N}", null, Now, null, Now);
        return (source, item);
    }

    private static User NewUser()
    {
        EmailAddress email = EmailAddress.Create($"diff-{Guid.NewGuid():N}@example.com").Value!;
        User user = User.Register(UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }
}
