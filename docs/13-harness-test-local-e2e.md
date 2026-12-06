# 13 — Harness de test local de bout en bout

> Comment lancer Atlas en local et exécuter la suite de tests d'API de bout en bout
> (PostgreSQL, API, collection Bruno, configuration INPI). Document opérationnel, à
> garder synchronisé avec `docker-compose.yml`, `bruno/` (et son `README.md`) et `src/Atlas.Api`.

---

## But

Permettre à un contributeur (humain ou Claude Code) de :

1. démarrer une base PostgreSQL de dev (Docker **ou** Podman),
2. appliquer les migrations,
3. lancer l'API,
4. exécuter la collection Bruno versionnée pour valider l'API de bout en bout, sans aucune étape
   manuelle, sans INPI réel par défaut, et de façon rejouable à volonté.

Chaque dossier Bruno crée ses propres comptes jetables (vérifiés via un endpoint de dev) et les
supprime en fin de dossier : la suite est autonome, idempotente, et passe deux fois de suite sur
la même base. Détail de la collection : [`bruno/README.md`](../bruno/README.md).

---

## Prérequis

| Outil | Usage |
|---|---|
| .NET 10 SDK | build / `dotnet run` / `dotnet ef` / `dotnet test` |
| Docker (Desktop, ou Engine + compose) **ou** Podman (rootless) + `podman-compose` | conteneur PostgreSQL de dev (`docker-compose.yml` inchangé) et tests d'intégration Testcontainers |
| `dotnet-ef` | migrations (`dotnet tool install --global dotnet-ef` si absent) |
| Node.js + `npx` | exécuter `@usebruno/cli` (épinglé en 4.4.0, comme le nightly) |

---

## Étape 1 — PostgreSQL de dev (Docker ou Podman)

```bash
docker compose up -d        # à la racine du repo
podman compose up -d        # équivalent sans Docker (provider podman-compose)
```

- Conteneur `atlas-postgres` (`postgres:17-alpine`), identifiants `atlas` / `atlas`, base `atlas`,
  volume `atlas-pgdata` (`atlas_atlas-pgdata` une fois préfixé par le projet compose).
- **Le port hôte est `5433`, pas `5432`.** Une instance PostgreSQL native est souvent déjà
  présente sur `5432` ; le mappage `5433:5432` évite le conflit. La chaîne de connexion de dev
  (`appsettings.json`) et la factory design-time `AtlasDbContextFactory` (codée en dur) pointent
  sur `5433`.
- **Conflit possible sur `5433`** : un autre conteneur de dev peut déjà publier ce port. Lister
  (`docker ps -a` / `podman ps -a`) et arrêter le conteneur concurrent avant `compose up`.
- Attendre que le healthcheck soit `healthy` avant les migrations :
  `docker inspect --format "{{.State.Health.Status}}" atlas-postgres`
  (Podman : `podman inspect --format '{{.State.Health.Status}}' atlas-postgres`).

---

## Étape 2 — Migrations EF Core

```bash
dotnet ef database update --project src/Atlas.Infrastructure.Persistence
```

- Avec ou sans `--startup-project src/Atlas.Api` (forme de `CLAUDE.md`, du `README.md` racine et du
  workflow nightly), le résultat est **identique** : EF utilise dans les deux cas la factory
  design-time `AtlasDbContextFactory`, dont la chaîne est **codée en dur** (`localhost:5433`) ;
  `ConnectionStrings__Atlas` est ignorée par `dotnet ef`. Sans `--startup-project`, `Atlas.Api`
  n'est simplement pas compilé.
- Aucune migration EF ne crée le schéma Hangfire : `AddVeille` ne crée que `feed_source` et
  `feed_item`. Le schéma `hangfire` est créé par Hangfire.PostgreSql **au démarrage de l'API** quand
  `BackgroundJobs:Enabled` vaut `true` (défaut). Appliquer quand même les migrations avant de lancer
  l'API : `FeedSourceSeeder` et `VeillePackSeeder` écrivent dans les tables EF au démarrage.

---

## Étape 3 — Lancer l'API

