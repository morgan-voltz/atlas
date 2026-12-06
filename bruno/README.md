# Collection Bruno — Atlas API

Tests d'API versionnés avec [Bruno](https://www.usebruno.com/) (fichiers `.bru` en clair,
git-friendly). Ils couvrent l'auth (inscription, vérification, login, refresh, 2FA, verrouillage),
la connexion INPI, les entreprises, marques et brevets, l'historique, le compte / RGPD, les favoris
(F-017, F-018), les devices push (F-020), la veille (F-041 à F-049), les téléchargements en masse
(F-014), les actes / bilans (F-013), les exports CSV (F-021), le rapport PDF (F-022) et les
préférences d'accessibilité. Ne sont pas couverts : `resend-verification`, `forgot-password` et
`reset-password` (aucun `.bru`).

Mode d'emploi complet du harness (base, migrations, API, INPI) :
[`docs/13-harness-test-local-e2e.md`](../docs/13-harness-test-local-e2e.md).

## Prérequis : démarrer le harness local

Depuis la racine du dépôt :

```bash
# 1. PostgreSQL de dev (conteneur sur le port hôte 5433, pour ne pas heurter un PG natif sur 5432)
docker compose up -d        # ou, sans Docker : podman compose up -d

# 2. Appliquer le schéma
dotnet ef database update --project src/Atlas.Infrastructure.Persistence

# 3. Lancer l'API (profil http → http://localhost:5023)
dotnet run --project src/Atlas.Api --launch-profile http
```

L'API démarre en environnement `Development` :
- clés JWT (RS256) et clé de chiffrement générées automatiquement ;
- emails **non envoyés** : le lien de vérification est écrit dans les logs et le token est capturé
  pour `GET /dev/verification-token` (`CapturingEmailSender`) ;
- endpoints `/dev/*` mappés (absents en production), dont `GET /dev/verification-token?email=`
  qu'utilise toute la collection pour vérifier ses comptes sans lire les logs ;
- push **non envoyés** (`LoggingNotificationDispatcher`, sauf `Fcm:*` / `Apns:*` / `Wns:*` configurés) ;
- cache en mémoire (pas de Redis requis) ; jobs Hangfire actifs (sources et packs de veille seedés).

## Principes de la collection

- **Chaque dossier est autonome et idempotent.** Il crée ses propres comptes jetables
  (`<préfixe>-<horodatage>-<aléa>@atlas.test`, inscription → `GET /dev/verification-token` →
  vérification → login), ne dépend d'aucun état laissé par un autre dossier et les supprime en
  fin de dossier (`DELETE /account` : la cascade RGPD efface favoris, abonnements, packs, likes,
  signalements, credentials INPI…). Un dossier passe seul, dans n'importe quelle combinaison et
  deux fois de suite. **Aucune étape manuelle.**
- **Aucune fuite de session entre dossiers.** En début de dossier, `accessToken` est vidé ; à chaque
  création de compte jetable, le cookie de refresh `atlas_refresh` du compte précédent est retiré
  du cookie jar. Le jeton est capturé uniquement sur succès et vidé en cas d'échec : une étape
  ratée fait échouer la suite du dossier en 401, jamais avec le jeton d'un autre compte ni un
  `Bearer {{accessToken}}` littéral.
- **Nettoyage même après un échec.** Si une étape intermédiaire ratée (refresh, défi 2FA) a vidé
  `accessToken`, le nettoyage supprime quand même le compte avec son dernier jeton valide
  (`cleanupToken`, tenu à jour par le post-script de collection). Les gardes INPI ne bloquent
  jamais le nettoyage local (`DELETE /account`, `DELETE /inpi/connection`).
