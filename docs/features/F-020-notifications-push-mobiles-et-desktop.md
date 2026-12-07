# F-020 — Notifications push mobiles (et desktop)

> **Statut** : ✅ Backend complet (29 mai 2026), client MAUI restant. **Toutes les plateformes push** sont livrées : **FCM** (Android + Web Push) JWT RS256, **APNs** (iOS + macOS) JWT ES256 HTTP/2, **WNS** (Windows desktop) OAuth2 `client_credentials` + Toast XML. Architecture : interface interne `IPlatformPushDispatcher` + `CompositeNotificationDispatcher` qui fan-out vers tous les adapters configurés, l'un après l'autre (ils partagent le `DbContext` de la portée — cf. correctif du 6 décembre ci-dessous), avec isolation des erreurs. Cleanup auto des tokens morts (FCM : 404 / UNREGISTERED ; APNs : 410 / BadDeviceToken ; WNS : 410 / 404). Bascule DI : ≥ 1 plateforme configurée → composite ; aucune → `LoggingNotificationDispatcher` (dev). Ports + endpoints (28 mai) : entité `DeviceRegistration`, port `INotificationDispatcher`, API `POST/DELETE/GET /devices`. **Reste** : client MAUI (récupération du token natif par plateforme + `POST /devices` au démarrage).

> **Correctif (6 décembre 2026, `docs/17` §12)** : `POST /devices` avec un token encore enregistré par un **autre** compte (autre compte connecté sur l'appareil) répondait 500 (index unique sur le token). Le token appartient désormais au compte connecté : l'ancien enregistrement est supprimé (l'appareil ne reçoit plus les notifications de l'ancien compte) et un nouveau est créé, sans rien reprendre de l'ancien ; la réponse est celle d'un premier enregistrement (rien ne révèle que le token était connu). La suppression est ensembliste : pas de 500 si l'ancien enregistrement disparaît pendant la requête. Modèle de confiance : posséder le token vaut preuve de présence sur l'appareil (un token divulgué permet de détacher l'appareil d'un compte et d'y faire afficher les notifications d'un autre).

> **Correctif sécurité (6 décembre 2026, `docs/17` §14)** : (1) **SSRF / fuite du jeton WNS** — un ChannelUri n'est accepté (`POST /devices`, `400 validation.failed` sinon) et n'est contacté qu'en `https` sur `notify.windows.com` ou l'un de ses sous-domaines (règle Microsoft), hôte en ASCII, sans IP littérale, port exotique ni identifiants ; auparavant, toute URL absolue recevait le toast et le jeton d'accès WNS du serveur. Le token APNs doit être hexadécimal (il est inséré dans le chemin de l'envoi). Les lignes antérieures non conformes sont supprimées au premier envoi, sans requête. (2) **Clients HTTP** — un client nommé par usage : enregistrés sous un même nom, les dispatchers partageaient leur configuration et, avec FCM et APNs configurés, l'envoi FCM était adressé à `api.push.apple.com` avec le jeton OAuth Google : aucun push Android n'aboutissait (et un 404 en retour supprimait l'appareil Android). Chaque client n'émet que vers les hôtes de son service et ne suit aucune redirection. (3) **Concurrence** — dispatchers appelés l'un après l'autre : en parallèle sur le même `DbContext`, seule la première plateforme était servie (exception de concurrence d'EF Core). Un échec ou un délai dépassé sur un appareil ou une plateforme n'empêche pas les suivants ; seule l'annulation demandée par l'appelant interrompt la diffusion. (4) **Journaux** — plus de journalisation HTTP par défaut sur les clients du push (elle écrivait l'URI, dont le token APNs) : hôte, statut et durée seulement.
> **Correctif (6 décembre 2026, `docs/17` §16)** : le même token envoyé deux fois en parallèle (ou par deux comptes au même instant) répondait 200 et 500 (index unique sur le token) : la requête perdante est rejouée sur l'état relu — « touch » de l'enregistrement gagnant (même `id`) s'il est au même compte, transfert sinon.

**Description** : alertes envoyées en push sur l'app mobile MAUI en complément des emails. Étendu pour couvrir aussi le desktop (Windows / macOS).

**Valeur user** : immédiateté de l'information.

**Complexité** : ★★★

**APIs externes** : Firebase Cloud Messaging (Android), APNs (iOS).

**Dépendances** : F-009, F-019.

---

### Amendement (7 décembre 2026) — politique de diffusion (ADR-030, doc 04 §12.5)

- Payload push d'un changement de favori : titre au **nom validé** ou au SIREN, changements sans valeurs pour une
  entreprise restreinte ; l'adaptateur de repli (`LoggingNotificationDispatcher`) ne journalise que le type et le SIREN
  (jamais titre ni corps).
