using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Favorites;

public class RefreshFavoritesHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly ICompanyFavoriteSnapshotRepository _snapshots = Substitute.For<ICompanyFavoriteSnapshotRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IInpiCredentialsRepository _inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ICompanyDataProvider _companyProvider = Substitute.For<ICompanyDataProvider>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();
    private readonly IFavoriteEventRepository _events = Substitute.For<IFavoriteEventRepository>();
    private readonly IFeedItemFavoriteMatchRepository _mentions = Substitute.For<IFeedItemFavoriteMatchRepository>();

    public RefreshFavoritesHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
        _crypto.Decrypt(Arg.Any<string>()).Returns(ci => ci.ArgAt<string>(0) + "-decrypted");
    }

    private RefreshFavoritesHandler CreateHandler(DiffusionMode mode = DiffusionMode.Minimale) => new(
        _favorites,
        _snapshots,
        new FavoriteDiffusionReconciler(_snapshots, _events, _mentions, _clock),
        _users,
        _inpiCredentials,
        _crypto,
        Reader(_companyProvider, mode),
        new PerUserSaver(_unitOfWork, _users, NullLogger<PerUserSaver>.Instance),
        _publisher,
        NullLogger<RefreshFavoritesHandler>.Instance);

    /// <summary>Valeurs d'un cliché d'entité diffusible (identité comprise).</summary>
    private static CompanyFavoriteSnapshotValues Values(UniteLegale company) =>
        CompanyFavoriteSnapshotValues.Complete(
            company.Denomination,
            company.FormeJuridique,
            company.ActivitePrincipale?.Code,
            company.Adresse?.Line,
            company.Dirigeants);

    private static CompanyFavoriteSnapshot SnapshotOf(UserId userId, UniteLegale company, DateTimeOffset capturedAt) =>
        CompanyFavoriteSnapshot.Capture(userId, company.Siren, Values(company), capturedAt);

    private static User NewUser(out EmailAddress email)
    {
        email = EmailAddress.Create($"u-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }

    private static UniteLegale UniteLegale(string sirenValue, string denomination, string? forme = "SAS", string? naf = "62.01Z") =>
        new(
            Siren.Create(sirenValue).Value,
            denomination,
            forme,
            naf is null ? null : new Naf(naf, "Activité"),
            new Address("1 rue de la Paix", "75001", "Paris", "France"),
            new DateOnly(2010, 1, 1),
            StatutDiffusion.Diffusible,
            TypePersonne.Morale,
            OppositionProspection: null,
            Dirigeants: []);

    [Fact]
    public async Task User_without_inpi_credentials_is_skipped()
    {
        UserId userId = UserId.New();
        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>())
            .Returns(new List<UserId> { userId });
        _inpiCredentials.GetByUserIdAsync(userId, Arg.Any<CancellationToken>()).Returns((InpiCredentials?)null);

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersProcessed.Should().Be(0);
        await _publisher.DidNotReceive().Publish(Arg.Any<CompanyFavoriteChangedNotification>(), Arg.Any<CancellationToken>());
    }

    // ── Politique de diffusion (doc 04 §12.5) ─────────────────────────────────────

    [Theory]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Morale)]
    [InlineData(DiffusionMode.Stricte, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Stricte, TypePersonne.Morale)]
    public async Task A_restricted_favorite_keeps_no_identity_and_its_events_are_neutralized_without_alert(
        DiffusionMode mode, TypePersonne type)
    {
        // Favori hérité (nom et cliché nominatifs) d'une entreprise en diffusion partielle : quel que soit le mode ou
        // le type de personne, rien d'identifiant n'est conservé, et ce retrait n'est pas une « évolution » alertée.
        User user = NewUser(out _);
        UniteLegale company = Company(EiSiren, StatutDiffusion.Partielle, type);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, EiSiren, Sentinel, Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        CompanyFavoriteSnapshot legacy = SnapshotOf(user.Id, company, Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { legacy });
        StubSheet(_companyProvider, company);
        FavoriteEvent bodacc = FavoriteEvent.Record(
            user.Id, EiSiren, FavoriteEventType.BodaccPublished, $"BODACC : Vente — {Sentinel}", $"Commerçant : {Sentinel}",
            Now.AddDays(-3), "A-1");
        _events.GetForUserAndSirenAsync(user.Id, EiSiren, Arg.Any<CancellationToken>())
            .Returns(new List<FavoriteEvent> { bodacc });
        var captured = new List<CompanyFavoriteSnapshot>();
        _snapshots.When(repository => repository.AddAsync(Arg.Any<CompanyFavoriteSnapshot>(), Arg.Any<CancellationToken>()))
            .Do(call => captured.Add(call.ArgAt<CompanyFavoriteSnapshot>(0)));

        Result<FavoriteRefreshSummary> result = await CreateHandler(mode)
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.Value!.FavoritesWithheld.Should().Be(1);
        result.Value!.FavoritesWithChanges.Should().Be(0);
        favorite.NameSnapshot.Should().BeNull();
        bodacc.Title.Should().Be($"BODACC : Vente — {EiSiren.Value}");
        bodacc.Summary.Should().BeNull();
        await _snapshots.Received(1).RemoveAsync(legacy, Arg.Any<CancellationToken>());
        CompanyFavoriteSnapshot recaptured = captured.Should().ContainSingle().Subject;
        recaptured.IdentityWithheld.Should().BeTrue();
        recaptured.Denomination.Should().BeNull();
        recaptured.AdresseLine.Should().BeNull();
        recaptured.DirigeantsHash.Should().BeEmpty();
        await _publisher.DidNotReceive().Publish(Arg.Any<CompanyFavoriteChangedNotification>(), Arg.Any<CancellationToken>());
        await _mentions.Received(1).RemoveWithoutValidatedNameAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_change_of_a_restricted_company_is_alerted_without_values_and_titled_by_its_siren()
    {
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, EiSiren, null, Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        CompanyFavoriteSnapshot previous = CompanyFavoriteSnapshot.Capture(
            user.Id, EiSiren, CompanyFavoriteSnapshotValues.WithIdentityWithheld("1000", "4321A"), Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { previous });
        StubSheet(_companyProvider, Company(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique)); // NAF 4322A

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.Value!.FavoritesWithChanges.Should().Be(1);
        await _publisher.Received(1).Publish(
            Arg.Is<CompanyFavoriteChangedNotification>(notification =>
                notification.Denomination == null
                && notification.Changes.Count == 1
                && notification.Changes[0].Field == "NafCode"
                && notification.Changes[0].ValuesWithheld
                && notification.Changes[0].OldValue == null
                && notification.Changes[0].NewValue == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_company_becoming_diffusible_recovers_its_name_and_identity_without_alert()
    {
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, DiffusibleSiren, null, Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        CompanyFavoriteSnapshot previous = CompanyFavoriteSnapshot.Capture(
            user.Id, DiffusibleSiren, CompanyFavoriteSnapshotValues.WithIdentityWithheld("5499", "4322A"), Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { previous });
        StubSheet(_companyProvider, Company(DiffusibleSiren, StatutDiffusion.Diffusible, TypePersonne.Morale, "RENAULT"));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        favorite.NameSnapshot.Should().Be("RENAULT");
        result.Value!.FavoritesWithChanges.Should().Be(0, "l'identité redevenue disponible n'est pas une évolution de l'entreprise");
        await _snapshots.Received(1).AddAsync(
            Arg.Is<CompanyFavoriteSnapshot>(snapshot => !snapshot.IdentityWithheld && snapshot.Denomination == "RENAULT"),
            Arg.Any<CancellationToken>());
        await _publisher.DidNotReceive().Publish(Arg.Any<CompanyFavoriteChangedNotification>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, true)]
    public async Task A_transient_inpi_failure_keeps_a_recent_evaluation_but_withholds_a_stale_one(
        int daysSinceEvaluation, bool withheld)
    {
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, DiffusibleSiren, "RENAULT", Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        CompanyFavoriteSnapshot snapshot = SnapshotOf(user.Id, Diffusible(DiffusibleSiren), Now.AddDays(-daysSinceEvaluation));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { snapshot });
        _companyProvider.GetBySirenAsync(DiffusibleSiren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(InpiErrors.Unavailable));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.Value!.FavoritesFailed.Should().Be(1);
        (favorite.NameSnapshot is null).Should().Be(withheld);
        snapshot.IdentityWithheld.Should().Be(withheld);
        result.Value!.FavoritesWithheld.Should().Be(withheld ? 1 : 0);
    }

    [Fact]
    public async Task A_durable_failure_withholds_the_name_and_the_identity_without_destroying_the_snapshot()
    {
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, DiffusibleSiren, "RENAULT", Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        CompanyFavoriteSnapshot snapshot = SnapshotOf(user.Id, Diffusible(DiffusibleSiren), Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { snapshot });
        _companyProvider.GetBySirenAsync(DiffusibleSiren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(CompanyErrors.NotFound(DiffusibleSiren)));

        await CreateHandler().Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        favorite.NameSnapshot.Should().BeNull();
        snapshot.IdentityWithheld.Should().BeTrue();
        snapshot.NafCode.Should().NotBeNull("forme juridique et activité restent suivies");
        await _snapshots.DidNotReceive().RemoveAsync(Arg.Any<CompanyFavoriteSnapshot>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_user_without_inpi_access_has_names_and_identities_withheld_and_saved()
    {
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, DiffusibleSiren, "RENAULT", Now.AddDays(-30));
        CompanyFavoriteSnapshot snapshot = SnapshotOf(user.Id, Diffusible(DiffusibleSiren), Now.AddDays(-1));
        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>()).Returns(new List<UserId> { user.Id });
        _inpiCredentials.GetByUserIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns((InpiCredentials?)null);
        _favorites.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite> { favorite });
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot> { snapshot });

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.Value!.FavoritesWithheld.Should().Be(1);
        favorite.NameSnapshot.Should().BeNull();
        snapshot.IdentityWithheld.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _companyProvider.DidNotReceive().GetBySirenAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_diffusible_favorite_gets_its_server_validated_name()
    {
        // Le nom conservé suit le RNE (renommage), jamais un nom fourni par le client.
        User user = NewUser(out _);
        CompanyFavorite favorite = CompanyFavorite.Mark(user.Id, DiffusibleSiren, null, Now.AddDays(-30));
        ConnectedUserWith(user, favorite);
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavoriteSnapshot>());
        StubSheet(_companyProvider, Diffusible(DiffusibleSiren, "RENAULT SAS"));

        await CreateHandler().Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        favorite.NameSnapshot.Should().Be("RENAULT SAS");
    }

    private void ConnectedUserWith(User user, CompanyFavorite favorite)
    {
        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>()).Returns(new List<UserId> { user.Id });
        _inpiCredentials.GetByUserIdAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(user.Id, "enc-u", "enc-p", Now));
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _favorites.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite> { favorite });
    }

    [Fact]
    public async Task First_run_captures_initial_snapshot_without_notification()
    {
        User user = NewUser(out _);
        Siren siren = Siren.Create("552032534").Value;
        SetupConnectedUserWithFavorite(user, siren);
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavoriteSnapshot>());
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(UniteLegale("552032534", "Renault")));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FavoritesProcessed.Should().Be(1);
        result.Value!.FavoritesWithChanges.Should().Be(0);
        await _snapshots.Received(1).AddAsync(Arg.Any<CompanyFavoriteSnapshot>(), Arg.Any<CancellationToken>());
        await _publisher.DidNotReceive().Publish(Arg.Any<CompanyFavoriteChangedNotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Detected_change_publishes_notification_and_replaces_snapshot()
    {
        User user = NewUser(out _);
        Siren siren = Siren.Create("552032534").Value;
        SetupConnectedUserWithFavorite(user, siren);

        UniteLegale previous = UniteLegale("552032534", "Renault");
        UniteLegale current = UniteLegale("552032534", "Renault SAS"); // dénomination modifiée

        CompanyFavoriteSnapshot previousSnap = SnapshotOf(user.Id, previous, Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavoriteSnapshot> { previousSnap });
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(current));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FavoritesWithChanges.Should().Be(1);
        result.Value.UsersSkipped.Should().Be(0);
        await _snapshots.Received(1).RemoveAsync(previousSnap, Arg.Any<CancellationToken>());
        await _snapshots.Received(1).AddAsync(Arg.Is<CompanyFavoriteSnapshot>(s => s.Denomination == "Renault SAS"), Arg.Any<CancellationToken>());
        await _publisher.Received(1).Publish(
            Arg.Is<CompanyFavoriteChangedNotification>(n =>
                n.UserId == user.Id
                && n.SirenValue == "552032534"
                && n.Changes.Any(c => c.Field == "Denomination")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task No_change_does_not_publish_notification()
    {
        User user = NewUser(out _);
        Siren siren = Siren.Create("552032534").Value;
        SetupConnectedUserWithFavorite(user, siren);

        UniteLegale company = UniteLegale("552032534", "Renault");
        CompanyFavoriteSnapshot previousSnap = SnapshotOf(user.Id, company, Now.AddDays(-1));
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavoriteSnapshot> { previousSnap });
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(company));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FavoritesWithChanges.Should().Be(0);
        await _publisher.DidNotReceive().Publish(Arg.Any<CompanyFavoriteChangedNotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Processes_all_favorites_when_user_has_several()
    {
        // Couvre le fetch parallèle borné (M5) : tous les favoris sont traités, quel que soit l'ordre.
        User user = NewUser(out _);
        Siren siren1 = Siren.Create("552032534").Value;
        Siren siren2 = Siren.Create("652014051").Value;

        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>())
            .Returns(new List<UserId> { user.Id });
        _inpiCredentials.GetByUserIdAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(user.Id, "enc-u", "enc-p", Now));
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _favorites.GetByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new List<CompanyFavorite>
        {
            CompanyFavorite.Mark(user.Id, siren1, "Renault", Now),
            CompanyFavorite.Mark(user.Id, siren2, "Carrefour", Now),
        });
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavoriteSnapshot>()); // premier passage pour les deux
        _companyProvider.GetBySirenAsync(siren1, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(UniteLegale("552032534", "Renault")));
        _companyProvider.GetBySirenAsync(siren2, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(UniteLegale("652014051", "Carrefour")));

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FavoritesProcessed.Should().Be(2);
        await _snapshots.Received(2).AddAsync(Arg.Any<CompanyFavoriteSnapshot>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task User_deleted_during_the_refresh_is_skipped_and_the_next_users_are_processed()
    {
        // Compte effacé (RGPD, cascade) pendant que le job interroge l'INPI pour lui : l'enregistrement de ses
        // snapshots échoue. Avant correctif, l'exception interrompait tout le job jusqu'au retry Hangfire.
        User deleted = NewUser(out _);
        User other = NewUser(out _);
        Siren siren = Siren.Create("552032534").Value;
        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>())
            .Returns(new List<UserId> { deleted.Id, other.Id });
        foreach (User user in new[] { deleted, other })
        {
            _inpiCredentials.GetByUserIdAsync(user.Id, Arg.Any<CancellationToken>())
                .Returns(InpiCredentials.Create(user.Id, "enc-u", "enc-p", Now));
            _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
            _favorites.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
                .Returns(new List<CompanyFavorite> { CompanyFavorite.Mark(user.Id, siren, "Renault", Now) });
            _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
                .Returns(new List<CompanyFavoriteSnapshot>());
        }
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(UniteLegale("552032534", "Renault")));

        // 1er enregistrement (compte supprimé) : refusé par la base ; 2e (compte toujours actif) : accepté.
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<int>(new InvalidOperationException("Violation de clé étrangère vers users.")),
            Task.FromResult(1));
        _users.GetStatusAsync(deleted.Id, Arg.Any<CancellationToken>()).Returns((UserStatus?)null);
        _users.GetStatusAsync(other.Id, Arg.Any<CancellationToken>()).Returns(UserStatus.Active);

        Result<FavoriteRefreshSummary> result = await CreateHandler()
            .Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersProcessed.Should().Be(2);
        result.Value.UsersSkipped.Should().Be(1);
        _unitOfWork.Received(1).DiscardPendingChanges();
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _snapshots.Received(1).AddAsync(
            Arg.Is<CompanyFavoriteSnapshot>(snapshot => snapshot.UserId == other.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Write_failure_of_a_user_who_still_exists_still_fails_the_job()
    {
        // Garde-fou : seul un compte disparu est ignoré ; un autre échec reste un vrai défaut (retry Hangfire).
        User user = NewUser(out _);
        Siren siren = Siren.Create("552032534").Value;
        SetupConnectedUserWithFavorite(user, siren);
        _snapshots.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavoriteSnapshot>());
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(UniteLegale("552032534", "Renault")));
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("Panne de la base.")));
        _users.GetStatusAsync(user.Id, Arg.Any<CancellationToken>()).Returns(UserStatus.Active);

        Func<Task> act = () => CreateHandler().Handle(new RefreshFavoritesCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Panne de la base.");
        _unitOfWork.DidNotReceive().DiscardPendingChanges();
    }

    private void SetupConnectedUserWithFavorite(User user, Siren siren)
    {
        _snapshots.GetUserIdsWithFavoritesAsync(Arg.Any<CancellationToken>())
            .Returns(new List<UserId> { user.Id });
        _inpiCredentials.GetByUserIdAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(user.Id, "enc-u", "enc-p", Now));
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _favorites.GetByUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite> { CompanyFavorite.Mark(user.Id, siren, "Renault", Now) });
    }
}