```bash
dotnet run --project src/Atlas.Api --launch-profile http
```

- Écoute sur `http://localhost:5023` (profil `http`). Le profil `https` ajoute `https://localhost:7201`
  (requis seulement pour le client Uno : le cookie `atlas_refresh` est `Secure`, mais le CLI Bruno le
  transmet aussi sur `http://localhost`).
- En `Development` : clés JWT / crypto auto-générées, cache en mémoire (pas de Redis requis), envoi
  d'email simulé (`CapturingEmailSender` : lien dans les logs, token restitué par
  `GET /dev/verification-token`), endpoints `/dev/*` mappés, rate limiting relâché.
- **Il n'existe pas d'endpoint `/health`**, mais `GET /` répond `200 {"name":"Atlas API","status":"ok"}` :
  c'est la sonde du workflow nightly (`curl -fs http://localhost:5023/`). En `Development`,
  `GET /openapi/v1.json` répond aussi.

---

## Étape 4 — Tester avec Bruno

La suite d'API est versionnée dans `bruno/` (fichiers `.bru`), en dossiers numérotés `01-Auth` →
`24-Rules-Flow` plus `90-INPI-E2E-CI`. **Commande sûre par défaut** (toute la collection, sans
appel à l'INPI réel ni à la PI) :

```bash
cd bruno                    # racine de la collection (obligatoire)
npx --yes @usebruno/cli@4.4.0 run -r --env Local --exclude-tags inpi-pi,inpi-rne
```

- Environ 170 requêtes en ~40 s, plus jusqu'à 30 s d'attente dans chacun des dossiers `02-2FA` et
  `10-2FA-Flow` (codes TOTP à usage unique, cf. ci-dessous). Résultat attendu : tout vert ; les
  requêtes de `90-INPI-E2E-CI` non taguées apparaissent « skipped » (dossier réservé à `--env CI`).
- Un dossier seul, ou une combinaison, passe de la même façon (`run 11-Favorites --env Local`,
  `run 22-Veille-Marketplace 08-Scenarios -r --env Local`) : chaque dossier crée et supprime ses
  propres comptes jetables, rien ne dépend d'un autre dossier ni d'un run précédent.
- **`-r`** descend dans les sous-dossiers (`08-Scenarios/Lockout`). `run` sans chemin joue toute la
  collection récursivement, même sans `-r`.
- **Garder `--exclude-tags inpi-pi,inpi-rne`** : c'est le premier verrou. Le second est l'opt-in
  exigé par les gardes du script de collection (cf. « Politique INPI ») : tant que
  `ATLAS_BRUNO_ALLOW_RNE=1` / `ATLAS_BRUNO_ALLOW_PI=1` ne sont pas exportés, même un run sans
  `--exclude-tags`, dans un checkout qui a un `bruno/.env` renseigné, n'envoie aucun
  `POST /inpi/connection` ni aucune requête PI.
- Lancer depuis `bruno/`, sinon : `You can run only at the root of a collection`.
- Les gardes INPI et le nettoyage des comptes jetables ont leurs propres tests de non-régression,
  sans API ni INPI : `tools/bruno-guards/check.sh` (faux serveur local, cf. `bruno/README.md`).
- Le bac à sable de script Bruno (mode sûr par défaut) **n'a pas** `require('crypto')` mais **a
  `crypto-js`** : les codes TOTP sont calculés par l'aide partagée `atlas.totp` (`bruno/collection.bru`).
- **Un code TOTP ne sert qu'une fois** : l'API refuse tout code d'un pas de 30 s égal ou antérieur au
  dernier accepté pour le compte (anti-rejeu, `docs/17` §11.1), en 401 `users.invalid_two_factor_code`.
  Les parcours 2FA présentent donc à chaque étape (`enable`, `verify`, `disable`) un code inédit
  (`atlas.freshTotp`) : pas courant, puis pas suivant (toléré par la fenêtre de ±1 pas), puis attente
  du changement de pas (≤ 30 s) avant la désactivation.

### Run avec l'INPI RNE réel

Avec les identifiants techniques dans `bruno/.env` (cf. « Configuration INPI ») **et** l'opt-in
explicite `ATLAS_BRUNO_ALLOW_RNE=1`, exporté pour ce seul run (pas écrit dans le `.env`) :

```bash
ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run -r --env Local --exclude-tags inpi-pi
```

Ajoute les requêtes taguées `inpi-rne` (`03-INPI` Connect / Status connecté, `04-Companies`,
`16-Company-Attachments`, `20-Company-Report`). Chaque dossier ouvre sa propre session INPI sur son
compte jetable, puis `INPI Disconnect` et suppression du compte. Coût : ~4 logins SSO RNE et une
dizaine d'appels RNE par run, aucun appel PI. Si un `INPI Connect` est refusé, les requêtes
`inpi-rne` suivantes du run sont sautées (coupe-circuit : un seul login refusé par run) ; le
nettoyage local (`INPI Disconnect`, suppression du compte) est toujours joué.

### Équivalent local du nightly

```bash
ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run 90-INPI-E2E-CI --env CI --exclude-tags inpi-pi
```

Même commande que `.github/workflows/bruno-inpi-e2e.yml` (qui exporte aussi
`ATLAS_BRUNO_ALLOW_RNE=1`). Sans l'opt-in ou sans `bruno/.env`, seules les étapes 01-04, 13
(`INPI Disconnect`, nettoyage local) et 14 sont jouées ; avec les deux, l'enchaînement RNE réel. En
local, l'email est généré (`e2e-local-<horodatage>@atlas-ci.test`) si `GITHUB_RUN_ID` est absent.
Différences avec le nightly : build Release, `BackgroundJobs__Enabled=false`, PostgreSQL 16.

---

## Configuration INPI (compte réel)

L'intégration INPI utilise un **compte réel**. Points à connaître :

- Les identifiants techniques vont dans `bruno/.env` (gitignoré, modèle `bruno/.env.example`),
  **jamais** dans `bruno/environments/*.bru` (versionnés), qui les référencent via
  `{{process.env.INPI_USERNAME}}` / `{{process.env.INPI_PASSWORD}}`.
- Tant qu'aucun credential valide n'est configuré (`POST /inpi/connection`) pour le compte appelant,
  les endpoints `companies` (fiche, recherche, actes, rapport PDF), `trademarks` et `patents`
  renvoient **`409 inpi.not_connected`** — comportement **normal**, sans aucun appel INPI.
- Un compte **portail** `inpi.fr` standard **n'est pas** habilité à l'API : `sso/login` renvoie
  `403 connection_type_not_allowed`, que l'API mappe en `403 inpi.api_access_not_allowed`.
- Il faut demander l'accès API **« Entreprises / RNE »** sur `data.inpi.fr`
  (rubrique « Mes accès API / SFTP »), qui fournit des **identifiants techniques** (potentiellement
  différents du login portail).

### Politique INPI de la collection et risque de verrouillage

- **PI (marques, brevets) : autre mot de passe depuis le 29/06/2026.** Atlas ne stocke qu'**un**
  couple d'identifiants par utilisateur. `POST /inpi/connection` ne le valide que contre le RNE
  (`sso/login`), puis le réutilise pour la passerelle PI `api-gateway.inpi.fr`, qui a désormais son
  propre magasin d'identifiants (cf. `docs/03` §1.2, F-006). Avec le mot de passe RNE, toute requête
  marques / brevets d'un compte connecté répond **`400 inpi.invalid_credentials`**.
- ⚠️ **Risque de verrouillage du compte réel.** La session PI n'est mise en cache qu'après un login
  réussi : **chaque** appel PI refait une tentative de login refusée. D'où, dans la collection :
  - tag `inpi-pi` sur toute requête vers un endpoint PI d'Atlas (`05-Trademarks`, `17-Patents`,
    `08-Scenarios/13`, `90-INPI-E2E-CI` 09-11) ; la garde de `bruno/collection.bru` les **saute**
    tant que `ATLAS_BRUNO_ALLOW_PI=1` n'est pas exporté, quels que soient l'environnement et les
    `--exclude-tags`. Coupe-circuit : après une première réponse `inpi.invalid_credentials` d'un
    endpoint PI, les requêtes PI suivantes du run sont sautées ;
  - tag `inpi-rne` sur toute requête exigeant une vraie session RNE ; sautée sans l'opt-in
    `ATLAS_BRUNO_ALLOW_RNE=1` **ou** sans `INPI_USERNAME` / `INPI_PASSWORD` (`bruno/.env` ou
    environnement ; jamais de placeholder envoyé à l'INPI), et après un `INPI Connect` refusé. La
    seule présence de `bruno/.env` n'appelle donc jamais l'INPI ;
  - filet par URL, indépendant des tags : tout `/trademarks` ou `/patents` (hors `/favorites`) est
    traité comme `inpi-pi`, tout `POST /inpi/connection` comme `inpi-rne` ;
  - le nettoyage local (`DELETE /account`, `DELETE /inpi/connection`) échappe aux gardes : un dossier
    coupé par une garde ou un coupe-circuit supprime quand même son compte jetable ;
  - dans le Runner de l'app et le CLI, une requête gardée est sautée ; pour un « Send » isolé dans
    l'app, qui ignore `skipRequest`, la garde lève une erreur qui annule l'envoi ;
  - `90-INPI-E2E-CI` entièrement sauté hors `--env CI` : un run récursif sous `--env Local` ne peut
    plus enchaîner un vrai `POST /inpi/connection` avec le jeton d'un autre dossier ;
  - aucun jeton ni cookie de refresh n'est transmis d'un dossier à l'autre (jeton vidé et cookie
    `atlas_refresh` retiré en début de dossier, jeton capturé seulement sur succès, vidé sinon).
