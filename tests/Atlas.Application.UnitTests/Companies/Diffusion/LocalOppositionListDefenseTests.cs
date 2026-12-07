using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites;
using Atlas.Application.Favorites.GetMyCompanyFavorites;
using Atlas.Application.Favorites.PollBodacc;
using Atlas.Application.Veille.GetTimeline;
using Atlas.Application.Veille.MatchFavoritesInFeedItems;
using Atlas.Application.Veille.Rules.EvaluateFeedRules;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies.Diffusion;

/// <summary>
/// Défense en profondeur de la liste d'opposition locale (doc 04 §12.5.4) : même si un nom validé survivait à la
/// retenue appliquée au démarrage (instance restée sur l'ancienne configuration, écriture concurrente), un SIREN de la
/// liste n'est jamais nommé ni lié à un article par les lectures et les jobs qui réutilisent le nom conservé.
/// </summary>
public sealed class LocalOppositionListDefenseTests
{
    private const string StaleName = "ZZDIFFUSIBLE";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private static readonly Siren Opposed = DiffusibleSiren;
    private static readonly Siren Other = Siren.Create("652014051").Value;
    private static readonly DiffusionPolicy OppositionPolicy =
        Policy(DiffusionMode.Minimale, logger: null, Opposed.Value);

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();

    public LocalOppositionListDefenseTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    private PerUserSaver Saver() => new(_unitOfWork, _users, NullLogger<PerUserSaver>.Instance);

    private static FeedItem Article(string title, DateTimeOffset publishedAt) =>
        FeedItem.Create(
            new FeedSourceId(Guid.NewGuid()), title, $"https://x.test/{Guid.NewGuid():N}", null, publishedAt, null, Now);

    private static GetTimelineQuery TimelineQuery(UserId user, bool mentionsOnly) =>
        new(user.Value, null, 20, null, null, null, null, false, false, false, MentionsFavoritesOnly: mentionsOnly);

    private static void StubTimeline(IFeedItemRepository items, UserId user, IReadOnlyList<TimelineEntry> entries) =>
        items.GetTimelineAsync(
                user, Arg.Any<TimelineFilter>(), Arg.Any<TimelineCursor?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(entries);

    private void FollowedWithStaleName(UserId user) =>
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns([CompanyFavorite.Mark(user, Opposed, StaleName, Now)]);

    [Fact]
    public void The_validated_name_of_a_locally_opposed_siren_is_never_served()
    {
        UserId user = UserId.New();

        OppositionPolicy.ValidatedName(CompanyFavorite.Mark(user, Opposed, StaleName, Now)).Should().BeNull();
        OppositionPolicy.ValidatedName(CompanyFavorite.Mark(user, Other, "RENAULT", Now)).Should().Be("RENAULT");
        OppositionPolicy.IsLocallyOpposed(Opposed).Should().BeTrue();
        OppositionPolicy.IsLocallyOpposed(Other).Should().BeFalse();
    }

    [Fact]
    public async Task The_favorites_list_and_its_export_omit_the_name()
    {
        var user = Guid.NewGuid();
        _favorites.GetByUserAsync(new UserId(user), Arg.Any<CancellationToken>()).Returns(
        [
            CompanyFavorite.Mark(new UserId(user), Opposed, StaleName, Now),
            CompanyFavorite.Mark(new UserId(user), Other, "RENAULT", Now.AddMinutes(-1)),
        ]);

        var handler = new GetMyCompanyFavoritesHandler(_favorites, OppositionPolicy);

        Result<IReadOnlyList<CompanyFavoriteDto>> result =
            await handler.Handle(new GetMyCompanyFavoritesQuery(user), CancellationToken.None);

        result.Value!.Select(favorite => (favorite.Siren, favorite.Name)).Should().Equal(
            (Opposed.Value, (string?)null),
            (Other.Value, "RENAULT"));
    }

    [Fact]
    public async Task The_timeline_shows_neutral_events_and_drops_mentions()
    {
        UserId user = UserId.New();
        var items = Substitute.For<IFeedItemRepository>();
        var events = Substitute.For<IFavoriteEventRepository>();
        _favorites.GetSirensWithNameAsync(user, Arg.Any<CancellationToken>()).Returns([Opposed, Other]);
        FeedItem article = Article($"{StaleName} et RENAULT", Now.AddHours(-1));
        StubTimeline(items, user,
        [
            new TimelineEntry(article, false, false, false, 1,
                [new FavoriteMention(Opposed.Value, StaleName), new FavoriteMention(Other.Value, "RENAULT")]),
        ]);
        events.GetForUserAsync(user, Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<TimelineCursor?>(),
                Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                FavoriteEvent.Record(user, Opposed, FavoriteEventType.BodaccPublished, $"BODACC : Vente — {StaleName}",
                    $"Commerçant : {StaleName}", Now, "A-1"),
            ]);
        var handler = new GetTimelineHandler(items, events, _favorites, OppositionPolicy);

        Result<CursorPage<TimelineItemDto>> result =
            await handler.Handle(TimelineQuery(user, mentionsOnly: false), CancellationToken.None);

        result.Value!.Items.Should().HaveCount(2);
        result.Value.Items.Should().ContainSingle(item => item.Kind == "FavoriteEvent")
            .Which.Should().Match<TimelineItemDto>(item =>
                item.Title == $"BODACC : Vente — {Opposed.Value}" && item.Summary == null);
        result.Value.Items.Should().ContainSingle(item => item.Kind == "RssItem")
            .Which.MentionedFavorites.Should().Equal(new FavoriteMentionDto(Other.Value, "RENAULT"));
    }

