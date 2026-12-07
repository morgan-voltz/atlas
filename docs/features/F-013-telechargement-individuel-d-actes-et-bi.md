# F-013 — Téléchargement individuel d'actes et bilans

> **Statut** : 🟡 Backend implémenté (MVP 2, 29 mai 2026) ; **téléchargement et mapping de la liste corrigés le 6 décembre 2026** selon la documentation INPI (cf. ci-dessous) — **revalidation réelle à faire**. Extension `ICompanyDataProvider` avec `GetAttachmentsAsync` + `DownloadAttachmentAsync` (auth Bearer + retry 401 unifié dans `ExecuteAsync<T>` du `RneCompanyProvider`). Endpoints `GET /companies/{siren}/attachments` et `/attachments/{id}/download` (proxy binaire, `Results.Stream`). Entité `CompanyAttachment` (Id, Type enum `Acte`/`Bilan`/`Other`, Name, DepositedAt?, SizeBytes?, IsConfidential). Le 31 mai 2026, seule la **liste** avait été validée en réel (Bruno `90-INPI-E2E-CI` étape 12 : `GET /companies/{siren}/attachments` → 200) ; le téléchargement n'avait jamais abouti.

**Description** : depuis la fiche d'une entreprise, l'utilisateur voit la liste des actes (statuts, modifications) et bilans déposés, et peut télécharger chaque document en PDF.

**Valeur user** : usage central pour les experts-comptables et avocats — accéder rapidement aux documents juridiques d'une boîte.

**Complexité** : ★★

**APIs externes** : INPI RNE — liste `GET /api/companies/{siren}/attachments`, téléchargement `GET /api/actes/{id}/download` (actes) et `GET /api/bilans/{id}/download` (comptes annuels PDF).

**Dépendances** : F-004.

## Correctif du 6 décembre 2026 — routes et mapping selon la doc INPI

**Constat en réel** (RENAULT, SIREN 552032534) : `GET /api/companies/{siren}/attachments/{id}/download` répondait **404** pour un acte et pour un bilan pourtant renvoyés à l'instant par la liste — cette route n'existe pas. La liste comptait 212 pièces (192 actes, 20 bilans), dont **195 nommées « Document »** et **aucune confidentielle** : le mapping lisait des champs non documentés (`nom`, `confidentialite` booléen) et `typeRdd` comme une chaîne.

**Sources** (documentation technique officielle INPI, mai 2024) :

- « Accéder aux Actes d'une entreprise » v3.0 — <https://www.inpi.fr/sites/default/files/documentation%20technique%20API%20Actes%20v3.0_1.pdf>
- « Accéder aux comptes annuels PDF et saisis associés à une entreprise » v4 — <https://www.inpi.fr/sites/default/files/documentation%20technique%20API_comptes_annuels%20v4_0.pdf>

| Besoin | Route INPI (base `https://registre-national-entreprises.inpi.fr/api`) | Doc |
|---|---|---|
| Liste des pièces d'une entreprise | `GET /companies/{siren}/attachments` → `{ "actes": [], "bilans": [], "bilansSaisis": [] }` | Actes §C, Comptes annuels §C |
| Télécharger un acte (PDF) | `GET /actes/{id}/download` | Actes §D |
| Télécharger un bilan (PDF) | `GET /bilans/{id}/download` | Comptes annuels §G |
| Métadonnées unitaires (non utilisées) | `GET /actes/{id}`, `GET /bilans/{id}` | Actes §D, Comptes annuels §G |

