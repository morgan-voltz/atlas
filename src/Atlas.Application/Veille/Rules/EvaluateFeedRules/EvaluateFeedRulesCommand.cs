using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Rules.EvaluateFeedRules;

/// <summary>
/// Évalue toutes les règles actives contre les items ingérés depuis leur dernière évaluation
/// (F-046). Publie une <c>FeedRuleMatchedNotification</c> par règle déclenchée, consommée par
/// les handlers email et push. Idempotente : ré-exécutable après échec sans double-notif
/// grâce au watermark <c>LastEvaluatedAt</c> persisté par règle.
/// </summary>
public sealed record EvaluateFeedRulesCommand : IRequest<Result<FeedRuleEvaluationSummary>>;

/// <summary>
/// Bilan d'un passage, journalisé par <c>FeedPollingJob</c>. Les compteurs mesurent le travail effectué, y compris pour
/// un compte supprimé pendant son évaluation (ses alertes sont déjà publiées) ; <paramref name="UsersSkipped"/> compte
/// ces comptes, dont les watermarks n'ont pas été enregistrés (<c>PerUserSaver</c>, <c>docs/17</c> §11).
/// </summary>
public sealed record FeedRuleEvaluationSummary(
    int RulesProcessed,
    int RulesTriggered,
    int MatchesTotal,
    int UsersSkipped);
