using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Veille.MatchFavoritesInFeedItems;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Veille;

public class MatchFavoritesInFeedItemsHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly IFeedItemFavoriteMatchRepository _matches = Substitute.For<IFeedItemFavoriteMatchRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();

    public MatchFavoritesInFeedItemsHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    private MatchFavoritesInFeedItemsHandler CreateHandler(DiffusionPolicy? policy = null) => new(
        _favorites,
        _matches,
        _clock,
        new PerUserSaver(_unitOfWork, _users, NullLogger<PerUserSaver>.Instance),
        NullLogger<MatchFavoritesInFeedItemsHandler>.Instance,
        policy ?? Policy());

    private static FeedItem NewItem(string title, string? summary = null) =>
        FeedItem.Create(new FeedSourceId(Guid.NewGuid()), title, "https://x.test/" + Guid.NewGuid(), summary, Now, null, Now);

    private static CompanyFavorite NewFavorite(UserId userId, string siren, string name) =>
        CompanyFavorite.Mark(userId, Siren.Create(siren).Value, name, Now);

    [Fact]
    public async Task Each_run_first_purges_mentions_without_a_validated_name()
    {
        // Doc 04 §12.5 : une mention ne survit pas au nom validé qui l'a produite (entreprise devenue restreinte, favori
        // retiré) ; la purge précède le matching, qui ne cherche que des noms validés.
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { CompanyFavorite.Mark(userId, Siren.Create("000000018").Value, null, Now) });

        await CreateHandler().Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        await _matches.Received(1).RemoveWithoutValidatedNameAsync(Arg.Any<CancellationToken>());
        await _matches.DidNotReceive().GetCandidatesForUserAsync(
            Arg.Any<UserId>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Match_detects_company_name_in_title_as_whole_word()
    {
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { NewFavorite(userId, "552032534", "Renault") });

        FeedItem item = NewItem("Renault annonce une nouvelle usine");
        _matches.GetCandidatesForUserAsync(userId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(1);
        result.Value.UsersSkipped.Should().Be(0);
        await _matches.Received(1).AddRangeAsync(
            Arg.Is<IEnumerable<FeedItemFavoriteMatch>>(list => list.Any(m => m.MatchedName == "Renault")),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Match_does_not_create_false_positive_on_substring()
    {
        // « Total » ne doit pas matcher « TotalEnergies » (frontières mot).
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { NewFavorite(userId, "542051180", "Total") });

        FeedItem item = NewItem("TotalEnergies inaugure un parc solaire");
        _matches.GetCandidatesForUserAsync(userId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(0);
        await _matches.DidNotReceive().AddRangeAsync(Arg.Any<IEnumerable<FeedItemFavoriteMatch>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Match_detects_name_in_summary_case_insensitive()
    {
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { NewFavorite(userId, "552032534", "Renault") });

        FeedItem item = NewItem("Marché auto", "Le constructeur RENAULT a publié ses résultats trimestriels.");
        _matches.GetCandidatesForUserAsync(userId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(1);
    }

    [Fact]
    public async Task Match_ignores_short_names_to_avoid_noise()
    {
        // Noms < 3 caractères ignorés (signal trop court).
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { NewFavorite(userId, "552032534", "GE") });

        FeedItem item = NewItem("GE annonce de bons résultats");
        _matches.GetCandidatesForUserAsync(userId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(0);
    }

    [Fact]
    public async Task Match_skips_users_without_favorites_with_a_usable_name()
    {
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite>
            {
                CompanyFavorite.Mark(userId, Siren.Create("552032534").Value, nameSnapshot: null, Now),
            });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersScanned.Should().Be(0);
        await _matches.DidNotReceive().GetCandidatesForUserAsync(Arg.Any<UserId>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Match_does_not_call_SaveChanges_when_no_match_created()
    {
        UserId userId = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { NewFavorite(userId, "552032534", "Renault") });

        FeedItem item = NewItem("Vente automobile : record en juin");
        _matches.GetCandidatesForUserAsync(userId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(0);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Match_skips_a_user_deleted_during_the_run_and_saves_the_others()
    {
        // Compte effacé (RGPD, cascade) pendant le matching : l'insertion de ses mentions viole la clé étrangère vers
        // users. Avant correctif, l'enregistrement unique de fin de job échouait pour TOUS les comptes (et l'évaluation
        // des règles, chaînée après dans FeedPollingJob, n'était pas lancée).
        UserId deleted = UserId.New();
        UserId other = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(deleted, "552032534", "Renault"),
            NewFavorite(other, "552032534", "Renault"),
        });
        FeedItem item = NewItem("Renault annonce une nouvelle usine");
        _matches.GetCandidatesForUserAsync(Arg.Any<UserId>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<FeedItem> { item });

        // La base refuse les écritures en attente quand elles concernent le compte supprimé.
        UserId? lastWriter = null;
        _matches.When(repository => repository.AddRangeAsync(
                Arg.Any<IEnumerable<FeedItemFavoriteMatch>>(), Arg.Any<CancellationToken>()))
            .Do(call => lastWriter = call.ArgAt<IEnumerable<FeedItemFavoriteMatch>>(0).First().UserId);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ => lastWriter == deleted
            ? Task.FromException<int>(new InvalidOperationException("Violation de clé étrangère vers users."))
            : Task.FromResult(1));
        _users.GetStatusAsync(deleted, Arg.Any<CancellationToken>()).Returns((UserStatus?)null);

        Result<FavoriteMatchSummary> result = await CreateHandler()
            .Handle(new MatchFavoritesInFeedItemsCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.MatchesCreated.Should().Be(1); // seule la mention du compte restant est enregistrée.
        result.Value.UsersSkipped.Should().Be(1);
        _unitOfWork.Received(1).DiscardPendingChanges();
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