Les deux routes de téléchargement sont isolées dans `RneCompanyProvider.DownloadRoute` (seul endroit à corriger si l'INPI les fait évoluer).

### Contrat HTTP Atlas : inchangé, résolution côté serveur

`GET /companies/{siren}/attachments/{id}/download` — l'id (issu de la liste) suffit. Le handler relit la liste INPI du SIREN, retrouve la pièce par id (comparaison ordinale), en déduit la **famille** (donc la route INPI) et applique la **règle de confidentialité** avant tout téléchargement ; le port `ICompanyDataProvider.DownloadAttachmentAsync` reçoit la `CompanyAttachment` résolue.

Alternatives écartées :

- **type dans la route ou en query** : le client pourrait transmettre un type faux (→ 404 INPI trompeur) ; la confidentialité ne reposerait plus que sur le 403 INPI ; et comme les routes INPI de téléchargement ne portent pas le SIREN, le `{siren}` de notre route deviendrait décoratif — l'API servirait de proxy vers n'importe quel document INPI par son id.
- **métadonnées unitaires** (`GET /actes/{id}`, `GET /bilans/{id}`) : même coût en appels, mais exige le type côté client et une vérification supplémentaire du SIREN.

Coût : **un appel INPI de liste en plus par téléchargement unitaire** (quota INPI : 10 000 appels ou 10 000 Mo par jour et par compte). Le bulk F-014 réutilise la liste qu'il vient de lire et n'a pas ce surcoût. La route porte donc la politique de rate limiting **`expensive`** (20 req/min/compte, audit M3, cf. docs/17), comme `report.pdf` et `POST /downloads/bulk`.

### Mapping de la liste (`RneAttachmentMapper`)

- **Collections** : `actes` → `Acte`, `bilans` → `Bilan`. `bilansSaisis` est **ignoré** : ce sont les données financières saisies (JSON), pas un PDF — le PDF du même dépôt figure dans `bilans`. **Contrat vérifié** : l'objet doit porter au moins une des collections documentées (`actes`, `bilans`, `bilansSaisis`) sous forme de tableau, et `actes` / `bilans` doivent être des tableaux lorsqu'ils sont présents. Sinon — tableau direct, `{}`, message d'erreur servi en 200, ancienne clé non documentée `comptesAnnuels` seule, `"actes": null`… — le corps est hors contrat et donne `inpi.unavailable` (502) plutôt qu'une liste vide (ou amputée) trompeuse. Un tableau vide reste « aucune pièce ».
- **Confidentialité fail-safe** : `confidentiality` est une chaîne ; seule la valeur documentée `Public` (casse et espaces ignorés) rend une pièce publique. Toute autre valeur — absente, vide, `null`, booléen, `Confidentiel`… — la rend **confidentielle** : listée avec `isConfidential: true`, **refusée en 403** au téléchargement unitaire (`companies.attachment_confidential`, décidé par Atlas sans appel de téléchargement INPI — seule la liste est relue), **exclue** du téléchargement en masse (F-014).
- **403 de l'INPI** (liste, ou téléchargement d'une pièce listée `Public`) : selon la doc (Actes §F, comptes annuels §I), « l'utilisateur authentifié n'a pas les habilitations nécessaires » → `inpi.api_access_not_allowed` (403, réparable par l'utilisateur sur data.inpi.fr), et non `companies.attachment_confidential` (réservé au refus fail-safe ci-dessus) ni `inpi.unavailable` (« réessayez plus tard » serait trompeur).
- **Pièces supprimées** : `deleted` ≠ `false` → pièce écartée de la liste (l'INPI impose au rediffuseur de supprimer ces documents), donc non téléchargeable.
- **Libellé** (`name`) :
  - acte : `libelle` (ex. « Copie des statuts mis à jour ») › `nom` › types d'acte de `typeRdd` — tableau `{ typeActe, decision? }`, ex. « Décision(s) de l'actionnaire unique — Modification(s) statutaire(s) ; Statuts mis à jour » › `nomDocument` (nom du fichier au dépôt) › « Acte ». `nom` n'est pas documenté mais l'ancien mapper le lisait en premier : les 17 libellés réels de RENAULT venaient de `nom` ou de `libelle`, on ne sait pas encore lequel — repli conservé jusqu'à la revalidation réelle ;
  - bilan : type de comptes selon `typeBilan` (`C` complets, `S` simplifiés, `K` consolidés, `B` banques, `AC` agricoles complets, `AS` agricoles simplifiés — codes de la doc comptes annuels v4 §E ; les comptes d'assurances n'y ont pas de code —, sinon « Comptes annuels ») + date de clôture, ex. « Comptes annuels complets — exercice clos le 31/12/2025 ».
- **Date** (`depositedAt`) : `dateDepot` uniquement (la date de clôture d'un bilan figure dans son libellé).

### Fichier servi

Toujours `application/pdf`, quel que soit l'en-tête INPI (absent, `application/octet-stream`, `binary/octet-stream`…), les deux routes documentées servant un PDF (« Binary File »). Le début du corps est **vérifié** : sans signature `%PDF-` dans son premier Kio (tolérance des lecteurs PDF), il n'est jamais relayé sous un nom `.pdf` — page d'erreur HTML d'un WAF, JSON d'erreur ou corps vide reçus en 200 donnent `inpi.unavailable` (502 ; pièce ignorée et journalisée par le bulk F-014). Nom déterministe `{siren}_{acte|bilan}_{dateDépôt}_{id}.pdf` (id réduit à `[A-Za-z0-9_-]`), indépendant des en-têtes INPI (non documentés) et unique par entreprise.

**Servi en flux (7 décembre 2026, docs/17 §17).** La pièce n'est plus chargée en mémoire avant `Results.Stream` : `RneCompanyProvider` la remet dès son premier Kio lu et vérifié, puis elle est lue à la demande du client, sous des bornes (`Inpi:MaxDocumentBytes` 100 Mio — un bilan de RENAULT pèse 6,4 Mo ; aucune lecture n'attend l'INPI plus de `Inpi:TimeoutSeconds` ; au plus `Inpi:DocumentTimeoutSeconds`, 300 s, d'attente cumulée de l'INPI, hors temps du client). Tant que rien n'est servi — taille annoncée au-delà du plafond, INPI muet, trop lent ou au-delà avant le premier Kio —, la réponse est un 502. Au-delà, la réponse 200 est partie : une coupure **interrompt le téléchargement** (le client constate une réponse incomplète, jamais un fichier tronqué présenté comme complet — en HTTP/1.1 et HTTP/2 ; un client HTTP/1.0, dont la réponse se termine à la fermeture de la connexion, ne distingue pas l'interruption d'une fin normale), journalisée par un seul `Warning` (route sans id, octets reçus, borne franchie), sans exception non gérée. Le transfert entier dure au plus `Inpi:MaxDocumentTransferSeconds` (30 min), **client compris** : au-delà — client qui ne lit plus ou à peine —, il est interrompu (`Warning` de l'endpoint) et la connexion INPI libérée (docs/17 §17, L6). La pièce est libérée en fin de requête même si son corps n'est jamais écrit.

### Résilience

Les appels INPI passent par le pipeline de résilience standard (audit Lot 2, Polly : délai par tentative `Inpi:TimeoutSeconds`, 4 tentatives au plus dans 4 × ce délai, circuit breaker). Un **rejet du pipeline** — délai dépassé (`TimeoutRejectedException`), circuit ouvert (`BrokenCircuitException`), limiteur saturé — est converti en `inpi.unavailable` (502) par `RneCompanyProvider` et `InpiAuthenticationProvider`, au lieu de remonter en exception (HTTP 500 au téléchargement unitaire, job F-014 entier en échec). Le délai du pipeline ne couvre que l'attente des en-têtes : depuis le 7 décembre 2026, les requêtes n'attendent plus que ceux-ci (`ResponseHeadersRead`) et la lecture du corps — liste JSON comme pièce — est bornée à part (`InpiBodyStream`, docs/17 §17) ; avant, `HttpClient` la faisait sans délai ni limite de taille (vérifié le 06/12/2026 avec un budget de 4 s : un corps qui cale après les en-têtes n'était interrompu que par l'annulation de l'appelant, à 10 s).

### Réponses illisibles (audit M10)

Un 200 au corps **illisible** — vide, page HTML d'un WAF, JSON tronqué, jeu de caractères inconnu ou non pris en charge par .NET (UTF-7), chaîne lue non décodable (octets UTF-8 invalides, surrogate UTF-16 isolé) — ou **hors contrat** (liste ci-dessus, corps sans signature `%PDF-`) donne `inpi.unavailable` (502), jamais une exception ; une chaîne non décodable rend toute la liste indisponible (fail-safe), plutôt qu'une pièce écartée ou mal libellée. Avant le 6 décembre 2026, la liste ne capturait que `JsonException` : un `charset` inconnu (`InvalidOperationException`) ou UTF-7 (`NotSupportedException`) y donnait une 500, de même qu'une chaîne non décodable, que System.Text.Json ne décode qu'au mapping (`JsonElement.GetString`). Tous les corps INPI sont lus par `InpiResponseReader`, qui journalise chaque rejet en `Warning` — opération (`GET companies/{siren}/attachments`, `GET actes/{id}/download`, `GET bilans/{id}/download` : route **sans** SIREN ni id), statut, type et taille du contenu, position de l'erreur JSON — mais jamais le corps ni le message de l'exception, qui peut en citer un extrait.

### Tests

- `RneAttachmentMapperTests` : fixtures reprises des exemples de la doc INPI (actes §C/§E, comptes annuels §C/§H) + cas fail-safe (confidentialité, `deleted`, structures hors contrat dont `{}` et `comptesAnnuels` seul, libellés `nom` et `AS`).
- `RneAttachmentsIntegrationTests` (WireMock) : route acte, route bilan, 404, 403 INPI (liste et téléchargement), pièce confidentielle (aucun appel), type inconnu, 500, corps non PDF (HTML, JSON, vide, base64), liste illisible (vide, HTML, JSON tronqué, charset inconnu ou UTF-7, libellé non décodable : Latin-1 sans charset ou sous `charset=utf-8`, surrogate isolé), `Warning` journalisé sans SIREN, id ni contenu, en-têtes de type génériques, préfixe avant `%PDF-`, ré-authentification sur 401, rejets Polly (délai, circuit ouvert ou isolé, limiteur).
- `InpiResilienceIntegrationTests` (pipeline réel câblé en DI, `Inpi:TimeoutSeconds = 1`) : téléchargement et `sso/login` plus lents que le budget → `inpi.unavailable`.
- `RneBoundedReadsIntegrationTests` (WireMock, docs/17 §17) : bilan de 6,4 Mo remis en flux avec les bornes par défaut ; pièce remise dès son premier Kio alors que l'INPI envoie encore ; annoncée au-delà du plafond → 502 ; muette avant son premier Kio → 502 ; muette après, au-delà du plafond en cours de lecture ou égrenée au-delà du budget → lecture du flux en échec (`IOException`) ; liste des pièces égrenée → 502.
- `DownloadCompanyAttachmentHandlerTests`, `BulkDownloadHandlersTests` : résolution côté serveur dans la liste du SIREN demandé, 403/404, exclusion des confidentielles du ZIP, best-effort F-014 (exceptions par pièce ou par SIREN, annulation du job non avalée, journaux).
- `CompanyAttachmentsEndpointTests` (API HTTP réelle + WireMock) : liste, téléchargement acte/bilan, 403, 404, aucune requête vers l'ancienne route, INPI trop lent → 502 (et non 500), politique `expensive` sur la route ; bilan de 6,4 Mo servi en entier ; plafond franchi avant le premier Kio ou INPI muet avant lui → 502 ; muet après → téléchargement interrompu ; bulk F-014 de bout en bout (pièces muette, trop grosse, HTML écartées, pièce complète archivée intacte) ; client qui ne lit plus coupé à la durée maximale de transfert ; journal de l'hôte capturé : une pièce muette après son premier Kio donne un seul `Warning`, aucune `Error`.
- `AttachmentStreamResultTests` (unitaires, sans hôte) : pièce copiée puis libérée, client muet coupé à la durée maximale, source coupée ou client parti → réponse interrompue sans exception, pièce libérée même si le corps n'est jamais écrit.

**Revalidation réelle à faire** :

- un acte et un bilan de RENAULT (ex. ids `6a8c2d0c78bc80869c012039` et `6a33a929f9e4b401ad07b51a`) : vérifier qu'ils arrivent en PDF binaire (signature `%PDF-`) ;
- que la liste de RENAULT compte toujours ses **20 bilans** : l'ancien mapper lisait aussi la clé non documentée `comptesAnnuels`, désormais ignorée à côté de `actes` (rien ne prouve laquelle portait les bilans réels) ;
- que les 17 libellés déjà corrects le restent et que les ~195 « Document » prennent un libellé (`libelle` / `nom` / `typeRdd` / `typeBilan`) ;
- puis un SIREN ayant des comptes confidentiels pour observer les valeurs réelles de `confidentiality`.

**Reste à traiter** :

- ~~lecture du corps hors du délai du pipeline~~ : fait le 7 décembre 2026 (`ResponseHeadersRead`, vrai streaming borné, docs/17 §17) ;
- relayer au client la taille annoncée par l'INPI (`Content-Length`) quand elle est connue — la réponse est aujourd'hui `chunked`, sans barre de progression possible, et un client HTTP/1.0 ne voit pas une interruption ; à condition de garantir que le flux ne livre jamais plus d'octets qu'annoncé (docs/17 §17) ;
- limiter le nombre de téléchargements simultanés par compte (la politique `expensive` limite le débit de requêtes, pas leur concurrence) ;
- cache court de la liste par (compte INPI, SIREN) pour économiser l'appel de liste du téléchargement unitaire.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- **Fiche lue d'abord** (politique de diffusion) : liste refusée en mode strict pour une entreprise restreinte
  (`403 companies.diffusion_restreinte`) ; en mode minimal, liste servie avec des **libellés neutres** (« Acte »,
  « Comptes annuels », « Document ») et `isDownloadable: false` ; téléchargement refusé hors **fiche complète**, avant
  tout appel de liste ou de pièce (un PDF déposé ne se caviarde pas). SIREN inconnu → `404` dès la liste.
- Coût : liste = 2 appels INPI (rate limiting `expensive` étendu à la liste), téléchargement = 3 appels.
