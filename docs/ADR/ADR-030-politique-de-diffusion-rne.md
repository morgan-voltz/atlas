## ADR-030 — Politique de diffusion des données RNE (diffusion partielle)

**Statut** : ✅ Accepté
**Date** : 7 décembre 2026
**Amende** : **ADR-012** (réutilisation des données de dirigeants), **ADR-013** (substrat de surveillance), **ADR-022**
(historisation bi-temporelle), **ADR-023** (extraction documentaire), **ADR-024** (graphe d'écosystème), **ADR-027**
(cache client offline) — notes d'amendement datées dans chacun.
**Référence opérationnelle** : `docs/04-securite-rgpd.md` §12.5 (règles détaillées) et §12.6 (avis juridique requis).

### Contexte

Le 6 décembre 2026, la fiche d'un **entrepreneur individuel (EI) en diffusion partielle** a été servie nominativement
par Atlas (fiche et rapport PDF : dénomination = nom de la personne). Causes :

1. l'adaptateur INPI ne restreignait que `diffusionINSEE == "N"`, et seulement sur le premier chemin JSON présent,
   alors que l'INSEE a converti « N » en « P » (diffusion partielle) et qu'un statut absent passait pour diffusible ;
2. aucune sortie hors fiche (recherche, pièces, PDF, favoris, alertes F-019, BODACC, mentions de veille, timeline,
   journaux, clients) ne consultait le statut ; un nom envoyé par le client était conservé comme nom de favori.

Cadre retenu (sources dans docs/04 §1.3) :

- **C. com. R. 123-232-1** : sur opposition d'une personne physique, la mise à disposition de son identité est
  « limitée à l'identifiant au sein du répertoire et à la commune » (al. 2) ; pour le siège ou un établissement, à
  l'identifiant, la dénomination, le nom commercial, l'enseigne et la commune (al. 3).
- **INSEE** (page « statut de diffusion », 01/12/2026) : EI — ni nom, prénoms, pseudonyme, enseigne, nom commercial,
  adresse exacte, géolocalisation ; « les autres informations concernant l'unité légale restent diffusées » ;
  personne morale — seule l'adresse exacte ; « il est de votre responsabilité de tenir compte du statut de diffusion
  le plus récent ».
- **Doc API RNE INPI v3.0** : pour une entreprise non diffusible, « un rediffuseur ne peut donc pas les rediffuser
  même si elles sont publiées par le Registre National des Entreprises ».
- **Licence RNE INPI homologuée** (CRPA L. 323-2, D. 323-2-2) : données personnelles (art. 3), source et date
  (art. 2.4), critères de recherche de l'art. A. 123-69 (art. 2.5), responsabilité du réutilisateur (art. 4.3-4.4),
  sanctions (art. 5.1). Ce n'est **pas** la Licence Ouverte Etalab.

Décision de Morgan (06/12/2026) : **variante minimale par défaut, fail-closed, bascule stricte par configuration**.

### Décision

**1. Lecture fail-closed du statut** (adaptateur INPI). Seul « O » est diffusible ; « P » et « N » valent diffusion
partielle ; absent, vide, non textuel ou inconnu = **`Inconnu`, traité comme restreint** et journalisé. Plusieurs
chemins JSON sont lus (`formality.diffusionINSEE`, racine, `formality.content`, indicateur historique de l'entité) et
**la valeur la plus restrictive l'emporte**. Le type de personne est lu de `typePersonne`, des blocs
`personnePhysique`/`personneMorale` et de la forme juridique (catégorie 1) ; un seul indice de personne physique
suffit, et un type **inconnu est traité comme une personne physique**. `diffusionCommerciale = false` devient
`OppositionProspection`.

**2. Une politique unique** (`DiffusionPolicy`, Application) décide du **niveau** :

| Statut \ (mode, type) | Minimale, Morale | Minimale, Physique ou Inconnu | Stricte |
|---|---|---|---|
| Diffusible | FicheComplete | FicheComplete | FicheComplete |
| Partielle ou Inconnu | AdresseMasquee | IdentiteMasquee | SirenSeul |

et produit la **seule vue** exposable (`UniteLegaleDiffusable`), recopiée **champ par champ par liste blanche**, avec
les champs masqués et les capacités (liste des pièces, téléchargement, rapport). Un **lecteur unique**
(`DiffusableCompanyReader`) est le seul type de l'Application qui interroge le RNE ; seuls lui et la politique voient
`UniteLegale`/`CompanySummary` — règle verrouillée par les tests d'architecture.

**3. Données conservées indépendantes du mode.** Seule une entité **diffusible** garde son identité dans ce qui est
stocké (nom de favori, cliché F-019, titres d'événements, mentions de veille) ; pour une entité restreinte, quel que
soit le mode ou le type, rien d'identifiant n'est conservé (forme juridique et activité restent suivies, sans valeurs
dans les alertes — et sans alerte du tout pour une entité réduite à son SIREN, mode strict). Une bascule Minimale ↔
Stricte ne laisse donc **rien à purger** et ne crée pas d'alerte parasite.

**3 bis. Une évaluation « restreinte » vaut pour tous les suiveurs.** Le lecteur unique note chaque SIREN dont il produit
une fiche restreinte (« SIREN observés restreints ») ; en fin de requête ou de job (comportement MediatR), ces SIREN
sont retenus pour **tous** leurs suiveurs : nom validé retiré, identité du cliché retenue, événements neutralisés,
mentions supprimées (`StoredIdentityWithholder`, enregistrement suiveur par suiveur). Un passage « O » → « P » vu par
une fiche, par le job nocturne d'un autre utilisateur ou par un téléchargement en masse n'attend ni 03:00, ni la
réévaluation de chaque suiveur avec son propre compte INPI. Un échec de cette retenue ne fait jamais échouer la
lecture : le job nocturne la refait.

**4. Nom de favori validé côté serveur.** Jamais un nom envoyé par le client ; relu à l'ajout, réévalué chaque nuit
(`FavoriteDiffusionReconciler`) ; `null` pour une entité restreinte ou **non réévaluable** (compte INPI absent ou
refusé, SIREN introuvable, INPI indisponible depuis plus de 7 jours). Les écrivains des données dérivées nominatives
sont énumérés et verrouillés par un test d'architecture (lecture d'IL).

**5. Remise à zéro au déploiement** (migration `ApplyDiffusionPolicyToStoredData`, exécutée une fois) : noms hérités
retirés, identité des clichés retenue, mentions et orphelins supprimés, archives F-014 expirées — pas de fenêtre
pendant laquelle une donnée héritée serait prise pour validée.

**6. Gardes de lecture** en défense en profondeur : mentions servies seulement pour un favori suivi au nom validé
(Accueil, puces, règles F-046) ; événement d'un SIREN sans nom validé affiché neutre dans la timeline.

**7. Liste d'opposition locale** (`Diffusion:SirensRestreints`, variable d'environnement, jamais commitée) : force la
diffusion partielle d'un SIREN, au niveau d'une personne physique, quel que soit le JSON — relais RNE en retard sur
Sirene, opposition adressée directement à Atlas ; le type de personne exposé reste celui lu au registre. Appliquée aux
données conservées **au démarrage**, avant toute requête et tout job (un échec empêche le démarrage) ; en défense en
profondeur, un SIREN de la liste n'a jamais de nom validé à la lecture. Son contenu n'est jamais journalisé (sa
taille seulement).

**8. Mode configurable, fail-safe.** `Diffusion:Mode` = `Minimale` (défaut) | `Stricte` ; toute autre valeur (vide,
numérique, combinée, faute de frappe) **bloque le démarrage** ; le mode est journalisé au démarrage.

**9. Journaux** : jamais un nom, une adresse, un dirigeant ni un extrait BODACC d'une entité restreinte ; le SIREN est
admis (identifiant que la loi laisse diffuser). Enrichisseur de masquage étendu ; adaptateurs de repli assainis.

### Alternatives écartées

- **Strict par défaut** : plus sûr juridiquement si la phrase INPI s'impose, mais retire NAF, forme et dates qu'INSEE
  dit diffusables ; gardé comme bascule de configuration en attendant l'avis juridique (docs/04 §12.6-a).
- **Masquage côté client** : le client (WASM, desktop) est décompilable et ne doit recevoir aucune donnée restreinte.
- **Contrôles ad hoc par handler** : c'est l'état antérieur ; sans point unique, chaque nouvelle sortie oubliait le
  statut. Remplacés par la politique, le lecteur unique et les tests d'architecture.
- **Colonnes de statut sur le favori** (niveau, date d'évaluation) : inutiles une fois les données conservées rendues
  indépendantes du mode ; seule la date d'évaluation est portée par le cliché (borne des échecs transitoires).
- **Remise à zéro manuelle** (déclenchement Hangfire à la main) : oubliable ; remplacée par la migration. Le tableau de
  bord Hangfire n'est d'ailleurs exposé qu'en développement.
- **Attendre le job nocturne** pour appliquer une restriction aux données conservées : jusqu'à 24 h d'exposition d'une
  opposition (7 jours si l'INPI d'un suiveur est indisponible) ; remplacé par la retenue de fin de requête (3 bis) et
  l'application de la liste d'opposition au démarrage.
- **Ensemble en mémoire de « SIREN restreints observés » avec durée de vie**, consulté par chaque lecture : perdu au
  redémarrage, propre à chaque instance, et laisse l'identité en base ; écarté au profit d'une retenue persistée.

### Conséquences

- Contrat HTTP : `denomination` nullable, bloc `diffusion`, `statutDiffusion` des résultats, `isDiffusible` déprécié,
  `isDownloadable` par pièce, nom de favori ignoré, nouveau code `companies.diffusion_restreinte` (403) ; liste des
  pièces précédée de la fiche (404 sur SIREN inconnu, 2 appels INPI) ; téléchargement unitaire = 3 appels INPI.
- Une lecture de fiche restreinte (`GET /companies/{siren}`, rapport, pièces, ajout de favori) **écrit** en fin de
  requête : retrait des noms et identités conservés des suiveurs (3 bis). Effet de bord voulu, idempotent, borné aux
  SIREN effectivement restreints.
- Toute **nouvelle sortie** (MCP F-052, API publique F-028, exports F-021/F-066, CRM F-037, webhooks F-038, watchlists
  F-053, vue 360 F-056, présence de nom F-060/F-061, Sirene F-024, historique ADR-022, cache ADR-027, extraction
  ADR-023, graphe ADR-024) passe par la vue de la politique ; aucune finalité de prospection n'est présumée permise
  (engagement de la doc INPI soumis à l'avis juridique, docs/04 §12.6-i) et, a minima, les entités en opposition en
  sont exclues (inconnu = opposition présumée).
- **Statut par établissement** (Sirene) : non lu aujourd'hui ; le jour où Atlas affiche des établissements, le statut
  de l'établissement s'applique en plus de celui de l'unité légale (le plus restrictif l'emporte).
- Dette : date de dernière mise à jour INPI non affichée (licence art. 2.4) ; pagination de la recherche approximative
  (une page filtrée peut être plus courte que demandé, docs/04 §12.5).
- **Avant fusion** : vérification du JSON réel par Morgan (procédure docs/04 §12.5) ; canaris Bruno RENAULT.
