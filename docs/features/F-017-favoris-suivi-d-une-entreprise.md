# F-017 — Favoris : suivi d'une entreprise

> **Statut** : ✅ Backend implémenté (MVP 2, 28 mai 2026). Entité `CompanyFavorite` (UserId + Siren + NameSnapshot optionnel + AddedAt) avec index unique `(UserId, Siren)` et cascade FK RGPD sur User. Endpoints `POST /favorites/companies`, `DELETE /favorites/companies/{siren}`, `GET /favorites/companies`. Couvre la base du tableau de bord et débloque F-019 (alertes) puis F-047 (timeline mixte veille+favoris, feature phare). **Reste** : UI MAUI (onglet « Mes favoris »).

> **Correctif (6 décembre 2026, `docs/17` §16)** : deux ajouts simultanés du même favori (double clic) répondaient 204 et 500 (index unique `(UserId, Siren)`) : le second reçoit `409 favorites.company_already_favorite`, comme un ajout séquentiel.

**Description** : l'utilisateur marque une entreprise en favori. La fiche est alors accessible depuis un onglet "Mes favoris" et automatiquement mise à jour à chaque consultation.

**Valeur user** : pose les bases du tableau de bord et des alertes.

**Complexité** : ★★

**APIs externes** : aucune.

**Dépendances** : F-004, F-001.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Le nom d'un favori (`NameSnapshot`) est **validé côté serveur** : le `name` envoyé par le client est ignoré ; le
  serveur relit la fiche à l'ajout (1 appel INPI) et ne conserve que la dénomination d'une entreprise **diffusible**
  (`null` sinon, ou si la fiche est illisible). Réévalué chaque nuit (F-019). `name: null` → « Nom non affiché ».
- Retrait d'un favori : cliché, événements et mentions de veille supprimés.
- Noms hérités (saisis côté client avant le correctif) retirés par la migration `ApplyDiffusionPolicyToStoredData`.
