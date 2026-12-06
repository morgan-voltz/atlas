# Audit sécurité, résilience & performance de l'API

> Rapport d'audit de fond de l'API Atlas (`Atlas.Api` et les couches qu'elle mobilise), couvrant la **sécurité**, la **résilience**, la **performance** et la **maintenabilité**. Ce document trace les constats, les correctifs livrés (avec leur PR), et les rares items volontairement écartés ou différés avec leur justification.
> Il sert de **référence d'état** : avant de retoucher l'un des composants cités, vérifier ici si un correctif récent s'y applique.

**Version** : 1.3
**Date de l'audit** : 1ᵉʳ juin 2026
**Date de dernière mise à jour** : 6 décembre 2026 (addenda §10 à §12)

---

## Sommaire

- [1. Périmètre & méthodologie](#1-périmètre--méthodologie)
- [2. Verdict global](#2-verdict-global)
- [3. Points forts confirmés](#3-points-forts-confirmés)
- [4. Constats & correctifs par dimension](#4-constats--correctifs-par-dimension)
  - [4.1 Sécurité](#41-sécurité)
  - [4.2 Résilience des intégrations externes](#42-résilience-des-intégrations-externes)
  - [4.3 Performance (base de données & jobs)](#43-performance-base-de-données--jobs)
  - [4.4 Durcissement de l'API](#44-durcissement-de-lapi)
  - [4.5 Maintenabilité](#45-maintenabilité)
- [5. Items écartés ou différés](#5-items-écartés-ou-différés)
- [6. Faux positif notable](#6-faux-positif-notable)
- [7. Découpage en lots (PRs)](#7-découpage-en-lots-prs)
- [8. État final & recommandations](#8-état-final--recommandations)
- [9. Addendum du 25 septembre 2026 — dépendances vulnérables (NuGet Audit)](#9-addendum-du-25-septembre-2026--dépendances-vulnérables-nuget-audit)
- [10. Addendum du 6 décembre 2026 — jeton d'accès d'un compte supprimé (500 → 401)](#10-addendum-du-6-décembre-2026--jeton-daccès-dun-compte-supprimé-500--401)
- [11. Addendum du 6 décembre 2026 — authentification : rejeu TOTP et liens d'email](#11-addendum-du-6-décembre-2026--authentification--rejeu-totp-et-liens-demail)
- [12. Addendum du 6 décembre 2026 — erreurs 500 évitables (contraintes violées de façon prévisible)](#12-addendum-du-6-décembre-2026--erreurs-500-évitables-contraintes-violées-de-façon-prévisible)

---

## 1. Périmètre & méthodologie

L'audit a porté sur `Atlas.Api` et les couches mobilisées par ses endpoints : `Atlas.Application`, `Atlas.Infrastructure.Security`, `Atlas.Infrastructure.Persistence`, `Atlas.Infrastructure.Inpi`, `Atlas.Infrastructure.Bodacc`, `Atlas.Infrastructure.Veille`.

**Méthode** : trois explorations parallèles (persistance/EF, endpoints/autorisation, intégrations externes) puis vérification manuelle du noyau cryptographique et JWT (`AesGcmCryptoService`, `RsaSigningKeyProvider`, `JwtIssuer`, `Argon2idPasswordHasher`, rotation des refresh tokens). Chaque constat retenu a été confirmé dans le code (pas de supposition), classé par sévérité, puis corrigé et testé.

**Convention de référence** : les constats portent un code stable (`E2`, `M3`, `F1`…) utilisé dans les messages de commit et les PRs. `E` = élevé, `M` = moyen, `F` = faible (la numérotation suit l'ordre de l'audit, pas la sévérité).

---

## 2. Verdict global

L'API repose sur des **fondations saines** : architecture hexagonale respectée, modèle d'autorisation correct (**aucun IDOR exploitable**), cryptographie de base correcte, **aucune surface d'injection SQL** (tout passe par LINQ paramétré). Les corrections ont porté sur deux axes principaux — la **résilience / SSRF** des intégrations externes et la **performance des jobs de fond** — plus un volet de **durcissement** et de **maintenabilité**.

L'intégralité du périmètre a été traitée en **6 PRs** (cf. §7), à l'exception de deux items explicitement écartés/différés (cf. §5).

---

## 3. Points forts confirmés

- **IDOR maîtrisé** : le `userId` provient toujours du token (jamais d'un identifiant propriétaire fourni par le client), et chaque handler recoupe l'ownership de la ressource.
- **Cryptographie** : Argon2id conforme à `docs/04` (64 Mo / 3 itérations / parallélisme 4, comparaison à temps constant) ; AES-256-GCM correct (nonce aléatoire unique par chiffrement, tag d'authentification vérifié) ; JWT **RS256** avec validation issuer/audience/lifetime/clé et `MapInboundClaims = false`.
- **Gestion des secrets** : refresh tokens hachés au repos (jeton à haute entropie), cookie `HttpOnly + Secure + SameSite=Strict` ; secret TOTP chiffré au repos ; enrichisseur Serilog masquant les propriétés sensibles ; `InpiAccessCredentials.ToString()` masqué.
- **Hygiène** : DTOs systématiques (jamais d'entité domaine exposée), en-têtes de sécurité + CSP restrictive, CORS strict sans `*`, `IHttpClientFactory` partout, `System.Text.Json` exclusif, indexation des clés étrangères globalement excellente.

---

## 4. Constats & correctifs par dimension

> Légende statut : ✅ corrigé (PR) · 🔄 corrigé, en revue (PR à venir) · ⏸️ différé/écarté (cf. §5).

### 4.1 Sécurité

| Réf. | Sévérité | Constat | Correctif | Statut |
|---|---|---|---|---|
| **E2** | Élevée | **SSRF** sur les flux RSS fournis par l'utilisateur : le filtre d'hôte ne résolvait pas les noms DNS (rebinding/TOCTOU) et le client RSS suivait les redirections sans re-valider l'hôte → accès possible aux IP internes / métadonnées cloud (`169.254.169.254`). | `ConnectCallback` validant l'**IP réellement résolue** à chaque connexion TCP (fetch initial, redirection, rebinding), via `PrivateNetworkGuard` partagé avec `FeedSubscriptionPolicy`. | ✅ #142 |
| **E3** | Élevée | **XXE** potentiel au parsing des flux : aucun durcissement explicite des DTD sur du XML hostile. | `SafeXmlGuard` (`DtdProcessing=Prohibit`, `XmlResolver=null`, `MaxCharactersFromEntities=0`) appliqué **avant** `FeedReader`. | ✅ #142 |
| **M1** | Moyenne | **Énumération de comptes par timing** au login : un email inconnu répondait sans exécuter de hachage, donc plus vite. | Vérification Argon2id **factice** quand l'email est inconnu, pour égaliser le temps de réponse. | ✅ #142 |
| **M2** | Moyenne | **Pas de détection de réutilisation** de refresh token : la rotation existait, mais rejouer un jeton révoqué n'escaladait pas. | Le rejeu d'un refresh token déjà révoqué déclenche la **révocation de toute la famille** de jetons de l'utilisateur (theft detection). | ✅ #142 |
| **M3** | Moyenne | Endpoints coûteux sous la **seule limite globale** (quota INPI / CPU exposés). | Politique de rate limiting dédiée **`expensive`** (20 req/min/compte) sur `POST /downloads/bulk` et `GET /companies/{siren}/report.pdf` ; étendue le 6 décembre 2026 à `GET /companies/{siren}/attachments/{id}/download` (F-013 : 2 appels INPI — liste + pièce — et un PDF en mémoire par requête). Les recherches INPI restent sous la limite globale (100/min/compte), suffisante contre l'abus. | ✅ #146 |
| **F2** | Faible | **Injection de formule CSV** : `CsvWriter` ne neutralisait pas les cellules débutant par `= + - @` (exports favoris alimentés par des champs client). | Préfixe d'une apostrophe sur les cellules à risque (`CsvWriter.NeutralizeFormula`). | ✅ #146 |

Concernant les credentials INPI : déchiffrement transitoire correct, jamais loggés, `ToString()` masqué. Voir aussi **M9** (§4.2).

### 4.2 Résilience des intégrations externes

| Réf. | Sévérité | Constat | Correctif | Statut |
|---|---|---|---|---|
| **E1** | Élevée | **Aucune résilience HTTP câblée** sur les clients INPI/BODACC/RSS, malgré l'ADR-007/`docs/09` (retry + circuit breaker annoncés). Risque de *fail-storm* si l'INPI tombe. | `AddStandardResilienceHandler` (retry exponentiel sur erreurs transitoires + circuit breaker + timeout par tentative depuis la config ; `HttpClient.Timeout=Infinite` pour laisser le pipeline gouverner). Pour le client RSS, chaque tentative repasse par le `ConnectCallback` anti-SSRF (E2). | ✅ #143 |
| **M9** | Moyenne | `InpiAccessResolver` laissait remonter une `CryptographicException` (clé KMS tournée / blob corrompu), interrompant **tout** un job batch. | Capture → erreur métier `inpi.credentials_unreadable` (409), sans exposer de valeur sensible. | ✅ #143 |
| **M10** | Moyenne | Réponse INPI **200 illisible** (corps vide, page HTML d'un WAF, JSON tronqué, jeu de caractères inconnu) : `ReadFromJsonAsync` levait sans capture sur la fiche RNE, la recherche, `sso/login` et les notices PI → **HTTP 500** au lieu de 502 et interruption du job de rafraîchissement des favoris ; la liste des pièces et les recherches PI ne capturaient que `JsonException` (500 sur un charset inconnu) ; une entrée `null` dans une liste de résultats PI → `NullReferenceException`. Puis, en revue : `charset=utf-7` → `NotSupportedException` non capturée (500, toutes lectures) ; côté RNE, JSON valide dont une chaîne lue n'est pas décodable (octets UTF-8 invalides — Latin-1 sans charset ou sous `charset=utf-8` —, surrogate UTF-16 isolé) : System.Text.Json ne décode les chaînes d'un `JsonElement` qu'au mapping, d'où une `InvalidOperationException` dans le mapper (500 sur la fiche, `report.pdf`, la recherche et la liste). Constaté le 6 décembre 2026. | Lecture défensive commune `InpiResponseReader` (`Atlas.Infrastructure.Inpi`) : jeu de caractères vérifié avant lecture ; mapping RNE protégé par `TryMap` (seules les `InvalidOperationException` levées par System.Text.Json, une autre reste un bug visible) ; corps illisible ou hors contrat → `inpi.unavailable` (502) et `Warning` structuré (opération = route sans SIREN, terme, numéro ni id ; statut ; type, jeu de caractères et taille du contenu ; position de l'erreur JSON) — **jamais une valeur du corps ni le message de l'exception** (jeton `sso/login`, dirigeants), jamais les identifiants INPI. Nuances : le chemin JSON journalisé (`JsonPath`) peut contenir le nom d'une propriété inconnue d'un DTO typé (jamais une valeur) ; les journaux `Information` de HttpClientFactory (`System.Net.Http.HttpClient.*`, non filtrés par Serilog) portent le chemin de l'URL appelée — SIREN, numéro PI —, requête masquée : à traiter à part. Entrées `null` des listes PI ignorées. | 🔄 en revue (suite de #201) |

### 4.3 Performance (base de données & jobs)

| Réf. | Sévérité | Constat | Correctif | Statut |
|---|---|---|---|---|
| **E4a** | Élevée | `CompanyFavoriteRepository.GetAllAsync` chargeait toute la table en entités **trackées** (jobs en lecture seule). | `AsNoTracking()`. | ✅ #144 |
| **E4b** | Élevée | **N+1** dans `RefreshFavoritesHandler` : un `GetCurrentAsync` de snapshot par favori. | Préchargement de tous les snapshots du user en une requête (`ICompanyFavoriteSnapshotRepository.GetByUserAsync`) + lookup mémoire. | ✅ #144 |
| **E4c** | Moyenne | **N+1** dans le polling BODACC : un `GetKnownExternalIdsAsync` par favori. | Requête batch par SIREN (`GetKnownExternalIdsForUsersAsync`) puis regroupement en mémoire. | ✅ #145 |
| **E5a** | Moyenne | `GetTimelineAsync` utilisait un `ContinueWith` bloquant sur `.Result` (avalait les exceptions). | Remplacé par `await` + regroupement synchrone. | ✅ #144 |
| **E5b** | Moyenne | `GetTimelineAsync` lent en pagination profonde (page 50 ≈ 1,9 s). **Profilé** : la sous-requête `SourceCount` placée dans la projection paginée était évaluée par PostgreSQL pour toutes les lignes ordonnées **avant** l'OFFSET (~1000), pas seulement les 20 retournées. | `SourceCount` calculé dans une requête séparée restreinte aux items affichés (≤ pageSize). Mesuré : page 50 1,9 s → ~210 ms (9×). | ✅ #149 |
| **M4** | Moyenne | Archive ZIP du bulk download entièrement en `MemoryStream` (risque d'OOM sur gros volumes). | Construction sur **fichier temporaire** (`FileOptions.DeleteOnClose`), mémoire bornée. | ✅ #145 |
| **M5** | Moyenne | Appels INPI **séquentiels** dans `RefreshFavoritesHandler`. | Séparation **phase HTTP** (fetch parallèle borné, `MaxDegreeOfParallelism=4`) / **phase DB** (traitement séquentiel), pour respecter la non-thread-safety du `DbContext`. | ✅ #145 |
| **M7** | Moyenne | Compteur de likes `VeillePack` en read-modify-write → *lost update* entre likes concurrents. | Incrément/décrément **atomiques** en base (`ExecuteUpdate` ; décrément borné à 0 via `GREATEST`) pour Like **et** Unlike. | ✅ #144 |
| **M8** | Moyenne | Index manquant sur `feed_item.fetched_at` (filtré + trié par `ListFetchedSinceAsync`). | Index + migration `AddFeedItemFetchedAtIndex`. | ✅ #144 |
| **F6** | Faible | Aucun timeout de commande Npgsql explicite. | `CommandTimeout(30s)` dans `AddPersistenceInfrastructure`. | ✅ #146 |

### 4.4 Durcissement de l'API

| Réf. | Sévérité | Constat | Correctif | Statut |
|---|---|---|---|---|
| **F1** | Faible | `RegisterDevice` : un token > 4096 caractères faisait lever une `ArgumentException` dans `DeviceRegistration.Register` (→ 500). | `RegisterDeviceValidator` borne `Token` (≤ 4096) et `Label` (≤ 128) → **400** propre. | ✅ #146 |

### 4.5 Maintenabilité

| Réf. | Sévérité | Constat | Correctif | Statut |
|---|---|---|---|---|
| **F3** | Faible | ~58 répétitions de `if (!principal.TryGetUserId(out Guid userId)) return Results.Unauthorized();` à travers les endpoints. | Type lié **`CurrentUser`** (`IBindableFromHttpContext`, réutilise `ClaimsPrincipalExtensions.TryGetUserId`) : un paramètre `CurrentUser user` suffit. 13 fichiers allégés (−298 lignes nettes). | ✅ #147 |
| **F4** | Faible | Trois méthodes d'export CSV favoris quasi identiques. | Helper générique `FavoritesEndpoints.ExportAsync<TDto>`. | ✅ #147 |

> **Note `CurrentUser`** : `IBindableFromHttpContext<TSelf>` contraint `TSelf` à être un **type référence** — `CurrentUser` est donc une `class`. Les endpoints qui prennent ce paramètre doivent être derrière `RequireAuthorization()` ; le claim `sub` est alors garanti présent. `AuthEndpoints` a été traité de façon ciblée car `/verify-email` possède un paramètre `userId` qui n'est **pas** le claim.

---

## 5. Items écartés ou différés

| Réf. | Décision | Justification |
|---|---|---|
| **E5b — dénormalisation `SourceCount`** | ⏸️ Écarté (profilé) | La proposition initiale (colonne dénormalisée) est **inutile** : mesurée à ~0,2 ms, la sous-requête n'était pas le problème (cf. E5b §4.3, corrigé autrement en #149). |
| **E5b — index composite** `(cluster_id, published_at, fetched_at)` | ⏸️ Écarté (profilé) | **Aucun gain** mesuré vs l'index simple `cluster_id` existant (137/199 ms ≈ 142/210 ms). L'index simple actuel reste néanmoins essentiel (sans index cluster : 2,6–4,4 s). |
| **E5b — pagination keyset** | ✅ Fait (#151) | Implémentée : curseur `(OccurredAt, Id)` sur le flux fusionné RSS + événements, supprimant le plafond de fusion (500) et le sur-fetch ; chaque flux ne lit que `pageSize+1` entrées après le curseur. Contrat changé (`PagedResult` → `CursorPage`), clients Blazor + Uno mis à jour. |
| **M6** | ⏸️ Écarté | `SaveChanges` par utilisateur dans les jobs de fond : **choix de conception assumé** (progression incrémentale — un job interrompu ne reperd pas les users déjà traités), pas un bug. |
| **F5** | ⏸️ Écarté | AAD AES-GCM liant le ciphertext au `userId` (défense en profondeur, sévérité Faible). **Invasif** (changement de signature `ICryptoService` + threading du userId) et **casserait les `InpiCredentials` / secrets TOTP déjà chiffrés** : nécessiterait un format de chiffrement versionné + une migration de ré-chiffrement. À traiter dans une évolution dédiée si le besoin se confirme. |

---

## 6. Faux positif notable

Une exploration avait classé comme **« Critique »** un *fallback silencieux* vers une clé de chiffrement de développement en production (`AesGcmCryptoService` dérivant `SHA256("atlas-dev-insecure-crypto-key")` en l'absence de `Crypto:KeyBase64`). **C'est un faux positif** : `AddSecurityInfrastructure` impose `Crypto:KeyBase64` **et** `Jwt:PrivateKeyPem` via `ValidateOnStart()` hors environnement Development — l'application **refuse de démarrer** sans clé réelle. Le fallback n'est donc jamais atteignable en production. Aucune action requise.

---

## 7. Découpage en lots (PRs)

| PR | Lot | Thème |
|---|---|---|
| [#142](https://github.com/Morgan-Voltz/atlas/pull/142) | 1 | Sécurité — SSRF (E2), XXE (E3), timing login (M1), theft detection (M2) |
| [#143](https://github.com/Morgan-Voltz/atlas/pull/143) | 2 | Résilience — Polly INPI/BODACC/RSS (E1), garde déchiffrement INPI (M9) |
| [#144](https://github.com/Morgan-Voltz/atlas/pull/144) | 3a | Performance DB — N+1 favoris (E4a/E4b), timeline (E5a), likes atomiques (M7), index (M8) |
| [#145](https://github.com/Morgan-Voltz/atlas/pull/145) | 3b | Performance jobs — batch BODACC (E4c), ZIP temp (M4), parallélisme INPI (M5) |
| [#146](https://github.com/Morgan-Voltz/atlas/pull/146) | 4a | Durcissement — rate limiting (M3), injection CSV (F2), validation device (F1), timeout SQL (F6) |
| [#147](https://github.com/Morgan-Voltz/atlas/pull/147) | 4b | Maintenabilité — binder `CurrentUser` (F3), factorisation exports (F4) |
| [#149](https://github.com/Morgan-Voltz/atlas/pull/149) | E5b | Timeline — `SourceCount` hors projection paginée (profilé : page 50 9× plus rapide) |
| [#151](https://github.com/Morgan-Voltz/atlas/pull/151) | E5b | Timeline — pagination keyset (curseur), supprime le plafond de fusion et le sur-fetch |
| [#162](https://github.com/morgan-voltz/atlas/pull/162) | 9 | Dépendances — advisories NuGet Audit (4 paquets), Dependabot, run CI hebdomadaire, nightly INPI sur 5433 (addendum §9, 25 septembre 2026) |
| à venir (`fix/auth-jeton-compte-supprime`) | 10 | Sécurité — révocation des sessions d'un compte supprimé ou suspendu (500 → 401), cache d'état des comptes, filet FK (addendum §10, 6 décembre 2026) |
| à venir (`fix/auth-totp-rejeu`) | 11 | Sécurité — anti-rejeu TOTP : compare-and-set du dernier pas accepté par compte ; lien de vérification d'email valable 24 h (et non 24 jours) ; liens d'email invalides en 400, doc alignée (addendum §11, 6 décembre 2026) |

Chaque lot a été livré sur une branche dédiée, mergé en *squash* après CI verte (build Release + tests unitaires + tests d'architecture + tests d'intégration Docker), conformément à la Definition of Done (`CLAUDE.md`).

---

## 8. État final & recommandations

À l'issue de l'audit, **tout le périmètre sécurité / résilience / performance / durcissement / maintenabilité est traité**. Recommandations de suivi :

1. **Avant ouverture publique (F-028)** : les prérequis sécurité (SSRF, XXE, anti-timing, theft detection) sont en place. Réévaluer alors le rate limiting des recherches INPI si le quota devient un point sensible.
2. **Timeline (suite d'E5b)** : la **pagination keyset** est désormais en place (#151), supprimant le plafond de fusion (500) et le sur-fetch. Étape ultérieure éventuelle à très grande échelle : unifier les deux flux (RSS + événements) en une vue/`UNION ALL` paginée côté SQL plutôt qu'une fusion en mémoire de deux requêtes.
3. **F5** : si un modèle de menace « accès en écriture à la base » devient pertinent, introduire un format de chiffrement versionné permettant d'ajouter l'AAD sans casser les données existantes.
4. **Régression** : les comportements ajoutés sont couverts par des tests (unitaires + intégration Docker pour les requêtes EF et la résilience). Conserver cette couverture lors des évolutions des composants cités.
5. **Révocation de session (§10)** : avant toute prod multi-instance, brancher un backend partagé pour `IUserStatusCache` (ou régler `Auth:UserStatusCacheDuration` à zéro) ; *security stamp* pour révoquer aussi les access tokens d'un compte **actif** (reset de mot de passe, désactivation 2FA).
6. **Erreurs 500 évitables (§12)** : traiter les courses *check-then-insert* restantes (deux requêtes concurrentes, violation d'index unique) par un traitement uniforme plutôt qu'au cas par cas ; rendre l'évaluation des règles de veille tolérante à une règle supprimée par son propriétaire en cours de job (aujourd'hui tout le `feed-polling` échoue).

---

## 9. Addendum du 25 septembre 2026 — dépendances vulnérables (NuGet Audit)

> Hors périmètre de l'audit initial (code applicatif), même registre : **A06 — Vulnerable Components** (`docs/04`, tableau OWASP).

**Constat.** Le restore NuGet audite les dépendances directes et transitives contre la base d'advisories GitHub ; avec `TreatWarningsAsErrors` (`Directory.Build.props`), toute advisory devient une **erreur de restore**. Entre le dernier push sur `main` (25 juin, merge du shim DevEye `1011262`, CI verte) et le push suivant (10 septembre, #161), **dix advisories sur quatre paquets transitifs** ont été publiées (du 26 juin au 17 septembre — la dernière, GHSA-mggc-4xg6-vcxf, est même postérieure au push). Le run `ci.yml` du 10 septembre échoue au restore d'`Atlas.Api` sur `Microsoft.OpenApi` 2.0.0 et `System.Security.Cryptography.Xml` 10.0.8 ; les paquets de test (SSH.NET, Scriban) ne sont jamais atteints dans ce run mais auraient fait échouer l'étape suivante. **Aucune alerte ne remonte** : `ci.yml` n'a pas de run planifié, Dependabot n'est pas configuré, et le seul run planifié (`bruno-inpi-e2e`) est rouge chaque nuit **depuis sa création le 30 mai, sans jamais avoir été vert** — d'abord sur l'étape « Apply EF Core migrations » (la factory design-time `AtlasDbContextFactory` force `Port=5433`, celui du harness `docs/13`, alors que le service Postgres du workflow écoutait sur 5432), puis sur le restore à partir de juillet. Son échec quotidien s'est donc fondu dans un bruit déjà installé.

| Paquet vulnérable | Tiré par | Advisories | Correctif |
|---|---|---|---|
| `System.Security.Cryptography.Xml` 10.0.8 (pin transitif) | `Microsoft.EntityFrameworkCore.Design` | GHSA-23rf-6693-g89p, GHSA-8q5v-6pqq-x66h, GHSA-cvvh-rhrc-wg4q, GHSA-g8r8-53c2-pm3f, GHSA-mmjf-rqrv-855v | pin → **10.0.12** |
| `Microsoft.OpenApi` 2.0.0 | `Microsoft.AspNetCore.OpenApi` 10.0.8 | GHSA-v5pm-xwqc-g5wc | `Microsoft.AspNetCore.OpenApi` → **10.0.12** (tire ≥ 2.12) |
| `SSH.NET` 2025.1.0 | `Testcontainers` 4.12.0 | GHSA-mggc-4xg6-vcxf, GHSA-q939-rpr3-3284 | `Testcontainers` + `Testcontainers.PostgreSql` → **4.15.0** (tire 2026.0.0) |
| `Scriban.Signed` 7.2.0 | `WireMock.Net` 2.7.0 | GHSA-6q7j-xr26-3h2c, GHSA-q6rr-fm2g-g5x8 | `WireMock.Net` → **2.18.0** (tire 7.2.5) |
| `System.Security.Cryptography.Xml` 10.0.7 (tête WASM d'`Atlas.App`) | `Microsoft.Windows.Compatibility` 10.0.7 (implicite Uno.Sdk) | idem ligne 1 | référence directe **10.0.12** sur `net10.0-browserwasm` (le CPM d'`Atlas.App` n'a pas de transitive pinning). NB : cette ligne n'a jamais cassé `uno.yml` — `Atlas.App` est en `TreatWarningsAsErrors=false` ; les codes `NU1901`–`NU1904` y sont désormais promus en erreurs (`WarningsAsErrors`) pour que l'audit y soit bloquant aussi. |

Aucune suppression d'advisory (`NuGetAuditSuppress`) : tout est traité par montée de version. Exposition applicative : nulle pour SSH.NET / Scriban (outillage de test uniquement) et pour `Microsoft.OpenApi` (document OpenAPI servi en `Development` seulement, `Program.cs`), faible pour `Cryptography.Xml` (aucun usage direct de XML signé ou chiffré dans Atlas) — le vrai impact était le **blocage de la chaîne de build**.

**Mesures de processus (même PR, [#162](https://github.com/morgan-voltz/atlas/pull/162)).**
- `.github/dependabot.yml` : NuGet (CPM racine + `src/Atlas.App`) et GitHub Actions, hebdomadaire, groupé mineur/patch — le correctif arrive en PR au lieu d'une CI rouge à découvrir.
- `ci.yml` : run **planifié hebdomadaire** (lundi 06:00 UTC) + `workflow_dispatch`, pour voir une advisory sans attendre le push suivant (groupe de concurrence distinct par événement : un push pendant le run planifié ne l'annule plus) ; ajout des projets `Atlas.Shared.UnitTests` et `Atlas.Infrastructure.Storage.UnitTests`, jusque-là non exécutés en CI.
- `bruno-inpi-e2e.yml` : service Postgres exposé sur **5433** (comme le harness `docs/13` et la factory design-time), pour que l'étape de migration passe et que le nightly redevienne le juge de paix INPI.
- **Hors PR (réglages du dépôt, à faire à la main)** : renseigner les secrets **`INPI_USERNAME` / `INPI_PASSWORD`** (le dépôt n'a **aucun** secret : même avec le port corrigé, le nightly s'arrêtera à l'étape Bruno tant qu'ils manquent) ; activer **Dependabot alerts + security updates** (Settings → Code security ; le fichier ci-dessus ne fait que des *version updates*) ; protection de `main` (PR + CI verte obligatoires — #161 a été mergée sur des checks datés du 2 juin) ; notification d'échec des runs planifiés.

---

## 10. Addendum du 6 décembre 2026 — jeton d'accès d'un compte supprimé (500 → 401)

> Hors périmètre de l'audit initial, même registre : **A07 — Auth Failures** (`docs/04`, tableau OWASP) et droit à l'effacement (`docs/04` §8).

**Constat.** Au triage Bruno, `bru run 09-Flows 11-Favorites --env Local` : `09-Flows` supprime son compte (`DELETE /account`, RGPD art. 17), puis `11-Favorites/Add` réutilise l'access token restant → `POST /favorites/companies` répond **500** (Npgsql `23503` sur `FK_company_favorites_users_user_id`) au lieu d'un 401. L'access token est un JWT autoporteur de 15 min validé seulement cryptographiquement (signature, émetteur, audience, durée de vie) : l'effacement supprime en cascade les refresh tokens, mais rien ne rattachait l'access token à l'existence — ni à l'état — du compte. Même trou pour un compte **suspendu** (`UserStatus.Suspended`, sans use case à ce jour) : son access token restait accepté et `POST /auth/refresh` lui en délivrait de nouveaux. Endpoints protégés appelés avec le jeton d'un compte supprimé, avant correctif (test d'intégration + pile de dev réelle) :

| Avant correctif | Endpoints |
|---|---|
| **500** (clé étrangère vers `users`) | Vérifiés : `POST /favorites/companies`, `/favorites/trademarks`, `/favorites/patents`, `POST /devices`, `POST /downloads/bulk`, `POST /feed/rules`, `POST /veille/packs/{code}/apply`, `PATCH /feed/items/{id}/state`. Même motif par lecture du code : `POST /veille/packs/{code}/like` · `/report` · `/sync`, `POST /veille/packs/user`, `POST /feed/sources` (après le fetch RSS sortant), `POST /inpi/connection`, et l'historique des recherches (`SearchPerformedNotification`). |
| **2xx** sur des données déjà effacées | `GET /favorites/*` (et exports CSV), `/devices`, `/feed/rules`, `/feed/subscriptions`, `/feed/timeline`, `/veille/packs/mine`, `/search-history`, `/inpi/connection` |
| **404** `users.not_found` | `GET` / `PUT /user/preferences/accessibility`, `POST /auth/2fa/setup` · `/enable` · `/disable`, `GET /account/export` |
| Autres | `GET /companies/{siren}` 409 `inpi.not_connected` ; `DELETE /account` 204 (idempotent) |

**Options comparées.**

| Option | Sécurité / sémantique RGPD | Coût par requête | Multi-instance | Verdict |
|---|---|---|---|---|
| Traduire les violations de FK (23503) en 401 | Symptôme seulement : les lectures restent servies, les effets de bord hors FK (fetch RSS sortant de `POST /feed/sources`…) restent possibles ≤ 15 min pour une identité effacée ; rien pour la suspension | nul | neutre | **filet** uniquement |
| Liste noire Redis des jetons révoqués (prévue par ADR-010) | *Fail-open* : l'état se perd au redémarrage (en mémoire) ou à une purge Redis, et le jeton d'un compte supprimé redevient valide ; chaque chemin de révocation doit l'alimenter | 1 lecture Redis | exige Redis, absent de la préprod (ADR-019) | écartée |
| *Security stamp* / version de jeton en claim | Révoque aussi les jetons d'un compte **actif** (reset de mot de passe, 2FA) ; pour la suppression, rien de plus que l'absence de la ligne | même lecture + migration (colonne) | comme l'option retenue | différé (dette ci-dessous) |
| **Contrôle du sujet à la validation du jeton** (existence + statut), cache court | *Fail-closed* : la base fait foi, un compte absent est refusé pour toujours (rien à perdre au redémarrage) ; couvre suppression et suspension | 1 requête PK projetée sans cache, ≈ 0 avec | strict : cohérent sans Redis ; cache par instance : fenêtre bornée | **retenu** |

**Correctif.**
1. **Validation de session** — `SessionValidationJwtBearerEvents` (`JwtBearerEvents.TokenValidated`, `Atlas.Api`) envoie `ValidateSessionQuery` : compte inexistant ou non `Active` → challenge Bearer standard **401** `WWW-Authenticate: Bearer error="invalid_token"` (RFC 6750), sur **tous** les endpoints protégés d'un coup, sans toucher aux handlers. Règle métier unique : `UserStatus.AllowsSession()` (seul `Active`). Lecture par projection (`IUserRepository.GetStatusAsync`, `SELECT status … WHERE id = @id`) : ni hash de mot de passe ni secret TOTP chargés à chaque requête.
2. **Cache court** — port `IUserStatusCache`, adapter `InMemoryUserStatusCache` (premier adapter d'`Atlas.Infrastructure.Cache`) : l'état — y compris « absent » — est retenu `Auth:UserStatusCacheDuration` (30 s par défaut) ; `DeleteAccountHandler` l'invalide **après** la suppression et sans jeton d'annulation. Un état lu en base **avant** une invalidation n'est pas retenu après elle (compteur d'invalidations relevé avant chaque chargement, revérifié après l'écriture de l'entrée) : sans cela, une requête concurrente à cache froid qui avait lu « actif » juste avant l'effacement remettait cet état en cache pour 30 s. → révocation **immédiate**, dès la requête suivante, sur l'instance qui traite l'effacement (une requête déjà validée avant la suppression peut encore se terminer : cf. point 4). `00:00:00` = mode strict (relecture à chaque requête).
3. **Émission de jetons** — `RefreshTokenHandler` refuse un compte non actif (`users.invalid_refresh_token`, 401) : sinon le client d'un compte suspendu obtiendrait un access token aussitôt rejeté et rejouerait le refresh à chaque requête. De même, `VerifyTwoFactorHandler` refuse le défi 2FA d'un compte suspendu depuis l'étape mot de passe (`users.invalid_two_factor_challenge`, 401), avant l'examen du code : ni jeton, ni ligne `refresh_tokens`, ni code de secours consommé.
4. **Filet** — `RevokedSessionMiddleware` : quand l'écriture d'une requête authentifiée échoue comme sur une ligne disparue — insertion liée au compte qui viole une clé étrangère (SQLSTATE 23503), ou mise à jour / suppression d'une ligne chargée puis effacée en cascade (aucune ligne touchée : `DbUpdateConcurrencyException`, levée par EF Core sans SQLSTATE) —, la session est relue fraîchement (cache invalidé) ; révoquée → même 401 ; sinon l'exception est relancée (vrai défaut : 500 inchangé). Couvre la course « compte supprimé pendant une requête déjà authentifiée » (possible même en mode strict) et l'état périmé retenu par une autre instance. Un handler qui relit d'abord le compte (absent) répond, lui, 404 `users.not_found` — jamais 500.
5. **Le verrouillage temporaire (lockout) ne révoque pas les sessions** — choix délibéré : il ne protège que la saisie du mot de passe ; s'il coupait les sessions, quiconque connaît l'email d'un utilisateur pourrait le déconnecter de tous ses appareils en échouant cinq connexions (déni de service).

**Mesures.** Coût du contrôle par requête : build Release, 4 cycles entrelacés (chaque variante lancée seule, tour à tour, sur le même port et la même base de dev) × 3 000 requêtes séquentielles *keep-alive* par endpoint ; médiane des p50. Machine de dev chargée (load 5 à 8) : valeurs absolues gonflées, écarts relatifs stables d'un cycle à l'autre.

| Endpoint (une requête SQL) | `origin/main` | contrôle strict (TTL 0) | contrôle + cache 30 s |
|---|---|---|---|
| `GET /favorites/companies` | 1,05 ms | 1,47 ms (+0,42 ms, +40 %) | 1,08 ms (+3 %) |
| `GET /user/preferences/accessibility` | 0,74 ms | 0,92 ms (+0,18 ms, +25 %) | 0,76 ms (+3 %) |

Le contrôle strict double les allers-retours SQL des endpoints les plus légers ; le cache ramène l'écart dans le bruit. D'où le cache court par défaut, le mode strict restant disponible par configuration.

**Multi-instance et sémantique de l'effacement.** Le cache in-memory n'est invalidé que sur l'instance qui traite la suppression. En instance unique (préprod, ADR-019), la révocation est immédiate pour toute requête qui suit l'effacement. En multi-instance, une autre instance peut garder l'état « actif » au plus 30 s : celles de ses écritures qui insèrent une ligne liée au compte ou mettent à jour une ligne effacée sont rattrapées en 401 par le filet (qui assainit au passage son cache) ; les mises à jour qui relisent d'abord le compte répondent 404 `users.not_found` ; ses lectures servent des données déjà effacées (listes vides). Aucune donnée personnelle n'est donc ni servie ni recréée ; l'identité effacée reste seulement « reconnue » quelques secondes. Le jeton lui-même (claims `sub`, `email`) est la copie du client jusqu'à son expiration : rien n'en est conservé côté serveur.

**Journalisation.** Le refus d'un jeton révoqué à la validation n'est journalisé qu'en `Debug` : un client le rejoue à chaque requête jusqu'à l'expiration du jeton, et chaque requête est déjà tracée (statut 401) par le journal des requêtes Serilog. Chaque 401 du filet, rare, produit une ligne `Information` « Écriture refusée en 401 ». Quand il fait suite à une violation de clé étrangère, cette ligne est précédée des deux entrées `Error` qu'EF Core émet pour une commande SQL en échec (`Failed executing DbCommand`, `An exception occurred in the database while saving changes…`) : si des alertes sont branchées sur le niveau `Error`, rapprocher ces entrées de cette ligne avant de conclure à une panne (filtrer ces catégories masquerait les vraies erreurs SQL). Une mise à jour sans ligne touchée (`DbUpdateConcurrencyException`) n'émet, elle, aucune entrée `Error` : EF Core la journalise en `Debug` (constaté sur une course réelle, 64 déclenchements du filet, aucune ligne `ERR`).

**Dettes connues / suites.**
- **Prod multi-instance** : remplacer l'adapter in-memory par un backend partagé (cache local + invalidation pub/sub Redis de préférence ; un cache Redis seul coûte une lecture réseau par requête, comparable à la requête PK PostgreSQL : il déleste la base sans gagner en latence) ou régler `Auth:UserStatusCacheDuration` à `00:00:00`. Seul `Atlas.Infrastructure.Cache` change (port `IUserStatusCache`).
- **Révocation des access tokens d'un compte actif** : après réinitialisation du mot de passe (qui révoque les refresh tokens) ou désactivation du 2FA, l'access token déjà émis reste valide ≤ 15 min. Piste : *security stamp* (colonne + claim) comparé au même point (`ValidateSessionQuery`), invalidé via `IUserStatusCache`.
- **Suspension** : aucun use case ne pose encore `UserStatus.Suspended` ; celui qui le fera devra appeler `IUserStatusCache.InvalidateAsync` après persistance (sinon prise d'effet sous 30 s).
- **Limites du filet** : il ne couvre que les échecs d'écriture (clé étrangère, ligne disparue) des requêtes **authentifiées**. Un effet de bord antérieur à l'écriture dans la même requête (fetch RSS sortant de `POST /feed/sources`) peut encore se produire pendant la course. Les chemins **anonymes** d'émission de jetons (`POST /auth/login`, `/auth/refresh`, `/auth/2fa/verify`) sont hors filet : sans `sub`, la session ne peut pas être revérifiée avant de convertir l'erreur, et convertir sans vérifier maquillerait un vrai défaut en « identifiants invalides » (invisible des alertes 5xx). Si le compte est effacé entre la lecture et l'enregistrement de la rotation ou du login (fenêtre de quelques millisecondes), ils peuvent donc encore répondre **500** — course préexistante, sans donnée servie ni jeton remis (l'enregistrement échoue en bloc ; au nouvel essai, le client obtient 401). Piste si nécessaire : traduire ces deux exceptions en `users.invalid_refresh_token` / `users.invalid_credentials` après relecture du compte désigné par les entités en échec (`DbUpdateException.Entries`).

**Tests.** `RevokedSessionTests` (intégration, 13 tests) : compte supprimé → 401 sur 27 endpoints protégés, dont une lecture juste après l'effacement (invalidation du cache) ; challenge `invalid_token` ; refresh refusé ; compte actif inchangé ; compte suspendu (access token et refresh refusés) ; lockout sans effet sur les sessions ; compte supprimé hors de l'instance, cache chaud (filet → 401, puis cache assaini) ; compte supprimé pendant la requête (course simulée par un `IPipelineBehavior`) → 401 ; compte effacé (vraie `DeleteAccountCommand`) juste avant l'enregistrement d'une **mise à jour** — ligne `users` (`PUT /user/preferences/accessibility`) et ligne fille (`POST /devices` avec un token déjà enregistré) → 401 ; garde-fou : clé étrangère ou `DbUpdateConcurrencyException` simulées pour un compte **actif** → 500 (pas de maquillage en 401) ; jeton bien signé sans `sub` exploitable → 401 (témoin forgé de la même façon accepté). Contre-épreuves : sans le filet, les scénarios de course renvoient 500 (`DbUpdateConcurrencyException` pour les mises à jour, avant extension du filet) ; un filet qui ne revérifie pas la session fait échouer le garde-fou ; sans l'invalidation, la lecture post-effacement renvoie 200. Unitaires : `ValidateSessionHandlerTests`, `RefreshTokenHandlerTests` (compte non actif, lockout), `VerifyTwoFactorHandlerTests` (compte suspendu depuis le login), `PrivacyHandlersTests` (invalidation après suppression), `UserStatusTests`, `InMemoryUserStatusCacheTests` (8 tests, dont une invalidation pendant un chargement en vol et une juste avant l'écriture de l'entrée ; nouveau projet `Atlas.Infrastructure.Cache.UnitTests`, ajouté à `ci.yml`) ; persistance : `UserStatusQueryTests`. Bruno : `09-Flows/10 Access token after delete (401)`. Course réelle (API locale en Release, base de dev, comptes jetables effacés par le scénario) : 8 tours de `DELETE /account` pendant que 8 workers martèlent `PUT /user/preferences/accessibility` et `POST /devices` (token déjà enregistré) → 19 570 réponses, **aucune 5xx** (204/200 avant l'effacement, 401 après), filet déclenché 64 fois ; la revue avait relevé 32 × 500 par endpoint sur ce scénario avant l'extension du filet.

---

## 11. Addendum du 6 décembre 2026 — authentification : rejeu TOTP et liens d'email

> Hors périmètre de l'audit initial, même registre : **A07 — Auth Failures** (`docs/04`, tableau OWASP).

### 11.1 Rejeu des codes TOTP

**Constat.** `TotpProvider.VerifyCode` appelait `Totp.VerifyTotp(code, out long _, window)` et jetait le pas de temps reconnu : rien ne retenait qu'un code avait déjà servi. Un même code restait donc accepté pendant toute sa fenêtre de validité (pas courant ± 1, jusqu'à 90 s), contrairement à RFC 6238 §5.2 (« the verifier MUST NOT accept the second attempt of the OTP after the successful validation has been issued for the first OTP ») et à OWASP ASVS (un OTP temporel ne sert qu'une fois). Le jeton de défi 2FA (JWT de 5 min) n'étant pas non plus à usage unique, un couple défi + code intercepté (proxy de hameçonnage, journal, regard par-dessus l'épaule) rouvrait une session à chaque rejeu ; deux requêtes simultanées avec le même code en ouvraient deux ; le code d'activation resservait au défi de connexion ; un code de connexion observé suffisait à désactiver le 2FA. **Points de vérification inventoriés** (seuls appelants de la vérification d'`ITotpProvider`) : activation (`EnableTwoFactorHandler`, secret en attente), défi de connexion (`VerifyTwoFactorHandler`), désactivation (`DisableTwoFactorHandler`). Aucun autre : la configuration (`SetupTwoFactorHandler`) ne fait que générer le secret, et ni la connexion ni les opérations de compte ne demandent de code.

**Options comparées.**

| Option | Multi-instance, redémarrage | Concurrence | Coût | Verdict |
|---|---|---|---|---|
| Cache local des pas consommés (`IMemoryCache`, TTL ≈ 90 s) | Un rejeu sur une autre instance passe ; état perdu au redémarrage (*fail-open*) | Sûr seulement sous verrou local | nul | écartée |
| Cache partagé (Redis `SET NX` + TTL) | Correct tant que Redis tient ; *fail-open* sur purge ou indisponibilité | Atomique (`NX`) | 1 aller-retour réseau | écartée : Redis absent de la préprod (ADR-019), même raisonnement qu'au §10 |
| Table des pas consommés (`user_id`, `pas`) sous clé unique | Correct | Atomique (violation de clé) | une ligne par code, purge à prévoir ; ne refuse que le même pas, pas un pas antérieur | écartée |
| **Colonne « dernier pas accepté » sur `users` + compare-and-set** | La base fait foi : toutes instances, après redémarrage (*fail-closed*) | Atomique (verrou de ligne) | une colonne nullable ; un `UPDATE` ciblé par vérification réussie | **retenue** |

**Correctif.**
1. `ITotpProvider.TryVerifyCode(secret, code, out long timeStep)` rend le pas du code reconnu (celui du code, pas l'horloge du serveur) et ne contrôle toujours que la correspondance cryptographique.
2. `IUserRepository.TryAcceptTwoFactorStepAsync(userId, timeStep)` : `UPDATE users SET two_factor_last_accepted_step = @pas WHERE id = @id AND (two_factor_last_accepted_step IS NULL OR two_factor_last_accepted_step < @pas)`, exécuté aussitôt (`ExecuteUpdate`, hors unité de travail), vrai si une ligne est touchée. Deux requêtes simultanées se sérialisent sur le verrou de la ligne ; sous READ COMMITTED, la seconde réévalue la condition sur la ligne déjà mise à jour et n'en touche aucune.
3. `TotpCodeVerifier` (Application), point unique des trois handlers : correspondance, puis consommation du pas. Un code exact mais déjà consommé reçoit la réponse d'un code faux (`users.invalid_two_factor_code`, 401) et laisse une ligne `Warning` « Code TOTP refusé (utilisateur …) : pas … déjà consommé ou dépassé (rejeu, requête concurrente), ou compte introuvable » (jamais le code ni le secret ; le compare-and-set ne touche aucune ligne non plus quand le compte a été supprimé entre sa lecture par le handler et la consommation). Ce point unique est **verrouillé par un test d'architecture** : dans `Atlas.Application`, `Atlas.Application.Premium` et `Atlas.Api`, seuls `TotpCodeVerifier` et `SetupTwoFactorHandler` (génération du secret et de l'URI de provisioning) dépendent d'`ITotpProvider` ; un handler ou un endpoint qui vérifierait un code avec le port lui-même, sans consommer son pas, fait échouer les tests d'architecture (CI).
4. Colonne `two_factor_last_accepted_step` (`bigint` nullable ; migration `AddTwoFactorLastAcceptedStep` = `ALTER TABLE users ADD two_factor_last_accepted_step bigint`, sans réécriture de la table). Propriété **fantôme** EF Core, sans pendant sur l'entité `User`, et **exclue des `UPDATE` de l'agrégat** (`AfterSaveBehavior.Ignore`) : `Update(user)` marque toutes les propriétés modifiées, si bien qu'un enregistrement du compte chargé avant une acceptation concurrente (connexion, préférences…) ramenait sinon la colonne à sa valeur lue — *lost update* qui rouvrait le rejeu du dernier code.

**Choix assumés.**
- Le pas est retenu **par compte**, pas par secret : il ne revient pas à zéro quand le 2FA est désactivé puis réactivé. Une réactivation dans les 30 s (60 s si le dernier code venait du pas « en avance ») qui suivent la dernière validation est refusée jusqu'au pas suivant : inoffensif, et plus simple qu'une remise à zéro qui devrait elle aussi passer par le compare-and-set.
- Le pas est consommé **avant** l'émission des jetons (ou l'activation, la désactivation), dans sa propre transaction : si l'enregistrement qui suit échoue, le code est perdu et l'utilisateur prend le suivant (≤ 30 s). Sens sûr, sans transaction explicite à ajouter à `IUnitOfWork`.
- Côté client : un code qui vient de servir (activation suivie d'une connexion dans les mêmes 30 s, double soumission) est refusé ; il faut le code suivant (`docs/11`).

**Tests.** Unitaires : `TotpProviderTests` (pas rendu = pas du code, y compris horloge du client en avance d'un pas) ; `TotpCodeVerifierTests` (code faux sans consommation ni trace, consommation, rejeu refusé et tracé en `Warning` avec l'utilisateur et le pas, jamais le code ni le secret) ; `EnableTwoFactorHandlerTests`, `VerifyTwoFactorHandlerTests`, `DisableTwoFactorHandlerTests` (nouveau) : pas consommé, code rejoué refusé sans activation, sans jeton ni désactivation ; compte suspendu depuis le login sans consommation. Persistance (PostgreSQL réel) : `TwoFactorStepReplayTests` (6) — un pas accepté une fois puis seulement des pas ultérieurs, suivi par compte, compte inconnu refusé, **16 acceptations simultanées du même pas → une seule**, enregistrement de l'agrégat chargé avant une acceptation sans recul du pas, compte neuf sans pas. HTTP : `TwoFactorReplayTests` (3) — code d'activation rejoué au défi → 401 puis code neuf → 200, une seule fois ; **8 vérifications simultanées du même code → une seule session** ; désactivation par le code d'activation refusée (2FA toujours exigé), puis code neuf → 204. Contre-épreuves : avec une lecture puis une écriture au lieu du compare-and-set, 16 acceptations simultanées sur 16 passent (3 essais sur 3) ; sans anti-rejeu, les trois tests HTTP échouent (200 ou 204 au rejeu, 8 sessions sur 8). Architecture : `DependencyRuleTests.Only_the_totp_code_verifier_and_the_setup_handler_depend_on_the_totp_provider` (contre-épreuve : deux types temporaires vérifiant un code par le port, l'un injecté, l'autre résolu dans une méthode `async` — dépendance portée par la seule machine à états générée —, sont tous deux signalés). Bruno : `02-2FA` (réécrit en parcours automatique par #202) et `10-2FA-Flow` présentaient le même code à `enable`, `verify` et `disable` (même pas de 30 s) ; contre l'API corrigée, `02-2FA/05-06` et `10-2FA-Flow/08-09` tombaient en 401 (témoin : 13 requêtes sur 17 avec les fichiers de `main`). Chaque étape présente désormais un code inédit (aide de collection `atlas.freshTotp`, dernier pas présenté retenu par dossier et vidé au setup) : pas courant à l'activation, pas suivant au défi (toléré par la fenêtre), puis attente du changement de pas (≤ 30 s) avant la désactivation ; repli sur le pas courant pour une étape jouée seule. Résultat contre l'API corrigée (base séparée) : 7/7 et 10/10 à chaque passage (7 passages de `02-2FA`, 5 de `10-2FA-Flow` : seuls, avec `01-Auth` et `09-Flows`, dans les deux ordres, deux fois de suite), aucune 5xx ; `tools/bruno-guards/check.sh` reste à 12/12 (≈ 1 min de plus, les attentes de pas). Contre-épreuve « lost update » : sans `AfterSaveBehavior.Ignore`, l'enregistrement de l'agrégat périmé remet le pas à `NULL`. Course réelle (API locale, base séparée) : 24 vérifications simultanées du même code, 3 tours → 1 × 200 et 23 × 401 à chaque tour, aucune 5xx. Migration jouée sur une base séparée : application, retour arrière, réapplication.

**Dettes connues / suites.**
- **Codes de secours, usage unique non garanti en concurrence** (constaté lors de cet audit, hors périmètre du correctif) : ils sont à usage unique en séquence (`GetActiveByHashAsync` filtre `used_at IS NULL`), mais `VerifyTwoFactorHandler` lit le code actif, le marque utilisé puis l'enregistre par un `UPDATE … WHERE id = @id` sans condition sur `used_at`. Sonde (8 contextes simultanés, même séquence que le handler) : 8 consommations sur 8 du même code. Portée limitée — il faut le mot de passe et un code de secours ; au pire une session de plus —, mais même famille que le rejeu TOTP. Piste : même compare-and-set (`UPDATE two_factor_recovery_codes SET used_at = @now WHERE user_id = @u AND code_hash = @h AND used_at IS NULL`, une ligne touchée ⇒ code accepté).

### 11.2 Durée de validité du lien de vérification d'email (24 jours au lieu de 24 h)

**Constat.** `appsettings.json` déclarait `"Auth:EmailVerificationTokenLifetime": "24:00:00"`. Le binder de configuration convertit un `TimeSpan` par `TimeSpan.Parse` (culture invariante), qui lit « [j.]hh:mm[:ss] » : dès que la première composante atteint 24, il bascule sur « j:hh:mm ». « 24:00:00 » vaut donc **24 jours**, en silence (« 25:30:00 », lui, ferait échouer le démarrage). Le défaut du code (`AuthSettings`, 24 h) était écrasé : les liens de vérification émis à l'inscription et au renvoi (`RegisterUserHandler`, `ResendVerificationHandler`) restaient valables 24 jours. Constaté sur une API locale : `email_verification_token_expires_at − created_at` = `24 days` avant correctif, `1 day` après.

**Inspection de toutes les durées** (`appsettings*.json` de l'API ; ceux d'`Atlas.Web` et d'`Atlas.Web.Client` n'en contiennent aucune, les autres durées sont des entiers `*Seconds` / `*Minutes`) :

| Clé | Valeur | Lue comme | Attendu | Remarque |
|---|---|---|---|---|
| `Auth:EmailVerificationTokenLifetime` | `24:00:00` → **`1.00:00:00`** | 24 jours → 24 h | 24 h | corrigée |
| `Auth:RefreshTokenLifetime` | `30.00:00:00` | 30 jours | 30 jours | |
| `Auth:AccessTokenLifetime` | `00:15:00` | 15 min | 15 min | liée à `AuthSettings` mais **lue nulle part** : la durée effective de l'access token est `Jwt:AccessTokenMinutes` (15) |
| `Auth:LockoutDuration` | `00:15:00` | 15 min | 15 min | |
| `Auth:UserStatusCacheDuration` | `00:00:30` | 30 s | 30 s | |
| `Auth:PasswordResetTokenLifetime` | absente | défaut du code, 1 h | 1 h | |
| `Inpi:TokenLifetimeFallback` | `01:00:00` | 1 h | 1 h | |

**Correctif.** `"1.00:00:00"`, et un verrou de régression, `ConfigurationDurationsTests` (intégration) : la configuration réelle de l'API, liée comme au démarrage par l'hôte de test, donne les durées attendues pour `Auth:*`, `Jwt:AccessTokenMinutes` et `Inpi:TokenLifetimeFallback` ; une garde générique parcourt tous les `appsettings*.json` de l'API et refuse toute valeur « h:mm[:ss] » dont la première composante atteint 24, clés futures comprises. Contre-épreuve : avec `24:00:00`, les deux tests échouent (« Expected 1d, but found 24d » ; clé désignée par la garde).

**Hors correctif.** Les liens déjà émis gardent l'échéance calculée à leur émission (24 jours au plus) : pas de reprise de données. Pour les ramener à 24 h sur une base existante (préprod), il suffit de borner leur échéance : `UPDATE users SET email_verification_token_expires_at = LEAST(email_verification_token_expires_at, now() + interval '24 hours') WHERE email_verification_token_expires_at IS NOT NULL;`. `Auth:AccessTokenLifetime`, sans effet, reste à supprimer ou à brancher sur `JwtIssuer` (doublon de `Jwt:AccessTokenMinutes`).

### 11.3 Statut HTTP d'un lien d'email invalide : doc et code alignés sur 400

**Constat.** `docs/11` annonçait `users.invalid_password_reset_token` en **401** et ne citait pas `users.invalid_verification_token`, alors que `ErrorHttpMapping` n'avait d'entrée pour aucun des deux : ils tombaient dans le cas par défaut, **400**.

**Décision : 400, rendu explicite.** Le jeton d'un lien d'email est une donnée de la requête, pas une authentification HTTP de son émetteur : les deux endpoints sont anonymes, un 401 imposerait un défi `WWW-Authenticate` sans objet (RFC 9110 §15.5.2), et renvoyer des identifiants ne changerait rien. Surtout, les clients lisent 401 comme une session expirée : le client web (`Atlas.Web.Client`, `AtlasApiClient.SendWithAuthAsync`) relance alors un refresh, rejoue la requête (une réinitialisation de mot de passe !) puis rend `unauthorized`, perdant le code métier que la page `ReinitialiserMotDePasse` traduit en message ; le client Uno, lui, cherche ce code dans le corps quel que soit le statut. Cohérent avec `inpi.invalid_credentials` (identifiants transmis en données, 400). 410 (expiré) et 422 sont écartés : le code confond volontairement « invalide » et « expiré », et l'API réserve 400 aux erreurs de saisie. `ErrorHttpMapping` porte désormais deux entrées explicites (400) commentées, pour que la sémantique ne dépende plus du cas par défaut ; `docs/11` est corrigée.

**Tests.** `EmailLinkTokenErrorTests` (intégration) : lien de vérification au jeton faux → 400 `users.invalid_verification_token` ; réinitialisation au jeton faux après une vraie demande → 400 `users.invalid_password_reset_token` ; ni l'un ni l'autre n'émet de `WWW-Authenticate`. Vérifié aussi sur une API locale (mêmes réponses). Ce sont des **verrous de non-régression** : le comportement était déjà 400 (cas par défaut d'`ErrorHttpMapping`), ils échouent si l'un de ces codes passe en 401 ou dans une autre famille, pas si l'on retire les deux entrées explicites — qui documentent la décision dans le code.

---

## 12. Addendum du 6 décembre 2026 — erreurs 500 évitables (contraintes violées de façon prévisible)

> Suite du §10 (même série de correctifs), registre **A04 — Insecure Design** (`docs/04`, tableau OWASP) : une contrainte de la base n'est pas une validation, sa violation prévisible doit être anticipée — par une règle métier, une borne de saisie ou un traitement par lots qui isole le compte fautif. Le transfert du token push touche aussi la confidentialité entre comptes (**A01**).

**Constat.** Chemins authentifiés et jobs de fond qui violaient une contrainte de façon prévisible (contre-épreuves en fin de section ; l'URL normalisée n'est reproduite qu'en test unitaire, les autres sur PostgreSQL réel) :

| Chemin | Avant correctif | Cause | Après |
|---|---|---|---|
| `POST /devices`, token encore enregistré par un **autre** compte (autre compte connecté sur l'appareil) | **500** (23505, index unique `device_registrations.token`) | `RegisterDeviceHandler` ne « touchait » l'enregistrement existant que s'il appartenait au même compte, sinon il insérait un doublon | 200, token réattribué au compte connecté — y compris si l'ancien enregistrement disparaît pendant la requête |
| Job `favorite-refresh` (F-019), compte supprimé pendant son traitement (fenêtre : les appels INPI) | exception : **tout le job** interrompu jusqu'au retry Hangfire, comptes suivants non traités | insertion de snapshot (23503) ou remplacement d'un snapshot déjà effacé (`DbUpdateConcurrencyException`) | compte ignoré (journalisé), job poursuivi |
| Job `bodacc-polling` (F-048), idem (fenêtre : les appels BODACC) | un seul `SaveChanges` en fin de job : événements de **tous** les comptes perdus | 23503 | enregistrement par compte, compte ignoré |
| Job `bodacc-polling`, annonce remontée pour deux SIREN suivis par le même compte | **23505** (index unique partiel `(user_id, external_id)`) ; le compte existant, job en échec à **chaque** exécution tant que l'annonce reste dans la fenêtre de 30 jours | aucune déduplication au sein d'un passage | un seul événement |
| `FeedPollingJob`, matching des favoris (F-047), compte supprimé | un seul `SaveChanges` : mentions de tous les comptes perdues, et l'évaluation des règles (chaînée après) n'était pas lancée | 23503 | enregistrement par compte, compte ignoré |
| `FeedPollingJob`, règles de surveillance (F-046), compte supprimé | job interrompu | mise à jour du watermark d'une règle effacée en cascade (`DbUpdateConcurrencyException`) | compte ignoré |
| `POST /favorites/trademarks`, `depositNumber` > 64 caractères | **500** (22001, `varchar(64)`) | seul le numéro vide était refusé en amont | 400 `validation.failed` |
| `POST /feed/sources`, URL de 2048 caractères dont la forme normalisée dépasse 2048 (`/` ajouté à un chemin vide) | **500** (22001, `varchar(2048)`), **après** le fetch sortant de validation du flux | longueur bornée sur la saisie, forme canonique (`Uri.ToString()`) enregistrée | 400 `veille.invalid_feed_source`, avant tout fetch |

Le doublon BODACC n'a pas été observé sur l'API réelle (aucun appel BODACC dans ce chantier) : il découle de la recherche plein texte `search(registre, "…")` qui peut faire remonter une même annonce pour plusieurs SIREN ; la déduplication est une défense en profondeur peu coûteuse.

**Correctifs.**
1. **Token push réattribué au compte connecté** (`RegisterDeviceHandler`). Le token identifie l'appareil (une installation de l'app) et reste unique globalement : il appartient au compte **actuellement connecté** dessus. Même compte : simple « touch » (inchangé). Autre compte : l'ancien enregistrement est supprimé — l'appareil ne reçoit plus les notifications de l'ancien compte, qui ne doivent pas s'afficher sur un appareil désormais utilisé par quelqu'un d'autre — puis un enregistrement **neuf** est inséré. La suppression est **ensembliste** (`IDeviceRegistrationRepository.DeleteByTokenOfOtherUsersAsync`, `ExecuteDelete` sur ce token détenu par un autre compte) et ne rien trouver n'est pas une erreur : si l'enregistrement lu disparaît avant l'écriture (compte de l'ancien détenteur effacé, appareil retiré, token mort nettoyé par un dispatcher, transfert concurrent), le transfert aboutit quand même. La première version supprimait l'entité lue : aucune ligne touchée → `DbUpdateConcurrencyException`, que le filet du §10 relançait (session du compte courant valide) → 500 (relevé en revue, reproduit en intégration). Suppression et insertion ne sont pas atomiques (même schéma que le remplacement des codes de récupération 2FA) : si l'insertion échoue, l'ancien enregistrement est déjà retiré, ce qui reste l'effet voulu. Rien n'est repris de l'ancien (identifiant, étiquette, dates) et la réponse est celle d'un premier enregistrement (`{ id }`) : le compte courant n'apprend ni que le token était connu, ni de quel compte. L'ancien compte voit simplement l'appareil disparaître de `GET /devices`. Modèle de confiance et abus résiduel : voir les limites ci-dessous.
2. **Jobs de fond : un compte disparu est ignoré, les autres traités.** Nouveau membre du port `IUnitOfWork.DiscardPendingChanges` (`AtlasDbContext` : détache les entrées ajoutées, modifiées ou supprimées) — indispensable : après un `SaveChanges` en échec, EF Core garde ces entrées et les **retente à chaque enregistrement suivant** du même contexte, si bien que le compte suivant échouait aussi. `PerUserSaver` (Application) enregistre les écritures d'un compte ; en cas d'échec, il relit le compte (`IUserRepository.GetStatusAsync`) : disparu → écritures abandonnées, une ligne `Information`, le job continue ; toujours présent → exception relancée telle quelle (vrai défaut : le job échoue et Hangfire le relance, comme avant). Même principe que le filet du §10 : l'exception n'est qu'un symptôme, la relecture tranche. Les quatre handlers enregistrent désormais par compte via `PerUserSaver` ; BODACC et matching passent ainsi d'**une** transaction globale à une par compte (aucune atomicité inter-comptes n'était requise ; la déduplication par `ExternalId` rend le polling BODACC rejouable). Leurs compteurs (`EventsCreated`, `MatchesCreated`) ne comptent plus que ce qui est enregistré, et chaque résumé compte les comptes ignorés (`UsersSkipped`). Les candidats du matching sont lus sans suivi EF (`AsNoTracking`) : sinon ils s'accumulaient dans le change-tracker et chaque enregistrement par compte refaisait `DetectChanges` sur tous (coût en comptes × items).
3. **BODACC** : la clé `(compte, ExternalId normalisé)` — celle de l'index — est retenue pendant le passage ; une annonce déjà prévue pour un compte n'est pas recréée.
4. **Bornes de saisie** : `AddTrademarkFavoriteValidator` (numéro de dépôt ≤ `TrademarkFavorite.MaxDepositNumberLength`, constante désormais partagée avec la configuration EF — même taille, aucune migration), même parade que `RegisterDeviceValidator` (F1) ; `FeedSource.Create` vérifie la longueur de l'URL **normalisée**, celle qui est enregistrée.

**Journalisation.** Un compte ignoré par un job produit une ligne `Information` « Job de fond {Operation} : utilisateur {UserId} supprimé pendant son traitement, ses écritures sont abandonnées ({ExceptionType}) ». Sa catégorie (`PerUserSaver`) étant commune, `{Operation}` nomme l'étape : `favorite-refresh`, `bodacc-polling`, `favorite-matching` ou `feed-rules` (ces deux dernières dans le job `feed-polling`). La ligne `Information` de fin de chaque job reprend `UsersSkipped` ; `EventsCreated` et `MatchesCreated` n'y comptent que ce qui est enregistré, les autres compteurs mesurent le travail effectué, compte ignoré compris (ses alertes sont déjà publiées). Pour une insertion (23503), la ligne du compte ignoré est précédée des deux entrées `Error` d'EF Core décrites au §10 (`Failed executing DbCommand`, `An exception occurred in the database while saving changes…`) ; pour le rafraîchissement des favoris, `RecordFavoriteEventOnChangeHandler` (qui enregistre pendant la publication de l'alerte) journalise en plus une `Error` « Échec d'enregistrement du FavoriteEvent ». Rapprocher ces entrées de la ligne `Information` avant de conclure à une panne.

**Limites / dettes connues.**
- **Courses *check-then-insert*** : deux requêtes concurrentes qui insèrent la même valeur unique passent toutes deux le contrôle préalable et la seconde répond encore **500** (23505) — `POST /favorites/*` (double clic), `POST /veille/packs/{code}/like` · `/apply` · `/sync` (abonnements), `PATCH /feed/items/{id}/state`, `POST /devices` (même token envoyé deux fois en parallèle), `POST /inpi/connection` ; entre comptes, `POST /feed/sources` sur une même URL nouvelle (fenêtre : le fetch RSS). Non déterministes, hors périmètre : un traitement uniforme (relecture après 23505 → réponse idempotente ou 409, ou `INSERT … ON CONFLICT`) reste à décider. Variante sur `POST /devices` : le « touch » de l'ancien détenteur qui croise le transfert de son token (son `UPDATE` ne touche plus aucune ligne → 500), deux comptes envoyant le même token au même instant.
- **Modèle de confiance du transfert de token** : posséder le token vaut preuve de présence sur l'appareil. Il est délivré par FCM / APNs / WNS à l'installation de l'app ; l'API ne le renvoie jamais (`DeviceRegistrationDto`) et son code ne le journalise pas — mais la journalisation HTTP par défaut de `HttpClient` (niveau `Information`, aucun filtre `System.Net.Http` dans `appsettings.json`) écrit l'URL des envois APNs, dont le chemin `/3/device/{token}` contient le token (préexistant, à filtrer avant de partager des journaux). Abus résiduel : un token divulgué permet à un autre compte de détacher l'appareil du compte qui l'utilise et d'y faire afficher ses propres notifications, dont des libellés qu'il choisit (push d'une règle de veille titré `Règle « {nom de la règle} »`). Avant ce correctif, un enregistrement actif ne pouvait pas être repris (500). La réponse au transfert est identique en contenu à un premier enregistrement (statut, en-têtes, corps `{ id }`) ; seule la latence diffère légèrement (une requête de suppression en plus).
- **Alerte envoyée avant l'enregistrement** : `RefreshFavoritesHandler` et `EvaluateFeedRulesHandler` publient l'alerte (email, push) avant d'enregistrer ; un compte effacé pendant son traitement peut encore recevoir l'alerte du cycle en cours (préexistant).
- **Règle supprimée par son propriétaire pendant l'évaluation** (préexistant, même famille que le correctif 2) : `EvaluateFeedRules` charge les règles actives en début de job ; si l'une est supprimée (`DELETE /feed/rules/{id}`) avant l'enregistrement de son compte, la mise à jour de son watermark ne touche aucune ligne (`DbUpdateConcurrencyException`). Le compte existant toujours, `PerUserSaver` relance (pas de masquage) et **tout** `feed-polling` échoue jusqu'au retry Hangfire : comptes suivants non évalués dans ce passage, alertes déjà publiées pour les autres règles de ce compte renvoyées au retry (watermarks non enregistrés). Plus probable qu'un effacement de compte (action courante, fenêtre = durée du job). Pistes : watermarks et déclencheurs enregistrés par `ExecuteUpdate` (0 ligne = règle disparue, ignorée), ou, sur échec d'un compte présent, vérifier que ses règles existent encore avant de relancer.
- **Enregistrements imbriqués** : `RecordFavoriteEventOnChangeHandler` et le nettoyage des tokens morts des dispatchers push appellent `SaveChanges` sur le contexte du job ; s'ils échouent pour une autre cause qu'un compte disparu, leurs écritures restent en attente et l'enregistrement du compte échoue à son tour (job en échec, préexistant).
- **Téléchargement en masse (F-014)** : job d'un seul compte ; si le compte est effacé pendant le job, la mise à jour finale échoue (`DbUpdateConcurrencyException`), Hangfire réessaie puis s'arrête (`downloads.not_found`) — et l'archive éventuellement écrite (`bulk/{id}.zip`) n'est purgée ni par la suppression du compte ni par un job.
- **`DiscardPendingChanges`** détache les entrées en attente sans les remettre dans leur état d'origine : réservé aux entités que l'appelant ne réutilise plus (cas des jobs ci-dessus, sans navigation). Pour un agrégat à entités possédées dont seule une partie est modifiée, la racine encore suivie les réintroduirait au `SaveChanges` suivant.

**Tests.** Unitaires : `DeviceHandlersTests` (transfert par suppression ensembliste sur le token normalisé, sans reprise de l'ancien enregistrement, étiquette non héritée ; « touch » et premier enregistrement sans suppression), `PerUserSaverTests` (succès, compte disparu → abandon et ligne de journal nommant l'étape, compte actif ou suspendu → relance de la même exception, annulation), un scénario « compte supprimé pendant le job » par handler, avec `UsersSkipped` = 1 (`RefreshFavoritesHandlerTests` — avec le garde-fou « échec d'un compte existant = job en échec » —, `PollBodaccForFavoritesHandlerTests`, `MatchFavoritesInFeedItemsHandlerTests`, `EvaluateFeedRulesHandlerTests`), doublon BODACC, `AddTrademarkFavoriteValidatorTests`, `FeedSourceTests` (URL normalisée). Persistance (PostgreSQL réel) : `DiscardPendingChangesTests` (insertion refusée retentée à chaque `SaveChanges` tant qu'elle reste en attente, puis enregistrement suivant réussi après abandon ; mise à jour refusée abandonnée, entités inchangées toujours suivies et enregistrables), `DeviceRegistrationRepositoryTests` (seul le token détenu par un autre compte est supprimé ; transfert réussi alors que l'enregistrement lu a disparu), `FeedItemFavoriteMatchRepositoryTests` (candidats du matching non suivis). Intégration : `AvoidableServerErrorsTests` (Alice puis Bob sur le même token → 200 et nouvel `id`, liste d'Alice vide, `DELETE` de son ancien `id` en 404, retour d'Alice = nouveau transfert ; compte d'Alice effacé entre la lecture et l'écriture du transfert → 200 ; numéro de dépôt de 65 caractères → 400, 64 → 204) ; `DeletedAccountDuringJobsTests` (deux comptes symétriques, vraie `DeleteAccountCommand` juste avant le premier enregistrement des écritures de celui qui est écrit en premier — l'autre est donc toujours traité après, quel que soit l'ordre de parcours du job : rafraîchissement de favoris **modifiés** (publication de l'alerte et enregistrement imbriqué, fournisseur RNE simulé, identifiants INPI factices), matching, règles, polling BODACC avec fournisseur simulé → job réussi, `UsersSkipped` = 1, écritures de l'autre compte en base ; annonce renvoyée pour deux SIREN suivis → un seul événement sur l'index réel). Contre-épreuves : sans correctif, `POST /devices` → 500 (transfert, puis course de l'enregistrement disparu), les quatre jobs échouent (23503, `DbUpdateConcurrencyException`), le doublon BODACC → 23505 sur `IX_favorite_events_user_id_external_id`, le numéro de dépôt → 500, l'URL normalisée trop longue est acceptée ; abandon neutralisé (`DiscardPendingChanges` sans effet) → les quatre scénarios d'effacement échouent, à chaque exécution (trois exécutions) ; sans `AsNoTracking`, les candidats du matching restent suivis.
