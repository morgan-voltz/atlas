# F-004 — Recherche entreprise par SIREN

> **Statut** : ✅ **Validé en réel le 31 mai 2026** (compte INPI habilité, suite Bruno `90-INPI-E2E-CI` : Company Detail RENAULT → 200, SIREN + dénomination corrects). Implémenté (MVP 1, 27 mai 2026). Value object `Siren` (Luhn), port `ICompanyDataProvider`, adapter `RneCompanyProvider` (`GET /companies/{siren}`, token Bearer mis en cache + ré-auth sur 401), endpoint `GET /companies/{siren}`. **Mapping aligné sur la doc technique INPI v4.0** : navigation JSON **défensive** (`RneCompanyMapper`) — chemins documentés en primaire (`identite.denomination`, `entreprise.activitePrincipale.codeNAF`, `entreprise.adresseEntreprise`, `indicateurDiffusionINSEE`) + variantes en repli ; **dirigeants désormais mappés** (`composition.pouvoirs`). L'auth `/sso/login` est confirmée conforme. **Reste** : confirmation par un **appel authentifié réel** (compte INPI requis) — la navigation défensive dé-risque l'écart de schéma.

**Description** : l'utilisateur saisit un numéro SIREN (9 chiffres) et consulte la fiche complète de l'entreprise : identité, adresse, dirigeants, code NAF, activité, observations, établissements (le cas échéant).

**Valeur user** : c'est la fonction de base, l'équivalent du "search bar" d'un outil de recherche entreprise. Sans ça, le produit n'existe pas.

**Complexité** : ★★

**APIs externes** : INPI RNE (`GET /companies/{siren}`).

**Dépendances** : F-003.

**Détails techniques** :
- Validation SIREN côté Core (Luhn algorithm, format 9 chiffres).
- Mapping de la réponse JSON RNE vers le modèle de domaine `Company`.
- Gestion des champs absents (certaines entreprises n'ont pas tous les champs renseignés).
- Respect du flag de diffusion partielle (`diffusionINSEE = "N"` → affichage restreint).
- Réponse RNE 200 inexploitable — corps vide, page HTML, JSON tronqué, jeu de caractères inconnu, ou valeur JSON qui n'est pas un objet — → `inpi.unavailable` (502). Avant le 6 décembre 2026, un corps illisible levait une exception : **500** sur `GET /companies/{siren}` (et `report.pdf`, F-022), et interruption du job de rafraîchissement des favoris (F-017/F-019) — audit M10, `docs/17`. Rejet journalisé (`Warning`, `InpiResponseReader`) avec la route `GET companies/{siren}`, sans le SIREN ni le contenu (dirigeants = données personnelles).
