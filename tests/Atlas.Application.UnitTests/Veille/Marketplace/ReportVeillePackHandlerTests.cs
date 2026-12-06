using Atlas.Application.Veille.Marketplace.ReportVeillePack;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

public sealed class ReportVeillePackHandlerTests
{
    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IVeillePackReportRepository _reports = Substitute.For<IVeillePackReportRepository>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public ReportVeillePackHandlerTests() => _clock.UtcNow.Returns(VeillePackFixtures.Now);

    private ReportVeillePackHandler CreateHandler() => new(_packs, _reports, _clock, _unitOfWork);

    [Fact]
    public async Task Handle_persists_pending_report_on_public_pack()
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _reports.ExistsPendingByReporterAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns(false);

        Result result = await CreateHandler().Handle(
            new ReportVeillePackCommand(caller.Value, "p", "Sources hors sujet"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _reports.Received(1).AddAsync(
            Arg.Is<VeillePackReport>(report =>
                report.VeillePackId == pack.Id
                && report.ReporterUserId == caller
                && report.Status == VeillePackReportStatus.Pending),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_is_idempotent_while_a_report_is_pending()
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);
        _reports.ExistsPendingByReporterAsync(caller, pack.Id, Arg.Any<CancellationToken>()).Returns(true);

        Result result = await CreateHandler().Handle(
            new ReportVeillePackCommand(caller.Value, "p", "Encore"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _reports.DidNotReceive().AddAsync(Arg.Any<VeillePackReport>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_rejects_empty_reason()
    {
        var caller = UserId.New();
        VeillePack pack = VeillePackFixtures.Build(PackAccessCase.PublicOfOther, caller, code: "p");
        _packs.GetByCodeAsync("p", Arg.Any<CancellationToken>()).Returns(pack);

        Result result = await CreateHandler().Handle(
            new ReportVeillePackCommand(caller.Value, "p", "   "), CancellationToken.None);

        result.Error!.Code.Should().Be("veille.invalid_veille_pack_report");
        await _reports.DidNotReceive().AddAsync(Arg.Any<VeillePackReport>(), Arg.Any<CancellationToken>());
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
            new ReportVeillePackCommand(caller.Value, "p", "Motif"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotPublic);
        await _reports.DidNotReceive().AddAsync(Arg.Any<VeillePackReport>(), Arg.Any<CancellationToken>());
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
            new ReportVeillePackCommand(caller.Value, "p", "Motif"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
        await _reports.DidNotReceive().AddAsync(Arg.Any<VeillePackReport>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_not_found_when_pack_missing()
    {
        _packs.GetByCodeAsync("missing", Arg.Any<CancellationToken>()).Returns((VeillePack?)null);

        Result result = await CreateHandler().Handle(
            new ReportVeillePackCommand(Guid.NewGuid(), "missing", "Motif"), CancellationToken.None);

        result.Error.Should().Be(VeilleErrors.VeillePackNotFound);
    }
}