    [Fact]
    public async Task Mentions_only_drops_an_article_that_mentions_only_an_opposed_siren()
    {
        UserId user = UserId.New();
        var items = Substitute.For<IFeedItemRepository>();
        FeedItem article = Article($"{StaleName} lève des fonds", Now);
        var onlyOpposed =
            new TimelineEntry(article, false, false, false, 1, [new FavoriteMention(Opposed.Value, StaleName)]);
        StubTimeline(items, user, [onlyOpposed]);
        var handler = new GetTimelineHandler(items, Substitute.For<IFavoriteEventRepository>(), _favorites, OppositionPolicy);

        Result<CursorPage<TimelineItemDto>> result =
            await handler.Handle(TimelineQuery(user, mentionsOnly: true), CancellationToken.None);

        result.Value!.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task The_matching_never_links_an_article_to_an_opposed_siren()
    {
        UserId user = UserId.New();
        var matches = Substitute.For<IFeedItemFavoriteMatchRepository>();
        FollowedWithStaleName(user);
        matches.GetCandidatesForUserAsync(user, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([Article($"{StaleName} condamné", Now)]);
        var handler = new MatchFavoritesInFeedItemsHandler(
            _favorites, matches, _clock, Saver(), NullLogger<MatchFavoritesInFeedItemsHandler>.Instance, OppositionPolicy);

        Result<FavoriteMatchSummary> result =
            await handler.Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.Value!.MatchesCreated.Should().Be(0);
        await matches.DidNotReceive()
            .AddRangeAsync(Arg.Any<IEnumerable<FeedItemFavoriteMatch>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_bodacc_announcement_cites_only_the_siren_and_keeps_no_excerpt()
    {
        UserId user = UserId.New();
        var events = Substitute.For<IFavoriteEventRepository>();
        var bodacc = Substitute.For<IBodaccProvider>();
        FollowedWithStaleName(user);
        var announcement = new BodaccAnnouncement(
            "A-9", Now.AddDays(-1), "Vente", null, $"Commerçant : {StaleName}, 1 RUE ZZOPPOSITION");
        bodacc.GetAnnouncementsAsync(Opposed, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok([announcement]));
        events.GetKnownExternalIdsForUsersAsync(
                Arg.Any<IReadOnlyCollection<UserId>>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());
        var handler = new PollBodaccForFavoritesHandler(
            _favorites, events, bodacc, _clock, Saver(), NullLogger<PollBodaccForFavoritesHandler>.Instance, OppositionPolicy);

        await handler.Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        await events.Received(1).AddAsync(
            Arg.Is<FavoriteEvent>(e => e.Title == $"BODACC : Vente — {Opposed.Value}" && e.Summary == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_rule_on_an_opposed_siren_is_never_triggered()
    {
        var userId = new UserId(Guid.NewGuid());
        var rules = Substitute.For<IFeedRuleRepository>();
        var items = Substitute.For<IFeedItemRepository>();
        var sources = Substitute.For<IFeedSourceRepository>();
        var mentions = Substitute.For<IFeedItemFavoriteMatchRepository>();
        var publisher = Substitute.For<IPublisher>();
        FeedSource source = FeedSource.Create(
            "Presse", "https://x.test/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now.AddHours(-2)).Value!;
        FeedRule rule = FeedRule.Create(userId, "Suivi", null, null, Opposed, true, false, Now.AddHours(-1)).Value!;
        FeedItem item = FeedItem.Create(source.Id, $"{StaleName} condamné", "https://x.test/d", null, Now, null, Now);
        rules.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([rule]);
        sources.GetActiveAsync(Arg.Any<CancellationToken>()).Returns([source]);
        items.ListFetchedSinceAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([item]);
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(User.Register(
            userId, EmailAddress.Create("rules@example.test").Value!, PasswordHash.FromHash("argon2id$dummy"), "tok",
            Now.AddDays(-1), TimeSpan.FromHours(24)));
        mentions.GetMentionsForUserAsync(
                userId, Arg.Any<IReadOnlyCollection<FeedItemId>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<FeedItemId, IReadOnlyList<FavoriteMention>>
            {
                [item.Id] = [new FavoriteMention(Opposed.Value, StaleName)],
            });

        Result<FeedRuleEvaluationSummary> result = await new EvaluateFeedRulesHandler(
                rules, items, sources, mentions, _users, _clock, Saver(), publisher,
                NullLogger<EvaluateFeedRulesHandler>.Instance, OppositionPolicy)
            .Handle(new EvaluateFeedRulesCommand(), CancellationToken.None);

        result.Value!.RulesTriggered.Should().Be(0);
        await publisher.DidNotReceive().Publish(Arg.Any<FeedRuleMatchedNotification>(), Arg.Any<CancellationToken>());
    }
}
