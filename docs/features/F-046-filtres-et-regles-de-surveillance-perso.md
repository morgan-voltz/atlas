# F-046 — Filtres et règles de surveillance personnalisées

> **Statut** : ✅ Backend implémenté (MVP 2, 29 mai 2026). Entité `FeedRule` (UserId + critères AND : `KeywordPattern` / `SourceId` / `MentionedSiren` (Siren) + actions : `NotifyEmail` / `NotifyPush`), invariants `Create` / `Update` (au moins un critère, au moins une action, nom ≤ 200, keyword ≤ 200), `RegisterEvaluation` / `RegisterTrigger`. Port `IFeedRuleRepository`. 5 use cases MediatR (`CreateFeedRule`, `UpdateFeedRule`, `DeleteFeedRule`, `ListMyFeedRules`, `EvaluateFeedRules`). Notification `FeedRuleMatchedNotification` + 2 handlers (`SendFeedRuleMatchedEmailHandler`, `DispatchFeedRuleMatchedPushHandler`) calqués sur F-019, gating sur `NotifyEmail` / `NotifyPush` par règle. Extension `IEmailSender.SendFeedRuleMatchedAsync` + adapters logging / capturing. 4 endpoints `/feed/rules` (POST/GET/PATCH/DELETE). Job Hangfire : `EvaluateFeedRulesCommand` chaîné dans `FeedPollingJob.PollAsync()` après `MatchFavoritesInFeedItemsCommand` (F-047) — voit donc les `FeedItemFavoriteMatch` pour évaluer `MentionedSiren`. Évaluation incrémentale par watermark `LastEvaluatedAt`. Table `feed_rule` (cascade FK user RGPD). 248 tests verts (89 domain + 155 application + 4 archi), dont 17 sur `FeedRule` (invariants + matching AND + watermark), CreateFeedRule (4), DeleteFeedRule (3), EvaluateFeedRules (4 — flux complet match/no-match/watermark). Adapter email **Brevo** livré le 29 mai 2026 (commun avec F-019) ; le `BrevoEmailSender` envoie les notifications de règle matchée via `SendFeedRuleMatchedAsync`. Reste : UI MAUI (CRUD des règles), validateurs FluentValidation câblés dans le pipeline si nécessaire.

> **Règle d'un autre utilisateur (6 décembre 2026)** : `PATCH` / `DELETE /feed/rules/{id}` répondent `404 veille.feed_rule_not_found` — exactement comme pour un id inconnu — au lieu de `403 veille.feed_rule_forbidden` (code supprimé), pour ne pas confirmer qu'un id de règle existe (même principe que F-049). Couvert par `UpdateFeedRuleHandlerTests`, `DeleteFeedRuleHandlerTests` et un test d'intégration à deux comptes (`VeilleIntegrityTests`).

> **Architecture liée** : `FeedRule` est le **support d'activation** des `WatchRule` futures. **F-057** étendra cette mécanique pour activer la surveillance sanctions par watchlist (« surveillance sanctions » comme `WatchRule`), réutilisant le moteur d'évaluation existant.

> **Robustesse (6 décembre 2026, `docs/17` §12)** : un compte supprimé pendant l'évaluation (règles effacées en cascade) faisait échouer l'enregistrement de leurs watermarks et interrompait le job. Enregistrement par compte via `PerUserSaver` : le compte disparu est ignoré, les règles des autres comptes sont évaluées et enregistrées. Limite (préexistante) : une règle supprimée par son propriétaire pendant l'évaluation fait encore échouer tout le `feed-polling` jusqu'au retry Hangfire.

**Description** : l'utilisateur configure des **filtres** sur sa timeline (par mot-clé, par entreprise favorite mentionnée, par source). Crée aussi des **règles** ("alerte-moi quand un nouvel item mentionne X").

**Valeur user** : transformer la veille passive en veille active et ciblée.

**Complexité** : ★★★

**APIs externes** : aucune.

**Dépendances** : F-044.

**Détails techniques** :
- Filtres : moteur de search-as-you-type sur les items en cache
- Règles : structure { critère, action } persistée
- Action : notification email, push, ou ajout à une liste dédiée

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Une règle portant sur le **SIREN d'une entreprise restreinte** (ou d'un favori sans nom validé) devient **inerte** :
  aucune mention n'est créée ni servie (garde de lecture des mentions). C'est voulu (le matching se fait sur le nom, que
  la loi retire) ; à signaler dans l'UI des règles.
