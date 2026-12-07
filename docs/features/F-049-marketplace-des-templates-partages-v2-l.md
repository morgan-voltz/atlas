# F-049 — Marketplace des templates partagés (V2 light, posée en MVP 2)

> **Statut** : ✅ Backend implémenté (MVP 2, 29 mai 2026). `VeillePack` étendu avec `AuthorUserId : UserId?` + `Visibility` enum (`System` / `Private` / `Public`) + compteur dénormalisé `LikesCount`. Nouvelle factory `CreateUserPack` (initialement `Private`). Méthodes `Publish` / `Unpublish` / `IncrementLikes` / `DecrementLikes` (avec plancher à 0). 2 nouvelles entités : `VeillePackLike` (index unique `(UserId, VeillePackId)`, cascade FK RGPD) et `VeillePackReport` (Pending / ReviewedNoAction / ReviewedRemoved, raison ≤ 500). Ports `IVeillePackLikeRepository`, `IVeillePackReportRepository` + extensions `GetPublicMarketplaceAsync` (paginé, trié `LikesCount desc, CreatedAt desc`) et `GetByAuthorAsync` sur `IVeillePackRepository`. 8 use cases MediatR (CreateUserVeillePack, Publish, Unpublish, Like, Unlike, Report, ListPublicMarketplace, GetMyAuthoredPacks). 8 endpoints sous `/veille/packs/*` (POST `/user`, PATCH `/user/{code}/publish|unpublish`, POST/DELETE `/{code}/like`, POST `/{code}/report`, GET `/community`, GET `/mine/authored`). Migration `AddVeillePackMarketplace` (3 colonnes sur `veille_pack` avec normalisation `System` des packs existants + 2 nouvelles tables, cascades FK RGPD). Modèle *report &amp; review* (modération a posteriori, pas de pré-modération). 21 tests (11 domaine + 10 handlers : Create / Like / Publish). **Reste** : UI MAUI (CRUD pack user + browse community + bouton like / report), workflow admin de revue des reports (endpoint et UI), recommandations / search facetté.

> **Correctif de contrôle d'accès (6 décembre 2026, branche `fix/F-049-packs-prives`)** : un pack utilisateur est créé `Private` **et** actif ; or le catalogue F-042 (`GET /veille/packs`, qui ne filtrait que sur `IsActive`) listait les brouillons de **tous** les utilisateurs, et `apply` / `sync` (qui ne vérifiaient que `IsActive`) permettaient à n'importe quel compte d'adopter le brouillon d'autrui (reproduit avec deux comptes : `200`, `subscriptionsAdded = 1`, pack listé dans le `/mine` du second compte). Like / report (`not_public`) et publish / unpublish (`403`) révélaient en outre l'existence d'un brouillon. Corrigé par une **règle de visibilité unique** portée par le domaine (`VeillePack.IsVisibleTo`) et appliquée à toute la surface — cf. § « Règles de visibilité » ci-dessous et `docs/11-api-endpoints.md`.

> **Intégrité des packs (6 décembre 2026, branche `fix/veille-integrite-packs`)** : (1) **espaces de noms disjoints** — le code d'un pack utilisateur commence par `u-`, celui d'un pack système jamais (invariant de `VeillePack`) : un utilisateur ne peut plus prendre le code d'un pack du catalogue, actuel ou futur, et l'amorçage du catalogue (`VeillePackSeeder`) ne modifie plus jamais un pack non système (il appliquait jusqu'ici `BumpVersion` / `SetSources` au pack trouvé par code, même celui d'un utilisateur ; il journalise désormais une erreur) ; (2) **format sûr** des codes (`[a-z0-9]` et tirets simples, ≤ 64 caractères, vérifié sur le code normalisé) — un `/` ou une espace rendait le pack inadressable ; (3) `POST /veille/packs/user` renvoie `Location: /veille/packs/mine/authored` (l'ancien chemin n'avait pas de `GET`) ; (4) la suppression d'un compte décrémente, dans la même transaction, le `LikesCount` des packs qu'il aimait — une seule fois, même si plusieurs suppressions du compte arrivent en même temps (verrou sur la ligne du compte). Détail : `docs/11-api-endpoints.md` § « Codes de pack », `docs/17-audit-securite-perf.md` §13.