- **Jamais le SIREN réel d'un entrepreneur individuel** (ni son nom) dans un `.bru`, un environnement ou une
  documentation commitée : c'est une donnée personnelle, et un EI peut être en diffusion partielle (doc 04 §12.5,
  ADR-030). Les requêtes RNE réelles visent des personnes morales diffusibles (RENAULT, 552032534) ; un cas de
  diffusion partielle se teste par fixtures (tests d'intégration WireMock, SIREN fictifs `000000018`…), et un SIREN
  à vérifier en réel se passe en `--env-var` le temps d'un run local, jamais commité.
- **Canaris de diffusion** (`90-INPI-E2E-CI/07` et `08`, nightly) : RENAULT doit rester « Diffusible », « Morale »,
  fiche complète, et la recherche doit lire le statut (au moins un « Diffusible », aucun « Inconnu »). Rouges = JSON
  INPI qui a changé de forme ; la lecture fail-closed masquerait alors les fiches — corriger `RneCompanyMapper`.
- **Gardes INPI**, appliquées par le script de collection (cf. « Tags INPI et gardes ») : sans
  opt-in explicite (`ATLAS_BRUNO_ALLOW_RNE=1`, `ATLAS_BRUNO_ALLOW_PI=1`), aucun run n'appelle
  l'INPI, même sans `--exclude-tags` et même avec un `bruno/.env` renseigné.

Le script de collection [`collection.bru`](collection.bru) s'exécute avant celui de chaque requête
(app et CLI). Il porte les gardes et des aides partagées, appelées depuis les pré-scripts :

| Aide | Rôle |
|---|---|
| `atlas.createVerifiedAccount(emailVar, prefix, tokenVar)` | Compte jetable vérifié (inscription → token de dev → vérification) ; vide `tokenVar` d'abord (pour `accessToken` : `atlas.resetSession()`) et retire toujours le cookie de refresh du compte précédent, pose l'email dans `emailVar`. La requête qui l'appelle (`POST /auth/login`) se connecte et capture le jeton. |
| `atlas.resetSession()` | Début de dossier : vide `accessToken` et `cleanupToken`, retire `atlas_refresh` du cookie jar (`atlas.forgetRefreshCookie()`) ; appelée aussi par les dossiers qui s'inscrivent eux-mêmes (`01-Auth`, `09-Flows`, `10-2FA-Flow`, `90-INPI-E2E-CI`). |
| `atlas.prepareCleanup()` | Pré-script des nettoyages du compte principal : jeton courant, sinon `cleanupToken` ; sautée si le compte n'a jamais été connecté. |
| `atlas.skip(message)` | Saute la requête : `bru.runner.skipRequest()` dans le Runner et le CLI, erreur qui annule l'envoi pour un « Send » isolé de l'app. |
| `atlas.verifyAccount(email)` / `atlas.login(email, tokenVar)` | Vérifie / connecte un compte existant (nettoyage d'un compte laissé non vérifié). |
| `atlas.freshTotp(secret, stepVar)` | Code TOTP **inédit** pour l'étape 2FA en cours (`enable`, `verify`, `disable`) : l'API n'accepte chaque pas de 30 s qu'une fois par compte (anti-rejeu, RFC 6238 §5.2) et dans une fenêtre de ±1 pas. `stepVar` retient le dernier pas présenté (vidé par l'étape de setup) : vide, le pas courant ; sinon le pas suivant, après attente du changement de pas si besoin (≤ 30 s). |
| `atlas.totp(secret, step)` / `atlas.totpStep()` | Code TOTP d'un pas donné, le pas courant par défaut (RFC 6238, SHA1 / 6 chiffres / 30 s, via `crypto-js`) / numéro du pas courant. |
| `atlas.uniqueEmail(prefix)` | Email jetable unique. |

## Commandes (CLI)

Toujours depuis `bruno/` (sinon : `You can run only at the root of a collection`). CLI épinglé
en 4.4.0 (comme le nightly) : `--exclude-tags` et l'héritage des tags de dossier en dépendent.

```bash
cd bruno

# Commande sûre par défaut : toute la collection, sans INPI réel ni PI (~170 requêtes, ~40 s
# plus l'attente d'un pas TOTP neuf, jusqu'à 30 s, dans chacun des dossiers 02-2FA et 10-2FA-Flow)
npx --yes @usebruno/cli@4.4.0 run -r --env Local --exclude-tags inpi-pi,inpi-rne

# Un dossier seul, ou plusieurs dans un même run (joués dans l'ordre donné)
npx --yes @usebruno/cli@4.4.0 run 11-Favorites --env Local
npx --yes @usebruno/cli@4.4.0 run 22-Veille-Marketplace 14-Veille-Packs 08-Scenarios -r --env Local

# Rapport JSON (ou --reporter-junit / --reporter-html)
npx --yes @usebruno/cli@4.4.0 run -r --env Local --exclude-tags inpi-pi,inpi-rne --reporter-json ../bruno-results.json
```

- **`-r`** descend dans les sous-dossiers (nécessaire pour `08-Scenarios/Lockout`). `run` **sans
  chemin** joue toute la collection récursivement, même sans `-r`.
- **Garder `--exclude-tags inpi-pi,inpi-rne`** dans la commande par défaut : c'est le premier
  verrou. Le second est l'opt-in exigé par les gardes (cf. « Tags INPI et gardes ») : sans
  `ATLAS_BRUNO_ALLOW_RNE=1` ni `ATLAS_BRUNO_ALLOW_PI=1`, même un run sans `--exclude-tags` dans un
  checkout qui a un `bruno/.env` n'envoie aucun `POST /inpi/connection` ni aucune requête PI.
- Les dossiers listés partagent les variables runtime ; c'est sans effet sur le résultat puisque
  chaque dossier repart de zéro (comptes, jetons et cookie de refresh propres).
- Résultat attendu de la commande par défaut : tout vert ; les 5 requêtes de `90-INPI-E2E-CI`
  non taguées sont **sautées** hors environnement CI.

### Avec l'INPI RNE réel (`bruno/.env` + opt-in `ATLAS_BRUNO_ALLOW_RNE=1`)

```bash
ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run -r --env Local --exclude-tags inpi-pi
```

Ajoute les requêtes `inpi-rne` : `03-INPI` (Connect, Status connecté), `04-Companies`,
`16-Company-Attachments`, `20-Company-Report`. Chaque dossier ouvre **sa propre** session INPI sur
son compte jetable et la ferme (`INPI Disconnect` puis suppression du compte) : environ 4 logins
SSO RNE et une dizaine d'appels RNE par run. Les identifiants du `.env` ne sont validés que contre
le RNE (`sso/login`) : aucun appel PI. Exporter `ATLAS_BRUNO_ALLOW_RNE` pour le seul run concerné ;
ne pas l'écrire dans `bruno/.env` (il y deviendrait permanent, et le CLI masque dans sa sortie toute
valeur du `.env`).

### Avec la PI (marques / brevets) — seulement après réinitialisation du mot de passe passerelle

```bash
ATLAS_BRUNO_ALLOW_PI=1 ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run -r --env Local
```

À ne lancer qu'une fois le login de la passerelle `api-gateway.inpi.fr` réparé (cf. ci-dessous).
Les dossiers PI ouvrent d'abord une session INPI (`INPI Connect`, tagué `inpi-rne`), d'où les deux
opt-in. Exporter ces variables pour le seul run concerné ; ne pas les écrire dans `bruno/.env`.

### Équivalent local du nightly (`90-INPI-E2E-CI`)

```bash
ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run 90-INPI-E2E-CI --env CI --exclude-tags inpi-pi
```

Sans l'opt-in ou sans `bruno/.env`, seules les étapes 01-04, 13 (`INPI Disconnect`, nettoyage
local) et 14 sont jouées (les autres étapes `inpi-rne` se sautent) ; avec les deux,
l'enchaînement RNE réel complet. `GITHUB_RUN_ID` n'est plus nécessaire en local : sans lui,
`01 Register` génère `e2e-local-<horodatage>@atlas-ci.test`. Différences avec le nightly : build
Release, `BackgroundJobs__Enabled=false`, PostgreSQL 16.

## Tags INPI et gardes

| Tag / garde | Requêtes | Exclu par défaut | Garde du script de collection |
|---|---|---|---|
| `inpi-rne` | Exigent une vraie session INPI RNE : `03-INPI/03 INPI Connect` et `04 Status - connecté`, dossiers entiers `04-Companies`, `16-Company-Attachments`, `20-Company-Report` (tag de dossier dans `folder.bru`), les `INPI Connect` de `05` et `17`, `90-INPI-E2E-CI` 05-08, 12-13 | oui | Sautée sauf opt-in `ATLAS_BRUNO_ALLOW_RNE=1` **et** `INPI_USERNAME` / `INPI_PASSWORD` présents (`bruno/.env` ou environnement ; jamais de placeholder envoyé). Coupe-circuit : après un `INPI Connect` refusé, les requêtes `inpi-rne` suivantes du run sont sautées (un seul login refusé par run). |
| `inpi-pi` | Endpoints PI d'Atlas (`/trademarks`, `/patents`) : dossiers entiers `05-Trademarks` et `17-Patents`, `08-Scenarios/13`, `90-INPI-E2E-CI` 09-11 | oui | Sautée sauf `ATLAS_BRUNO_ALLOW_PI=1`, **quels que soient l'environnement et les flags**. Coupe-circuit : après une première réponse `inpi.invalid_credentials` (ou `inpi.api_access_not_allowed`) d'un endpoint PI, les requêtes PI suivantes du run sont sautées. |
| `90-INPI-E2E-CI` (`folder.bru`) | Tout le dossier | — | Sauté hors environnement `CI` (pas de `ciEmail`) : un run sous `--env Local` n'envoie jamais son `POST /inpi/connection`. |

Compléments, valables pour toutes les gardes :

- **Filet par URL.** Indépendamment des tags, toute requête vers `/trademarks` ou `/patents` (hors
  `/favorites/…`) est traitée comme `inpi-pi`, et tout `POST /inpi/connection` comme `inpi-rne` :
  un tag oublié sur une nouvelle requête ne suffit pas à appeler l'INPI. Sans `req.getTags()`
  (version de Bruno trop ancienne), le script de collection bloque toutes les requêtes.
- **Nettoyage local jamais bloqué.** `DELETE /account` et `DELETE /inpi/connection` n'appellent pas
  l'INPI (suppression locale, idempotente) : ils échappent aux gardes, y compris dans les dossiers
  tagués en entier dont ils héritent le tag, et se sautent seuls quand le dossier n'a connecté aucun
  compte. Un dossier coupé par une garde ou par un coupe-circuit ne laisse donc pas de compte
  jetable orphelin. La suppression du compte purge de toute façon ses credentials en cascade.
- **Runner et CLI : requête sautée** (`bru.runner.skipRequest()`). **« Send » isolé dans l'app :
  envoi bloqué par une erreur** du pré-script, l'app ignorant `skipRequest` hors du Runner (app
  4.3.0, `src/ipc/network/index.js`) ; message `[garde …] … → envoi bloqué (mode standalone …)`.

