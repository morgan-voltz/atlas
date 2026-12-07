using Atlas.Application.UnitTests.Common;
using Atlas.Application.Veille;
using Atlas.Application.Veille.ApplyVeillePack;
using Atlas.Application.Veille.SyncVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille;

public sealed class SyncVeillePackHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly IVeillePackRepository _packRepo = Substitute.For<IVeillePackRepository>();
    private readonly IVeillePackEnrollmentRepository _enrollmentRepo = Substitute.For<IVeillePackEnrollmentRepository>();
    private readonly IVeilleSubscriptionRepository _subscriptionRepo = Substitute.For<IVeilleSubscriptionRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public SyncVeillePackHandlerTests() => _clock.UtcNow.Returns(Now);

    private SyncVeillePackHandler CreateHandler() =>
        new(_packRepo, _enrollmentRepo, new VeillePackEnroller(_subscriptionRepo, _clock), _unitOfWork);

    private static VeillePack PackAtVersion(int version, int sources)
    {
        VeillePack pack = VeillePack.Create("cabinet-pi", "Cabinet PI", "Veille PI", Now).Value!;
        pack.SetSources(Enumerable.Range(0, sources).Select(_ => FeedSourceId.New()).ToList());
        while (pack.Version < version)
        {
            pack.BumpVersion();
        }

        return pack;
    }

    [Fact]
    public async Task Handle_returns_not_enrolled_when_no_enrollment()
    {
        VeillePack pack = PackAtVersion(1, 2);
        _packRepo.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(Arg.Any<UserId>(), pack.Id, Arg.Any<CancellationToken>()).Returns((VeillePackEnrollment?)null);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.veille_pack_not_enrolled");
        await _unitOfWork.ShouldNotHaveSavedAsync();
    }

    [Fact]
    public async Task Handle_is_noop_when_up_to_date()
    {
        VeillePack pack = PackAtVersion(1, 3);
        VeillePackEnrollment enrollment = VeillePackEnrollment.Create(UserId.New(), pack.Id, 1, Now);
        _packRepo.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(Arg.Any<UserId>(), pack.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _subscriptionRepo.ExistsAsync(Arg.Any<UserId>(), Arg.Any<FeedSourceId>(), Arg.Any<CancellationToken>()).Returns(true);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SubscriptionsAdded.Should().Be(0);
        await _subscriptionRepo.DidNotReceive().AddAsync(Arg.Any<VeilleSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_subscribes_missing_sources_and_bumps_applied_version()
    {
        VeillePack pack = PackAtVersion(2, 3);
        VeillePackEnrollment enrollment = VeillePackEnrollment.Create(UserId.New(), pack.Id, 1, Now);
        _packRepo.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(Arg.Any<UserId>(), pack.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _subscriptionRepo.ExistsAsync(Arg.Any<UserId>(), Arg.Any<FeedSourceId>(), Arg.Any<CancellationToken>()).Returns(false);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SubscriptionsAdded.Should().Be(3);
        result.Value!.Version.Should().Be(2);
        enrollment.AppliedVersion.Should().Be(2);
        _enrollmentRepo.Received(1).Update(enrollment);
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.VeilleSubscriptionUserSource);
    }

    [Fact]
    public async Task Handle_is_replayed_once_on_the_state_left_by_a_concurrent_synchronisation()
    {
        // L'autre synchronisation a créé l'abonnement manquant entre nos lectures et notre enregistrement
        // (docs/17 §16) : rejouée sur l'inscription relue, celle-ci n'ajoute rien et réussit.
        VeillePack pack = PackAtVersion(2, 1);
        VeillePackEnrollment stale = VeillePackEnrollment.Create(UserId.New(), pack.Id, 1, Now);
        VeillePackEnrollment reread = VeillePackEnrollment.Create(UserId.New(), pack.Id, 2, Now);
        _packRepo.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(Arg.Any<UserId>(), pack.Id, Arg.Any<CancellationToken>()).Returns(stale, reread);
        _subscriptionRepo.ExistsAsync(Arg.Any<UserId>(), Arg.Any<FeedSourceId>(), Arg.Any<CancellationToken>())
            .Returns(false, true);
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.VeilleSubscriptionUserSource);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SubscriptionsAdded.Should().Be(0);
        _enrollmentRepo.Received(1).Update(reread);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_not_enrolled_when_the_enrollment_vanished_before_the_replay()
    {
        // Course perdue puis inscription effacée en cascade (compte ou pack supprimé) avant le nouvel essai.
        VeillePack pack = PackAtVersion(2, 1);
        VeillePackEnrollment stale = VeillePackEnrollment.Create(UserId.New(), pack.Id, 1, Now);
        _packRepo.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(Arg.Any<UserId>(), pack.Id, Arg.Any<CancellationToken>())
            .Returns(stale, (VeillePackEnrollment?)null);
        _subscriptionRepo.ExistsAsync(Arg.Any<UserId>(), Arg.Any<FeedSourceId>(), Arg.Any<CancellationToken>()).Returns(false);
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.VeilleSubscriptionUserSource);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotEnrolled);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    // ---- F-049 : visibilité, vérifiée AVANT l'inscription ----

    [Theory]
    [InlineData(PackAccessCase.System)]
    [InlineData(PackAccessCase.PublicOfOther)]
    [InlineData(PackAccessCase.OwnPrivate)]
    public async Task Handle_syncs_enrolled_pack_visible_to_caller(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "pack", sourceCount: 2);
        VeillePackEnrollment enrollment = VeillePackEnrollment.Create(caller, pack.Id, pack.Version, Now);
        _packRepo.GetByCodeAsync("pack", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _subscriptionRepo.ExistsAsync(Arg.Any<UserId>(), Arg.Any<FeedSourceId>(), Arg.Any<CancellationToken>()).Returns(false);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(caller.Value, "pack"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.SubscriptionsAdded.Should().Be(2);
        _enrollmentRepo.Received(1).Update(enrollment);
    }

    [Theory]
    [InlineData(PackAccessCase.PrivateOfOther)]
    [InlineData(PackAccessCase.InactiveSystem)]
    [InlineData(PackAccessCase.InactivePublicOfOther)]
    public async Task Handle_returns_not_found_for_pack_invisible_to_caller_even_when_enrolled(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "pack");
        VeillePackEnrollment enrollment = VeillePackEnrollment.Create(caller, pack.Id, pack.Version, Now);
        _packRepo.GetByCodeAsync("pack", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(caller.Value, "pack"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        await _subscriptionRepo.DidNotReceive().AddAsync(Arg.Any<VeilleSubscription>(), Arg.Any<CancellationToken>());
        _enrollmentRepo.DidNotReceive().Update(Arg.Any<VeillePackEnrollment>());
        await _unitOfWork.ShouldNotHaveSavedAsync();
    }

    [Fact]
    public async Task Handle_returns_not_found_rather_than_not_enrolled_for_private_draft_of_another_user()
    {
        // Sans cet ordre (visibilité puis inscription), un 409 not_enrolled confirmerait l'existence du brouillon.
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PrivateOfOther, caller, code: "pack");
        _packRepo.GetByCodeAsync("pack", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns((VeillePackEnrollment?)null);

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(caller.Value, "pack"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
    }

    [Fact]
    public async Task Handle_returns_not_found_to_third_party_adherent_once_author_unpublishes()
    {
        var adherent = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, adherent, code: "pack");
        VeillePackEnrollment enrollment = VeillePackEnrollment.Create(adherent, pack.Id, pack.Version, Now);
        _packRepo.GetByCodeAsync("pack", Arg.Any<CancellationToken>()).Returns(pack);
        _enrollmentRepo.GetAsync(adherent, pack.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        pack.Unpublish(); // l'auteur repasse son pack en brouillon après l'adhésion

        Result<ApplyVeillePackResult> result =
            await CreateHandler().Handle(new SyncVeillePackCommand(adherent.Value, "pack"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        enrollment.AppliedVersion.Should().Be(1, "l'inscription n'est pas touchée (dormante)");
        await _subscriptionRepo.DidNotReceive().AddAsync(Arg.Any<VeilleSubscription>(), Arg.Any<CancellationToken>());
    }
}
