# F-028 — API publique du projet

**Description** : exposition d'une API REST publique permettant à des tiers (devs, intégrations) d'utiliser les fonctions du projet via clé API.

**Valeur user** : intégration avec des CRMs, outils internes, scripts d'automatisation.

**Complexité** : ★★★★

**APIs externes** : aucune (exposition de l'existant).

**Dépendances** : MVP 1 complet.

**Détails techniques** : gestion des clés API, quotas, documentation Swagger / OpenAPI, rate limiting.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Prérequis : toute réponse de l'API publique passe par la vue de la politique de diffusion (même use case que l'API
  interne) ; aucune recherche par nom ne liste un EI restreint ; documentation publique du bloc `diffusion`.