- Le nightly exporte `ATLAS_BRUNO_ALLOW_RNE=1` et exclut la PI (`--exclude-tags inpi-pi`) ;
  « Run workflow » avec `include_pi` la rejoue (et exporte `ATLAS_BRUNO_ALLOW_PI=1`). Ne le faire,
  comme un run local
  `ATLAS_BRUNO_ALLOW_PI=1 ATLAS_BRUNO_ALLOW_RNE=1 npx --yes @usebruno/cli@4.4.0 run -r --env Local`,
  **qu'après réinitialisation du mot de passe de la passerelle PI**.

---

## Tests d'intégration .NET (Testcontainers)

Les projets `*.IntegrationTests` démarrent leurs propres conteneurs PostgreSQL éphémères
(Testcontainers) : ils ne touchent pas à la base de dev. Sous Docker, `dotnet test` suffit. Sous
Podman rootless, exposer le socket compatible Docker :

```bash
systemctl --user enable --now podman.socket
DOCKER_HOST=unix:///run/user/$(id -u)/podman/podman.sock TESTCONTAINERS_RYUK_DISABLED=true \
  dotnet test tests/Atlas.Infrastructure.Persistence.IntegrationTests
```

Sans `DOCKER_HOST`, les tests échouent immédiatement (pas de `/var/run/docker.sock`).
`TESTCONTAINERS_RYUK_DISABLED=true` n'est utile que si le conteneur de nettoyage Ryuk ne démarre pas.

