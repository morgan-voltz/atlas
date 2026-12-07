# F-021 — Export CSV / Excel de résultats

> **Statut** : 🟡 MVP CSV livré (MVP 2, 29 mai 2026). Helper `Atlas.Application.Common.CsvWriter` (RFC 4180, UTF-8 + BOM, CRLF, échappement quotes/virgules/newlines). 3 endpoints d'export favoris : `GET /favorites/{companies,trademarks,patents}/export` → `text/csv` avec `Content-Disposition: attachment`. Pas de dépendance NuGet ajoutée. **Reste** : export XLSX (ClosedXML), export des résultats de recherche RNE/PI (paginé, à concevoir), export de la veille (timeline). PR #42.

**Description** : depuis une liste de résultats ou un panier, l'utilisateur exporte les données en CSV ou XLSX.

**Valeur user** : intégration avec les outils existants des utilisateurs (Excel, Google Sheets, CRM).

**Complexité** : ★★

**APIs externes** : aucune.

**Dépendances** : F-005.

**Détails techniques** : bibliothèque ClosedXML ou EPPlus pour Excel.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Export des favoris entreprise : colonne `Dénomination` = nom validé (vide pour une entreprise restreinte, non
  évaluée ou de la liste d'opposition locale) ; `Cache-Control: no-store`. Tout **nouvel export** (F-066, exports de
  recherche) passe par la vue de la politique de diffusion. **Prospection** : aucune finalité de prospection n'est
  présumée permise — la doc API INPI signale l'engagement du licencié « à ne pas utiliser les données à des fins de
  prospection, notamment commerciale » et des mesures contre le téléchargement en masse, portée soumise à l'avis
  juridique (doc 04 §1.3, §12.6-i) ; a minima, les entités en opposition à la prospection en sont toujours exclues
  (inconnu = opposition présumée).