> **Courses (6 décembre 2026, `docs/17` §16)** : deux créations de pack simultanées au même code répondaient 201 et 500 (constat d'origine, index unique du code) : la seconde reçoit `409 veille.veille_pack_code_already_used` ; deux likes simultanés du même compte répondent 204 chacun et ne comptent qu'une fois (auparavant : 204 et 500).

**Description** : les utilisateurs peuvent partager leurs templates de veille curés. D'autres users peuvent les adopter en un clic.

**Valeur user** : effet réseau, capitalisation collective, croissance organique. Les pros aiment partager leur expertise.

**Complexité** : ★★★★

**APIs externes** : aucune.

**Dépendances** : F-042.

**Détails techniques** :
- Templates "publics" exposés sur une page dédiée
- Système de votes / favoris communautaires
- Modération : modèle "report & review", pas de pré-modération sauf signal
- Avantage stratégique : crée du contenu généré par les users

## Règles de visibilité

Un pack est **visible** par un utilisateur s'il est **actif** et : **système** (F-042), **ou** **publié** (`Public`), **ou** **brouillon** (`Private`) dont il est l'auteur (`VeillePack.IsVisibleTo`). Toute la surface s'appuie sur cette règle :

| Surface | Comportement attendu |
|---|---|
| Catalogue F-042 `GET /veille/packs` | Packs **système** uniquement. Les packs utilisateurs n'y figurent jamais, même publiés : la fiche F-042 décrit des packs pré-curés par métier, proposés à l'onboarding (doc 12 : « choisis un pack métier pour démarrer »), et la marketplace a son propre catalogue. |
| Catalogue communautaire `GET /veille/packs/community` | Packs **publiés** actifs uniquement (inchangé). |
| `GET /veille/packs/mine/authored` | Tous **mes** packs, quel que soit leur état (inchangé). |
| `GET /veille/packs/mine` | Mes inscriptions aux packs **encore visibles** par moi. |
| `apply` / `sync` | Pack système, pack publié, ou **mon** brouillon (l'auteur peut appliquer son propre brouillon pour le tester). Visibilité vérifiée avant l'inscription. |
| `like` / `report` | Packs **publiés** ; pack visible non publié (système, mon brouillon) → `not_public`. |
| `unlike` | Idempotent sur un pack visible ; retirer **son** like reste toujours possible (donnée de l'utilisateur, qui connaissait déjà le pack). |
| `publish` / `unpublish` | Réservés à l'auteur ; `403` sur un pack visible d'autrui. |

**Pack invisible = pack inexistant** : le brouillon d'un autre utilisateur et un pack désactivé reçoivent, sur **toute** opération par code, la réponse d'un code inconnu (`404 veille.veille_pack_not_found`, même message) — jamais `403` ni `not_public`, qui confirmeraient son existence.

**Adhérent tiers d'un pack dépublié** : quand l'auteur repasse son pack en brouillon (`unpublish`), le pack sort de `/community` et du `/mine` de ses adhérents ; `apply` / `sync` / `like` / `report` leur répondent 404 — ils ne peuvent donc plus tirer l'état courant d'un brouillon. Rien n'est supprimé chez eux : les abonnements déjà créés restent les leurs (sources partagées, qu'ils ont pu suivre par ailleurs), l'inscription est conservée en sommeil et redevient visible si le pack est republié, et leur like reste retirable. Ce choix non destructif est réversible ; une suppression des inscriptions à la dépublication ne le serait pas.

**Limites connues** :

- Espace des codes **utilisateurs** (`u-…`) commun à tous les comptes (index unique) : `POST /veille/packs/user` répond `409 veille.veille_pack_code_already_used` si le code est pris, y compris par le brouillon d'un autre — cela révèle qu'un code est utilisé (ni le contenu, ni l'auteur).
- Packs utilisateurs **hérités** (créés avant le 6 décembre 2026) : codes conservés tels quels, sans migration, éventuellement hors de l'espace `u-` ou mal formés.
- Publier un pack expose à tous les utilisateurs ses sources (URL comprises, via `apply` puis `GET /feed/subscriptions`) : c'est l'objet même du partage, à rappeler dans l'UI de publication.
- Aucun endpoint ne permet à un adhérent de se désinscrire d'un pack (l'inscription dormante d'un pack dépublié ne peut pas être supprimée par l'utilisateur, hors suppression de compte).