---

## Endpoints de développement

Mappés **uniquement** si l'environnement est `Development` (cf. `Program.cs`), ils n'existent jamais
en production et servent à automatiser Bruno (`src/Atlas.Api/Endpoints/DevEndpoints.cs`) :

| Endpoint | Rôle |
|---|---|
| `GET /dev/verification-token?email=` | Restitue `{ userId, token }` de vérification email (capturé en RAM par `DevVerificationTokenStore`, perdu au redémarrage de l'API), pour enchaîner `register → verify` sans accès aux logs. Utilisé par toute la collection. |
| `GET /dev/password-reset-token?email=` | Restitue `{ userId, token }` de réinitialisation de mot de passe (même capture RAM), pour automatiser `forgot-password → reset-password`. Aucune requête Bruno ne l'utilise encore. |
| `POST /dev/feed/poll` | Déclenche immédiatement le polling des sources de veille au lieu d'attendre le job Hangfire. |

---

## Veille (F-041) et Hangfire

- Le polling des sources de veille tourne via **Hangfire** (storage PostgreSQL), planifié toutes les
  ~30 min. Sources système et packs de veille seedés au démarrage (`FeedSourceSeeder`,
  `VeillePackSeeder`).
- Désactivable via la configuration `BackgroundJobs:Enabled=false` (les tests d'intégration et le
  workflow nightly le désactivent). Dans ce cas, rien de ceci n'est mis en place : ni schéma
  `hangfire`, ni seeders (donc pas de packs système pour `14-Veille-Packs` / `22-Veille-Marketplace`,
  et l'ajout d'une source de veille déclenche un vrai fetch), ni dashboard `/hangfire`.
  `POST /downloads/bulk` laisse alors le job en `Pending` (`LoggingBulkDownloadEnqueuer`).
- Endpoints associés : `GET /feed/items` (auth), `POST /dev/feed/poll` (dev), dashboard Hangfire
  sur `/hangfire` (dev).

---

## Pièges courants

| Symptôme | Cause / solution |
|---|---|
| `429 Too Many Requests` dès le premier `Register`, puis `401` partout | La politique `auth-strict` est à 10 req/60 s par IP en prod. Elle est **relâchée en `Development`** via `appsettings.Development.json` (`AuthStrict` 1000/60, `Global` 10000/60) ; vérifier que l'API tourne bien en `Development`. |
| `Token de vérification introuvable … l'API tourne-t-elle en Development ?` (pré-script `01 Compte jetable`) | `GET /dev/verification-token` répond 404 : API hors `Development`, ou redémarrée entre l'inscription et la vérification (store en RAM). |
| `You can run only at the root of a collection` | Lancer le CLI Bruno depuis `bruno/`, pas depuis la racine du repo. |
| Sous-dossiers Bruno ignorés | Ajouter `-r` à la commande `run`. |
| Requêtes « skipped » avec `[garde inpi-rne]` / `[garde inpi-pi]` | Voulu : `ATLAS_BRUNO_ALLOW_RNE` / `ATLAS_BRUNO_ALLOW_PI` non exporté, identifiants INPI absents, ou coupe-circuit (`INPI Connect` refusé, ou refus PI, plus tôt dans le run). |
| App Bruno : `[garde …] … → envoi bloqué (mode standalone …)` sur un « Send » isolé | Voulu : même garde, mais l'app ignore `skipRequest` hors du Runner ; seule une erreur de pré-script annule l'envoi. Jouer le dossier dans le Runner, ou lancer l'app avec l'opt-in voulu. |
| `14-Veille-Packs/02 Catalog` : pack système absent | L'API ne seede les packs qu'avec `BackgroundJobs:Enabled=true`. |
| `404` sur `/health` | Cet endpoint n'existe pas ; sonder `GET /` (200). |
| Migrations qui ne trouvent pas la base | Vérifier que le conteneur est `healthy` et que le port est bien `5433`. |
| `compose up` : port `5433` déjà utilisé | Un autre conteneur de dev publie `5433` : l'arrêter (`podman ps -a` puis `podman stop <nom>`, ou `docker …`). |
| Conflit de port `5432` | Un PostgreSQL natif occupe `5432` ; le conteneur de dev est volontairement sur `5433`. |

---

## Arrêt et nettoyage

```bash
# Arrêter l'API : Ctrl+C dans le terminal de `dotnet run`
docker compose down        # (ou podman compose down) arrête et supprime le conteneur + le réseau
docker compose down -v     # supprime aussi le volume : reset complet de la base
```

- Les comptes créés par la collection Bruno sont supprimés en fin de dossier. Un run interrompu
  peut en laisser (emails `@atlas.test` / `@atlas-ci.test`) : requête de repérage et suppression
  dans `bruno/README.md`, « Nettoyage ».
- Le PostgreSQL natif éventuel sur `5432` n'est pas concerné par `compose down`.
