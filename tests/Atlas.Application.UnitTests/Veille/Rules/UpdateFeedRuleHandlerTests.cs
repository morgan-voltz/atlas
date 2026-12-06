using Atlas.Application.Veille.Rules;
using Atlas.Application.Veille.Rules.UpdateFeedRule;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Veille.Rules;

public sealed class UpdateFeedRuleHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly IFeedRuleRepository _rules = Substitute.For<IFeedRuleRepository>();
    private readonly IFeedSourceRepository _sources = Substitute.For<IFeedSourceRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private UpdateFeedRuleHandler CreateHandler() => new(_rules, _sources, _unitOfWork);

    [Fact]
    public async Task Handle_owner_updates_rule()
    {
        var ownerId = UserId.New();
        FeedRule rule = FeedRule.Create(ownerId, "Ma règle", "atlas", null, null, true, false, Now).Value!;
        _rules.GetByIdAsync(rule.Id, Arg.Any<CancellationToken>()).Returns(rule);

        Result<FeedRuleDto> result = await CreateHandler().Handle(
            RenameCommand(ownerId.Value, rule.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Name.Should().Be("Renommée");
        rule.KeywordPattern.Should().Be("dotnet");
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_returns_not_found_when_missing()
    {
        _rules.GetByIdAsync(Arg.Any<FeedRuleId>(), Arg.Any<CancellationToken>()).Returns((FeedRule?)null);

        Result<FeedRuleDto> result = await CreateHandler().Handle(
            RenameCommand(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(VeilleErrors.FeedRuleNotFound);
    }

    [Fact]
    public async Task Handle_returns_not_found_when_rule_belongs_to_another_user()
    {
        var ownerId = UserId.New();
        FeedRule rule = FeedRule.Create(ownerId, "Règle privée", "atlas", null, null, true, false, Now).Value!;
        _rules.GetByIdAsync(rule.Id, Arg.Any<CancellationToken>()).Returns(rule);

        Result<FeedRuleDto> result = await CreateHandler().Handle(
            RenameCommand(Guid.NewGuid(), rule.Id.Value), CancellationToken.None);

        // La règle d'autrui est traitée comme inexistante (principe F-049) : même erreur qu'un id inconnu, pas de 403
        // qui confirmerait que l'identifiant existe. Et elle n'est pas modifiée.
        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(VeilleErrors.FeedRuleNotFound);
        rule.Name.Should().Be("Règle privée");
        rule.KeywordPattern.Should().Be("atlas");
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private static UpdateFeedRuleCommand RenameCommand(Guid userId, Guid ruleId) =>
        new(
            userId,
            ruleId,
            "Renommée",
            "dotnet",
            SourceId: null,
            MentionedSiren: null,
            NotifyEmail: true,
            NotifyPush: false,
            IsActive: true);
}
