using Atlas.Application.Common.Behaviors;
using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites.ApplyLocalOppositionList;
using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies.Diffusion;

/// <summary>
/// Retenue de l'identité conservée de tous les suiveurs d'une entreprise évaluée restreinte (doc 04 §12.5.4) : SIREN
/// observés par le lecteur, comportement MediatR qui les applique en fin de requête, liste d'opposition locale au
/// démarrage.
/// </summary>
public sealed class StoredIdentityWithholdingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly ICompanyFavoriteSnapshotRepository _snapshots =
        Substitute.For<ICompanyFavoriteSnapshotRepository>();
    private readonly IFavoriteEventRepository _events = Substitute.For<IFavoriteEventRepository>();
    private readonly IFeedItemFavoriteMatchRepository _mentions = Substitute.For<IFeedItemFavoriteMatchRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();

    public StoredIdentityWithholdingTests()
    {
        _snapshots.GetBySirensAsync(Arg.Any<IReadOnlyCollection<Siren>>(), Arg.Any<CancellationToken>()).Returns([]);
        _events.GetBySirensAsync(Arg.Any<IReadOnlyCollection<Siren>>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    private StoredIdentityWithholder Withholder() => new(
        _favorites,
        _snapshots,
        _events,
        _mentions,
        new PerUserSaver(_unitOfWork, _users, NullLogger<PerUserSaver>.Instance));

    private static CompanyFavoriteSnapshot NamedSnapshot(UserId userId, Siren siren) =>
        CompanyFavoriteSnapshot.Capture(
            userId,
            siren,
            CompanyFavoriteSnapshotValues.Complete(
                Sentinel, "1000", "4322A", SentinelStreet, [new Dirigeant(SentinelDirigeant, "Gérant")]),
            Now.AddDays(-1));

    private static IReadOnlyCollection<Siren> AnySirens => Arg.Any<IReadOnlyCollection<Siren>>();

    private static IReadOnlyCollection<Siren> SirensAre(params Siren[] expected) =>
        Arg.Is<IReadOnlyCollection<Siren>>(sirens => sirens.SequenceEqual(expected));

    private void Followers(params CompanyFavorite[] favorites) =>
        _favorites.GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>()).Returns(favorites);

    // ── Retenue pour tous les suiveurs ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Every_follower_of_a_restricted_siren_loses_the_stored_identity()
    {
        UserId alice = UserId.New();
        UserId bob = UserId.New();
        CompanyFavorite aliceFavorite = CompanyFavorite.Mark(alice, EiSiren, Sentinel, Now.AddDays(-30));
        CompanyFavorite bobFavorite = CompanyFavorite.Mark(bob, EiSiren, Sentinel, Now.AddDays(-20));
        CompanyFavoriteSnapshot aliceSnapshot = NamedSnapshot(alice, EiSiren);
        CompanyFavoriteSnapshot bobSnapshot = NamedSnapshot(bob, EiSiren);
        FavoriteEvent bodacc = FavoriteEvent.Record(
            bob, EiSiren, FavoriteEventType.BodaccPublished, $"BODACC : Vente — {Sentinel}",
            $"Commerçant : {Sentinel}, Lyon", Now.AddDays(-2), "A-1");
        FavoriteEvent rne = FavoriteEvent.Record(
            alice, EiSiren, FavoriteEventType.RneChanged, $"Mise à jour de {Sentinel}", "Champ modifié : Adresse.",
            Now.AddDays(-3));
        Followers(aliceFavorite, bobFavorite);
        _snapshots.GetBySirensAsync(Arg.Any<IReadOnlyCollection<Siren>>(), Arg.Any<CancellationToken>())
            .Returns([aliceSnapshot, bobSnapshot]);
        _events.GetBySirensAsync(Arg.Any<IReadOnlyCollection<Siren>>(), Arg.Any<CancellationToken>())
            .Returns([bodacc, rne]);
        _mentions.RemoveForSirensAsync(Arg.Any<IReadOnlyCollection<Siren>>(), Arg.Any<CancellationToken>())
            .Returns(3);

        StoredIdentityWithholding result = await Withholder().WithholdAsync([EiSiren], CancellationToken.None);

        aliceFavorite.NameSnapshot.Should().BeNull();
        bobFavorite.NameSnapshot.Should().BeNull();
        aliceSnapshot.IdentityWithheld.Should().BeTrue();
        bobSnapshot.Denomination.Should().BeNull();
        bodacc.Title.Should().Be($"BODACC : Vente — {EiSiren.Value}");
        bodacc.Summary.Should().BeNull();
        rne.Title.Should().Be($"Mise à jour de {EiSiren.Value}");
        result.Should().Be(new StoredIdentityWithholding(
            FavoritesWithheld: 2, EventsNeutralized: 2, MentionsRemoved: 3, UsersSkipped: 0));
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _mentions.Received(1).RemoveForSirensAsync(SirensAre(EiSiren), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_follower_with_nothing_left_to_withhold_is_not_saved_again()
    {
        UserId alice = UserId.New();
        CompanyFavoriteSnapshot withheld = CompanyFavoriteSnapshot.Capture(
            alice, EiSiren, CompanyFavoriteSnapshotValues.WithIdentityWithheld("1000", "4322A"), Now);
        Followers(CompanyFavorite.Mark(alice, EiSiren, null, Now));
        _snapshots.GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>()).Returns([withheld]);

        StoredIdentityWithholding result = await Withholder().WithholdAsync([EiSiren], CancellationToken.None);

        result.FavoritesWithheld.Should().Be(0);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _mentions.Received(1).RemoveForSirensAsync(AnySirens, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_follower_deleted_meanwhile_is_skipped_without_blocking_the_others()
    {
        UserId deleted = UserId.New();
        UserId other = UserId.New();
        CompanyFavorite otherFavorite = CompanyFavorite.Mark(other, EiSiren, Sentinel, Now);
        Followers(CompanyFavorite.Mark(deleted, EiSiren, Sentinel, Now), otherFavorite);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("ligne disparue"), _ => Task.FromResult(1));
        _users.GetStatusAsync(deleted, Arg.Any<CancellationToken>()).Returns((UserStatus?)null);

        StoredIdentityWithholding result = await Withholder().WithholdAsync([EiSiren], CancellationToken.None);

        result.UsersSkipped.Should().Be(1);
        result.FavoritesWithheld.Should().Be(1);
        otherFavorite.NameSnapshot.Should().BeNull();
        _unitOfWork.Received(1).DiscardPendingChanges();
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_follower_nothing_else_is_read_or_deleted()
    {
        Followers();

        StoredIdentityWithholding result = await Withholder().WithholdAsync([EiSiren], CancellationToken.None);

        result.Should().Be(StoredIdentityWithholding.None);
        await _snapshots.DidNotReceive().GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>());
        await _mentions.DidNotReceive().RemoveForSirensAsync(AnySirens, Arg.Any<CancellationToken>());
    }

    // ── SIREN observés par le lecteur ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_reader_notes_every_sheet_evaluated_restricted_and_only_those()
    {
        var provider = Substitute.For<ICompanyDataProvider>();
        StubSheet(provider, Company(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique));
        StubSheet(provider, Company(PmSiren, StatutDiffusion.Inconnu, TypePersonne.Morale));
        StubSheet(provider, Diffusible(DiffusibleSiren));
        var observations = new RestrictedSirenObservations();
        DiffusableCompanyReader reader = Reader(provider, observations: observations);

        foreach (Siren siren in new[] { EiSiren, PmSiren, DiffusibleSiren })
        {
            (await reader.GetAsync(siren, Access, CancellationToken.None)).IsSuccess.Should().BeTrue();
        }

        observations.Drain().Should().BeEquivalentTo([EiSiren, PmSiren]);
        observations.Drain().Should().BeEmpty("une observation n'est appliquée qu'une fois");
    }

    [Fact]
    public async Task A_siren_of_the_local_opposition_list_is_observed_whatever_the_registry_says()
    {
        var provider = Substitute.For<ICompanyDataProvider>();
        StubSheet(provider, Diffusible(DiffusibleSiren));
        var observations = new RestrictedSirenObservations();
        var reader = new DiffusableCompanyReader(
            provider,
            Policy(DiffusionMode.Minimale, logger: null, DiffusibleSiren.Value),
            observations,
            NullLogger<DiffusableCompanyReader>.Instance);

        await reader.GetAsync(DiffusibleSiren, Access, CancellationToken.None);

        observations.Drain().Should().Equal(DiffusibleSiren);
    }

    // ── Comportement MediatR : fin de requête ───────────────────────────────────────────────────────────────────

    private sealed record Ping : IRequest<string>;

    private (StoredIdentityWithholdingBehavior<Ping, string> Behavior, IServiceProvider Services) Behavior(
        RestrictedSirenObservations observations,
        ILogger<StoredIdentityWithholdingBehavior<Ping, string>>? logger = null)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(StoredIdentityWithholder)).Returns(_ => Withholder());
        services.GetService(typeof(IUnitOfWork)).Returns(_unitOfWork);
        var behavior = new StoredIdentityWithholdingBehavior<Ping, string>(
            observations, services, logger ?? NullLogger<StoredIdentityWithholdingBehavior<Ping, string>>.Instance);
        return (behavior, services);
    }

    [Fact]
    public async Task Sirens_observed_during_a_request_are_withheld_once_it_completes()
    {
        var observations = new RestrictedSirenObservations();
        (StoredIdentityWithholdingBehavior<Ping, string> behavior, _) = Behavior(observations);
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), EiSiren, Sentinel, Now);
        Followers(favorite);

        string response = await behavior.Handle(new Ping(), _ =>
        {
            observations.Observe(EiSiren);
            return Task.FromResult("fiche");
        }, CancellationToken.None);

        response.Should().Be("fiche");
        favorite.NameSnapshot.Should().BeNull();
        await _favorites.Received(1).GetBySirensAsync(SirensAre(EiSiren), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_nested_request_leaves_the_withholding_to_the_outermost_one()
    {
        var observations = new RestrictedSirenObservations();
        (StoredIdentityWithholdingBehavior<Ping, string> behavior, _) = Behavior(observations);
        Followers();

        await behavior.Handle(new Ping(), async _ =>
        {
            await behavior.Handle(new Ping(), __ =>
            {
                observations.Observe(EiSiren);
                return Task.FromResult("interne");
            }, CancellationToken.None);

            // Pas encore : la requête externe a peut-être des écritures en attente.
            await _favorites.DidNotReceive().GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>());
            return "externe";
        }, CancellationToken.None);

        await _favorites.Received(1).GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Nothing_is_withheld_when_the_handler_throws()
    {
        var observations = new RestrictedSirenObservations();
        (StoredIdentityWithholdingBehavior<Ping, string> behavior, _) = Behavior(observations);

        Func<Task> act = () => behavior.Handle(new Ping(), _ =>
        {
            observations.Observe(EiSiren);
            throw new InvalidOperationException("échec du handler");
        }, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await _favorites.DidNotReceive().GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_withholding_never_fails_the_request_and_logs_no_siren()
    {
        var observations = new RestrictedSirenObservations();
        var logger = new RecordingLogger<StoredIdentityWithholdingBehavior<Ping, string>>();
        (StoredIdentityWithholdingBehavior<Ping, string> behavior, _) = Behavior(observations, logger);
        _favorites.GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("base indisponible"));

        string response = await behavior.Handle(new Ping(), _ =>
        {
            observations.Observe(EiSiren);
            return Task.FromResult("fiche");
        }, CancellationToken.None);

        response.Should().Be("fiche");
        _unitOfWork.Received(1).DiscardPendingChanges();
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
        logger.Mentions(EiSiren.Value).Should()
            .BeFalse("un SIREN observé peut être celui d'une opposition adressée à Atlas");
    }

    [Fact]
    public async Task A_request_without_observation_resolves_no_withholding_service()
    {
        var observations = new RestrictedSirenObservations();
        (StoredIdentityWithholdingBehavior<Ping, string> behavior, IServiceProvider services) = Behavior(observations);

        await behavior.Handle(new Ping(), _ => Task.FromResult("ok"), CancellationToken.None);

        services.ReceivedCalls().Should().BeEmpty();
    }

    // ── Liste d'opposition locale au démarrage ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_local_opposition_list_is_applied_to_every_follower()
    {
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), DiffusibleSiren, "ZZDIFFUSIBLE", Now);
        Followers(favorite);
        var handler = new ApplyLocalOppositionListHandler(
            Settings(DiffusionMode.Minimale, DiffusibleSiren.Value, EiSiren.Value), Withholder());

        Result<LocalOppositionListSummary> result =
            await handler.Handle(new ApplyLocalOppositionListCommand(), CancellationToken.None);

        result.Value.Should().Be(new LocalOppositionListSummary(
            Sirens: 2, FavoritesWithheld: 1, EventsNeutralized: 0, MentionsRemoved: 0, UsersSkipped: 0));
        favorite.NameSnapshot.Should().BeNull();
        await _favorites.Received(1).GetBySirensAsync(
            Arg.Is<IReadOnlyCollection<Siren>>(sirens =>
                sirens.Count == 2 && sirens.Contains(DiffusibleSiren) && sirens.Contains(EiSiren)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_local_opposition_the_startup_reads_nothing()
    {
        var handler = new ApplyLocalOppositionListHandler(DiffusionSettings.Default, Withholder());

        Result<LocalOppositionListSummary> result =
            await handler.Handle(new ApplyLocalOppositionListCommand(), CancellationToken.None);

        result.Value!.Sirens.Should().Be(0);
        await _favorites.DidNotReceive().GetBySirensAsync(AnySirens, Arg.Any<CancellationToken>());
    }
}
