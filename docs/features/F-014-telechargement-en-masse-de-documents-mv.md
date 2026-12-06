# F-014 — Téléchargement en masse de documents — ✅ MVP 2 (29 mai 2026), téléchargement corrigé le 6 décembre 2026

**Description** : l'utilisateur sélectionne plusieurs entreprises (via une liste de SIREN, jusqu'à 50) et lance un téléchargement groupé de tous leurs bilans/actes, livré sous forme d'archive ZIP avec une arborescence par SIREN.

**Valeur user** : automatisation d'une tâche fastidieuse pour les cabinets traitant des dizaines d'entreprises.

**Complexité** : ★★★★

**APIs externes** : INPI RNE (liste `GET /api/companies/{siren}/attachments`, puis `GET /api/actes/{id}/download` ou `GET /api/bilans/{id}/download` par pièce — cf. F-013).

**Dépendances** : F-013.

**Implémentation** :
- Endpoints `POST /downloads/bulk`, `GET /downloads/bulk/{id}`, `GET /downloads/bulk/{id}/archive`.
- Job Hangfire `BulkDownloadJob.RunAsync(jobId)` enfilé après la création du job en base. Idempotent : si le job est déjà finalisé, no-op.
- Limite : 50 SIREN par job, validés en amont (Luhn) avant enqueue.
- Stockage temporaire via port `IFileStorage` (adapter `LocalFileStorage` filesystem ; clé `bulk/{jobId:N}.zip`).
- TTL d'archive : 24h. Status renvoie `410 Gone` après expiration.
- Par SIREN : une lecture de la liste des pièces, puis un téléchargement par pièce **publique**, transmise au provider avec sa famille (route acte ≠ route bilan). Arborescence `{siren}/{siren}_{acte|bilan}_{dateDépôt}_{id}.pdf`.
- **Pièces confidentielles exclues** (fail-safe F-013 : toute confidentialité INPI autre que `Public`, y compris absente) ; pièces supprimées à la source absentes de la liste.
- Best-effort : une pièce ou un SIREN en échec est ignoré sans arrêter le job, et journalisé (`Warning` : SIREN, id de pièce, code d'erreur — jamais d'identifiants INPI).
- Suivi par polling client (l'envoi push/email est repoussé à un lot ultérieur).

**Correctif du 6 décembre 2026** : jusque-là, chaque pièce était demandée à la route inexistante `companies/{siren}/attachments/{id}/download` (404 INPI) et l'échec était ignoré **silencieusement** — les archives produites étaient vides alors que le job passait `Ready`. Le job utilise désormais les routes documentées (cf. F-013) et trace les pièces ignorées.

**Reste à traiter dans un lot futur** :
- Notification push/email à la finalisation du job.
- Job récurrent de purge des archives expirées + entités `BulkDownloadJob`.
- Adapter S3 (MinIO, Wasabi, AWS) pour la prod.
- Rate limiting INPI dédié aux téléchargements (aujourd'hui : limites par défaut du `RneCompanyProvider`).
- **Volume vs quotas INPI** : maintenant que les téléchargements aboutissent, une grande entreprise compte ~200 pièces (RENAULT : 212) ; un job de 50 SIREN peut dépasser le quota quotidien du compte INPI de l'utilisateur (10 000 appels ou 10 000 Mo par jour, HTTP 429), et chaque 429 est rejoué par le pipeline de résilience avant d'être ignoré. Prévoir un filtre (ex. statuts à jour + N derniers bilans), un plafond de pièces par job et un arrêt propre du job sur 429. Le licencié s'engage aussi, par la licence INPI, à prévenir le téléchargement en masse non autorisé.
