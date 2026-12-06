# F-019 — Alerte email sur modification d'une entreprise favorite

> **Statut** : ✅ Backend implémenté + **adapter Brevo livré (29 mai 2026)**. `CompanyFavoriteSnapshot` (un cliché vivant par `(UserId, SIREN)`) + `DiffWith(UniteLegale)` détecte les changements de dénomination / forme juridique / NAF / adresse / dirigeants (hash). Job Hangfire `favorite-refresh` cron `0 3 * * *` (désactivable). Notification MediatR `CompanyFavoriteChangedNotification` → 2 handlers : email (via `IEmailSender.SendFavoriteChangeAsync`) et push (via `INotificationDispatcher`, cf. F-020). Users sans compte INPI connecté passés silencieusement. **Adapter email Brevo** (provider France RGPD-compliant) : `BrevoEmailSender` (HttpClient typé, `POST /v3/smtp/email` avec header `api-key`) avec template HTML + texte, switch DI sur `Email:Brevo:ApiKey` (sans clé → fallback `LoggingEmailSender` dev). Reste : templates email enrichis (logo, branding).

> **Architecture liée** : F-019 est la **première implémentation** du patron formalisé par **ADR-013** (substrat de surveillance — stratégie `IStateMonitor<UniteLegale>` : retraits détectés, état comparé). F-048 (BODACC) est la première instance du patron `IItemStreamMonitor<TItem>` (flux append-only). L'extraction effective du runner mutualisé est planifiée pour F-057 (3ᵉ instance).

> **Robustesse (6 décembre 2026, `docs/17` §12)** : un compte supprimé (RGPD, cascade) pendant que le job l'interroge à l'INPI faisait échouer l'enregistrement de ses snapshots et l'exception interrompait **tout** le job jusqu'au retry Hangfire. Les écritures sont désormais enregistrées compte par compte via `PerUserSaver` : un compte disparu est ignoré (ligne `Information`), les suivants sont traités ; tout autre échec fait toujours échouer le job.

**Description** : un job quotidien re-fetch les fiches favorites. Si une modification est détectée (changement d'adresse, de dirigeant, dépôt d'un bilan, etc.), l'utilisateur reçoit un email résumant les changements.

**Valeur user** : première fonction de veille — passage d'un outil de consultation à un outil pro-actif.

**Complexité** : ★★★★

**APIs externes** : INPI RNE.

**Dépendances** : F-017.

**Détails techniques** :
- Cron job nocturne.
- Mécanisme de diff entre snapshots de fiches.
- Persistance des snapshots historiques (utile aussi pour de futures features de timeline).
- Gestion fine des erreurs (un user dont le compte INPI a expiré ne bloque pas les autres).

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Le job `favorite-refresh` lit chaque fiche par le lecteur unique (`DiffusableCompanyReader`) et réconcilie les
  données conservées (`FavoriteDiffusionReconciler`) : cliché **sans identité** (`identity_withheld`) pour une entreprise
  restreinte, quel que soit le mode — forme juridique et NAF restent suivis ; alertes d'une entreprise restreinte **sans
  valeurs** (« modifié (valeurs non affichées — diffusion restreinte) ») ; aucune alerte quand seule la disponibilité de
  l'identité change (champ retenu jamais comparé) ; événements neutralisés.
- Entreprise non réévaluable (compte INPI absent ou refusé, SIREN introuvable, INPI indisponible plus de 7 jours —
  `evaluated_at`) : nom retiré, identité du cliché retenue, sans alerte ni destruction.
- Email et push : titre au nom validé ou, à défaut, au SIREN. Compteurs du job : `FavoritesWithheld`, `MentionsPurged`.
