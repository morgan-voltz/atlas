# F-013 — Téléchargement individuel d'actes et bilans

> **Statut** : 🟡 Backend implémenté (MVP 2, 29 mai 2026) ; **téléchargement et mapping de la liste corrigés le 6 décembre 2026** selon la documentation INPI (cf. ci-dessous) — **revalidation réelle à faire**. Extension `ICompanyDataProvider` avec `GetAttachmentsAsync` + `DownloadAttachmentAsync` (auth Bearer + retry 401 unifié dans `ExecuteAsync<T>` du `RneCompanyProvider`). Endpoints `GET /companies/{siren}/attachments` et `/attachments/{id}/download` (proxy binaire, `Results.Stream`). Entité `CompanyAttachment` (Id, Type enum `Acte`/`Bilan`/`Other`, Name, DepositedAt?, SizeBytes?, IsConfidential). Le 31 mai 2026, seule la **liste** avait été validée en réel (Bruno `90-INPI-E2E-CI` étape 12 : `GET /companies/{siren}/attachments` → 200) ; le téléchargement n'avait jamais abouti.

**Description** : depuis la fiche d'une entreprise, l'utilisateur voit la liste des actes (statuts, modifications) et bilans déposés, et peut télécharger chaque document en PDF.

**Valeur user** : usage central pour les experts-comptables et avocats — accéder rapidement aux documents juridiques d'une boîte.

**Complexité** : ★★

**APIs externes** : INPI RNE — liste `GET /api/companies/{siren}/attachments`, téléchargement `GET /api/actes/{id}/download` (actes) et `GET /api/bilans/{id}/download` (comptes annuels PDF).

**Dépendances** : F-004.

## Correctif du 6 décembre 2026 — routes et mapping selon la doc INPI

**Constat en réel** (RENAULT, SIREN 552032534) : `GET /api/companies/{siren}/attachments/{id}/download` répondait **404** pour un acte et pour un bilan pourtant renvoyés à l'instant par la liste — cette route n'existe pas. La liste comptait 212 pièces (192 actes, 20 bilans), dont **195 nommées « Document »** et **aucune confidentielle** : le mapping lisait des champs inexistants (`nom`, `confidentialite` booléen) et `typeRdd` comme une chaîne.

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

Coût : **un appel INPI de liste en plus par téléchargement unitaire** (quota INPI : 10 000 appels ou 10 000 Mo par jour et par compte). Le bulk F-014 réutilise la liste qu'il vient de lire et n'a pas ce surcoût.

### Mapping de la liste (`RneAttachmentMapper`)

- **Collections** : `actes` → `Acte`, `bilans` → `Bilan`. `bilansSaisis` est **ignoré** : ce sont les données financières saisies (JSON), pas un PDF — le PDF du même dépôt figure dans `bilans`. Les formes non documentées (tableau direct, `comptesAnnuels`) ne sont plus acceptées : un corps hors contrat donne `inpi.unavailable` (502) plutôt qu'une liste vide trompeuse (un tableau vide reste « aucune pièce »).
- **Confidentialité fail-safe** : `confidentiality` est une chaîne ; seule la valeur documentée `Public` (casse et espaces ignorés) rend une pièce publique. Toute autre valeur — absente, vide, `null`, booléen, `Confidentiel`… — la rend **confidentielle** : listée avec `isConfidential: true`, **refusée en 403** au téléchargement unitaire (`companies.attachment_confidential`, sans aucun appel INPI), **exclue** du téléchargement en masse (F-014). Un 403 de l'INPI au téléchargement produit la même erreur.
- **Pièces supprimées** : `deleted` ≠ `false` → pièce écartée de la liste (l'INPI impose au rediffuseur de supprimer ces documents), donc non téléchargeable.
- **Libellé** (`name`) :
  - acte : `libelle` (ex. « Copie des statuts mis à jour ») › types d'acte de `typeRdd` — tableau `{ typeActe, decision? }`, ex. « Décision(s) de l'actionnaire unique — Modification(s) statutaire(s) ; Statuts mis à jour » › `nomDocument` (nom du fichier au dépôt) › « Acte » ;
  - bilan : type de comptes selon `typeBilan` (`C` complets, `S` simplifiés, `K` consolidés, `B` banques, `AC` agricoles complets, sinon « Comptes annuels ») + date de clôture, ex. « Comptes annuels complets — exercice clos le 31/12/2025 ».
- **Date** (`depositedAt`) : `dateDepot` uniquement (la date de clôture d'un bilan figure dans son libellé).

### Fichier servi

`application/pdf` (un `application/octet-stream` de l'INPI est normalisé) ; nom déterministe `{siren}_{acte|bilan}_{dateDépôt}_{id}.pdf` (id réduit à `[A-Za-z0-9_-]`), indépendant des en-têtes INPI (non documentés) et unique par entreprise.

### Tests

- `RneAttachmentMapperTests` : fixtures reprises des exemples de la doc INPI (actes §C/§E, comptes annuels §C/§H) + cas fail-safe (confidentialité, `deleted`, structures hors contrat).
- `RneAttachmentsIntegrationTests` (WireMock) : route acte, route bilan, 404, 403 INPI, pièce confidentielle (aucun appel), type inconnu, 500, `octet-stream`, ré-authentification sur 401.
- `DownloadCompanyAttachmentHandlerTests`, `BulkDownloadHandlersTests` : résolution côté serveur, 403/404, exclusion des confidentielles du ZIP.
- `CompanyAttachmentsEndpointTests` (API HTTP réelle + WireMock) : liste, téléchargement acte/bilan, 403, 404, aucune requête vers l'ancienne route.

**Revalidation réelle à faire** : un acte et un bilan de RENAULT (ex. ids `6a8c2d0c78bc80869c012039` et `6a33a929f9e4b401ad07b51a`), puis un SIREN ayant des comptes confidentiels pour observer les valeurs réelles de `confidentiality`.
