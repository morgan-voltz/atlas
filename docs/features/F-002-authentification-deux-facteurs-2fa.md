# F-002 — Authentification deux facteurs (2FA)

> **Statut** : ✅ Implémenté (MVP 1, 27 mai 2026). TOTP RFC 6238 (Otp.NET), secret chiffré AES-256-GCM (`ICryptoService`), 10 codes de secours hashés, défi 2FA à la connexion. Endpoints `/auth/2fa/{setup,enable,disable,verify}`. WebAuthn/passkeys non couvert (futur).

**Description** : l'utilisateur peut activer un 2FA TOTP (Google Authenticator, Authy, etc.) pour sécuriser son compte.

**Valeur user** : protection contre les compromissions de mots de passe. Indispensable pour un service qui stocke des credentials INPI.

**Complexité** : ★★

**APIs externes** : aucune.

**Dépendances** : F-001.

**Détails techniques** : RFC 6238 TOTP, génération QR code, codes de secours (10 codes one-time imprimables).

**Anti-rejeu (6 décembre 2026)** : un code TOTP n'est accepté qu'une fois (RFC 6238 §5.2) — activation, défi de connexion et désactivation passent par un point de vérification unique (`TotpCodeVerifier`). Le dernier pas de temps accepté est mémorisé par compte (colonne `users.two_factor_last_accepted_step`, migration `AddTwoFactorLastAcceptedStep`) : un code dont le pas est inférieur ou égal est refusé (`users.invalid_two_factor_code`), y compris quand deux requêtes présentent le même code au même instant. Détail : `docs/17` §11.

**Codes de secours à usage unique, y compris en concurrence (6 décembre 2026)** : un code de secours n'était à usage unique qu'en séquence — lu, marqué puis enregistré, il était accepté par toutes les requêtes simultanées qui le présentaient (8 sessions sur 8). Il est désormais consommé par compare-and-set atomique en base (`UPDATE … SET used_at = … WHERE … AND used_at IS NULL`, sans migration), depuis un point d'acceptation unique (`RecoveryCodeVerifier`, verrouillé par un test d'architecture) : une seule requête l'accepte, les autres reçoivent la réponse d'un code faux (`users.invalid_two_factor_code`) et le refus est tracé en `Warning`, jamais le code. Inventaire : seul le défi de connexion (`/auth/2fa/verify`) accepte un code de secours ; `enable` et `disable` n'acceptent qu'un code TOTP. Limite connue : un utilisateur qui a perdu son application d'authentification ne peut ni désactiver ni reconfigurer son 2FA avec un code de secours (décision produit à prendre). Autres dettes relevées en revue, non corrigées : le second facteur n'est freiné que par le rate limiting par IP (aucune limite d'échecs par compte), deux activations simultanées peuvent laisser deux lots de codes valables, les codes (64 bits) sont hachés en SHA-256 sans sel, et le champ du code ouvre un pavé numérique sur mobile. Détail : `docs/17` §15.
