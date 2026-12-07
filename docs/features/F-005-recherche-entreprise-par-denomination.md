# F-005 — Recherche entreprise par dénomination

> **Statut** : ✅ Implémenté (MVP 1, 27 mai 2026), validé en réel le 31 mai 2026. `ICompanyDataProvider.SearchByNameAsync` → `PagedResult<CompanySummary>` (SIREN, dénomination, ville, NAF) ; endpoint `GET /companies?name=&page=&pageSize=` (réutilise le client RNE + cache token). Mapping des items aligné sur la doc INPI v4.0 (navigation défensive, cf. F-004). **✅ Validé en réel le 31 mai 2026** (Bruno `90-INPI-E2E-CI` : Company Search → 200, forme `PagedResult` conforme). Debouncing 300 ms côté client (MAUI, F-009).

**Description** : l'utilisateur saisit tout ou partie d'un nom d'entreprise, le système retourne une liste de résultats avec pagination.

**Valeur user** : la majorité des recherches commencent sans connaître le SIREN. Cette fonction est complémentaire de F-004.

**Complexité** : ★★

**APIs externes** : INPI RNE (`GET /companies?companyName=...`).

**Dépendances** : F-003.

**Détails techniques** :
- Debouncing côté client (300ms) pour éviter de saturer l'API.
- Pagination avec curseur (`searchAfter`).
- Affichage des résultats avec SIREN, dénomination, ville, code NAF.
- Réponse RNE 200 illisible (corps vide, page HTML, JSON tronqué, jeu de caractères inconnu ou non pris en charge, chaîne lue non décodable — UTF-8 invalide, surrogate UTF-16 isolé — dans un résultat) → `inpi.unavailable` (502) pour toute la page, comme la recherche PI, et non plus une exception (500 avant le 6 décembre 2026, audit M10) ; rejet journalisé (`Warning`, `InpiResponseReader`) sans le terme recherché, qui peut être le nom d'une personne. **Limite connue** : un JSON valide qui n'est pas un tableau (`{}`, `null`) donne encore une page vide, à l'inverse de la fiche (non-objet → 502) — à trancher au regard d'ADR-018 (indisponible ≠ vide).

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Résultats filtrés par la politique de diffusion : un **entrepreneur individuel** (ou un type de personne inconnu) en
  diffusion restreinte n'est **jamais** listé — la recherche par nom révélerait le lien nom ↔ SIREN que
  l'art. R. 123-232-1 retire ; en mode strict, aucune entité restreinte. Une personne morale restreinte (mode minimal)
  est listée avec `statutDiffusion`.
- Le filtrage porte sur la page INPI : une page peut être plus courte que `pageSize` (`totalCount` = éléments de la
  page). Résidu signalé (doc 04 §12.5.3, §12.6-k) : avec `pageSize=1`, l'appelant peut déduire qu'un résultat a été
  exclu (sans SIREN ni commune).
- Note statique des clients sous les résultats, vraie dans les deux modes (« Les entreprises en diffusion restreinte —
  dont les entrepreneurs individuels en diffusion partielle ou au statut de diffusion non communiqué — peuvent ne pas
  apparaître dans la recherche par nom. Recherchez-les par leur SIREN. »). Les deux têtes détectent un SIREN saisi
  (9 chiffres ; clé de Luhn vérifiée dans la tête Uno) et proposent l'accès direct à sa fiche. Journaux : jamais le
  terme ni un nom, seulement des compteurs.
