# API Atlas — inventaire des endpoints

> **Périmètre** : tous les endpoints HTTP exposés par `Atlas.Api`, groupés par domaine fonctionnel.
> Document **vivant** : à mettre à jour à chaque PR qui ajoute, modifie ou supprime un endpoint.

**Dernière mise à jour** : 6 décembre 2026 — révocation des sessions d'un compte supprimé ou suspendu (401 sur tous les endpoints 🔐) ; section F-049 (marketplace des packs de veille) et règles de visibilité des packs (correctif de contrôle d'accès) ; erreurs 500 évitables : réattribution d'un token push (`POST /devices`), bornes du numéro de dépôt (`POST /favorites/trademarks`) et de l'URL normalisée (`POST /feed/sources`) ; codes TOTP à usage unique (anti-rejeu, `/auth/2fa/*`) ; liens d'email invalides en 400 (doc alignée sur le code).

---

## Conventions générales

### Authentification

| Mécanisme | Détail |
|---|---|
| **Schéma** | `Authorization: Bearer {access_token}` (JWT RS256) |
| **Émission** | `POST /auth/login` ou `POST /auth/2fa/verify` |
| **Durée de vie** | 15 minutes (`Jwt:AccessTokenMinutes`) |
| **Refresh** | `POST /auth/refresh` (cookie HttpOnly `atlas_refresh`, rotatif) |
| **Révocation** | Le jeton d'un compte **supprimé** (`DELETE /account`) ou **suspendu** est refusé sur tous les endpoints 🔐 même avant son expiration : `401` + `WWW-Authenticate: Bearer error="invalid_token"`, sans corps (comme un jeton expiré). Suppression : effet immédiat (dès la requête suivante) sur l'instance qui la traite. Suspension : effet sous `Auth:UserStatusCacheDuration` (30 s) tant qu'aucun use case n'invalide le cache d'état des comptes. Son refresh échoue (`users.invalid_refresh_token`), de même que la vérification 2FA d'un compte suspendu depuis le login (`users.invalid_two_factor_challenge`). Le verrouillage temporaire (`users.account_locked`) ne coupe pas les sessions ouvertes. Cf. `docs/17` §10. |

Légende dans le tableau d'inventaire :
- 🔓 **Anonyme** — pas d'authentification requise.
- 🔐 **Authentifié** — `Authorization: Bearer …` obligatoire.
- 🚦 **Rate-limited** — politique `auth-strict` (10 req / 60 s par IP ou par `sub`).
- 🧪 **Dev only** — actif uniquement si `ASPNETCORE_ENVIRONMENT=Development`.

### Format des erreurs

Toutes les erreurs métier respectent **RFC 7807 ProblemDetails** :

```json
{
  "type": "users.invalid_credentials",
  "title": "users.invalid_credentials",
  "status": 401,
  "detail": "Identifiants invalides."
}
```

Mapping `code métier → status HTTP` centralisé dans [`ErrorHttpMapping.cs`](../src/Atlas.Api/Endpoints/ErrorHttpMapping.cs).

### Sécurité transverse (Lots 2a + 2b)

- **CORS** : seules les origines listées dans `Cors:AllowedOrigins` sont autorisées (jamais `*`).
- **Headers de sécurité** : `X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin`, `X-Frame-Options: DENY`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`, `Permissions-Policy` restrictive.
- **HSTS** hors Development.
- **Rate limiting global** : 100 req / 60 s par `sub` (ou par IP si anonyme).
- **Rate limiting `expensive`** (audit M3, en plus du global) : 20 req / 60 s par compte, partagées entre `POST /downloads/bulk`, `GET /companies/{siren}/report.pdf` et `GET /companies/{siren}/attachments/{id}/download` (endpoints qui consomment le quota INPI de l'utilisateur).

---

## Health

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/` | 🔓 | Health check minimal — `{ name: "Atlas API", status: "ok" }` |

---

## Authentification — `/auth/*`

