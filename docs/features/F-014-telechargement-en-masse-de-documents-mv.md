# F-014 — Téléchargement en masse de documents — 🟡 MVP 2 (29 mai 2026), téléchargement corrigé le 6 décembre 2026, revalidation réelle à faire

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
- Best-effort : une pièce ou un SIREN en échec — erreur métier, **ou exception inattendue du provider** (hors annulation du job) — est ignoré sans arrêter le job, et journalisé (`Warning` : SIREN, id de pièce, code d'erreur ou exception — jamais d'identifiants INPI). Une erreur d'écriture de l'archive, elle, fait échouer le job (archive inutilisable). Un bilan par SIREN est journalisé (`Information` : pièces archivées, confidentielles écartées, en échec).
- **Pièces lues en entier avant l'archive** (7 décembre 2026, docs/17 §17) : le provider remet chaque pièce en flux, borné (100 Mio, INPI muet `Inpi:TimeoutSeconds`, 300 s d'attente cumulée) ; le job la recopie d'abord dans un tampon disque (fichier temporaire supprimé à la fermeture). Une lecture interrompue — INPI muet, trop lent, plafond franchi — n'écarte que cette pièce (`Warning` : id, SIREN, octets reçus) ; l'archive ne contient jamais d'entrée tronquée. Une erreur d'écriture du tampon (disque plein) fait échouer le job, comme une erreur d'écriture de l'archive.
- **Noms d'entrées par liste blanche** (7 décembre 2026) : `[A-Za-z0-9._-]`, tout autre caractère devient `_`, sans point de tête ni de queue, 100 caractères au plus, `document.pdf` pour un nom vide — quel que soit l'OS du serveur (`Path.GetInvalidFileNameChars()`, utilisé jusque-là, ne couvre sous Linux que `\0` et `/` : un antislash ou `:` passait). Un nom de périphérique Windows (`CON`, `PRN`, `AUX`, `NUL`, `COM0`–`COM9`, `LPT0`–`LPT9` avant le premier point, casse ignorée) est préfixé de `_` : `NUL.pdf` désigne sinon le périphérique à l'extraction.
- **Job `Failed` si les échecs ne laissent rien à archiver** (aucune pièce archivée et au moins un échec) : message « Aucun document n'a pu être téléchargé depuis l'INPI (N échec(s)). » suivi de la première erreur métier rencontrée (ex. compte non habilité) — plutôt qu'une archive vide `Ready` qui passerait pour « aucun document ». Une archive vide sans aucun échec (seulement des pièces confidentielles) reste `Ready`, avec un `Warning` (c'est aussi la signature d'une valeur `confidentiality` réelle différente de la doc).
- Suivi par polling client (l'envoi push/email est repoussé à un lot ultérieur).

**Correctif du 6 décembre 2026** : jusque-là, chaque pièce était demandée à la route inexistante `companies/{siren}/attachments/{id}/download` (404 INPI) et l'échec était ignoré **silencieusement** — les archives produites étaient vides alors que le job passait `Ready`. Le job utilise désormais les routes documentées (cf. F-013), trace les pièces ignorées, et passe `Failed` quand tout a échoué. Un INPI trop lent ou un circuit ouvert (rejet du pipeline de résilience) n'est plus une exception qui faisait échouer tout le job et perdre les pièces déjà téléchargées : c'est l'échec de la seule pièce (`inpi.unavailable`).

**Reste à traiter dans un lot futur** :
- Notification push/email à la finalisation du job.
- Job récurrent de purge des archives expirées + entités `BulkDownloadJob`.
- Adapter S3 (MinIO, Wasabi, AWS) pour la prod.
- Rate limiting INPI dédié aux téléchargements (aujourd'hui : limites par défaut du `RneCompanyProvider`).
- Compteurs par job exposés à l'utilisateur (pièces archivées / confidentielles / en échec) : aujourd'hui seulement dans les journaux serveur ; un job `Ready` partiel ne dit pas ce qui manque (schéma `BulkDownloadJob` à étendre, ou rapport dans l'archive).
- **Volume vs quotas INPI** : maintenant que les téléchargements aboutissent, une grande entreprise compte ~200 pièces (RENAULT : 212) ; un job de 50 SIREN peut dépasser le quota quotidien du compte INPI de l'utilisateur (10 000 appels ou 10 000 Mo par jour, HTTP 429), et chaque 429 est rejoué par le pipeline de résilience avant d'être ignoré. Prévoir un filtre (ex. statuts à jour + N derniers bilans), un plafond de pièces par job et un arrêt propre du job sur 429. Le licencié s'engage aussi, par la licence INPI, à prévenir le téléchargement en masse non autorisé.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Chaque SIREN est d'abord lu en fiche : un SIREN hors fiche complète (diffusion restreinte, quel que soit le mode) ou
  introuvable est **exclu** de l'archive et signalé dans `LISEZMOI.txt` (SIREN seul, jamais un nom).
- Archives expirées **supprimées** par le job `bulk-archive-purge` (toutes les heures) ; `410` vérifié avant la présence
  de l'archive ; la migration du 7 décembre 2026 expire les archives existantes.
