using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites.PollBodacc;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Favorites;

public class PollBodaccForFavoritesHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly Siren Renault = Siren.Create("552032534").Value;

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly IFavoriteEventRepository _events = Substitute.For<IFavoriteEventRepository>();
    private readonly IBodaccProvider _bodacc = Substitute.For<IBodaccProvider>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();

    public PollBodaccForFavoritesHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    private PollBodaccForFavoritesHandler CreateHandler(DiffusionPolicy? policy = null) => new(
        _favorites, _events, _bodacc, _clock,
        new PerUserSaver(_unitOfWork, _users, NullLogger<PerUserSaver>.Instance),
        NullLogger<PollBodaccForFavoritesHandler>.Instance,
        policy ?? Policy());

    private static CompanyFavorite NewFavorite(UserId userId, Siren siren, string? name) =>
        CompanyFavorite.Mark(userId, siren, name, Now);

    [Theory]
    [InlineData("Renault", "BODACC : Vente — Renault", "Commerçant : Renault, Boulogne")]
    [InlineData(null, "BODACC : Vente — 552032534", null)]
    public async Task Without_a_validated_name_the_event_cites_only_the_siren_and_drops_the_excerpt(
        string? validatedName, string expectedTitle, string? expectedSummary)
    {
        // Doc 04 §12.5 : nom nul = entreprise restreinte, non évaluée ou non réévaluable. L'extrait BODACC nomme le
        // commerçant (pour un entrepreneur individuel, la personne) : il n'est conservé qu'avec un nom validé.
        UserId user = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(user, Renault, validatedName),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                new("A-1", Now.AddDays(-1), "Vente", null, "Commerçant : Renault, Boulogne"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(Arg.Any<IReadOnlyCollection<UserId>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        await CreateHandler().Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        await _events.Received(1).AddAsync(
            Arg.Is<FavoriteEvent>(e => e.Title == expectedTitle && e.Summary == expectedSummary),
            Arg.Any<CancellationToken>());
    }

    private static BodaccAnnouncement NewAnnouncement(string id, string type = "Création") =>
        new(id, Now.AddDays(-1), type, Court: "Tribunal de commerce de Paris", Excerpt: "Détails de l'annonce.");

    [Fact]
    public async Task Handle_creates_event_per_user_for_each_new_announcement()
    {
        UserId u1 = UserId.New();
        UserId u2 = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
            NewFavorite(u2, Renault, "Renault"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                NewAnnouncement("A-1"),
                NewAnnouncement("A-2", "Procédure collective"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(Arg.Any<IReadOnlyCollection<UserId>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SirensQueried.Should().Be(1); // dédup cross-user : 1 appel API pour 2 users.
        result.Value!.EventsCreated.Should().Be(4); // 2 users × 2 annonces.
        result.Value!.UsersSkipped.Should().Be(0);
        await _events.Received(4).AddAsync(Arg.Any<FavoriteEvent>(), Arg.Any<CancellationToken>());
        // Un enregistrement par utilisateur (un compte supprimé en cours de route n'emporte pas les autres).
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_skips_a_user_deleted_during_polling_and_saves_the_others()
    {
        // Compte effacé (RGPD, cascade) pendant les appels BODACC : l'insertion de ses événements viole la clé
        // étrangère vers users. Avant correctif, l'enregistrement unique de fin de job échouait pour TOUS les comptes.
        UserId deleted = UserId.New();
        UserId other = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(deleted, Renault, "Renault"),
            NewFavorite(other, Renault, "Renault"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                NewAnnouncement("A-1"),
                NewAnnouncement("A-2"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(
                Arg.Any<IReadOnlyCollection<UserId>>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        // La base refuse les écritures en attente quand elles concernent le compte supprimé.
        UserId? lastWriter = null;
        _events.When(repository => repository.AddAsync(Arg.Any<FavoriteEvent>(), Arg.Any<CancellationToken>()))
            .Do(call => lastWriter = call.ArgAt<FavoriteEvent>(0).UserId);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ => lastWriter == deleted
            ? Task.FromException<int>(new InvalidOperationException("Violation de clé étrangère vers users."))
            : Task.FromResult(2));
        _users.GetStatusAsync(deleted, Arg.Any<CancellationToken>()).Returns((UserStatus?)null);

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.EventsCreated.Should().Be(2); // seuls ceux du compte restant sont enregistrés.
        result.Value!.UsersSkipped.Should().Be(1);
        _unitOfWork.Received(1).DiscardPendingChanges();
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_creates_an_announcement_once_per_user_when_several_followed_sirens_return_it()
    {
        // Une annonce peut remonter pour deux SIREN suivis par le même utilisateur : un second événement de même
        // ExternalId violerait l'index unique (user_id, external_id) et ferait échouer l'enregistrement.
        Siren other = Siren.Create("652014051").Value;
        UserId u1 = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
            NewFavorite(u1, other, "Carrefour"),
        });
        _bodacc.GetAnnouncementsAsync(
                Arg.Any<Siren>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                NewAnnouncement("A-1", "Fusion"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(
                Arg.Any<IReadOnlyCollection<UserId>>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SirensQueried.Should().Be(2);
        result.Value!.EventsCreated.Should().Be(1);
        await _events.Received(1).AddAsync(
            Arg.Is<FavoriteEvent>(e => e.UserId == u1 && e.ExternalId == "A-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_skips_already_known_announcements()
    {
        UserId u1 = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                NewAnnouncement("A-1"),
                NewAnnouncement("A-2"),
            }));
        // A-1 déjà connu : on doit créer seulement A-2.
        _events.GetKnownExternalIdsForUsersAsync(Arg.Any<IReadOnlyCollection<UserId>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>> { [u1] = new[] { "A-1" } });

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.EventsCreated.Should().Be(1);
        await _events.Received(1).AddAsync(
            Arg.Is<FavoriteEvent>(e => e.ExternalId == "A-2" && e.Type == FavoriteEventType.BodaccPublished),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_counts_failure_and_continues_with_other_sirens()
    {
        Siren other = Siren.Create("652014051").Value;
        UserId u1 = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
            NewFavorite(u1, other, "Carrefour"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Fail(BodaccErrors.Unavailable));
        _bodacc.GetAnnouncementsAsync(other, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                NewAnnouncement("B-1"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(Arg.Any<IReadOnlyCollection<UserId>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SirensQueried.Should().Be(1);
        result.Value!.SirensFailed.Should().Be(1);
        result.Value!.EventsCreated.Should().Be(1);
    }

    [Fact]
    public async Task Handle_does_not_save_when_no_events_created()
    {
        UserId u1 = UserId.New();
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>()));

        Result<BodaccPollSummary> result = await CreateHandler()
            .Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.EventsCreated.Should().Be(0);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Created_event_uses_announcement_published_date_as_occurredAt()
    {
        UserId u1 = UserId.New();
        DateTimeOffset annDate = Now.AddDays(-5);
        _favorites.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            NewFavorite(u1, Renault, "Renault"),
        });
        _bodacc.GetAnnouncementsAsync(Renault, Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(new List<BodaccAnnouncement>
            {
                new("A-1", annDate, "Création", null, "Excerpt"),
            }));
        _events.GetKnownExternalIdsForUsersAsync(Arg.Any<IReadOnlyCollection<UserId>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<UserId, IReadOnlyCollection<string>>());

        await CreateHandler().Handle(new PollBodaccForFavoritesCommand(), CancellationToken.None);

        // L'OccurredAt doit être la date de l'annonce, pas Now (tri timeline correct).
        await _events.Received(1).AddAsync(
            Arg.Is<FavoriteEvent>(e => e.OccurredAt == annDate),
            Arg.Any<CancellationToken>());
    }
}
