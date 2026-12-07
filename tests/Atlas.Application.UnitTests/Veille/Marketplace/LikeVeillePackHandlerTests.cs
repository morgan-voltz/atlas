using Atlas.Application.UnitTests.Common;
using Atlas.Application.Veille.Marketplace.LikeVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

public sealed class LikeVeillePackHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IVeillePackLikeRepository _likes = Substitute.For<IVeillePackLikeRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public LikeVeillePackHandlerTests() => _clock.UtcNow.Returns(Now);

    private LikeVeillePackHandler CreateHandler() => new(_packs, _likes, _clock, _unitOfWork);

    private static VeillePack PublishedPack(UserId author)
    {
        VeillePack pack = VeillePack.CreateUserPack(author, "u-p", "P", string.Empty, Now).Value!;
        pack.Publish();
        return pack;
    }

    [Fact]
    public async Task Handle_increments_counter_and_persists_like()
    {
        VeillePack pack = PublishedPack(new UserId(Guid.NewGuid()));
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.ExistsAsync(Arg.Any<UserId>(), Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>()).Returns(false);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(Guid.NewGuid(), "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        // M7 : l'incrément est atomique côté repository (et non plus un read-modify-write sur l'entité).
        await _packs.Received(1).IncrementLikesAsync(pack.Id, Arg.Any<CancellationToken>());
        await _likes.Received(1).AddAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.VeillePackLikeUserPack);
    }

    [Fact]
    public async Task Handle_succeeds_without_counting_twice_when_a_concurrent_like_wins_the_race()
    {
        // Double clic : les deux likes passent le contrôle, l'index unique n'en garde qu'un et seule la requête qui
        // l'a enregistré incrémente le compteur (docs/17 §16).
        VeillePack pack = PublishedPack(new UserId(Guid.NewGuid()));
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.ExistsAsync(Arg.Any<UserId>(), Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>()).Returns(false);
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.VeillePackLikeUserPack);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(Guid.NewGuid(), "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _packs.DidNotReceive().IncrementLikesAsync(Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_is_idempotent_when_already_liked()
    {
        VeillePack pack = PublishedPack(new UserId(Guid.NewGuid()));
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.ExistsAsync(Arg.Any<UserId>(), Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>()).Returns(true);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(Guid.NewGuid(), "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _packs.DidNotReceive().IncrementLikesAsync(Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>());
        await _likes.DidNotReceive().AddAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PackAccessCase.System)]
    [InlineData(PackAccessCase.OwnPrivate)]
    public async Task Handle_returns_not_public_for_visible_pack_outside_marketplace(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotPublic);
        await _likes.DidNotReceive().AddAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PackAccessCase.PrivateOfOther)]
    [InlineData(PackAccessCase.InactiveSystem)]
    [InlineData(PackAccessCase.InactivePublicOfOther)]
    public async Task Handle_returns_not_found_for_pack_invisible_to_caller(PackAccessCase accessCase)
    {
        // Avant F-049 (correctif) : « not_public » sur le brouillon d'autrui, ce qui confirmait son existence.
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        await _likes.DidNotReceive().AddAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
        await _packs.DidNotReceive().IncrementLikesAsync(Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>());
        await _unitOfWork.ShouldNotHaveSavedAsync();
    }

    [Fact]
    public async Task Handle_returns_not_found_when_pack_missing()
    {
        _packs.GetByCodeAsync("missing", Arg.Any<CancellationToken>()).Returns((VeillePack?)null);

        Result result = await CreateHandler().Handle(
            new LikeVeillePackCommand(Guid.NewGuid(), "missing"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.veille_pack_not_found");
    }
}
