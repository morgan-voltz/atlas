# F-007 — Vue détaillée d'une marque

> **Statut** : 🟡 Implémenté (MVP 1, 27 mai 2026) — à valider contre l'API réelle. `TrademarkDetail` (déposant, dates, statut, type, classes de Nice via `NiceClassification`), `TrademarkImage` ; endpoints `GET /trademarks/{depositNumber}` et `GET /trademarks/{depositNumber}/image` (proxy binaire). Réutilise l'adapter PI de F-006 (`GET /marques/notice/{id}`, `GET /marques/image/{id}`). **Limites** : mêmes réserves best-effort que F-006 (contrat PI supposé). La **notice** (`GET /marques/notice/{id}`) n'a pas pu être validée en réel le 31 mai 2026 car la **recherche** (F-006) est bloquée (mai : 405 sur `search` ; depuis le 29/06/2026 : auth refusée par la passerelle 1.2.0, mot de passe passerelle à réinitialiser — cf. F-006) et ne fournit donc pas de `depositNumber` à enchaîner. À revérifier une fois F-006 corrigé. Tests via WireMock (notice + image).

**Description** : depuis un résultat de recherche, l'utilisateur ouvre la fiche détaillée d'une marque (notice complète, classes Nice, image/logo si disponible).

**Valeur user** : la valeur d'une recherche marque est dans le détail (qui possède quoi, depuis quand, pour quels produits/services).

**Complexité** : ★★

**APIs externes** : INPI PI (`GET /marques/notice/{id}`, `GET /marques/image/{id}`).

**Dépendances** : F-006.

**Robustesse** : notice PI 200 illisible (corps vide, page HTML, JSON tronqué ou non décodable, jeu de caractères inconnu ou non pris en charge) ou `null` → `inpi.unavailable` (502), journalisé (`Warning`, `InpiResponseReader`) sans le numéro de dépôt ni le contenu ; une entrée `null` dans `classes` est ignorée. Avant le 6 décembre 2026, un corps illisible levait une exception : 500 sur `GET /trademarks/{depositNumber}` (audit M10, `docs/17`).

**Image servie (7 décembre 2026, `docs/17` §17)** : le `Content-Type` INPI était relayé sans contrôle — une page HTML de WAF reçue en 200 aurait été servie en `text/html` depuis l'origine de l'API. `GET /trademarks/{depositNumber}/image` n'accepte plus que JPEG, PNG, GIF, WebP, BMP et TIFF : type annoncé **et** signature (nombre magique) vérifiés, image servie sous le type de sa signature, 10 Mio au plus (`Inpi:MaxImageBytes`) ; sinon `inpi.unavailable` (502) et `Warning` « hors contrat » sans contenu. Un 204 de l'INPI donne `trademarks.image_not_found` (404). La requête d'image annonce ces seuls types (`Accept`) au lieu de `application/json`. ⚠️ Formats et en-tête à revalider avec l'API PI réelle : une image servie sous un type absent de la liste (`application/octet-stream`…) serait refusée. Les notices sont lues sous plafond (64 Mio) et délai (`Inpi:TimeoutSeconds`), et un rejet du pipeline de résilience (délai, circuit ouvert), qui remontait en 500, donne aussi 502.
