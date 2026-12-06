using Atlas.Application.Veille.Marketplace.UnlikeVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

public sealed class UnlikeVeillePackHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IVeillePackLikeRepository _likes = Substitute.For<IVeillePackLikeRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private UnlikeVeillePackHandler CreateHandler() => new(_packs, _likes, _unitOfWork);

    private static VeillePack PublishedPack(UserId author)
    {
        VeillePack pack = VeillePack.CreateUserPack(author, "u-p", "P", string.Empty, Now).Value!;
        pack.Publish();
        return pack;
    }

    [Fact]
    public async Task Handle_removes_like_and_decrements_counter_atomically()
    {
        VeillePack pack = PublishedPack(new UserId(Guid.NewGuid()));
        var userId = Guid.NewGuid();
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.GetAsync(new UserId(userId), pack.Id, Arg.Any<CancellationToken>())
            .Returns(VeillePackLike.Create(pack.Id, new UserId(userId), Now));

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(userId, "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _likes.Received(1).RemoveAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _packs.Received(1).DecrementLikesAsync(pack.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_is_idempotent_when_not_liked()
    {
        VeillePack pack = PublishedPack(new UserId(Guid.NewGuid()));
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.GetAsync(Arg.Any<UserId>(), Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>())
            .Returns((VeillePackLike?)null);

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(Guid.NewGuid(), "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _packs.DidNotReceive().DecrementLikesAsync(Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>());
        await _likes.DidNotReceive().RemoveAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_not_found_when_pack_missing()
    {
        _packs.GetByCodeAsync("missing", Arg.Any<CancellationToken>()).Returns((VeillePack?)null);

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(Guid.NewGuid(), "missing"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.veille_pack_not_found");
    }

    // ---- F-049 : visibilité ----

    [Theory]
    [InlineData(PackAccessCase.System)]
    [InlineData(PackAccessCase.PublicOfOther)]
    [InlineData(PackAccessCase.OwnPrivate)]
    public async Task Handle_is_idempotent_without_like_on_pack_visible_to_caller(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns((VeillePackLike?)null);

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(PackAccessCase.PrivateOfOther)]
    [InlineData(PackAccessCase.InactiveSystem)]
    [InlineData(PackAccessCase.InactivePublicOfOther)]
    public async Task Handle_returns_not_found_without_like_on_pack_invisible_to_caller(PackAccessCase accessCase)
    {
        // Un 204 « idempotent » sur le brouillon d'autrui le distinguerait d'un code inconnu (404).
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns((VeillePackLike?)null);

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        await _likes.DidNotReceive().RemoveAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
        await _packs.DidNotReceive().DecrementLikesAsync(Arg.Any<VeillePackId>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_removes_own_like_even_after_author_unpublished_the_pack()
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _likes.GetAsync(caller, pack.Id, Arg.Any<CancellationToken>())
            .Returns(VeillePackLike.Create(pack.Id, caller, Now));
        pack.Unpublish(); // liké quand il était public, repassé en brouillon depuis

        Result result = await CreateHandler().Handle(
            new UnlikeVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue("retirer sa propre donnée ne révèle rien que l'appelant ne sache déjà");
        await _likes.Received(1).RemoveAsync(Arg.Any<VeillePackLike>(), Arg.Any<CancellationToken>());
        await _packs.Received(1).DecrementLikesAsync(pack.Id, Arg.Any<CancellationToken>());
    }
}
