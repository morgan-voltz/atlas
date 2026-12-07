# F-018 — Favoris : suivi d'une marque ou d'un brevet

> **Statut** : ✅ Backend implémenté (MVP 2, 29 mai 2026). Entités `TrademarkFavorite` (UserId, DepositNumber, NameSnapshot?, AddedAt) et `PatentFavorite` (UserId, PublicationNumber, TitleSnapshot?, AddedAt) avec ports repositories + erreurs métier. 6 use cases Application (Add/Remove/GetMine × 2). 6 endpoints `POST/DELETE/GET /favorites/trademarks` et `/favorites/patents` sous le même groupe `/favorites/*`. Persistence : tables `trademark_favorites` et `patent_favorites` (index unique `(user, dépôt/publication)`, cascade FK RGPD). Tests handlers (10) + cascade RGPD étendue. PR #41.

> **Correctif (6 décembre 2026, `docs/17` §12)** : `POST /favorites/trademarks` avec un numéro de dépôt de plus de 64 caractères répondait 500 (colonne `deposit_number` en `varchar(64)`, SQLSTATE 22001). `AddTrademarkFavoriteValidator` borne le numéro (après trim) à `TrademarkFavorite.MaxDepositNumberLength` → 400 `validation.failed`.

> **Correctif (6 décembre 2026, `docs/17` §16)** : même course que F-017 pour les marques et les brevets (index uniques par compte et numéro) : `409 favorites.trademark_already_favorite` / `favorites.patent_already_favorite` au lieu de 500.

**Description** : équivalent F-017 pour la PI.

**Valeur user** : suivi d'un portefeuille IP.

**Complexité** : ★★

**APIs externes** : aucune.

**Dépendances** : F-006, F-015.
