# F-003 — Connexion d'un compte INPI à son profil

> **Statut** : ✅ Implémenté (MVP 1, 27 mai 2026). Test de connexion via `IInpiAuthenticationProvider` (`POST /sso/login` RNE), credentials chiffrés AES-256-GCM (`ICryptoService`, jamais loggés), statut Active/Invalid. Endpoints `/inpi/connection` (POST/GET/DELETE). Cache court du token RNE + ré-authentification sur 401 : livrés avec F-004 (`RneCompanyProvider`). **6 décembre 2026** : le jeton obtenu par le test de connexion alimente désormais ce cache (`InpiTokenCache`, clé `inpi:token:{username}`, partagé entre `InpiAuthenticationProvider` et `RneCompanyProvider`) — la liaison d'un compte puis sa première requête RNE ne coûtent plus qu'**un** `sso/login` au lieu de deux. Le test de connexion lui-même n'est jamais servi depuis le cache (identifiants toujours réellement vérifiés).

> **Correctif (6 décembre 2026, `docs/17` §16)** : deux `POST /inpi/connection` simultanés d'un compte encore sans identifiants répondaient 204 et 500 (index unique : un jeu d'identifiants par compte) : la seconde est rejouée sur l'état relu et remplace les identifiants de la première (204 chacune), sans second appel à l'INPI.

**Description** : depuis ses paramètres, l'utilisateur fournit ses identifiants INPI (email + mot de passe). Le système teste la connexion, stocke les credentials chiffrés, et marque le compte comme "actif".

**Valeur user** : sans ça, aucune fonction métier ne peut être utilisée. C'est le pont entre l'identité utilisateur SaaS et la capacité à appeler l'INPI.

**Complexité** : ★★★

**APIs externes** : INPI RNE (test de connexion).

**Dépendances** : F-001.

**Détails techniques** :
- Chiffrement des credentials en AES-256-GCM avec une clé dérivée du mot de passe utilisateur (ou idéalement une clé spécifique stockée dans un KMS type Azure Key Vault, AWS Secrets Manager, ou Vault).
- Test de connexion en appelant `/sso/login` du RNE.
- Stockage du token JWT obtenu en cache court (expiration du JWT moins 1 min ; repli 1h si le JWT n'expose pas `exp`), y compris celui du test de connexion.
- Refresh automatique lorsque le token approche de l'expiration (entrée de cache expirée → nouveau `sso/login`) ou sur 401.
- Réponse `sso/login` 200 inexploitable — corps vide, page HTML, JSON tronqué ou non décodable, jeu de caractères inconnu ou non pris en charge (UTF-7), ou sans `token` — → `inpi.unavailable` (502), jamais une exception : avant le 6 décembre 2026, un corps illisible faisait répondre **500** à `POST /inpi/connection` comme à toute requête RNE à authentifier (audit M10, `docs/17`). Le rejet est journalisé (`Warning`, `InpiResponseReader`) sans le corps : ni jeton ni identifiants dans les logs.
