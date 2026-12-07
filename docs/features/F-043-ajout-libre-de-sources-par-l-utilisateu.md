# F-043 — Ajout libre de sources par l'utilisateur

> **Statut** : ✅ Implémenté (MVP 2, 27 mai 2026). Entité `VeilleSubscription`, port `IFeedSubscriptionPolicy` (limite par utilisateur configurable + blocklist d'hôtes + anti-SSRF Lot 2a), endpoints `POST /veille/subscriptions`, `DELETE /veille/subscriptions/{id}`, `GET /veille/subscriptions`. PR #18.

> **Correctif (6 décembre 2026, `docs/17` §12)** : la longueur de l'URL (≤ 2048) est vérifiée aussi sur sa forme normalisée, celle qui est enregistrée (`/` ajouté à un chemin vide…) : une URL de 2048 caractères passait la validation puis échouait en base (500, après le fetch de validation) ; désormais 400 `veille.invalid_feed_source` avant tout fetch.

> **Correctif (6 décembre 2026, `docs/17` §16)** : ajouts simultanés — la même URL nouvelle par deux comptes n'est stockée qu'une fois et les deux y sont abonnés (201 chacun : la requête perdante s'abonne à la source de l'autre, sans second fetch) ; la même source deux fois par un compte donne 201 puis `409 veille.already_subscribed` (auparavant : 500).

**Description** : l'utilisateur peut ajouter manuellement n'importe quel flux RSS / Atom. Le système valide la source (parsing test) et l'intègre à son abonnement.

**Valeur user** : indispensable pour les power users et les cas particuliers non couverts par les templates.

**Complexité** : ★★

**APIs externes** : la source RSS fournie par l'utilisateur.

**Dépendances** : F-041.

**Détails techniques** :
- Validation : test de fetch, parsing, vérification taille raisonnable
- Modération : bibliothèque d'URLs interdites (sources de spam, contenu manifestement illégal)
- Limite de sources par compte : configurable selon le plan (illimité en self-hosted, limite en hébergé selon offre)