Cf. [`AuthEndpoints.cs`](../src/Atlas.Api/Endpoints/AuthEndpoints.cs) et [`AuthContracts.cs`](../src/Atlas.Api/Endpoints/AuthContracts.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/auth/register` | 🔓 🚦 | Inscription. Body `{ email, password }`. Envoie un email de vérification (lien valable 24 h, `Auth:EmailVerificationTokenLifetime`). |
| `GET` | `/auth/verify-email?userId=&token=` | 🔓 | Active le compte à partir du lien email. |
| `POST` | `/auth/resend-verification` | 🔓 🚦 | Renvoie un lien de vérification neuf (valable 24 h). Body `{ email }`. **Réponse uniforme** (anti-énumération) : 200 même si l'email est inconnu ou déjà vérifié. |
| `POST` | `/auth/forgot-password` | 🔓 🚦 | Demande de réinitialisation. Body `{ email }`. **Réponse uniforme** : 200 même si l'email est inconnu. Envoie un lien (expire sous 1 h). |
| `POST` | `/auth/reset-password` | 🔓 🚦 | Réinitialise le mot de passe. Body `{ userId, token, newPassword }` (mdp ≥ 12). Token à usage unique ; **révoque toutes les sessions actives**. |
| `POST` | `/auth/login` | 🔓 🚦 | Authentification mot de passe. Body `{ email, password }`. Retourne soit `{ accessToken, expiresAt }` + cookie refresh, soit `{ twoFactorRequired: true, challengeToken }`. |
| `POST` | `/auth/refresh` | 🔓 🚦 | Rotation du refresh token (cookie `atlas_refresh`). Retourne un nouvel `accessToken`. |
| `POST` | `/auth/logout` | 🔓 | Révoque le refresh token + supprime le cookie. Idempotent. |

### 2FA TOTP — `/auth/2fa/*`

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/auth/2fa/setup` | 🔐 | Génère un secret TOTP, retourne `{ secret, qrUrl, recoveryCodes }`. |
| `POST` | `/auth/2fa/enable` | 🔐 | Active la 2FA après vérification d'un code. Body `{ code }`. |
| `POST` | `/auth/2fa/disable` | 🔐 | Désactive la 2FA. Body `{ code }`. |
| `POST` | `/auth/2fa/verify` | 🔓 🚦 | Valide le code TOTP lors d'une connexion. Body `{ challengeToken, code }`. Retourne `{ accessToken, expiresAt }` + cookie refresh. |

**Codes TOTP à usage unique** (RFC 6238 §5.2) : un code accepté par `enable`, `verify` ou `disable` ne l'est plus — ni rejoué, même avec un défi encore valide, ni présenté au même instant par une autre requête (une seule aboutit) — et un code d'un pas antérieur au dernier accepté est refusé aussi. Réponse identique à un code faux : `users.invalid_two_factor_code` (401). Conséquence côté client : un code qui vient de servir (activation suivie d'une connexion dans les mêmes 30 s, double soumission) est refusé ; il faut le code suivant de l'application d'authentification. Les codes de secours restent acceptés par `verify`. Cf. `docs/17` §11.

### Codes d'erreur principaux

| Code | HTTP | Sens |
|---|---|---|
| `users.email_already_in_use` | 409 | Email déjà inscrit |
| `users.invalid_credentials` | 401 | Login ou mot de passe invalide |
| `users.email_not_verified` | 403 | Compte non vérifié |
| `users.account_locked` | 423 | Trop d'échecs (verrouillage temporaire) |
| `users.invalid_refresh_token` | 401 | Cookie refresh invalide/expiré |
| `users.invalid_two_factor_code` | 401 | Code TOTP invalide **ou déjà utilisé** (anti-rejeu), ou code de secours invalide |
| `users.invalid_two_factor_challenge` | 401 | Challenge token expiré/invalide |
| `users.invalid_verification_token` | 400 | Lien de vérification d'email invalide ou expiré (`GET /auth/verify-email`) |
| `users.invalid_password_reset_token` | 400 | Lien de réinitialisation invalide ou expiré (`POST /auth/reset-password`) |
| `users.two_factor_already_enabled` | 409 | 2FA déjà actif |
| `users.two_factor_not_enabled` | 409 | 2FA non actif |

Les deux liens d'email répondent **400**, pas 401 : leur jeton est une donnée de la requête, pas une authentification HTTP (endpoints anonymes, aucun défi `WWW-Authenticate` possible, RFC 9110 §15.5.2), et un 401 est lu par les clients comme une session expirée — le client web relancerait un refresh, rejouerait la requête puis afficherait « session expirée » au lieu du message propre au lien. Même logique que `inpi.invalid_credentials` (400).

---

## Connexion compte INPI — `/inpi/connection`

Cf. [`InpiEndpoints.cs`](../src/Atlas.Api/Endpoints/InpiEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/inpi/connection` | 🔐 | Stocke les identifiants INPI chiffrés (AES-256-GCM) après test de connexion `/sso/login`. Body `{ username, password }`. |
| `GET` | `/inpi/connection` | 🔐 | Statut du compte INPI (`Active`, `Invalid`, `NotConfigured`). Jamais les credentials. |
| `DELETE` | `/inpi/connection` | 🔐 | Supprime les credentials chiffrés. |

| Code | HTTP | Sens |
|---|---|---|
| `inpi.invalid_credentials` | 400 | Test `/sso/login` refusé |
| `inpi.api_access_not_allowed` | 403 | Compte INPI sans droit API |
| `inpi.unavailable` | 502 | RNE injoignable, en erreur ou trop lent (budget du pipeline de résilience dépassé) ; réponse `/sso/login` illisible (corps vide, page HTML, JSON tronqué ou non décodable, jeu de caractères inconnu ou non pris en charge comme UTF-7) ou sans jeton — jamais une 500 |
| `inpi.not_connected` | 409 | Aucun compte INPI lié (pour les endpoints qui en ont besoin) |

---

## Entreprises — `/companies`

Cf. [`CompaniesEndpoints.cs`](../src/Atlas.Api/Endpoints/CompaniesEndpoints.cs). Tous 🔐 et nécessitent `inpi.not_connected` = false.

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/companies?name=&page=&pageSize=` | 🔐 | Recherche par dénomination. Pagination. |
| `GET` | `/companies/{siren}` | 🔐 | Fiche complète (identité, NAF, adresse, dirigeants…). Publie `SearchPerformedNotification`. |
| `GET` | `/companies/{siren}/attachments` | 🔐 | F-013 — liste des actes et bilans (`{ id, type, name, depositedAt?, sizeBytes?, isConfidential }`), `type` ∈ `Acte` / `Bilan`. Pièces supprimées à la source exclues ; `isConfidential` = confidentialité INPI différente de `Public` (fail-safe : valeur absente ou inconnue comprise). |
| `GET` | `/companies/{siren}/attachments/{id}/download` | 🔐 | F-013 — PDF de la pièce (proxy INPI, toujours `application/pdf`, fichier `{siren}_{acte\|bilan}_{dateDépôt}_{id}.pdf` ; un corps INPI sans signature `%PDF-` n'est jamais relayé). L'`id` issu de la liste suffit : la famille (route INPI `actes/{id}/download` ou `bilans/{id}/download`) et la confidentialité sont **résolues côté serveur** dans la liste du SIREN — 2 appels INPI (liste + téléchargement), d'où la politique de rate limiting **`expensive`** (20 req/min/compte, M3 ; `429` au-delà). |
| `GET` | `/companies/{siren}/report.pdf` | 🔐 | F-022 — rapport PDF (identité, NAF, adresse, dirigeants, documents). Rate limiting `expensive`. |

| Code | HTTP | Sens |
|---|---|---|
| `companies.invalid_siren` | 400 | SIREN mal formé (9 chiffres + Luhn) |
| `companies.not_found` | 404 | SIREN inconnu du RNE |
| `companies.attachment_not_found` | 404 | Id absent de la liste des pièces de ce SIREN (inconnu, supprimé à la source ou d'une autre entreprise), ou inconnu de l'INPI au téléchargement |
| `companies.attachment_confidential` | 403 | Pièce non publique (confidentialité INPI ≠ `Public`, fail-safe) : refus décidé par Atlas, sans appel de téléchargement INPI (seule la liste est relue) |
| `inpi.api_access_not_allowed` | 403 | L'INPI refuse la liste ou le téléchargement d'une pièce listée `Public` (403 : « l'utilisateur authentifié n'a pas les habilitations nécessaires ») — compte INPI non habilité |
| `inpi.unavailable` | 502 | RNE injoignable, en erreur, trop lent (budget du pipeline de résilience dépassé) ou circuit ouvert ; réponse illisible — corps vide, page HTML, JSON tronqué, jeu de caractères inconnu ou non pris en charge (UTF-7), chaîne lue non décodable (UTF-8 invalide, surrogate UTF-16 isolé : toute la fiche, la page de recherche ou la liste est alors indisponible) — de la fiche, de la recherche, de la liste ou de `/sso/login` ; fiche qui n'est pas un objet JSON ; réponse de liste hors du contrat documenté ; fichier reçu qui n'est pas un PDF |

---

## Marques — `/trademarks`

Cf. [`TrademarksEndpoints.cs`](../src/Atlas.Api/Endpoints/TrademarksEndpoints.cs). Tous 🔐 et nécessitent INPI connecté.

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/trademarks?name=&page=&pageSize=` | 🔐 | Recherche par dénomination (INPI PI). |
| `GET` | `/trademarks/{depositNumber}` | 🔐 | Notice détaillée (classes de Nice, dates, statut). |
| `GET` | `/trademarks/{depositNumber}/image` | 🔐 | Proxy binaire de l'image/logo. |

| Code | HTTP | Sens |
|---|---|---|
| `trademarks.not_found` | 404 | Numéro de dépôt inconnu |
| `trademarks.image_not_found` | 404 | Pas d'image associée |
| `inpi.unavailable` | 502 | Émis à la place d'`inpi.pi_unavailable` (pas encore implémenté) : INPI PI injoignable ou en erreur (statut non 2xx) ; réponse 200 illisible (corps vide, page HTML, JSON tronqué ou non décodable, jeu de caractères inconnu ou non pris en charge comme UTF-7) ; notice `null` |
| `inpi.pi_unavailable` | 502 | **Prévu par l'ADR-018, pas encore émis par le code** (`inpi.unavailable` en attendant) : source INPI Propriété Industrielle injoignable (`apidiffusion` down / dé-enregistrée, timeout). À ne **pas** confondre avec un résultat vide ni avec un problème d'accès. Extension optionnelle `retryAfterSeconds`. Cf. ADR-018. |

---

## Brevets — `/patents` (F-015 / F-016)

Cf. [`PatentsEndpoints.cs`](../src/Atlas.Api/Endpoints/PatentsEndpoints.cs). 🔐 et nécessite INPI connecté.

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/patents?title=&inventor=&applicant=&page=&pageSize=` | 🔐 | F-016 — recherche multi-critères. Au moins un critère requis. Pagination clampée à `[1, 100]`. |
| `GET` | `/patents/{publicationNumber}` | 🔐 | F-015 — notice brevet : titre, déposant, inventeurs, dates, statut, abrégé. Le numéro est normalisé (majuscules, sans espace). |

| Code | HTTP | Sens |
|---|---|---|
| `patents.invalid_publication_number` | 400 | Format invalide (longueur 4-32, lettres/chiffres/`-`/`.`/`/`) |
| `patents.not_found` | 404 | Numéro de publication inconnu |
| `patents.empty_search` | 400 | Aucun critère de recherche fourni |
| `inpi.unavailable` | 502 | Émis à la place d'`inpi.pi_unavailable` (pas encore implémenté) : INPI PI injoignable ou en erreur (statut non 2xx) ; réponse 200 illisible (corps vide, page HTML, JSON tronqué ou non décodable, jeu de caractères inconnu ou non pris en charge comme UTF-7) ; notice `null` |
| `inpi.pi_unavailable` | 502 | **Prévu par l'ADR-018, pas encore émis par le code** (`inpi.unavailable` en attendant) : source INPI Propriété Industrielle injoignable (`apidiffusion` down / dé-enregistrée, timeout). À ne **pas** confondre avec un résultat vide ni avec un problème d'accès. Extension optionnelle `retryAfterSeconds`. Cf. ADR-018. |

---

## Historique de recherches — `/search-history`

Cf. [`SearchHistoryEndpoints.cs`](../src/Atlas.Api/Endpoints/SearchHistoryEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/search-history` | 🔐 | 200 dernières recherches de l'utilisateur (`type`, `query`, `createdAt`). |

---

## Compte utilisateur (RGPD) — `/account`

Cf. [`AccountEndpoints.cs`](../src/Atlas.Api/Endpoints/AccountEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/account/export` | 🔐 | Export RGPD (art. 20) — JSON structuré, **sans** hash de mot de passe ni credentials INPI. |
| `DELETE` | `/account` | 🔐 | Suppression du compte (art. 17). **Cascade FK** sur tout : refresh tokens, INPI credentials, codes 2FA, historique, favoris, snapshots, devices, mentions, événements. **Révoque les sessions** : l'access token encore valide est ensuite refusé en `401` sur tous les endpoints 🔐. |

---

## Favoris entreprise — `/favorites/companies` (F-017)

Cf. [`FavoritesEndpoints.cs`](../src/Atlas.Api/Endpoints/FavoritesEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/favorites/companies` | 🔐 | Marquer une entreprise en favori. Body `{ siren, name? }`. |
| `DELETE` | `/favorites/companies/{siren}` | 🔐 | Retirer un favori. |
| `GET` | `/favorites/companies` | 🔐 | Liste de mes favoris (`siren`, `name?`, `addedAt`), tri AddedAt desc. |
| `GET` | `/favorites/companies/export` | 🔐 | F-021 — export CSV. Fichier `favoris-entreprises.csv`. |

### Favoris marques (F-018)

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/favorites/trademarks` | 🔐 | Marquer une marque en favori. Body `{ depositNumber, name? }`. `depositNumber` ≤ 64 caractères après trim (taille de la colonne), sinon `400` `validation.failed`. |
| `DELETE` | `/favorites/trademarks/{depositNumber}` | 🔐 | Retirer un favori. |
| `GET` | `/favorites/trademarks` | 🔐 | Mes marques favorites (tri AddedAt desc). |
| `GET` | `/favorites/trademarks/export` | 🔐 | F-021 — export CSV (RFC 4180, UTF-8 + BOM). Fichier `favoris-marques.csv`. |

### Favoris brevets (F-018)

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/favorites/patents` | 🔐 | Marquer un brevet en favori. Body `{ publicationNumber, title? }`. Numéro normalisé. |
| `DELETE` | `/favorites/patents/{publicationNumber}` | 🔐 | Retirer un favori. |
| `GET` | `/favorites/patents` | 🔐 | Mes brevets favoris (tri AddedAt desc). |
| `GET` | `/favorites/patents/export` | 🔐 | F-021 — export CSV. Fichier `favoris-brevets.csv`. |

### Codes d'erreur favoris

| Code | HTTP | Sens |
|---|---|---|
| `favorites.company_already_favorite` | 409 | SIREN déjà en favori |
| `favorites.company_not_favorite` | 404 | Tentative de retrait sur un SIREN non favori |
| `favorites.invalid_siren` | 400 | SIREN mal formé |
| `favorites.trademark_already_favorite` | 409 | Marque déjà en favori |
| `favorites.trademark_not_favorite` | 404 | Marque non favori |
| `favorites.invalid_deposit_number` | 400 | Numéro de dépôt vide (trop long : `validation.failed`, 400) |
| `favorites.patent_already_favorite` | 409 | Brevet déjà en favori |
| `favorites.patent_not_favorite` | 404 | Brevet non favori |
| `favorites.invalid_publication_number` | 400 | Numéro de publication invalide |

---

## Devices push — `/devices` (F-020)

Cf. [`DevicesEndpoints.cs`](../src/Atlas.Api/Endpoints/DevicesEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/devices` | 🔐 | Enregistre / met à jour un token push. Body `{ platform, token, label? }`. `platform ∈ { "FcmAndroid", "ApnsIos", "WindowsWns", "MacOsApns" }`. Upsert sur token : même compte → l'enregistrement existant est « touché » (même `id`). Token encore enregistré par un **autre** compte (autre compte connecté sur l'appareil) → **réattribué** au compte courant : l'ancien enregistrement est supprimé (l'appareil ne reçoit plus les notifications de l'ancien compte), un nouveau est créé (nouvel `id`, rien n'est repris de l'ancien), y compris si l'ancien enregistrement disparaît pendant la requête. Réponse `200 { id }` identique en contenu à un premier enregistrement : rien ne révèle que le token était connu, ni de quel compte (seule la latence diffère légèrement) ; auparavant : `500`. Modèle de confiance : posséder le token vaut preuve de présence sur l'appareil — un token divulgué permet de détacher l'appareil d'un compte et d'y faire afficher les notifications d'un autre. Cf. `docs/17` §12. |
| `DELETE` | `/devices/{id}` | 🔐 | Désenregistre un device. Refuse les devices d'un autre user (404). |
| `GET` | `/devices` | 🔐 | Liste de mes devices (sans le token). Tri `lastSeenAt` desc. |

| Code | HTTP | Sens |
|---|---|---|
| `devices.not_found` | 404 | Device inconnu OU appartient à un autre user |
| `devices.invalid_token` | 400 | Token vide |
| `devices.invalid_platform` | 400 | Plateforme inconnue |

**Dispatch des notifications** : `INotificationDispatcher` → `CompositeNotificationDispatcher` → fan-out vers `FcmNotificationDispatcher` (Android + Web Push), `ApnsNotificationDispatcher` (iOS + macOS) et `WnsNotificationDispatcher` (Windows desktop), selon les plateformes configurées (`Fcm:*`, `Apns:*`, `Wns:*`). Cleanup auto des tokens morts (FCM 404/UNREGISTERED, APNs 410/BadDeviceToken, WNS 410/404).

---

## Veille — `/feed/*` (F-041 à F-047)

Cf. [`FeedEndpoints.cs`](../src/Atlas.Api/Endpoints/FeedEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/feed/items?page=&pageSize=` | 🔐 | Items RSS récents (toutes sources confondues, non personnalisé). |
| `POST` | `/feed/sources` | 🔐 | Ajout libre d'une source RSS/Atom. Body `{ url, name? }`. Anti-SSRF (rejet IP privées, loopback, 169.254/16). `url` ≤ 2048 caractères (sinon `400` `validation.failed`), y compris sous sa forme normalisée, celle qui est enregistrée (`/` ajouté à un chemin vide…) : sinon `400` `veille.invalid_feed_source`, avant tout fetch (auparavant : `500`). |
| `GET` | `/feed/subscriptions` | 🔐 | Mes abonnements de veille. |
| `DELETE` | `/feed/subscriptions/{id}` | 🔐 | Désabonnement. |
| `GET` | `/feed/timeline?…` | 🔐 | Timeline mixte personnalisée (RSS + RNE + BODACC). Voir paramètres ci-dessous. |
| `PATCH` | `/feed/items/{id}/state` | 🔐 | Marque un item lu/favori/archivé. Body `{ isRead?, isFavorite?, isArchived? }`. |

### Paramètres de `GET /feed/timeline`

| Paramètre | Type | Défaut | Description |
|---|---|---|---|
| `page` | int | 1 | Page courante |
| `pageSize` | int | 20 | Taille de page (max 100 selon validator) |
| `sourceId` | guid? | — | Filtre par source RSS (F-044) |
| `after` | datetime? | — | Borne inférieure `OccurredAt` |
| `before` | datetime? | — | Borne supérieure `OccurredAt` |
| `keyword` | string? | — | Filtre titre/résumé (case-insensitive) |
| `unread` | bool | false | Seulement les items RSS non lus |
| `favorites` | bool | false | Seulement les items RSS marqués favoris |
| `includeArchived` | bool | false | Inclure les items archivés |
| `mentionsFavoritesOnly` | bool | false | F-047 — seulement les items RSS qui mentionnent un favori de l'utilisateur |

**DTO de réponse** — union discriminée :
```jsonc
{
  "kind": "RssItem" | "FavoriteEvent",
  "id": "...",
  "title": "...",
  "summary": "...",
  "occurredAt": "...",
  "isRead": false, "isFavorite": false, "isArchived": false,
  // RssItem only
  "sourceId": "...", "url": "...", "categories": [...],
  "sourceCount": 1,                    // F-045 (« N sources rapportent »)
  "mentionedFavorites": [{...}],       // F-047
  // FavoriteEvent only
  "eventType": "RneChanged" | "BodaccPublished",
  "eventSiren": "552032534"
}
```

**Fusion** : items RSS (jusqu'à 500) + `FavoriteEvent` (jusqu'à 500) mergés en mémoire, triés par `occurredAt` desc, paginés. Events exclus si filtre RSS-only actif (`sourceId`, `unread`, `favoritesOnly`, `mentionsFavoritesOnly`).

### Codes d'erreur Veille

| Code | HTTP | Sens |
|---|---|---|
| `veille.subscription_not_found` | 404 | Abonnement inconnu |
| `veille.feed_item_not_found` | 404 | Item inconnu |
| `veille.already_subscribed` | 409 | Déjà abonné à cette source |
| `veille.subscription_limit_reached` | 409 | Plafond utilisateur atteint |
| `veille.source_blocked` | 403 | URL refusée par la policy (anti-SSRF / blocklist) |
| `veille.fetch_failed` | 502 | RSS injoignable |
| `veille.feed_unreachable` / `veille.invalid_feed_source` | 400 | URL invalide |

---

## Packs de veille — `/veille/packs` (F-042, F-049)

Cf. [`VeillePackEndpoints.cs`](../src/Atlas.Api/Endpoints/VeillePackEndpoints.cs). Deux familles de packs partagent le même espace de codes (`code` unique, normalisé en minuscules) :

- les **packs système** (F-042) — curés par l'équipe (`visibility = System`, sans auteur) ;
- les **packs utilisateurs** (F-049) — créés en **brouillon** (`Private`) à partir des abonnements de leur auteur, puis publiables au catalogue communautaire (`Public`).

### Règles de visibilité (F-049)

Un pack est **visible** par l'appelant s'il est **actif** et : système, **ou** publié (`Public`), **ou** brouillon (`Private`) dont l'appelant est l'auteur — règle unique `VeillePack.IsVisibleTo`, appliquée par tous les handlers. Correctif du 6 décembre 2026 : auparavant le catalogue F-042 listait les brouillons de tous les utilisateurs et `apply` / `sync` permettaient d'adopter le brouillon d'autrui.

| Règle | Effet |
|---|---|
| Pack **non visible** (brouillon d'un autre utilisateur, pack désactivé) | Traité comme **inexistant** : toute opération par code répond `404 veille.veille_pack_not_found`, **exactement** comme un code inconnu (même code, même message) — jamais `403` ni `not_public`, qui révéleraient son existence. |
| Catalogue F-042 (`GET /veille/packs`) | Packs **système** actifs uniquement — jamais de pack utilisateur, même publié (ceux-ci sont sur `/community`). |
| `apply` / `sync` | Autorisés sur un pack visible : système, publié, ou brouillon **de l'appelant**. La visibilité est vérifiée **avant** l'inscription (`sync` sur un pack invisible → 404, pas 409). |
| `like` / `report` | Pack visible mais non publié (pack système, ou brouillon de l'appelant) → `404 veille.veille_pack_not_public`. |
| `publish` / `unpublish` | Réservés à l'auteur. Pack **visible** d'autrui (système, publié par un autre) → `403 veille.veille_pack_forbidden` ; pack invisible → `404 veille.veille_pack_not_found`. |
| L'auteur repasse son pack en brouillon (`unpublish`) | Pour les **adhérents tiers** : le pack disparaît de `/community` et de leur `/mine` ; `apply`, `sync`, `like`, `report` → 404. **Rien n'est supprimé chez eux** : leurs abonnements (`GET /feed/subscriptions`) restent les leurs, leur inscription est conservée (dormante) et redevient visible si le pack est republié, et ils peuvent toujours retirer **leur** like (`DELETE …/like` → 204). |

> **Limite connue** : l'espace de codes est global. `POST /veille/packs/user` répond `409 veille.veille_pack_code_already_used` si **n'importe quel** pack — brouillon d'autrui compris — porte déjà ce code : cela révèle qu'un code est pris (ni le contenu, ni l'auteur). C'est le compromis habituel d'un identifiant choisi par l'utilisateur.

### F-042 — catalogue système et inscriptions

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/veille/packs` | 🔐 | Catalogue des packs **système** actifs, triés par nom : `[{ code, name, description, version, sourceCount }]`. |
| `GET` | `/veille/packs/mine` | 🔐 | Mes inscriptions aux packs **encore visibles** : `[{ code, name, appliedVersion, currentVersion, updateAvailable, appliedAt }]`. |
| `POST` | `/veille/packs/{code}/apply` | 🔐 | S'inscrire à un pack visible (système, publié, ou mon brouillon) : abonne à toutes ses sources (qui **ignorent la limite** F-043). Idempotent. `200 { code, name, subscriptionsAdded, version }`. |
| `POST` | `/veille/packs/{code}/sync` | 🔐 | Re-synchroniser un pack visible déjà appliqué sur sa version courante. `200 { code, name, subscriptionsAdded, version }`. |

| Code | HTTP | Sens |
|---|---|---|
| `veille.veille_pack_not_found` | 404 | Code inconnu **ou pack non visible** (brouillon d'autrui, pack désactivé) |
| `veille.veille_pack_not_enrolled` | 409 | `sync` d'un pack visible sans inscription préalable |
| `validation.failed` | 400 | Code de plus de 64 caractères |

### F-049 — marketplace communautaire

| Méthode | Path | Auth | Succès | Description |
|---|---|---|---|---|
| `GET` | `/veille/packs/community?page=&pageSize=` | 🔐 | 200 | Packs **publiés** actifs, triés `likesCount` desc puis `createdAt` desc. `PagedResult<VeillePackMarketplaceDto>` = `{ items, page, pageSize, totalCount }`. `page` < 1 → 1 ; `pageSize` ≤ 0 → 20, > 100 → 100. |
| `POST` | `/veille/packs/user` | 🔐 | 201 | Crée un pack utilisateur en **brouillon** (`Private`) à partir de **mes** abonnements. Body `{ code, name, description?, subscriptionIds }` — les `subscriptionIds` qui ne m'appartiennent pas sont ignorés. En-tête `Location: /veille/packs/user/{code}` (aucun `GET` n'est exposé sur ce chemin à ce jour). |
| `GET` | `/veille/packs/mine/authored` | 🔐 | 200 | Mes packs (brouillons et publiés, désactivés compris), du plus récent au plus ancien : `[VeillePackMarketplaceDto]`. |
| `PATCH` | `/veille/packs/user/{code}/publish` | 🔐 | 200 | Publie mon pack (`Private` → `Public`). Idempotent. Renvoie le `VeillePackMarketplaceDto`. |
| `PATCH` | `/veille/packs/user/{code}/unpublish` | 🔐 | 200 | Repasse mon pack en brouillon (`Public` → `Private`) — effet sur les adhérents : cf. règles ci-dessus. Idempotent. |
| `POST` | `/veille/packs/{code}/like` | 🔐 | 204 | Like d'un pack publié. Idempotent (pas de double comptage). |
| `DELETE` | `/veille/packs/{code}/like` | 🔐 | 204 | Retire mon like. Idempotent sur un pack visible ; toujours possible si j'ai un like sur ce pack, même dépublié depuis. |
| `POST` | `/veille/packs/{code}/report` | 🔐 | 202 | Signale un pack publié (modération *report & review*, sans action automatique). Body `{ reason }` (1 à 500 caractères). Idempotent tant que mon signalement précédent est `Pending`. |

`VeillePackMarketplaceDto` = `{ code, name, description, version, sourceCount, authorUserId, likesCount, visibility, createdAt }`, avec `visibility` ∈ `"System"` / `"Private"` / `"Public"`.

| Code | HTTP | Endpoints | Sens |
|---|---|---|---|
| `validation.failed` | 400 | `POST /user` | `code` vide ou > 64 caractères, `name` vide ou > 200, `description` > 1000, `subscriptionIds` vide |
| `veille.invalid_veille_pack` | 400 | `POST /user` | Aucun des `subscriptionIds` n'est un de mes abonnements, ou invariant du domaine non respecté |
| `veille.veille_pack_code_already_used` | 409 | `POST /user` | Code déjà pris par un pack (système ou utilisateur, quelle que soit sa visibilité) |
| `veille.veille_pack_not_found` | 404 | `publish`, `unpublish`, `like`, `unlike`, `report` | Code inconnu **ou pack non visible** — réponse identique (pour `unlike` : sauf si j'ai un like sur ce pack) |
| `veille.veille_pack_forbidden` | 403 | `publish`, `unpublish` | Pack visible dont je ne suis pas l'auteur (pack système, pack publié par un autre) |
| `veille.veille_pack_not_public` | 404 | `like`, `report` | Pack visible mais non publié (pack système, mon propre brouillon) |
| `veille.invalid_veille_pack_report` | 400 | `report` | Motif vide ou > 500 caractères |

> `veille.veille_pack_immutable` (409) figure dans le mapping mais n'est pas atteignable par ces endpoints : un pack système n'ayant pas d'auteur, `publish` / `unpublish` y répondent 403 avant toute transition.

---

## Téléchargements en masse — `/downloads` (F-014)

Cf. [`DownloadsEndpoints.cs`](../src/Atlas.Api/Endpoints/DownloadsEndpoints.cs). Tous 🔐 et nécessitent INPI connecté (pour le job d'arrière-plan).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `POST` | `/downloads/bulk` | 🔐 | Crée un job pour une liste de SIREN (≤ 50). Body `{ "sirens": ["…", "…"] }`. Renvoie `202` avec `Location: /downloads/bulk/{jobId}` et `{ jobId }`. |
| `GET` | `/downloads/bulk/{jobId}` | 🔐 | Statut du job : `Pending` → `Running` → `Ready` ou `Failed`. Renvoie `archiveKey`, `errorMessage`, `requestedAt`, `completedAt`, `expiresAt`. |
| `GET` | `/downloads/bulk/{jobId}/archive` | 🔐 | Stream binaire ZIP. Disponible uniquement si statut `Ready` et non expiré. |

**TTL d'archive** : 24 h à compter de la création du job. Après expiration, `GET /archive` renvoie `410 Gone`.

**Arborescence du ZIP** : un dossier par SIREN, contenant les documents **publics** retournés par INPI RNE, nommés `{siren}_{acte|bilan}_{dateDépôt}_{id}.pdf` (mêmes règles que le téléchargement unitaire F-013 : pièces dont la confidentialité INPI n'est pas `Public` exclues, pièces supprimées à la source absentes). Une pièce ou un SIREN qui échoue — erreur INPI, délai dépassé, exception inattendue — n'arrête pas les autres (best-effort, échecs journalisés côté serveur). Si les échecs ne laissent **aucune** pièce à archiver, le job passe `Failed` (`errorMessage` : nombre d'échecs + première erreur INPI) au lieu de livrer une archive vide.

| Code | HTTP | Sens |
|---|---|---|
| `downloads.empty_sirens` | 400 | Liste vide |
| `downloads.too_many_sirens` | 400 | Plus de 50 SIREN |
| `downloads.invalid_siren` | 400 | Un SIREN ne passe pas Luhn |
| `downloads.not_found` | 404 | Job inconnu, ou propriété d'un autre utilisateur |
| `downloads.not_ready` | 409 | Archive demandée alors que le job n'est pas `Ready` |
| `downloads.expired` | 410 | Archive expirée (TTL dépassé) |

---

## Endpoints de développement — `/dev/*` 🧪

Actifs **uniquement** si `ASPNETCORE_ENVIRONMENT=Development`. Cf. [`DevEndpoints.cs`](../src/Atlas.Api/Endpoints/DevEndpoints.cs).

| Méthode | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/dev/verification-token?email=` | 🔓 🧪 | Récupère le dernier token d'activation pour un email (utilisé par les tests Bruno). |
| `POST` | `/dev/feed/poll` | 🔓 🧪 | Force un cycle de polling RSS + clustering + matching favoris (sans attendre le cron Hangfire). |

Et `/hangfire` (dashboard) est exposé en dev également (`MapHangfireDashboard`).

---

## Jobs Hangfire (background, hors API publique)

Pour mémoire — pas des endpoints HTTP, mais des récurrents Hangfire planifiés au démarrage de l'API :

| Job ID | Cron | Description |
|---|---|---|
| `feed-polling` | `*/30 * * * *` | F-041/F-045/F-047 v1 : poll RSS → clusterise → matche favoris |
| `favorite-refresh` | `0 3 * * *` | F-019 : compare snapshots RNE des favoris, publie notifications |
| `bodacc-polling` | `0 4 * * *` | F-048 : interroge BODACC pour les SIREN favoris, crée `FavoriteEvent` `BodaccPublished` |

Plus des jobs **à la demande** enfilés depuis les endpoints :

| Job | Trigger | Description |
|---|---|---|
| `BulkDownloadJob.RunAsync(jobId)` | `POST /downloads/bulk` (F-014) | Télécharge et zippe les bilans/actes des SIREN demandés, écrit dans `IFileStorage`. Idempotent. |

Désactivables via `BackgroundJobs:Enabled=false` (utilisé par les tests d'intégration).

---

## Mémo pour la maintenance

À chaque PR qui ajoute / modifie un endpoint :

1. Mettre à jour la **table du groupe concerné** (méthode, path, auth, description).
2. Ajouter les **codes d'erreur métier** si nouveaux (table d'erreurs du groupe).
3. Référencer le **fichier source** si nouveau groupe (lien Markdown).
4. Mettre à jour le **header** « Dernière mise à jour » + n° de PR.
5. Mettre à jour les **jobs Hangfire** si un nouveau récurrent est planifié.
