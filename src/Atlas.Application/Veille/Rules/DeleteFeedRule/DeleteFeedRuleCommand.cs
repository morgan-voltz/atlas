using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Rules.DeleteFeedRule;

/// <summary>
/// Supprime une règle de surveillance (F-046). Règle inconnue ou appartenant à un autre utilisateur :
/// <c>veille.feed_rule_not_found</c> dans les deux cas (la règle d'autrui est traitée comme inexistante).
/// </summary>
public sealed record DeleteFeedRuleCommand(Guid UserId, Guid RuleId) : IRequest<Result>;