`08-Scenarios/13` et `17-Patents/02` n'atteignent pas l'INPI (compte jamais connecté, ou
validation avant toute résolution INPI) ; ils portent quand même `inpi-pi` par politique, que le
filet par URL applique aussi : **aucun appel aux endpoints PI d'Atlas sans opt-in explicite.**

**Tests de non-régression des gardes** (sans API ni INPI, ~2 min 30) : depuis la racine du dépôt,
`tools/bruno-guards/check.sh`. Il joue la collection avec le CLI 4.4.0 contre un faux serveur local
(`mock_api.py`, aucun appel sortant), sur une copie de `bruno/` faite **sans** `bruno/.env`, et
vérifie 12 scénarios : Connect refusé sans compte orphelin, run racine sans opt-in ni
`--exclude-tags` sans aucun appel INPI, coupe-circuit PI, nettoyage après un refresh ou un défi 2FA
refusé, révocation du refresh token au logout (`09-Flows/07` doit échouer sans elle), « Send » isolé
de l'app simulé (`standalone-shim.js`), version sans `req.getTags()`, filet par URL. À relancer
après toute modification de `collection.bru` ou des tags.

> **PI : identifiants distincts et risque de verrouillage.** `INPI Connect` ne valide le couple
> que contre le RNE ; le même couple sert ensuite à la passerelle PI `api-gateway.inpi.fr`, qui a
> son propre mot de passe depuis son redéploiement du 29/06/2026 (cf. `docs/03` §1.2, F-006). Tant
> qu'il n'est pas réinitialisé, toute requête PI d'un compte connecté répond
> `400 inpi.invalid_credentials` et refait un login refusé sur le compte réel (la session PI n'est
> mise en cache qu'après succès). D'où l'opt-in obligatoire.

> **Accès API requis.** Un compte portail inpi.fr standard n'est **pas** habilité à l'API :
> `Connect` renvoie **403 `inpi.api_access_not_allowed`**. Activer l'accès via data.inpi.fr →
> « Mes accès API / SFTP » et utiliser les identifiants techniques fournis.

## Organisation des dossiers

Chaque dossier commence par `01 Compte jetable` (ou un parcours d'inscription explicite) et finit
par `99 Nettoyage - compte jetable` (ou une suppression de compte équivalente).

| Dossier | Feature | Contenu | Mode |
|---|---|---|---|
| `01-Auth` | F-001 | Register (email unique, 200 exigé) → Dev fetch verification token → Verify Email → Login → Refresh → Logout → nettoyage | défaut |
| `02-2FA` | F-002 | Setup → Enable → Login (défi 2FA) → Verify Challenge → Disable ; un code TOTP inédit par étape (`atlas.freshTotp`), d'où une attente du pas suivant (≤ 30 s) avant Disable | défaut |
| `03-INPI` | F-003 | Status non connecté → Connect → Status connecté → Disconnect (idempotent) → Status | défaut + `inpi-rne` |
| `04-Companies` | F-004 / F-005 | Connect → Search → Detail → Disconnect | `inpi-rne` |
| `05-Trademarks` | F-006 / F-007 | Connect → Search → Detail → Image → Disconnect | `inpi-pi` |
| `06-Search History` | F-008 | List (vide pour un compte neuf) | défaut |
| `07-Account` | F-012 (RGPD) | Export (bon compte, aucune donnée sensible) → Delete (sert de nettoyage) | défaut |
| `08-Scenarios` | sécurité / validation | mot de passe faible, email invalide, login non vérifié (403), mauvais mot de passe (401), JWT absent / trafiqué (401), SIREN invalide (400), INPI non connecté (`connected:false`, 409), compte non vérifié supprimé en fin ; sous-dossier `Lockout` (5 échecs → 423, compte supprimé avec le jeton obtenu avant le verrou) | défaut (+ `13` en `inpi-pi`) |
| `09-Flows` | E2E inscription → RGPD | register → vérif → login → export → logout → refresh refusé (le refresh token révoqué est rejoué explicitement) → suppression → login refusé → jeton du compte supprimé refusé en écriture et en lecture | défaut |
| `10-2FA-Flow` | E2E 2FA | register → vérif → login → setup → enable → défi → verify → disable → suppression ; codes TOTP inédits comme `02-2FA` (attente ≤ 30 s avant disable) | défaut |
| `11-Favorites` | F-017 | Add (204) → List → Remove (204) → List vide | défaut |
| `12-Devices` | F-020 | Register (jeton push unique) → List (sans `token`) → Unregister | défaut |
| `13-Veille` | F-041 / F-043 / F-044 | Recent items → Add source (201) → Subscriptions → Timeline (items `RssItem` de la source abonnée) → Unsubscribe → Timeline vide → Set item state inconnu (404) → Set item state | défaut |
| `14-Veille-Packs` | F-042 | Catalog (`cabinet-pi`) → Mine vide → Apply (200) → Mine (`appliedVersion` / `currentVersion`) → Sync (200) | défaut |
| `15-Downloads` | F-014 | Validations (400) → Request bulk (202) → Get status (jamais Ready sans INPI) → not found (404) → Download archive (409 `downloads.not_ready`) | défaut |
| `16-Company-Attachments` | F-013 | Connect → List → Download (PDF) → Download not found (404) → cas confidentiel (403, si `confidentialSiren`) → Disconnect | `inpi-rne` |
| `17-Patents` | F-015 / F-016 | Search sans critère (400) → Connect → Search → Detail → Detail not found (404) → Disconnect | `inpi-pi` |
| `18-IP-Favorites` | F-018 | Marques et brevets : Add (204) → List → Remove (204), + Add invalide (400) ×2 | défaut |
| `19-Favorites-Export` | F-021 | CSV vide (en-tête seule) → favori entreprise / marque / brevet + CSV correspondant (une ligne) | défaut |
| `20-Company-Report` | F-022 | Connect → Report PDF → Report not found (404) → Disconnect | `inpi-rne` |
| `21-Feed-Rules` | F-046 | Create (201) → List → Update → Delete → Create vide (400) | défaut |
| `22-Veille-Marketplace` | F-049 | **Deux comptes** (auteur, communauté) : source + pack brouillon (201) → code déjà pris (409) → mine/authored → catalogue F-042 sans le brouillon → like du brouillon refusé (404) → Publish → community → Like ×2 (`likesCount` 1) → Unlike → Report (202) → Unpublish par un non-auteur (403) → Unpublish → like refusé (404) | défaut |
| `23-Accessibility` | Lot 5c | Valeurs par défaut exactes → Update → Round-trip | défaut |
| `24-Rules-Flow` | E2E F-046 | Create → List contient → Patch → Delete → List exclut | défaut |
| `90-INPI-E2E-CI` | Lot 10 — INPI réel | Register → Verify → Login → Connect → Status → fiche / recherche entreprise → (PI 09-11) → actes → Disconnect → suppression | `--env CI` uniquement |

### Cas non couverts

Le cas 403 de `16-Company-Attachments` (07) n'est pas couvert tant que `confidentialSiren` est vide :
la requête est alors sautée avec un message « NON TESTÉ » explicite (RENAULT, le SIREN par défaut,
n'a aucun document confidentiel).

## Variables (`environments/Local.bru`)

| Variable | Rôle |
|---|---|
| `baseUrl` | URL de l'API (`http://localhost:5023`) |
| `password` | Mot de passe de tous les comptes jetables |
| `accessToken` | Jeton du compte jetable du dossier en cours (runtime ; vide dans l'environnement pour ne jamais envoyer de littéral) |
| `cleanupToken` | Dernier jeton valide du compte principal du dossier (runtime, post-script de collection) : sert au nettoyage si une étape ratée a vidé `accessToken` |
| `communityAccessToken` / `freshAccessToken` / `lockAccessToken` | Jetons secondaires : compte communauté (22), compte non vérifié et compte verrouillé (08) |
| `email` / `accountEmail` | Emails jetables (runtime) : `01-Auth` / les autres dossiers |
| `userId` / `verificationToken` | Capturés par `01-Auth/02 Dev fetch verification token` |
| `challengeToken` / `totpCode` | Parcours 2FA (runtime, calculés) |
| `totpSecret` / `tfaSecret` | Secret TOTP du compte jetable de `02-2FA` / `10-2FA-Flow` (runtime, capturé au setup) |
| `totpLastStep` / `tfaLastStep` | Dernier pas TOTP présenté par `02-2FA` / `10-2FA-Flow` (runtime, `atlas.freshTotp`) : l'API refuse tout code d'un pas égal ou antérieur, le pas suivant part de là |
| `flowRefreshCookie` | Refresh token de `09-Flows`, capturé dans le cookie jar par `06 Logout` et rejoué par `07` (runtime) |
| `siren` / `companyName` | SIREN et nom de test (défaut RENAULT, 552032534) |
| `siren404` | SIREN valide (Luhn) et jamais attribué (défaut `000000000`, le RNE répond 404) pour `20/04`. Ne pas prendre un SIREN Luhn-valide « au hasard » : il peut appartenir à une personne réelle (entrepreneur individuel, parfois non diffusible) |
| `confidentialSiren` | SIREN d'une société ayant déclaré ses comptes confidentiels, pour le cas 403 de `16` (vide par défaut → cas non testé) |
| `depositNumber` / `publicationNumber` | Marque (4074462) et brevet (EP2937234A1) de test, lus tels quels depuis l'environnement (jamais recapturés : aucun état ne passe d'un dossier à l'autre) |
| `patentDetailNumber` / `trademarkDetailNumber` | Numéros propres aux détails PI : premier résultat de `17/04 Search` (pour `17/05`) et de `90/09 Trademark Search` (pour `90/10`, `CI.bru`), sinon la valeur de test ci-dessus |
| `patentTitle` / `patentInventor` / `patentApplicant` | Critères de `17/04 Search` (déposant `renault` par défaut) |
| `inpiUsername` / `inpiPassword` | **Identifiants techniques API INPI**, lus dans `bruno/.env` |
| `feedSourceUrl` | Flux RSS de test (.NET Blog, source seedée : aucun appel réseau à l'ajout) |
| `packCode` | Pack système pour Apply / Sync (`cabinet-pi`, cf. `src/Atlas.Api/Veille/VeilleCatalog.cs`) |
| `packSubscriptionId` / `userPackCode` | Abonnement source et code (unique, préfixe `u-` obligatoire) du pack utilisateur de `22` (runtime, généré par `05 Create user pack`) |
| `deviceToken` / `devicePlatform` / `deviceId` | `12-Devices` (jeton push régénéré à chaque run, `deviceId` capturé) |
| `feedItemId` / `subscriptionId` / `feedSourceId` / `ruleId` / `bulkJobId` / `manySirens` / `attachmentId` / `confidentialAttachmentId` | Capturés en cours de dossier (runtime) |

Une variable capturée n'est posée que sur succès et vidée sinon.

### Secrets : `bruno/.env` (jamais commité)

Les identifiants INPI ne vivent **pas** dans un fichier versionné. Copier `bruno/.env.example` en
`bruno/.env` (gitignoré) et y renseigner :

```dotenv
INPI_USERNAME=...
INPI_PASSWORD='...'   # quotes simples si caractères spéciaux ($ % !)
```

`environments/Local.bru` et `CI.bru` les référencent via `{{process.env.INPI_USERNAME}}` /
`{{process.env.INPI_PASSWORD}}` ; Bruno (app et CLI) charge automatiquement le `.env`. Sans lui,
**ou sans l'opt-in `ATLAS_BRUNO_ALLOW_RNE=1`** (à exporter pour le run, pas à écrire dans le `.env`),
les requêtes `inpi-rne` se sautent : la seule présence du `.env` n'appelle jamais l'INPI.

## Utilisation dans l'app Bruno

1. Ouvrir le dossier `bruno/` dans Bruno (*Open Collection*), environnement **Local**.
2. Lancer un dossier entier avec le *Runner* : il crée son compte, joue ses requêtes et le supprime.
   Pour jouer une requête isolée, jouer d'abord `01 Compte jetable` du même dossier. Dans les
   dossiers 2FA, chaque « Send » d'`enable`, `verify` ou `disable` présente un code neuf (pas
   courant au premier code après le setup, puis le pas qui suit le dernier présenté) : il peut
   attendre jusqu'à 30 s le changement de pas, et un code recopié d'une étape précédente est
   refusé (401 `users.invalid_two_factor_code`).
3. Les tags `inpi-pi` / `inpi-rne` se filtrent aussi dans le Runner ; les gardes du script de
   collection s'y appliquent (requête sautée).
4. **« Send » d'une requête isolée** : l'app ignore `bru.runner.skipRequest()` hors du Runner. Les
   gardes lèvent donc une erreur de pré-script, seule façon d'annuler l'envoi : une requête
   gardée affiche `[garde …] … → envoi bloqué (mode standalone …)` au lieu de partir.
5. Les opt-in se lisent dans l'environnement du processus de l'app : la lancer avec la variable
   (Flatpak, app fermée au préalable :
   `flatpak run --env=ATLAS_BRUNO_ALLOW_RNE=1 com.usebruno.Bruno`) plutôt que de l'écrire dans
   `bruno/.env`.
6. Les variables runtime survivent d'un run à l'autre dans l'app : après un coupe-circuit, effacer
   `inpiRneBlocked` / `inpiPiBlocked` (variables runtime) avant de réessayer.

Validé avec le CLI 4.4.0. Le comportement « Send » isolé de l'app (Flatpak v4.3.0 sur le poste de
dev) a été vérifié dans ses sources (`src/ipc/network/index.js` : mode `standalone`, `skipRequest`
ignoré, envoi annulé sur erreur de pré-script) et simulé avec le CLI ; l'app elle-même n'a pas été
rejouée.

## `90-INPI-E2E-CI` — workflow GitHub Actions

Orchestré par `.github/workflows/bruno-inpi-e2e.yml` (bouton « Run workflow » ou nightly `0 2 * * *`
UTC) contre l'INPI **réel**, avec l'environnement `environments/CI.bru` (email
`e2e-{{process.env.GITHUB_RUN_ID}}@atlas-ci.test`) et un `bruno/.env` écrit à la volée depuis les
secrets du dépôt :

| Secret | Contenu |
|---|---|
| `INPI_USERNAME` | Identifiant API INPI (data.inpi.fr > « Mes accès API ») |
| `INPI_PASSWORD` | Mot de passe associé (entouré de quotes simples si caractères spéciaux) |

Le workflow exporte l'opt-in `ATLAS_BRUNO_ALLOW_RNE=1` : sans lui, les étapes RNE (05-08, 12-13)
seraient sautées par la garde. Les étapes PI (09-11) sont exclues par défaut
(`--exclude-tags inpi-pi`) ; « Run workflow » avec `include_pi` coché les rejoue en exportant
`ATLAS_BRUNO_ALLOW_PI=1`. Ne le faire qu'après réinitialisation du mot de passe de la passerelle PI.

## Nettoyage

Les comptes jetables sont supprimés en fin de dossier (cascade RGPD), y compris quand une étape
intermédiaire échoue (`cleanupToken`) ou qu'une garde coupe le reste du dossier. Un run
**interrompu** (Ctrl+C, API arrêtée) peut en laisser (et, en mode `inpi-rne`, des credentials INPI
chiffrés rattachés à un compte orphelin) :

```bash
# Comptes résiduels des runs Bruno (podman ; ou docker exec)
podman exec atlas-postgres psql -U atlas -d atlas -c \
  "select email, status, created_at from users where email like '%@atlas.test' or email like '%@atlas-ci.test' order by created_at"
```

Les supprimer via l'API (login puis `DELETE /account`, ou `GET /dev/verification-token` d'abord
pour un compte non vérifié) ou repartir d'une base vierge (`docker compose down -v`, cf. `docs/13`).
Un compte `lock-*` reste verrouillé 15 min. Un orphelin à 2FA actif (`2fa-*`, `tfa-*` d'un run
interrompu) ne se supprime pas ainsi : son secret TOTP n'existait que dans les variables runtime du
run. Il faut le supprimer directement en base de dev (`delete from users where email = '…'`, la
cascade fait le reste) ou repartir d'une base vierge.

## Notes par domaine

- `13-Veille/03 Add source` valide l'URL (parsing + anti-SSRF) ; le polling des items se fait en
  background via le job Hangfire `feed-polling` (`*/30 * * * *`). Forcer un polling : `POST /dev/feed/poll`.
  Sans aucun item en base, `13-Veille/05 Timeline` et `09 Set item state` sont sautées avec un
  message « NON TESTÉE » explicite.
- `13-Veille/05 Timeline` renvoie un DTO union discriminé (`kind = "RssItem" | "FavoriteEvent"`) ;
  jouée pendant l'abonnement, elle exige des `RssItem` de la source abonnée (`feedSourceUrl` doit
  avoir été pollée). Les `FavoriteEvent` n'apparaissent qu'après un `favorite-refresh`
  (`0 3 * * *`) ou un `bodacc-polling` (`0 4 * * *`) qui détecte un changement ; le compte jetable,
  sans favori, n'en a jamais.
- `12-Devices/02 Register` n'envoie **pas** de push en dev (`LoggingNotificationDispatcher`) ; un token déjà enregistré par un autre compte lui est réattribué (200, auparavant 500).
- `15-Downloads/05 Request bulk (accepted)` : le compte jetable n'étant jamais connecté à l'INPI, le
  job Hangfire passe en `Failed` (« Aucun compte INPI connecté. ») sans aucun appel INPI. Le chemin
  `Ready` → archive ZIP n'est pas couvert (plus de 200 appels RNE pour RENAULT).
- `14-Veille-Packs` et `22-Veille-Marketplace` supposent les packs et sources seedés au démarrage
  (`BackgroundJobs:Enabled=true`, défaut local ; désactivé dans le nightly).
