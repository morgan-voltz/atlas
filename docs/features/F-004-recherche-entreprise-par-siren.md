# F-004 — Recherche entreprise par SIREN

> **Statut** : ✅ **Validé en réel le 31 mai 2026** (compte INPI habilité, suite Bruno `90-INPI-E2E-CI` : Company Detail RENAULT → 200, SIREN + dénomination corrects). Implémenté (MVP 1, 27 mai 2026). Value object `Siren` (Luhn), port `ICompanyDataProvider`, adapter `RneCompanyProvider` (`GET /companies/{siren}`, token Bearer mis en cache + ré-auth sur 401), endpoint `GET /companies/{siren}`. **Mapping aligné sur la doc technique INPI v4.0** : navigation JSON **défensive** (`RneCompanyMapper`) — chemins documentés en primaire (`identite.denomination`, `entreprise.activitePrincipale.codeNAF`, `entreprise.adresseEntreprise`, `indicateurDiffusionINSEE`) + variantes en repli ; **dirigeants désormais mappés** (`composition.pouvoirs`). L'auth `/sso/login` est confirmée conforme. **Reste** : confirmation par un **appel authentifié réel** (compte INPI requis) — la navigation défensive dé-risque l'écart de schéma.

**Description** : l'utilisateur saisit un numéro SIREN (9 chiffres) et consulte la fiche complète de l'entreprise : identité, adresse, dirigeants, code NAF, activité, observations, établissements (le cas échéant).

**Valeur user** : c'est la fonction de base, l'équivalent du "search bar" d'un outil de recherche entreprise. Sans ça, le produit n'existe pas.

**Complexité** : ★★

**APIs externes** : INPI RNE (`GET /companies/{siren}`).

**Dépendances** : F-003.

**Détails techniques** :
- Validation SIREN côté Core (Luhn algorithm, format 9 chiffres).
- Mapping de la réponse JSON RNE vers le modèle de domaine `Company`.
- Gestion des champs absents (certaines entreprises n'ont pas tous les champs renseignés).
- Respect du statut de diffusion (cf. amendement du 7 décembre 2026 ci-dessous : « O » seul diffusible, fail-closed).
- Réponse RNE 200 inexploitable — corps vide, page HTML, JSON tronqué, jeu de caractères inconnu ou non pris en charge (UTF-7), chaîne lue par le mapping non décodable (octets UTF-8 invalides, comme un texte Latin-1 servi sans charset ; surrogate UTF-16 isolé), ou valeur JSON qui n'est pas un objet — → `inpi.unavailable` (502). Avant le 6 décembre 2026, un corps illisible levait une exception : **500** sur `GET /companies/{siren}` (et `report.pdf`, F-022), et interruption du job de rafraîchissement des favoris (F-017/F-019) — audit M10, `docs/17`. Rejet journalisé (`Warning`, `InpiResponseReader`) avec la route `GET companies/{siren}`, sans le SIREN ni le contenu (dirigeants = données personnelles). Verrouillé de bout en bout par `CompanyUnreadableInpiResponseTests` (API HTTP réelle + WireMock).
- **Limite connue** : tout objet JSON est accepté comme fiche. Un `{}` ou un objet d'erreur servi en 200 (`{"code":500,"message":"…"}`) donne une fiche « (dénomination non disponible) » sans forme juridique, NAF, adresse ni dirigeants — et le job des favoris y voit un changement : alerte, puis seconde alerte au retour de la vraie fiche. Exiger un contrat minimal (objet `formality`, `siren` égal au SIREN demandé) suppose de le valider d'abord contre l'INPI réel — à trancher avec la limite analogue de la recherche (F-005) au regard d'ADR-018.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Statut lu **fail-closed** : seul « O » est diffusible ; « P », « N », absent ou inconnu = diffusion restreinte
  (le flag `diffusionINSEE = "N"` seul ne suffisait plus : l'INSEE a converti « N » en « P »). Chemins lus :
  `formality.diffusionINSEE`, racine, `formality.content`, `indicateurDiffusionINSEE` de l'entité — le plus restrictif
  l'emporte. Type de personne (`typePersonne`, blocs `personnePhysique`/`personneMorale`, forme juridique de
  catégorie 1) et opposition à la prospection (`diffusionCommerciale`) lus aussi.
- Fiche servie **par la politique de diffusion** (`DiffusionPolicy`, liste blanche) : bloc `diffusion` (statut, niveau,
  type de personne, `maskedFields`, capacités), `denomination` nullable, `isDiffusible` déprécié (doc 11). Mode minimal
  (défaut) : identité, adresse précise et dirigeants d'un EI masqués, adresse précise d'une personne morale masquée ;
  mode strict : SIREN et statut seuls.
- La dénomination absente vaut désormais `null` (plus de libellé « (dénomination non disponible) »). **Limite connue
  mise à jour** : un `{}` servi en 200 donne une fiche au statut **inconnu**, donc masquée (fail-closed) ; le job des
  favoris y voit encore un changement de forme ou d'activité (alerte **sans valeurs**), puis un second au retour de la
  vraie fiche.
- Tests : `RneCompanyMapperDiffusionTests`, `RneDiffusionAdapterTests` (forme du JSON de l'incident, « O »/« N »/« P »/
  absent/`null`), `DiffusionPolicyTests`, `DiffusionPartielleNoLeakTests`.
