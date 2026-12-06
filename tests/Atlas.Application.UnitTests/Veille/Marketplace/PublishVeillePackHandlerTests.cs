using Atlas.Application.Veille.Marketplace;
using Atlas.Application.Veille.Marketplace.PublishVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

public sealed class PublishVeillePackHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private PublishVeillePackHandler CreateHandler() => new(_packs, _unitOfWork);

    [Fact]
    public async Task Handle_author_publishes_successfully()
    {
        Guid authorId = Guid.NewGuid();
        VeillePack pack = VeillePack.CreateUserPack(new UserId(authorId), "u-p", "P", string.Empty, Now).Value!;
        _packs.GetByCodeAsync("u-p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new PublishVeillePackCommand(authorId, "u-p"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Code.Should().Be("u-p");
        pack.Visibility.Should().Be(VeillePackVisibility.Public);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_forbidden_when_caller_is_not_author_of_a_visible_pack()
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new PublishVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackForbidden);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PackAccessCase.PrivateOfOther)]
    [InlineData(PackAccessCase.InactiveSystem)]
    [InlineData(PackAccessCase.InactivePublicOfOther)]
    public async Task Handle_returns_not_found_when_pack_is_invisible_to_caller(PackAccessCase accessCase)
    {
        // Avant F-049 (correctif) : 403 sur le brouillon d'autrui, ce qui confirmait son existence.
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(accessCase, caller, code: "p");
        VeillePackVisibility visibilityBefore = pack.Visibility;
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new PublishVeillePackCommand(caller.Value, "p"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        pack.Visibility.Should().Be(visibilityBefore, "non publié quand l'appelant est refusé");
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_fails_on_system_pack()
    {
        VeillePack systemPack = VeillePack.Create("cabinet-pi", "Cabinet PI", string.Empty, Now).Value!;
        _packs.GetByCodeAsync("cabinet-pi", Arg.Any<CancellationToken>()).Returns(systemPack);

        Result<VeillePackMarketplaceDto> result = await CreateHandler().Handle(
            new PublishVeillePackCommand(Guid.NewGuid(), "cabinet-pi"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.veille_pack_forbidden",
            "pack système n'a pas d'auteur user → refusé en amont par la garde author check");
    }
}
