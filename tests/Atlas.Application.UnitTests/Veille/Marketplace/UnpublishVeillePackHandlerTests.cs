using Atlas.Application.Veille.Marketplace;
using Atlas.Application.Veille.Marketplace.UnpublishVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

public sealed class UnpublishVeillePackHandlerTests
{
    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private UnpublishVeillePackHandler CreateHandler() => new(_packs, _unitOfWork);

    [Fact]
    public async Task Handle_author_unpublishes_own_public_pack()
    {
        var author = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.OwnPrivate, author, code: "p");
        pack.Publish();
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new UnpublishVeillePackCommand(author.Value, "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Visibility.Should().Be("Private");
        pack.Visibility.Should().Be(VeillePackVisibility.Private);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_is_idempotent_on_own_draft()
    {
        var author = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.OwnPrivate, author, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new UnpublishVeillePackCommand(author.Value, "p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        pack.Visibility.Should().Be(VeillePackVisibility.Private);
    }

    [Theory]
    [InlineData(PackAccessCase.System)]
    [InlineData(PackAccessCase.PublicOfOther)]
    public async Task Handle_returns_forbidden_on_pack_visible_to_a_non_author(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        VeillePackVisibility visibilityBefore = pack.Visibility;
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new UnpublishVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackForbidden);
        pack.Visibility.Should().Be(visibilityBefore);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PackAccessCase.PrivateOfOther)]
    [InlineData(PackAccessCase.InactiveSystem)]
    [InlineData(PackAccessCase.InactivePublicOfOther)]
    public async Task Handle_returns_not_found_on_pack_invisible_to_caller(PackAccessCase accessCase)
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        VeillePackVisibility visibilityBefore = pack.Visibility;
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new UnpublishVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound, "ne pas révéler l'existence du brouillon d'autrui");
        pack.Visibility.Should().Be(visibilityBefore);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_not_found_when_pack_missing()
    {
        _packs.GetByCodeAsync("missing", Arg.Any<CancellationToken>()).Returns((VeillePack?)null);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new UnpublishVeillePackCommand(Guid.NewGuid(), "missing"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
    }
}
