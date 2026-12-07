# F-042 — Catalogue de templates de veille par métier

> **Statut** : ✅ Implémenté (MVP 2, 27 mai 2026). Entité `VeillePack` versionnée (champ `Version` incrémenté à chaque évolution), `IVeillePackRepository`, enrôlement / désenrôlement utilisateur, re-sync au upgrade via `VeillePackEnrollment.Version`. Sources système rattachées au pack ; **les sources d'un pack ignorent la limite par utilisateur** des sources libres (F-043). Endpoints `/veille/packs/*`. PR #19.

> **Correctif (6 décembre 2026, `docs/17` §16)** : deux `apply` (ou `sync`) simultanés du même pack répondaient 200 et 500 (index uniques de l'inscription et des abonnements) : la requête perdante est rejouée sur l'état relu ; idempotente, elle répond 200 (`subscriptionsAdded` = 0).

**Description** : bibliothèque de "Packs de veille" pré-curés. À l'inscription ou plus tard, l'utilisateur choisit un ou plusieurs templates correspondant à son métier (Cabinet PI, Expert-comptable, Compliance, Investisseur, Veille concurrentielle B2B, etc.). Les sources sont automatiquement abonnées.

**Valeur user** : friction zéro à l'onboarding. Un user obtient une veille pertinente en 30 secondes au lieu de configurer 2 heures.

**Complexité** : ★★★

**APIs externes** : aucune (sources internes au catalogue).

**Dépendances** : F-041.

**Détails techniques** :
- Catalogue persisté en BDD avec structure `Template > Sources > FeedDetails`
- Constitué initialement à partir du document `07-flux-rss-veille.md` (cercles de pertinence)
- Versionné (un template peut évoluer, les utilisateurs choisissent s'ils synchronisent)

**Périmètre du catalogue (précisé le 6 décembre 2026, correctif F-049)** : `GET /veille/packs` n'expose que les packs **système** actifs. Depuis F-049, la table `veille_pack` contient aussi des packs créés par les utilisateurs (brouillons `Private` et packs publiés `Public`) : ils n'apparaissent jamais dans ce catalogue — les packs publiés ont leur catalogue communautaire (`GET /veille/packs/community`), un brouillon n'est visible que de son auteur. `apply` / `sync` acceptent un pack système, un pack publié ou un brouillon de l'appelant ; tout autre code répond `404 veille.veille_pack_not_found`, comme un code inconnu. Règles complètes : fiche F-049 § « Règles de visibilité » et `docs/11-api-endpoints.md`.

**Amorçage du catalogue (6 décembre 2026)** : `VeillePackSeeder` ne modifie **jamais** un pack non système. Si un pack utilisateur hérité occupe le code d'un pack du catalogue, le seeder journalise une erreur et passe au suivant — le pack système n'est pas créé tant que son code n'est pas changé dans `VeilleCatalog`. Les codes du catalogue sont des slugs bien formés et ne commencent jamais par `u-`, préfixe réservé aux packs utilisateurs (F-049) : un utilisateur ne peut plus prendre le code d'un pack système, actuel ou futur.
