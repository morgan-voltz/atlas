# F-044 — Timeline unifiée de la veille

> **Statut** : ✅ Backend implémenté (MVP 2, 27 mai 2026). Timeline par utilisateur agrégeant abonnements libres (F-043) et packs (F-042), états par item (`FeedItemUserState` : lu / non lu / favori / archivé), filtrage par source/date/mot-clé, pagination. Endpoints `/timeline/*`. **Reste** : UI MAUI (cf. doc 06 §UI veille). PR #20.

> **Correctif (6 décembre 2026, `docs/17` §16)** : deux premiers changements d'état simultanés d'un item (`PATCH /feed/items/{id}/state`) répondaient 200 et 500 (index unique compte × item) : la requête perdante applique ses drapeaux à l'état créé par l'autre (200 chacune). Seuls les drapeaux modifiés sont écrits : des PATCH simultanés posant des drapeaux différents se cumulent, à deux comme à trois requêtes et plus, sur un état neuf comme sur un état **existant** (le *lost update* préexistant de ce dernier cas est fermé). Deux PATCH simultanés qui changent le même drapeau en sens contraires : ce drapeau garde l'une des deux valeurs.

**Description** : vue principale de la feature : une timeline chronologique inversée affichant tous les items des sources abonnées de l'utilisateur, avec filtres et tri.

**Valeur user** : l'interface où le user passe son temps. Le "Twitter de sa veille".

**Complexité** : ★★★★

**APIs externes** : aucune (consomme F-041).

**Dépendances** : F-041, F-042, F-043.

**Détails techniques** :
- UI MAUI accessible (cf. doc 06 — section UI veille)
- Pagination infinie ou par "load more"
- Marquer comme lu/non lu, favori, archivé
- Filtres : par source, par date, par mot-clé
