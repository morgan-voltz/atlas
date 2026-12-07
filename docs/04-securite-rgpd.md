# Sécurité & Conformité RGPD

> Document de référence sur les exigences de sécurité technique et organisationnelle pour la mise en conformité du projet avec le RGPD et les bonnes pratiques de cybersécurité.
> **Disclaimer** : ce document est rédigé par un dev pour un dev. Il pose 90% du chemin technique et conceptuel. Avant la mise en production avec de vrais utilisateurs payants, **une revue par un avocat data privacy est fortement recommandée** (compter 500–1500€ pour une analyse complète + rédaction des CGU/politique de confidentialité).

**Version** : 1.2
**Date de dernière mise à jour** : 7 décembre 2026 (licence RNE de l'INPI §1.3 et §2.2, journaux §5.7, politique de
diffusion §12.5, avis juridique requis §12.6 — ADR-030 ; précédemment, 6 décembre 2026 : révocation des sessions à
l'effacement, §5.4.3 et §8.1 ; notifications push : SSRF WNS et journaux HTTP, §5.5 et §5.7)

---

## Sommaire

- [1. Cadre légal applicable](#1-cadre-légal-applicable)
- [2. Qualification juridique](#2-qualification-juridique)
- [3. Les 7 principes RGPD](#3-les-7-principes-rgpd)
- [4. Bases légales du traitement](#4-bases-légales-du-traitement)
- [5. Mesures techniques de sécurité](#5-mesures-techniques-de-sécurité)
- [6. Mesures organisationnelles](#6-mesures-organisationnelles)
- [7. Choix d'hébergement](#7-choix-dhébergement)
- [8. Droits des personnes](#8-droits-des-personnes)
- [9. Gestion des violations de données](#9-gestion-des-violations-de-données)
- [10. Documentation obligatoire](#10-documentation-obligatoire)
- [11. Gestion des sous-traitants](#11-gestion-des-sous-traitants)
- [12. Cas particuliers](#12-cas-particuliers)
- [13. Checklist par sprint](#13-checklist-par-sprint)
- [14. Roadmap conformité](#14-roadmap-conformité)

---

## 1. Cadre légal applicable

Le projet est soumis à plusieurs corpus juridiques :

### 1.1 Niveau européen

- **RGPD (Règlement (UE) 2016/679)** : règlement général sur la protection des données. S'applique dès qu'on traite des données personnelles de résidents de l'UE.
- **Directive ePrivacy (2002/58/CE)** : régit notamment les cookies, le marketing direct, les communications électroniques.
- **NIS2 (Directive (UE) 2022/2555)** : cybersécurité pour certains opérateurs essentiels — probablement pas applicable au MVP, mais à surveiller si le projet grossit.

### 1.2 Niveau français

- **Loi Informatique et Libertés (1978, modifiée 2018)** : transpose et complète le RGPD en France. Donne pouvoirs et missions à la CNIL.
- **Code de commerce (art. L.123-50 et suivants)** : régit la diffusion des données du RNE.
- **Code de la propriété intellectuelle (art. L.411-1)** : missions de l'INPI.
- **Loi pour une République numérique (2016)** : ouverture des données publiques.
- **Loi PACTE (2019)** : création du RNE, transferts depuis le RNCS.
- **Recommandation CNIL cookies (2020)** : règles précises sur les bandeaux de consentement.

### 1.3 Spécifique aux données du RNE

Le RNE est un registre public « à des fins de consultation ou réutilisation » (**C. com. L. 123-52**, version du
03/05/2025) : la **mise à disposition du public** de l'identité et du domicile des personnes physiques est limitée
(al. 2) au nom, nom d'usage, pseudonyme, prénoms, mois et année de naissance et commune de résidence ; le registre en
contient davantage (al. 3), réservé aux autorités et professions de l'**art. R. 123-318**.

**Licence** : les données sont réutilisées sous la **licence RNE de l'INPI** (homologuée, CRPA L. 323-2 et
D. 323-2-2 ; PDF d'août 2024) — **ce n'est pas la Licence Ouverte Etalab**. Elle impose :

- **art. 2.4** : mentionner la source et la date de dernière mise à jour (*dette : la date de mise à jour INPI n'est
  pas encore affichée par la fiche ni le PDF*) ; ne pas suggérer de caution de l'INPI ;
- **art. 2.5** : respecter les restrictions de critères de recherche de l'**art. A. 123-69 C. com.** (pas de recherche
  par capacité, sanctions personnelles ou patrimoniales, interdictions de gérer, poursuites ou sanctions pénales —
  vigilance F-055, F-057 et tout filtre BODACC) ;
- **art. 3** : données personnelles réutilisables dans le respect du livre III du CRPA (CRPA L. 322-2 : loi 78-17
  applicable) ;
- **art. 4.3-4.4** : le réutilisateur est seul responsable de sa réutilisation, qui ne doit pas induire en erreur ;
- **art. 5.1** : sanctions de l'art. L. 326-1 CRPA.

**Statut de diffusion** (Sirene, relayé par le RNE dans `diffusionINSEE`) : « O » diffusible ; « P » diffusion
partielle (art. **R. 123-232-1** C. com., en vigueur au 01/01/2023) ; « N » ancien code, converti en « P » par l'INSEE
(« il est de votre responsabilité de tenir compte du statut de diffusion le plus récent ») ; champ absent = non
communiqué. La doc API RNE de l'INPI (v3.0) précise : « un rediffuseur ne peut donc pas les rediffuser même si elles
sont publiées par le Registre National des Entreprises ». Règles d'Atlas : **§12.5** et **ADR-030**.

**Opposition à la prospection** (art. 21 §2 RGPD, **R. 123-320** C. com.) : champ `diffusionCommerciale` à `false`,
exposé comme `OppositionProspection` ; jamais exploité à des fins de prospection.

**Engagements « particulièrement signalés » par la doc API RNE de l'INPI** (v3.0, §A, rappel de la licence) : le
licencié « s'engage notamment à ne pas utiliser les données à des fins de prospection, notamment commerciale » — sans
distinguer les entités en opposition des autres — et à prendre les mesures appropriées contre l'« indexation par des
tiers » et l'« accès ou téléchargement non autorisé (téléchargement en masse, etc.) ». La licence homologuée de 2024
(art. 3) ne reprend pas la première phrase : sa portée (prospection interdite pour toutes les entités, ou seulement
pour celles en opposition ?) est **soumise à l'avis juridique** (§12.6-i) ; rien dans Atlas ne présume qu'une
prospection soit permise.

**Bénéficiaires effectifs** : régime distinct depuis l'arrêt CJUE Sovim (novembre 2022), accès restreint (§12.4).

Pas de non-diffusion propre au RNE pour les entrepreneurs individuels en général (le décret 2025-840 vise
l'occultation du domicile des dirigeants et associés ; réponse ministérielle JO 26/05/2026 : réflexion en cours).

---

## 2. Qualification juridique

### 2.1 Rôle dans le RGPD

En tant qu'opérateur du SaaS, tu es **responsable de traitement** (RGPD art. 4.7) pour :

| Type de donnée | Statut | Base légale |
|---|---|---|
| Comptes utilisateurs (email, hash mot de passe, profil) | Responsable de traitement | Exécution du contrat (art. 6.1.b) |
| Credentials INPI chiffrés | Responsable de traitement | Exécution du contrat |
| Historique de recherches | Responsable de traitement | Exécution du contrat |
| Favoris, annotations | Responsable de traitement | Exécution du contrat |
| Données INPI mises en cache localement | Responsable de traitement (zone grise) | Intérêt légitime |
| Newsletters / marketing | Responsable de traitement | Consentement explicite (art. 6.1.a) |
| Logs techniques (IPs, sessions) | Responsable de traitement | Intérêt légitime (sécurité) |

### 2.2 Tu N'ES PAS responsable du traitement initial des données INPI

Les données du RNE / des marques sont collectées et publiées par l'INPI dans le cadre de **ses missions de service public**. L'INPI est responsable de traitement de ces données. Tu es un **réutilisateur**, ce qui implique :

- Respecter les conditions de la **licence RNE de l'INPI** (§1.3, pas la licence Etalab) et les CGU INPI.
- Documenter ta réutilisation dans ton registre des traitements.
- Ne pas dénaturer ou détourner les données.

---

## 3. Les 7 principes RGPD

L'article 5 du RGPD impose 7 principes que tu dois respecter **et pouvoir prouver** que tu respectes (principe d'accountability).

### 3.1 Licéité, loyauté, transparence

- **Licéité** : tout traitement doit avoir une base légale (cf. §4).
- **Loyauté** : ne pas traiter en cachette ou par tromperie.
- **Transparence** : informer les personnes (politique de confidentialité claire, lisible).

### 3.2 Limitation des finalités

Les données collectées pour une finalité X ne peuvent pas être utilisées pour une finalité Y incompatible. Exemple : tu ne peux pas utiliser l'email d'inscription pour de la prospection commerciale sans nouveau consentement.

### 3.3 Minimisation

Ne collecter que ce qui est strictement **nécessaire**. Tu n'as pas besoin de la date de naissance ou de la civilité pour qu'un user utilise un outil de recherche d'entreprise.

### 3.4 Exactitude

Les données doivent être exactes et à jour. Mécanisme de correction obligatoire (cf. droits des personnes).

### 3.5 Limitation de la conservation

Définir une **durée de conservation maximale** pour chaque type de donnée :

| Type de donnée | Durée recommandée |
|---|---|
| Compte utilisateur actif | Durée d'inscription |
| Compte inactif (>2 ans sans connexion) | Suppression ou anonymisation automatique |
| Logs techniques | 90 jours à 1 an max |
| Historique de recherches | Configurable user, défaut 12 mois |
| Données de facturation | 10 ans (obligation comptable) |
| Sauvegardes | 90 jours glissants |

### 3.6 Intégrité et confidentialité

Sécurité technique et organisationnelle. C'est l'objet des §5 et §6 de ce document.

### 3.7 Accountability

Tu dois **prouver** ta conformité. D'où la documentation obligatoire (registre, politique, etc.).

---

## 4. Bases légales du traitement

Le RGPD reconnaît **6 bases légales possibles** (art. 6). Pour ton SaaS, les bases pertinentes sont :

### 4.1 Exécution du contrat (art. 6.1.b)

S'applique à tout ce qui est **nécessaire pour fournir le service**.

Exemples :
- Stocker email et mot de passe pour permettre la connexion
- Stocker les credentials INPI pour faire les appels API
- Stocker les recherches et favoris

### 4.2 Intérêt légitime (art. 6.1.f)

S'applique pour des traitements **proportionnés** où ton intérêt (en tant que responsable) ne porte pas atteinte aux droits fondamentaux des personnes.

Exemples :
- Logs de sécurité (détection d'attaques)
- Mise en cache des données INPI pour performance
- Analyse anonymisée d'usage pour améliorer le produit

**Documentation requise** : test de mise en balance ("LIA — Legitimate Interest Assessment") à conserver.

### 4.3 Consentement (art. 6.1.a)

S'applique pour les traitements **non strictement nécessaires** au service.

Exemples :
- Newsletter / emails marketing
- Cookies de tracking analytique non-essentiel
- Partage de données à des tiers (s'il y en a)

**Le consentement doit être** : libre, spécifique, éclairé, univoque. Pas de cases pré-cochées, pas d'opt-out déguisé.

### 4.4 Obligation légale (art. 6.1.c)

Exemples :
- Conservation des données comptables (10 ans)
- Réponse à une réquisition judiciaire

---

## 5. Mesures techniques de sécurité

### 5.1 Chiffrement au repos (at-rest)

#### 5.1.1 Niveau base de données

PostgreSQL doit être chiffré au niveau du système de fichiers ou du volume :
- **LUKS** (Linux) pour le chiffrement disque complet
- **BitLocker** (Windows)
- Chez les cloud providers : option "Encryption at rest" activée (souvent par défaut chez Clever Cloud, Scaleway, etc.)

#### 5.1.2 Chiffrement applicatif des données ultra-sensibles

Pour les credentials INPI (la donnée la plus critique) : **chiffrement au niveau colonne**, en plus du chiffrement disque.

**Architecture recommandée — envelope encryption** :
1. Chaque utilisateur a sa propre **DEK (Data Encryption Key)** — clé AES-256.
2. Cette DEK est elle-même chiffrée par une **KEK (Key Encryption Key)** stockée dans un **KMS** (Azure Key Vault, AWS KMS, HashiCorp Vault).
3. La DEK chiffrée est stockée dans la base, à côté des credentials qu'elle protège.
4. Pour utiliser les credentials INPI : récupérer la DEK chiffrée → la déchiffrer via le KMS → déchiffrer les credentials → utiliser → effacer de la mémoire.

**Bibliothèque .NET recommandée** : `Microsoft.AspNetCore.DataProtection` + `Azure.Security.KeyVault.Keys` (ou équivalent).

#### 5.1.3 Algorithmes

- **Symétrique** : AES-256-GCM (recommandé en 2026)
- **Asymétrique** : RSA-4096 ou ECDH P-384
- **Hash mots de passe** : Argon2id avec coût ajustable. Plus moderne que bcrypt, recommandé par OWASP.

### 5.2 Chiffrement en transit (in-transit)

#### 5.2.1 HTTPS partout

- **TLS 1.3 minimum**. Pas de TLS 1.0/1.1/1.2 (sauf compatibilité descendante limitée).
- **HSTS** (`Strict-Transport-Security`) avec `max-age=31536000; includeSubDomains; preload`.
- Certificats Let's Encrypt automatiques (ACME) ou via le cloud provider.

#### 5.2.2 Mobile

Sur les apps MAUI :
- **Certificate pinning** : embarquer le hash du certificat serveur dans l'app pour bloquer les attaques MITM via un faux CA installé sur le device.
- Désactiver les protocoles obsolètes côté client (ne jamais accepter TLS 1.0/1.1).

#### 5.2.3 Services internes

Si plusieurs services backend communiquent (futur) : **mTLS** (mutual TLS), où chaque service présente un certificat à l'autre.

### 5.3 Gestion des secrets

**Règle absolue : aucun secret dans le code source ou les fichiers commités.**

#### 5.3.1 En développement

- `dotnet user-secrets` pour ASP.NET Core
- Fichiers `.env` dans `.gitignore`
- Idéalement, utiliser un coffre-fort de mots de passe partagé (Bitwarden, 1Password)

#### 5.3.2 En production

- Variables d'environnement injectées par l'orchestrateur (Docker secrets, Kubernetes secrets)
- Secrets sensibles dans un **KMS** récupérés au démarrage de l'application
- Rotation périodique (au moins annuelle)

#### 5.3.3 Détection automatique en CI

- **`gitleaks`** ou **`trufflehog`** en pre-commit hook et en GitHub Actions
- Bloque tout push contenant un secret détecté
- Si un secret a été commité par accident : **changer le secret immédiatement** (pas seulement le supprimer de l'historique, c'est trop tard)

### 5.4 Authentification & gestion des sessions

#### 5.4.1 Mots de passe

- **Argon2id** pour le hash. Paramètres : memory 64 MB, iterations 3, parallelism 4 (à ajuster selon le hardware).
- **Politique de complexité** : minimum 12 caractères, conformément aux dernières recommandations de l'ANSSI (la "complexité" type 1 majuscule + 1 chiffre + 1 spécial n'est plus une bonne pratique — la longueur prime).
- **Pas de rotation forcée** : la rotation périodique obligatoire est déconseillée par le NIST depuis 2017 (les users finissent par utiliser des variantes prédictibles).

#### 5.4.2 Multi-factor authentication (MFA / 2FA)

- **TOTP obligatoire** pour tout compte avec credentials INPI connectés.
- Conforme RFC 6238 (SHA-1, 6 chiffres, pas de 30 s, tolérance de ±1 pas pour la dérive d'horloge).
- **Anti-rejeu** (RFC 6238 §5.2, OWASP ASVS) : un code TOTP n'est accepté **qu'une fois**, pour toute opération (activation, défi de connexion, désactivation). Le dernier pas de temps accepté est mémorisé par compte, en base (`users.two_factor_last_accepted_step`) : un code dont le pas est inférieur ou égal est refusé, y compris entre requêtes simultanées et entre instances (compare-and-set atomique). Cette valeur ne révèle que l'instant de la dernière validation 2FA, à 30 s près ; elle disparaît avec le compte. Cf. `docs/17` §11.
- Codes de secours (10 codes one-time imprimables, seul leur hash est stocké — SHA-256 sans sel de codes de 64 bits, en deçà de NIST SP 800-63B §5.1.2.2 : dette, `docs/17` §15), acceptés au seul défi de connexion. **Usage unique, y compris en concurrence** : un code n'est accepté qu'en étant consommé par compare-and-set atomique en base (`two_factor_recovery_codes.used_at`), depuis un point unique (`RecoveryCodeVerifier`) — de requêtes simultanées présentant le même code, une seule ouvre une session, quelle que soit l'instance. Un code déjà consommé reçoit la réponse d'un code faux ; le refus est tracé (`Warning` : utilisateur, date de la première consommation), jamais le code ni son hash. Cf. `docs/17` §15.
- Possibilité future : WebAuthn / passkeys pour une UX moderne.

#### 5.4.3 Sessions

- **JWT courts** : 15 à 60 minutes max
- **Refresh tokens** stockés en httpOnly cookie, durée de vie 30 jours, rotation à chaque usage
- **Révocation à l'effacement et à la suspension** : à chaque requête authentifiée, l'API vérifie que la session portée par l'access token est toujours honorée — compte existant **et** `Active` (`UserStatus.AllowsSession()`). Le jeton d'un compte supprimé (art. 17) ou suspendu est refusé en **401** (`WWW-Authenticate: Bearer error="invalid_token"`) sans attendre son expiration, et son refresh échoue. L'état du compte est retenu au plus `Auth:UserStatusCacheDuration` (30 s) par instance ; la suppression l'invalide immédiatement — dès la requête suivante — sur l'instance qui la traite, tandis qu'une **suspension** ne prend effet qu'à l'expiration de cette rétention tant qu'aucun use case ne l'invalide (aucun ne pose encore `Suspended`). Détail, mesures et limites multi-instance : `docs/17` §10.
- **Le verrouillage temporaire (lockout) ne révoque pas les sessions** : il ne protège que la saisie du mot de passe (sinon, cinq échecs provoqués par un tiers déconnecteraient l'utilisateur de tous ses appareils).
- **Pas encore de révocation des access tokens d'un compte actif** : après reset de mot de passe (qui révoque les refresh tokens) ou désactivation 2FA (qui ne révoque ni l'access token ni les refresh tokens), l'access token déjà émis reste valide ≤ 15 min : *security stamp* envisagé, cf. `docs/17` §10.
- Sur mobile : tokens stockés dans **Keychain (iOS)** ou **Android Keystore**, jamais dans SharedPreferences/UserDefaults

### 5.5 Sécurité applicative — OWASP Top 10 (2021/2025)

| Risque | Protection |
|---|---|
| **A01 — Broken Access Control** | Authorization handlers ASP.NET Core, vérifier "user owns the resource" dans chaque endpoint |
| **A02 — Cryptographic Failures** | Chiffrement systématique, pas d'algos obsolètes (MD5, SHA1) |
| **A03 — Injection (SQL, NoSQL, OS)** | EF Core paramétré, jamais de string concaténée. Validation stricte des inputs |
| **A04 — Insecure Design** | Threat modeling au début, revues de design |
| **A05 — Security Misconfiguration** | Templates sécurisés par défaut, headers de sécurité (CSP, X-Frame-Options, etc.) |
| **A06 — Vulnerable Components** | Dependabot, dotnet-outdated, scan régulier des CVE |
| **A07 — Auth Failures** | Argon2id, 2FA, lockout après 5 échecs de mot de passe (le second facteur n'est freiné que par le rate limiting par IP, sans limite par compte : dette, `docs/17` §15), captcha si nécessaire |
| **A08 — Software Integrity Failures** | Signature des packages NuGet, supply chain verification |
| **A09 — Logging & Monitoring Failures** | Serilog structuré, alerting, audit trail |
| **A10 — SSRF** | Validation stricte des URLs externes, allowlist plutôt que blocklist. Push (F-020, `docs/17` §14) : un ChannelUri WNS n'est accepté et ne reçoit le jeton d'accès WNS du serveur que s'il est en `https` sur `notify.windows.com` ou l'un de ses sous-domaines (règle Microsoft), hôte en ASCII, sans IP littérale, port exotique ni identifiants ; chaque client HTTP du push n'émet que vers les hôtes de son service et ne suit aucune redirection |

### 5.6 Headers de sécurité HTTP

À configurer dans le middleware ASP.NET Core :

```
Strict-Transport-Security: max-age=31536000; includeSubDomains; preload
Content-Security-Policy: default-src 'self'; ...
X-Content-Type-Options: nosniff
X-Frame-Options: DENY
Referrer-Policy: strict-origin-when-cross-origin
Permissions-Policy: ...
```

### 5.7 Logging sans fuite de données personnelles

**Piège classique** :

```csharp
// MAUVAIS — fuite l'email dans les logs
Logger.LogInformation("User {User} logged in", user);

// BON — log l'ID, pas la valeur
Logger.LogInformation("User {UserId} logged in", user.Id);
```

Règles :
- Logger les **IDs**, jamais les valeurs sensibles
- Masquer automatiquement les emails, téléphones, IPs (utilisable en Serilog Enricher custom)
- Aucun mot de passe, token, ou credential dans les logs (même temporaire pour debug)
- **URL sortantes porteuses de secrets** : la journalisation par défaut d'`IHttpClientFactory` écrit l'URI de chaque requête (niveau `Information`, portée comprise ; .NET ne masque que la requête de l'URL, et un interrupteur global lève ce masquage). Un client dont le chemin ou l'URL porte un secret — push APNs (`/3/device/{token}`), ChannelUri WNS — retire ces journaux (`RemoveAllLoggers`) et journalise l'hôte seul (`PushHttpClientLogger`, `docs/17` §14). Un filtre de niveau ne suffit pas : Serilog (`UseSerilog`) ignore les filtres Microsoft.Extensions.Logging. Limite : la **trace** d'activité `System.Net.Http` (`url.full`) garde le chemin de l'URL (seule la requête est masquée), donc le token APNs ; rien n'est exporté aujourd'hui (aucun projet ne référence OpenTelemetry), mais le jour où un traçage HTTP sortant sera activé, réécrire `url.full` pour les hôtes push (`docs/17` §14, « Limites »)
- **Diffusion restreinte (§12.5)** : aucun nom, nom commercial, enseigne, adresse, dirigeant ni extrait BODACC d'une
  entreprise en diffusion restreinte dans un journal — le **SIREN est admis** (identifiant que l'art. R. 123-232-1
  laisse diffuser). Les journaux de la politique, de la recherche, des jobs et du téléchargement en masse ne portent
  que SIREN, niveau, compteurs et codes d'erreur (jamais le terme recherché ni un nom), et jamais l'appartenance d'un
  SIREN à la liste d'opposition locale (seule sa taille est journalisée, au démarrage). Les requêtes HTTP sont
  journalisées **sans chaîne de requête** (Serilog : chemin seul) ; la catégorie
  `Microsoft.AspNetCore.Hosting.Diagnostics`, qui la recopie (`?name=`, `?keyword=`), reste au niveau `Warning` dans
  toutes les configurations, développement compris (`appsettings.Development.json`). Les adaptateurs de repli
  (`LoggingEmailSender`, `LoggingNotificationDispatcher`, actifs en production sans Brevo ni canaux push) ne
  journalisent ni dénomination, ni titre, ni corps. L'enrichisseur de masquage couvre aussi les propriétés
  `Denomination`, `NameSnapshot`, `MatchedName`, `Title`, `Excerpt` (défense en profondeur). Vérifié par un test
  d'intégration qui capture les journaux réels (sink Serilog branché par `ReadFrom.Services`).
- Rétention courte (90 jours par défaut)
- Logs eux-mêmes chiffrés au repos si possible

### 5.8 Rate limiting et anti-abuse

- Rate limiting **par IP** et **par utilisateur** sur tous les endpoints sensibles
- **AspNetCoreRateLimit** ou **`Microsoft.AspNetCore.RateLimiting`** (intégré .NET 7+)
- Captcha (hCaptcha plutôt que reCAPTCHA pour conformité RGPD) sur signup et login en cas de tentatives multiples

### 5.9 Tests de sécurité

| Type | Outil | Fréquence |
|---|---|---|
| **SAST** (analyse statique) | SonarQube, Security Code Scan, Roslyn analyzers | À chaque PR |
| **DAST** (analyse dynamique) | OWASP ZAP | Avant chaque release |
| **Dependency scanning** | Dependabot, Snyk | Continu |
| **Secret scanning** | gitleaks, trufflehog | À chaque commit |
| **Pentest manuel** | Cabinet externe ou freelance | Annuel, avant ouverture publique |
| **Bug bounty** | YesWeHack, HackerOne | À partir de la phase 3 |

### 5.10 Consommation sûre des API tierces (INPI)

Une réponse de l'INPI — ou d'un équipement placé devant lui (WAF, passerelle) — est une **entrée non fiable**, au même titre qu'une saisie utilisateur (*OWASP API10:2023 — Unsafe Consumption of APIs* ; consommation de ressources : *API4:2023*). Règles appliquées par `Atlas.Infrastructure.Inpi` (détail : `docs/17` §17 et §4.2 M10) :

- **Lectures bornées** : un corps n'est jamais lu sans plafond de taille ni délai. Le pipeline de résilience ne couvre que l'attente des en-têtes ; le corps est ensuite lu sous plafond (JSON 64 Mio, image 10 Mio, pièce 100 Mio), délai d'inactivité et budget d'attente (`Inpi:*`, validés au démarrage). Au-delà : `inpi.unavailable` (502), jamais une requête ou un job bloqué, jamais la mémoire du serveur remplie. Une pièce servie en flux l'est en 30 min au plus, client compris (`Inpi:MaxDocumentTransferSeconds`) : un client qui lit à peine ne retient pas indéfiniment la connexion INPI.
- **Pas de copie intégrale en mémoire** des documents relayés : les pièces PDF sont servies en flux, après vérification de leur signature.
- **Jamais de type de contenu relayé tel quel** : ce que l'API sert depuis son origine est vérifié — signature `%PDF-` pour une pièce (servie en `application/pdf`), liste blanche de formats d'image matriciels **et** signature pour une image (servie sous le type de sa signature ; HTML, SVG, JSON refusés). Avec `X-Content-Type-Options: nosniff` (§5.6), le navigateur n'interprète donc jamais un contenu tiers comme document actif.
- **Noms de fichiers par liste blanche** (archives F-014) : jamais une liste noire dépendante de l'OS du serveur ; ni séparateur (`/`, `\`), ni lecteur (`:`), ni `..`, ni nom de périphérique Windows (`CON`, `NUL`, `COM1`…, préfixé de `_`).
- **Journaux sans contenu** : un rejet est journalisé avec la route (sans identifiant), le statut, le type, les tailles et la borne franchie — jamais un octet du corps ni le message d'une exception (jeton `sso/login`, données des dirigeants).

---

## 6. Mesures organisationnelles

### 6.1 Registre des activités de traitement (art. 30 RGPD)

Document **obligatoire** dès qu'on traite des données personnelles régulièrement. Pour chaque traitement, documenter :

- Nom du traitement
- Finalité(s)
- Catégories de données traitées
- Catégories de personnes concernées
- Destinataires (qui voit les données)
- Durée de conservation
- Mesures de sécurité techniques et organisationnelles
- Transferts hors UE (le cas échéant)
- Base légale

**Outil recommandé** : Excel ou Notion pour démarrer. Outils dédiés (DASTRA, Dastra, Privacy Tools) quand le projet grossit.

### 6.2 Politique de confidentialité

Document **public**, accessible depuis chaque page du site et des apps. Doit contenir :

- Identité du responsable de traitement (toi)
- Coordonnées (email DPO si applicable)
- Finalités du traitement avec bases légales
- Catégories de données collectées
- Destinataires
- Durées de conservation
- Droits des personnes et comment les exercer
- Existence d'un transfert hors UE (le cas échéant)
- Droit de réclamation auprès de la CNIL

### 6.3 CGU / CGV

Conditions Générales d'Utilisation (et de Vente quand monétisation). Doivent encadrer :

- Description du service
- Création et gestion du compte
- Obligations de l'utilisateur (notamment sur la légalité de l'usage des données INPI auxquelles il accède via son propre compte)
- Disponibilité et niveau de service
- Limitation de responsabilité
- Propriété intellectuelle (rappel : la licence du code est AGPL, mais l'usage du service relève des CGU)
- Modification, résiliation
- Droit applicable et juridiction

### 6.4 DPO — Délégué à la Protection des Données

#### 6.4.1 Obligation légale

Obligatoire si (art. 37 RGPD) :
- Tu es une autorité publique
- Tes activités principales nécessitent un **suivi régulier et systématique à grande échelle**
- Tes activités principales consistent en un **traitement à grande échelle de données sensibles**

**Pour un MVP avec quelques centaines d'utilisateurs** : pas obligatoire. Mais c'est une bonne pratique de :
- Auto-désigner un DPO interne (toi pour démarrer)
- Avoir une adresse `dpo@tondomaine.fr` qui répond aux demandes
- Recourir à un DPO externe mutualisé (200–500€/mois) quand tu auras des clients professionnels exigeants

### 6.5 DPIA — Analyse d'impact

Obligatoire (art. 35 RGPD) si le traitement est susceptible d'engendrer **un risque élevé pour les droits et libertés**. Critères :
- Évaluation/scoring systématique
- Décision automatisée avec effet juridique
- Surveillance systématique
- Traitement à grande échelle de données sensibles
- Croisement de données
- Données concernant des personnes vulnérables
- Usage innovant ou nouvelles technologies
- Empêchement d'exercice d'un droit ou d'un contrat

**Pour ton SaaS au démarrage** : probablement pas obligatoire. **Mais à reconsidérer** si tu introduis :
- Du scoring de risque d'entreprises basé sur agrégation automatique
- Du matching automatique de marques avec décision juridique
- Du graphe relationnel des dirigeants → **ADR-012 (doc 01) érige la DPIA en prérequis de mise en service** pour F-034 ; à réaliser avant tout livrable, conformément au gating.

---

## 7. Choix d'hébergement

### 7.1 Pourquoi héberger en Europe

L'hébergement hors UE pose deux problèmes :
1. **Transferts internationaux** : encadrés par des SCC (Standard Contractual Clauses), TIA (Transfer Impact Assessment) à mener. Lourd administrativement.
2. **CLOUD Act américain** : permet aux autorités US de demander l'accès à des données chez les providers US, même hors USA. Conflit avec RGPD.

### 7.2 Hébergeurs recommandés

| Hébergeur | Pays | Type | Prix | Avantages | Inconvénients |
|---|---|---|---|---|---|
| **Clever Cloud** | 🇫🇷 France | PaaS managé | €€ | Très simple pour .NET + PostgreSQL, support FR | Coûts qui montent à l'échelle |
| **Scaleway** | 🇫🇷 France | IaaS + managé | €€ | Moderne, dev-friendly, certifications | Plus cher qu'OVH |
| **OVHcloud** | 🇫🇷 France | IaaS + managé | € | Pas cher, catalogue large | UX rugueuse |
| **Outscale** | 🇫🇷 France | IaaS | €€€ | SecNumCloud, hébergeur "qualifié" | Cher, plus complexe |
| **Hetzner** | 🇩🇪 Allemagne | IaaS + bare metal | € | Excellent rapport perf/prix | Moins de managé |
| **Infomaniak** | 🇨🇭 Suisse | Hébergement web/PaaS | € | Vert (éco), Suisse RGPD-compatible | Catalogue limité |

### 7.3 Choix recommandé pour le MVP

**Clever Cloud** :
- PaaS managé : tu pousses ton code Git, ça se déploie
- Support natif .NET 8/9 (et Java, Node, Python, etc.)
- PostgreSQL managé inclus
- Hébergement en France (Paris)
- Conformité RGPD documentée
- Free tier généreux pour démarrer (puis montée progressive)

**Quand changer** : à partir de ~1000 utilisateurs ou besoin de plus de contrôle, migrer vers Scaleway ou OVH (IaaS avec Kubernetes ou Docker Swarm).

### 7.4 Cas particulier : si tu utilises un cloud US

Si pour une raison ou une autre tu utilises Azure / AWS / GCP, **obligations supplémentaires** :
- Activer les **Standard Contractual Clauses**
- Mener une **Transfer Impact Assessment** documentée
- **Chiffrer côté toi** (le cloud provider ne voit que des bytes chiffrés)
- Choisir une région UE (West Europe, France Central, Paris)
- Documenter ce choix dans le registre

---

## 8. Droits des personnes

Le RGPD donne 7 droits aux personnes concernées. Tu dois pouvoir les **honorer techniquement**, pas seulement les mentionner sur une page.

### 8.1 Implémentation des droits

| Droit | Article | Implémentation technique |
|---|---|---|
| **Information** | 13-14 | Politique de confidentialité accessible partout |
| **Accès** | 15 | Bouton "Télécharger mes données" → ZIP contenant un JSON structuré |
| **Rectification** | 16 | Interface de modification du profil |
| **Effacement** | 17 | Bouton "Supprimer mon compte" → suppression effective sous 30 jours. Implémenté : `DELETE /account` efface immédiatement le compte et, en cascade, toutes ses données ; ses sessions sont révoquées dans la foulée (access token encore valide refusé en 401, refresh impossible — §5.4.3) |
| **Limitation** | 18 | Possibilité de "geler" un compte sans le supprimer |
| **Portabilité** | 20 | Export en format JSON/CSV structuré |
| **Opposition** | 21 | Pour traitement basé sur intérêt légitime, possibilité de s'y opposer |

### 8.2 Anonymisation vs suppression

À la demande d'effacement, **tu ne peux pas toujours tout supprimer** (obligations comptables, logs de sécurité). Solution : **anonymisation**. Remplacer les données identifiantes par des valeurs neutres tout en conservant les enregistrements nécessaires.

Exemple : un user supprime son compte. Tu :
- Supprimes son email, nom, mot de passe, credentials INPI
- Anonymises son ID dans les logs (remplaces par un hash sans clé de réversion)
- Conserves les factures (obligation 10 ans) mais avec ID anonymisé

### 8.3 Délais de réponse

- **1 mois** pour répondre à une demande
- Possibilité de prolonger de 2 mois pour les demandes complexes (en motivant)
- **Gratuit**, sauf demandes manifestement infondées ou excessives

---

## 9. Gestion des violations de données

### 9.1 Définition

Toute "violation de la sécurité entraînant, de manière accidentelle ou illicite, la destruction, la perte, l'altération, la divulgation non autorisée ou l'accès non autorisé" à des données personnelles.

Exemples :
- Fuite d'une base de données
- Compromission du compte d'un admin
- Vol d'un laptop de dev avec des données
- Bug exposant des données d'un user à un autre

### 9.2 Procédure

1. **Détection** → systèmes de monitoring + alerting (Sentry, Better Stack, etc.)
2. **Confinement** → couper l'accès, révoquer les tokens
3. **Évaluation** → est-ce vraiment une violation ? quel impact pour les personnes ?
4. **Si haut risque** → notification CNIL **sous 72h** via le formulaire en ligne
5. **Si haut risque pour les personnes** → notification individuelle des utilisateurs concernés
6. **Documentation** → registre des violations, à conserver
7. **Remédiation** → corriger la faille, post-mortem

### 9.3 Préparer le plan AVANT le jour J

Un **incident response plan** rédigé à froid évite la panique. Document à avoir :
- Qui contacter (interne et externe)
- Comment évaluer la gravité
- Templates de notifications (CNIL, users)
- Procédures de confinement
- Communication publique éventuelle

---

## 10. Documentation obligatoire

Récapitulatif des documents à produire et tenir à jour :

| Document | Obligatoire ? | Destinataire | Fréquence de mise à jour |
|---|---|---|---|
| Registre des activités de traitement (RAT) | ✅ (si traitement régulier) | Interne + CNIL si demande | À chaque évolution majeure |
| Politique de confidentialité | ✅ | Public | À chaque évolution |
| CGU / CGV | ✅ | Public | À chaque évolution |
| DPA avec chaque sous-traitant | ✅ | Interne | À la signature de chaque vendor |
| Liste des sous-traitants | ✅ | Public | Continue |
| DPIA | Selon cas | Interne + CNIL si haut risque | Avant nouveau traitement à risque |
| Procédure de gestion des violations | Recommandé | Interne | Annuel |
| Bandeau cookies | ✅ (si cookies non essentiels) | Public | À chaque changement |
| Politique de sécurité interne | Recommandé | Interne | Annuel |
| Plan de continuité d'activité (BCP) | Recommandé | Interne | Annuel |

---

## 11. Gestion des sous-traitants

### 11.1 Définition

Un **sous-traitant** au sens RGPD est tout tiers qui traite des données personnelles **pour ton compte**. Exemples :

- Hébergeur (Clever Cloud, OVH...)
- Email transactionnel (Mailjet, Brevo, SendGrid...)
- Paiement (Stripe, Lemon Squeezy...)
- Analytics (Plausible, Matomo...)
- Erreurs / monitoring (Sentry, Better Stack...)
- Stockage de fichiers (S3-compatible...)

### 11.2 Obligations

Pour **chaque sous-traitant** :

1. **Vérifier sa conformité RGPD** : politique de confidentialité, DPA disponible, certifications (ISO 27001, SOC 2, HDS si santé)
2. **Signer un DPA** (Data Processing Agreement) — souvent disponible en self-service chez les vendors sérieux
3. **Le faire figurer dans la liste des sous-traitants** publique
4. **Vérifier la localisation des données** (UE de préférence)

### 11.3 Choix recommandés

| Fonction | Recommandation | Localisation |
|---|---|---|
| Email transactionnel | Brevo (ex-Sendinblue) | 🇫🇷 France |
| Email marketing | Brevo | 🇫🇷 France |
| Paiement | Stripe (avec config UE) | 🇮🇪 Irlande |
| Analytics web | Plausible self-hosted ou Matomo | UE |
| Monitoring erreurs | Sentry self-hosted ou GlitchTip | UE |
| Stockage fichiers | Scaleway Object Storage ou OVH | 🇫🇷 France |
| Notifications mobile | Firebase (Google) — sinon Pushy | Vérifier zone |
| CAPTCHA | hCaptcha plutôt que reCAPTCHA Google | 🇺🇸 mais plus respectueux |

---

## 12. Cas particuliers

### 12.1 Cookies et trackers

- Cookies **strictement nécessaires** (session, panier...) → pas de consentement requis
- Tous les autres (analytics, marketing, A/B test) → **consentement préalable explicite**
- **Bandeau cookies conforme** : possibilité de refuser aussi facile que d'accepter (pas de "dark pattern")
- Recommandation CNIL 2020 à respecter

**Pour démarrer sans bandeau** : utiliser uniquement des cookies de session essentiels + Plausible Analytics (qui ne pose pas de cookies).

### 12.2 Mineurs

Si ton service est accessible à des mineurs (-15 ans en France, -16 dans certains pays UE), **consentement parental requis**. Pour un SaaS B2B comme le tien, tu peux :
- Stipuler dans tes CGU qu'il faut être majeur pour s'inscrire
- Bloquer l'inscription des -15 ans (interface)
- Si tu détectes un mineur, supprimer le compte

### 12.3 Données sensibles

Le RGPD identifie des "catégories particulières" (art. 9) : santé, opinions politiques, religion, etc. **Tu ne devrais en avoir aucune** dans ton SaaS. Si jamais ça arrive (ex. un user qui colle un dossier client en pièce jointe contenant des données médicales) :
- Ne pas traiter
- Inviter à retirer

### 12.4 Bénéficiaires effectifs (BE)

**Régime spécial depuis l'arrêt CJUE Sovim (novembre 2022)** :
- Accès non libre
- Réservé aux "personnes habilitées" ou démontrant un "intérêt légitime"
- **Ne pas exposer dans le SaaS sans avis juridique préalable**

### 12.5 Diffusion partielle (politique de diffusion — ADR-030)

> Incident du 6 décembre 2026 : la fiche d'un entrepreneur individuel en diffusion partielle a été servie
> nominativement (fiche et rapport PDF). Cette section fixe les règles ; la décision est tracée dans **ADR-030**.
> Décision de Morgan : **variante minimale par défaut, fail-closed, bascule stricte par configuration**.

#### 12.5.1 Principes

1. **Lecture fail-closed** (adaptateur INPI) : seul « O » est diffusible ; « P » et « N » = `Partielle` ; absent,
   vide, non textuel ou inconnu = `Inconnu`, **traité comme restreint** et journalisé (SIREN seul). Chemins lus :
   `formality.diffusionINSEE`, racine, `formality.content.diffusionINSEE`, `indicateurDiffusionINSEE` de l'entité ;
   **la valeur la plus restrictive l'emporte**. Type de personne : `typePersonne` (« P »/« M »), blocs
   `personnePhysique`/`personneMorale` (objets), forme juridique de catégorie 1 ; un indice de personne physique
   suffit ; **type inconnu = personne physique**.
2. **Une politique unique** (`DiffusionPolicy`, Application) et un **lecteur unique** (`DiffusableCompanyReader`, seul
   type de l'Application qui lit le RNE — test d'architecture) : toute sortie reçoit la vue `UniteLegaleDiffusable`,
   recopiée **par liste blanche** (un champ ajouté au modèle RNE n'est jamais exposé sans être classé — test de
   classification).
3. **Données conservées sans identité d'entité restreinte, quel que soit le mode** (nom de favori, cliché F-019, titres
   d'événements, mentions de veille) : une bascule de mode ne laisse rien à purger.
4. **Mode** `Diffusion:Mode` = `Minimale` (défaut) | `Stricte` ; **toute autre valeur bloque le démarrage** (y compris
   vide, « 2 », « -1 », « Minimale,Stricte ») ; mode et taille de la liste d'opposition journalisés au démarrage.
5. **Liste d'opposition locale** `Diffusion:SirensRestreints` (tableau, ou SIREN séparés par des virgules) : SIREN
   traités comme en diffusion partielle, au **niveau** d'une personne physique, quel que soit le JSON — relais RNE en
   retard sur Sirene, opposition (art. 21 RGPD) adressée directement à Atlas. Le **type exposé** reste celui lu au
   registre (une société de la liste n'est pas présentée comme un « entrepreneur individuel »). Appliquée aux données
   conservées **au démarrage**, avant toute requête et tout job (§12.5.4). **Données personnelles : variable
   d'environnement uniquement, jamais commitée** ; un SIREN invalide bloque le démarrage ; l'appartenance d'un SIREN à
   la liste n'est jamais journalisée.

#### 12.5.2 Niveaux de diffusion

| Statut \ (mode, type) | Minimale, Morale | Minimale, Physique ou Inconnu | Stricte (tout type) |
|---|---|---|---|
| Diffusible (« O ») | FicheComplete | FicheComplete | FicheComplete |
| Partielle (« P », « N ») ou Inconnu | AdresseMasquee (al. 3) | IdentiteMasquee (al. 2) | SirenSeul |

| Champ (vue exposée) | FicheComplete | AdresseMasquee | IdentiteMasquee | SirenSeul |
|---|---|---|---|---|
| SIREN, statut | ✓ | ✓ | ✓ | ✓ |
| Dénomination (et futurs nom commercial, enseigne) | ✓ | ✓ | ✗ | ✗ |
| Forme juridique, NAF, date de création, type de personne, opposition à la prospection | ✓ | ✓ | ✓ | ✗ |
| Voie, code postal (code postal masqué par précaution, §12.6-g) | ✓ | ✗ | ✗ | ✗ |
| Commune, pays | ✓ | ✓ | ✓ | ✗ |
| Dirigeants | ✓ | ✓ | ✗ | ✗ |
| Listé en recherche par nom | oui | oui (statut affiché) | **non** | **non** |
| Liste des pièces (type, date) | libellés réels | libellés neutres | libellés neutres | **403** |
| Téléchargement (unitaire, masse) | oui | **non** | **non** | **non** |
| Rapport PDF | oui | masqué + mention | masqué + mention | **403** |

**Écart assumé au brief** (à valider, §12.6-j) : le brief limitait « statut absent = restreint » aux personnes
physiques ; Atlas l'applique aussi aux personnes morales (adresse précise masquée en minimal) — une société domiciliée
chez son dirigeant peut avoir choisi la diffusion partielle pour cette raison, et une panne de lecture se voit
bruyamment (canari RENAULT) plutôt que de fuiter en silence.

#### 12.5.3 Sorties

| Sortie | Minimale (défaut) | Stricte |
|---|---|---|
| Fiche `GET /companies/{siren}` | 200, champs masqués, bloc `diffusion` (`maskedFields` : catégories retenues par le niveau, qu'une valeur existe ou non) ; une fiche restreinte retire les noms conservés de tous les suiveurs (§12.5.4) | 200, SIREN + statut ; idem |
| Recherche par nom | EI restreints (et type inconnu) exclus ; PM restreinte listée avec `statutDiffusion` | toute entité restreinte exclue |
| Liste des pièces | fiche lue d'abord (2 appels INPI) ; libellés neutres ; `isDownloadable` | 403 `companies.diffusion_restreinte` |
| Téléchargement unitaire | 403 hors fiche complète, **avant** tout appel de liste ou de pièce | idem |
| Téléchargement en masse (F-014) | SIREN restreint ou introuvable exclu, ligne dans `LISEZMOI.txt` (SIREN seul) | idem |
| Rapport PDF (F-022) | vue masquée + mention du statut (sans en affirmer la cause) | 403 |
| Favori (ajout) | nom **relu côté serveur** (nom client ignoré) ; `null` si restreinte ou fiche illisible | idem |
| Liste / CSV favoris | `name: null` (cellule vide dans le CSV) ; les clients affichent « Nom non affiché » | idem |
| Alertes F-019 (email, push, événement) | titre au SIREN, champs modifiés **sans valeurs** | **aucune** alerte RNE pour une entité réduite au SIREN (dire qu'un champ masqué a changé en diffuserait déjà une information) ; le cliché suit forme et activité sans alerte |
| BODACC (F-048) | sans nom validé : titre au SIREN, extrait non conservé | idem |
| Mentions de veille (F-047), Accueil, règles F-046 | seulement pour un favori suivi au nom validé ; purge des autres | idem |
| Timeline | événement d'un SIREN sans nom validé affiché neutre ; mot-clé appliqué au texte affiché | idem |
| Journaux | §5.7 | idem |
| En-têtes HTTP | `Cache-Control: no-store` sur `/companies/*`, liste et export des favoris | idem |

Une **règle F-046 sur le SIREN d'une entreprise restreinte devient inerte** (aucune mention n'est créée ni servie) :
c'est voulu, et documenté pour l'utilisateur (F-046).

**Pagination de la recherche** : l'exclusion se fait sur la page renvoyée par l'INPI ; une page peut donc être plus
courte que `pageSize`. Résidu connu : avec `pageSize=1`, l'appelant peut apprendre qu'un résultat a été exclu pour un
terme donné (existence d'un EI restreint homonyme, sans SIREN ni commune) — risque faible, signalé §12.6-k.

#### 12.5.4 Données conservées

- **Invariant** : `CompanyFavorite.NameSnapshot` n'est écrit que par le serveur, depuis une évaluation passée par la
  politique : la dénomination d'une entité **diffusible**, sinon `null` (restreinte, non évaluée, non réévaluable).
  Les écrivains des données dérivées nominatives (nom de favori, cliché complet, mention, événement) sont énumérés
  par un test d'architecture (lecture d'IL).
- **Job nocturne** (`favorite-refresh`, `FavoriteDiffusionReconciler`) : nom revalidé ; cliché d'une entité restreinte
  sans identité (`identity_withheld`, forme et activité suivies) ; événements d'une entité restreinte neutralisés ;
  entité **non réévaluable** (compte INPI absent ou refusé, SIREN introuvable, INPI indisponible depuis plus de
  7 jours — `evaluated_at`) : nom retiré et identité du cliché retenue, qui **reviennent sans alerte** quand
  l'évaluation redevient possible ; purge des mentions sans nom validé en fin de passage (et à chaque matching, toutes
  les 30 min).
- **Une évaluation « restreinte » vaut pour tous les suiveurs** (retenue de l'identité conservée,
  `StoredIdentityWithholder`) : dès que le lecteur unique produit une fiche restreinte — consultation de la fiche, du
  rapport ou des pièces, ajout d'un favori, job nocturne, téléchargement en masse —, le SIREN est noté (« SIREN
  observés restreints ») et, **en fin de requête ou de job**, tous ses suiveurs perdent nom validé et identité du
  cliché, leurs événements sont neutralisés et ses mentions supprimées (comportement MediatR
  `StoredIdentityWithholdingBehavior`, enregistrement suiveur par suiveur). Le passage « O » → « P » d'un entrepreneur
  ne reste donc nommé ni jusqu'à 03:00, ni 7 jours chez un suiveur dont l'INPI est indisponible. Un échec de cette
  retenue ne fait jamais échouer la requête (journal `Warning`, compteurs seulement) : le job nocturne la refait. Un
  nom revient au job suivant si l'entreprise y est évaluée diffusible ; un titre d'événement neutralisé, non.
- **Liste d'opposition locale** : appliquée **au démarrage** de l'API, avant toute requête et tout job
  (`ApplyLocalOppositionListCommand`, même retenue pour chaque SIREN listé) ; un échec empêche le démarrage. En défense
  en profondeur, un SIREN de la liste n'a jamais de nom validé à la lecture (liste et export des favoris, titres
  BODACC, matching, mentions de la timeline, règles F-046), même si une écriture concurrente en laissait un.
- **Mentions** : supprimées dès qu'elles ne visent plus un favori au nom validé, **y compris pour un favori non
  réévaluable** (une mention conserve le nom et lie un article au SIREN). Au retour du nom, le matching ne recalcule
  que celles des **30 derniers jours** (sa fenêtre, `LookbackDays`) : les plus anciennes sont perdues.
- *Résidu assumé* : les titres et extraits d'événements **déjà enregistrés** d'un favori non réévaluable restent en
  base, servis neutres par la garde de lecture de la timeline, jusqu'à ce qu'une évaluation le dise restreint (pour
  n'importe quel suiveur, ci-dessus) ou au retrait du favori — les neutraliser sur une simple indisponibilité de
  l'accès INPI effacerait définitivement le nom d'entreprises diffusibles. Une durée de conservation au-delà de
  laquelle ils seraient neutralisés est à fixer avec l'avis juridique (§12.6-e).
- **Retrait d'un favori** : cliché, événements et mentions supprimés.
- **Archives F-014** : purgées à expiration (job `bulk-archive-purge`, toutes les heures). Le stockage local par défaut
  (`/tmp/atlas-storage`) dépend aussi des redémarrages.

#### 12.5.5 Mise en service (étapes ops)

1. **Avant fusion — vérification du JSON réel** par Morgan (son compte, aucune donnée d'identité affichée ;
   sortie à ne jamais committer) :

```bash
# Jeton RNE (identifiants saisis sans écho, jamais dans l'historique du shell ni dans un fichier)
read -r -p "Identifiant INPI : " U; read -rs -p "Mot de passe INPI : " P; echo
TOKEN=$(U="$U" P="$P" jq -n '{username: env.U, password: env.P}' \
  | curl -s -X POST https://registre-national-entreprises.inpi.fr/api/sso/login \
      -H 'Content-Type: application/json' --data-binary @- \
  | jq -r .token)
unset U P
```

```bash
# fiche (EI de l'incident, puis une PM) : clés et indicateurs seulement (blocs nuls compris : valeur null ou objet)
curl -s -H "Authorization: Bearer $TOKEN" https://registre-national-entreprises.inpi.fr/api/companies/$SIREN \
 | jq '{racine: keys, formality: (.formality|keys), diffusionINSEE: .formality.diffusionINSEE,
        typePersonne: .formality.typePersonne, diffusionCommerciale: .formality.diffusionCommerciale,
        content: (.formality.content|keys),
        blocs: (.formality.content | {personneMorale: (.personneMorale|type), personnePhysique: (.personnePhysique|type),
                                       exploitation: (.exploitation|type)})}'
# recherche : SIREN + indicateurs par élément
curl -s -H "Authorization: Bearer $TOKEN" "https://registre-national-entreprises.inpi.fr/api/companies?companyName=renault&pageSize=5" \
 | jq '[.[] | {siren, d: .formality.diffusionINSEE, t: .formality.typePersonne}]'
```

   Si le SIREN de l'incident porte « O » partout (relais en retard), l'ajouter à la liste d'opposition locale de la
   préproduction (`ATLAS_DIFFUSION_SIRENS_RESTREINTS` dans son `.env`, soit `Diffusion__SirensRestreints`) **avant** le
   déploiement. Si un indicateur est rangé ailleurs, ajouter son chemin à l'adaptateur. **Relever aussi les blocs
   nuls** (`personneMorale`, `exploitation` à `null` à côté de `personnePhysique`, forme de l'annexe 2 de la doc INPI) :
   l'ancien adaptateur ne lisait rien d'une telle fiche, si bien que les clichés F-019 hérités de ces favoris n'ont ni
   forme juridique ni activité. Le premier `favorite-refresh` émettra alors, une fois par favori concerné, une alerte
   « Forme juridique / Activité modifiée » (sans valeurs si l'entité est restreinte) : prévenir les utilisateurs, ou
   ajouter une étape de migration qui traite cette première recapture comme une capture initiale.
2. **Déploiement** : la migration `ApplyDiffusionPolicyToStoredData` (appliquée au démarrage en préproduction,
   `Database:MigrateOnStartup`) remet à zéro les données héritées : noms de favoris retirés, identité des clichés
   retenue, mentions et orphelins supprimés, archives F-014 expirées. Aucune fenêtre où un nom hérité passerait pour
   validé. Les mentions des 30 derniers jours (fenêtre du matching F-047) sont recalculées au premier `feed-polling`
   qui suit la revalidation des noms ; les plus anciennes ne reviennent pas.
3. **Après déploiement** (confort, pas sécurité) : les noms des entités diffusibles sont revalidés par le job
   `favorite-refresh` de 03:00 UTC. Aucun déclencheur manuel n'existe en production : le tableau de bord Hangfire
   n'est exposé qu'en développement (`Development`).
4. **Opposition adressée à Atlas** (art. 21 RGPD) : ajouter le SIREN à `ATLAS_DIFFUSION_SIRENS_RESTREINTS`, puis
   `docker compose up -d api`. Au démarrage, **avant** toute requête et tout job, la liste est appliquée aux données
   conservées de tous les suiveurs (noms, clichés, événements, mentions) ; le journal donne les compteurs (« Liste
   d'opposition locale appliquée… »), jamais le SIREN. Un échec (base injoignable) empêche le démarrage.
5. **Bascule de mode** (`Diffusion__Mode`) : redémarrage seul ; rien à purger (données conservées indépendantes du
   mode).
6. **Canaris nightly** (Bruno, RENAULT) : `diffusion.statut == "Diffusible"`, `diffusion.typePersonne == "Morale"`,
   aucun résultat de recherche au statut `Inconnu`.

#### 12.5.6 Sorties futures

MCP F-052, API publique F-028, exports F-021/F-066, connecteurs CRM F-037, webhooks F-038, watchlists F-053, vue 360
F-056, vérification et surveillance de présence d'un nom F-060/F-061 (oracle nom ↔ SIREN : exclusion des EI
restreints), Sirene F-024, historique ADR-022, cache client ADR-027, extraction ADR-023, graphe ADR-024 : **passent
par la vue de la politique** (même use case ou même lecteur). **Prospection** : aucune finalité de prospection n'est
présumée permise (engagement du licencié « à ne pas utiliser les données à des fins de prospection, notamment
commerciale », doc API INPI, §1.3 — portée soumise à l'avis juridique, §12.6-i) ; a minima, les entités en opposition
en sont toujours exclues (inconnu = opposition présumée). Statut de diffusion **par établissement** (Sirene) : le jour
où Atlas affiche des établissements, il s'applique en plus de celui de l'unité légale (le plus restrictif l'emporte).

### 12.6 Avis juridique requis (diffusion partielle)

À documenter, pas à trancher par l'équipe technique :

- **(a)** Portée de la phrase INPI (doc technique v3.0 : « un rediffuseur ne peut donc pas les rediffuser »), reprise
  ni par la licence homologuée ni par le code de commerce : toutes les données ou seulement l'identité ? Le mode
  minimal (lecture R. 123-232-1) est-il défendable, ou faut-il basculer en strict ? En mode strict, Atlas n'émet
  **aucune** alerte RNE pour une entité réduite au SIREN (lecture littérale : dire qu'un champ a changé diffuserait une
  information) ; à confirmer.
- **(b)** SaaS réservé aux inscrits : y a-t-il « mise à disposition du public » ou rediffusion, alors que chaque
  utilisateur consulte le RNE avec **son propre** compte INPI (ADR-003) ?
- **(c)** BODACC (publicité légale) : retirer l'extrait d'une entité restreinte (choix actuel) ou l'afficher ; le type
  d'annonce reste associé au SIREN.
- **(d)** Responsabilités Atlas / titulaire du compte INPI ; comptes **habilités R. 123-318** recevant des
  « informations confidentielles » qu'Atlas relaierait pour les entités diffusibles (non vérifié).
- **(e)** Purge et information : PDF générés, emails et push envoyés, journaux et données de préproduction antérieurs
  au correctif ; qualification éventuelle (non-respect d'une opposition ≠ violation de données art. 33 ?) ; durée de
  conservation des titres et extraits d'événements d'un favori non réévaluable (résidu §12.5.4).
- **(f)** Licence art. 2.5 → A. 123-69 : contrainte pour F-055, F-057 et tout filtre BODACC.
- **(g)** Code postal masqué par précaution (le texte ne cite que la « commune »).
- **(h)** Mode minimal : NAF, forme et dates d'un EI affichés ; alertes « champ modifié » sans valeur, plus strictes
  que nécessaire ; PM restreinte : dénomination affichée sur la fiche mais **non conservée** (favoris, alertes,
  BODACC) — lecture littérale du brief.
- **(i)** Prospection : portée de l'engagement de la doc API INPI (v3.0, §A) « à ne pas utiliser les données à des fins
  de prospection, notamment commerciale » face à la licence homologuée de 2024, qui ne le reprend pas — interdiction
  pour **toutes** les entités, ou seulement pour celles en opposition (art. R. 123-320) ? Mesures attendues contre
  l'indexation par des tiers et le téléchargement en masse (F-014, F-021). En attendant : interdiction dans les CGU,
  filtrage obligatoire des exports et connecteurs.
- **(j)** Statut absent traité comme restreint **aussi pour une personne morale** (sur-masquage si la source omet le
  champ).
- **(k)** Ré-identification par quasi-identifiants (NAF + date de création + commune) dans les petites communes en
  mode minimal ; oracle de pagination de la recherche (§12.5.3).
- **(l)** Opposabilité d'un relais RNE en retard sur Sirene (la liste d'opposition locale couvre le cas connu).
- **(m)** Purge des archives F-014 déjà téléchargées, des futurs historiques ADR-022 et caches ADR-027.

---

## 12bis. Surface agentique MCP — confinement et audit

> Doctrine canonique : **ADR-016** (sécurité & doctrine de la surface agentique). Voir aussi **ADR-011** (OAuth 2.1 + PKCE), **ADR-012/014/015** (doctrine de rapprochement et d'absence honnête héritée).

Le serveur MCP (**F-052**) est un **adapter entrant** au-dessus des use cases existants. Le consommateur n'est plus un humain qui lit, mais un agent qui interprète et agit. Quatre garde-fous structurants.

### 12bis.1 Taxonomie des scopes (lecture-d'abord, écriture explicite et bornée)

| Scope | Sens | Outils exposés (exemples) |
|---|---|---|
| `mcp:lecture-base` | Socle obligatoire — accès aux recherches et lectures non sensibles. | `search_companies`, `get_company`, `search_trademarks`, `get_trademark`, `get_company_dossier` (F-056), `get_veille_timeline` |
| `mcp:favoris.ecriture` | Mutations encadrées sur le périmètre favoris/watchlists. | `add_favorite`, `remove_favorite` |
| `mcp:veille.ecriture` | Mutations encadrées sur la veille de l'utilisateur. | `subscribe_feed_source`, `apply_veille_pack` |

**Principes** : (a) **lecture d'abord** — les écritures sont des outils séparés, sous scope explicite et **approbation humaine** ; (b) **pas d'outil omnibus** à entrée libre (le plus dangereux) — chaque outil a un **schéma d'entrée le plus étroit possible** ; (c) certains use cases sont **structurellement inatteignables** : suppression de compte, lecture/écriture de credentials INPI, gestion de mot de passe — pas exposés, point.

### 12bis.2 Confinement du contenu externe (anti-injection de prompt indirecte)

Les outils MCP retournent du **texte externe** (articles de presse, décisions de justice, observations RNE, annonces BODACC). Cette donnée est un **vecteur d'injection de prompt indirecte** : un agent qui lit le résultat peut être détourné par une consigne cachée dans le contenu.

**Doctrine** : le contenu externe est **clairement délimité comme donnée**, **jamais** exécuté ni interprété comme consigne. La parade structurelle, c'est l'**étroitesse de la surface d'écriture** — même si un agent est détourné, il ne peut pas faire de dégâts sans un outil d'écriture qu'il a le scope d'appeler.

**La doctrine voyage avec la donnée** : `MatchCandidate` n'a aucun champ « confirmé » (ADR-014), `SectionState` est explicite (ADR-015) — la sérialisation MCP **hérite gratuitement** de ces garde-fous, à condition de **ne jamais aplatir** ces champs dans le mapping et de garder le caveat **inline par item**.

### 12bis.3 Audit logging par outil

Chaque appel d'outil est tracé via Serilog (extension de la pipeline existante) :

- **Qui** : `UserId` (identité OAuth déléguée, jamais le serveur).
- **Quel outil** : nom canonique + version du `McpToolDescriptor`.
- **Quels paramètres** : SIREN consulté, dénomination cherchée, etc. (avec masquage `SensitiveDataMaskingEnricher` existant).
- **Quel résultat** : résumé (taille, état de section pour le dossier, nombre de candidats pour les matchers). Pas le contenu intégral des items externes (volume).

L'audit doit être **exportable** au compliance officer / au DPO pour analyse a posteriori.

### 12bis.4 Délégation utilisateur — les credentials ne traversent jamais

L'adapter MCP est un **OAuth Resource Server** (cf. ADR-011 — OpenIddict est le serveur d'autorisation). Validation systématique de l'**audience** du jeton (parade `token passthrough`).

Conséquence dure : les **credentials INPI** du compte de l'utilisateur (chiffrés au repos en AES-256-GCM, cf. §5) sont **déchiffrés en mémoire le temps d'une requête** et **jamais** retournés à l'agent ni exposés via un outil MCP. L'agent agit avec l'identité de l'utilisateur, jamais avec un privilège serveur plus large (parade *confused deputy*).

### 12bis.5 Garde-fous transverses

- **Descriptions d'outils versionnées et signées** — défense contre *rug pull* / poisoning de nos propres outils (un attaquant ne peut pas réécrire silencieusement une description pour la rendre malveillante).
- **Évolution du spec MCP surveillée** : la spécification 2026 est encore mouvante — une révision majeure (notamment sur les transports et les permissions) est à anticiper. À traiter comme une dépendance d'écosystème.
- **UX d'approbation humaine** : chaque outil d'écriture demande une confirmation explicite à l'utilisateur, jamais un consentement déduit.

---

## 13. Checklist par sprint

À utiliser comme **garde-fou** à chaque livraison de fonctionnalité.

### Avant chaque nouvelle feature

- [ ] Toute donnée nouvellement stockée est-elle vraiment **nécessaire** ?
- [ ] Est-ce une donnée personnelle ? Si oui, quelle base légale ?
- [ ] Est-elle chiffrée si sensible ?
- [ ] Y a-t-il une **durée de conservation** définie ?
- [ ] Cette feature touche-t-elle aux droits des personnes ?
- [ ] Est-ce qu'elle nécessite une mise à jour du registre des traitements ?

### Avant chaque push de code

- [ ] Aucun secret dans le commit (vérifié par scanner automatique)
- [ ] Aucun PII dans les logs ajoutés
- [ ] Les inputs sont validés (FluentValidation)
- [ ] Les permissions sont vérifiées (l'utilisateur a-t-il le droit ?)

### Avant chaque release

- [ ] Les dépendances ont été mises à jour (Dependabot)
- [ ] Les tests d'intégration passent
- [ ] Les headers de sécurité sont configurés
- [ ] La politique de confidentialité a-t-elle besoin d'être mise à jour ?
- [ ] Le registre des traitements a-t-il besoin d'être mis à jour ?

---

## 14. Roadmap conformité

### Avant MVP 1 (mois 0–4)

- [ ] Politique de confidentialité rédigée et publiée
- [ ] CGU rédigées et publiées
- [ ] Registre des activités de traitement initialisé
- [ ] Mécanismes techniques de base : chiffrement, hash mots de passe, JWT, HTTPS
- [ ] Implémentation des droits des personnes (accès, rectification, suppression)
- [ ] Bandeau cookies (ou choix Plausible pour éviter)
- [ ] DPAs signés avec les sous-traitants utilisés
- [ ] Liste des sous-traitants publiée

### Avant ouverture publique (entre MVP 1 et MVP 2)

- [ ] Audit de sécurité interne complet
- [ ] Pentest externe (cabinet ou freelance qualifié)
- [ ] Procédure de gestion des violations rédigée
- [ ] Plan de continuité d'activité minimal
- [ ] Revue juridique par un avocat data privacy
- [ ] Test des sauvegardes et de la restauration

### Phase de croissance (mois 6+)

- [ ] DPO désigné (interne ou externe mutualisé)
- [ ] Auto-évaluation annuelle de la conformité
- [ ] DPIA si nouveaux traitements à risque introduits
- [ ] Formation continue sur la sécurité (toi + futurs collaborateurs)
- [ ] Bug bounty si possible

---

## Ressources officielles

- **CNIL** : https://www.cnil.fr/ — autorité de contrôle française
- **Guide CNIL pour les développeurs** : https://www.cnil.fr/fr/la-cnil-publie-un-guide-rgpd-pour-les-developpeurs
- **CNIL — Outils et guides** : modèles de registre, MOOC RGPD gratuit
- **EDPB (European Data Protection Board)** : https://edpb.europa.eu/
- **ANSSI** : https://www.ssi.gouv.fr/ — recommandations sécurité françaises
- **OWASP** : https://owasp.org/ — Top 10, ASVS, cheat sheets

---

*Document évolutif. À mettre à jour à chaque évolution majeure du produit ou de la réglementation.*
