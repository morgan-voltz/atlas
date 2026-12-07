# F-012 — Conformité RGPD MVP

> **Statut** : 🟡 Backend implémenté (MVP 1, 27 mai 2026). **Export** (art. 20) : `GET /account/export` → JSON structuré sans données sensibles (pas de hash, ni credentials/secret INPI). **Effacement** (art. 17) : `DELETE /account` → suppression de l'utilisateur avec **cascade** EF (FK `ON DELETE CASCADE`) sur compte, refresh tokens, credentials INPI, codes 2FA, historique — validé sur Postgres réel. **Reste à faire (UI/contenu)** : politique de confidentialité, page CGU, bannière cookies (côté MAUI/site, F-009/F-011).

> **Compteurs dénormalisés (6 décembre 2026)** : la cascade efface aussi les likes de packs de veille du compte (F-049) ; dans la même transaction que l'effacement, `UserRepository.DeleteAsync` décrémente le `LikesCount` des packs concernés, que la cascade ne maintient pas. La ligne du compte est verrouillée avant le décrément : des suppressions concurrentes du même compte (double clic, rejeu) ne décrémentent qu'une fois.

**Description** : politique de confidentialité, page CGU, mécanismes d'export et de suppression du compte utilisateur, bannière cookies.

**Valeur user** : obligation légale, mais aussi gage de sérieux pour les early adopters.

**Complexité** : ★★★

**APIs externes** : aucune.

**Dépendances** : F-001.

**Détails techniques** : voir doc dédiée sécurité/RGPD pour les détails.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Respect du **statut de diffusion** (INSEE, R. 123-232-1) et de l'**opposition à la prospection** (R. 123-320) :
  politique unique, lecture fail-closed, données conservées sans identité d'entité restreinte, journaux sans identité,
  remise à zéro des données héritées par migration (`ApplyDiffusionPolicyToStoredData`). Licence applicable : licence
  RNE de l'INPI (pas Etalab). **Avis juridique requis** : doc 04 §12.6.
- Opposition adressée directement à Atlas : liste d'opposition locale `Diffusion:SirensRestreints` (variable
  d'environnement, jamais commitée), appliquée aux données conservées de tous les suiveurs **au démarrage** de l'API,
  avant toute requête et tout job ; une évaluation « restreinte » observée par une lecture de fiche vaut aussi pour
  tous les suiveurs (doc 04 §12.5.4).

---

## MVP 2 — Should have (mois 4–8)

**Objectif** : étoffer le produit avec les fonctions qui en font un vrai outil utilisable au quotidien. Le repo est public, on cherche les premiers feedbacks utilisateurs.

> **Le MVP 2 intègre également le Cluster Veille (F-041 à F-050)**, qui est documenté dans une section dédiée plus bas. Le cluster veille est une **feature majeure différenciante** (cf. ADR-009) et constitue la moitié du périmètre fonctionnel de ce jalon.
