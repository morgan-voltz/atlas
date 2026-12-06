# F-020 — Notifications push mobiles (et desktop)

> **Statut** : ✅ Backend complet (29 mai 2026), client MAUI restant. **Toutes les plateformes push** sont livrées : **FCM** (Android + Web Push) JWT RS256, **APNs** (iOS + macOS) JWT ES256 HTTP/2, **WNS** (Windows desktop) OAuth2 `client_credentials` + Toast XML. Architecture : interface interne `IPlatformPushDispatcher` + `CompositeNotificationDispatcher` qui fan-out vers tous les adapters configurés en parallèle, avec isolation des erreurs. Cleanup auto des tokens morts (FCM : 404 / UNREGISTERED ; APNs : 410 / BadDeviceToken ; WNS : 410 / 404). Bascule DI : ≥ 1 plateforme configurée → composite ; aucune → `LoggingNotificationDispatcher` (dev). Ports + endpoints (28 mai) : entité `DeviceRegistration`, port `INotificationDispatcher`, API `POST/DELETE/GET /devices`. **Reste** : client MAUI (récupération du token natif par plateforme + `POST /devices` au démarrage).

> **Correctif (6 décembre 2026, `docs/17` §12)** : `POST /devices` avec un token encore enregistré par un **autre** compte (autre compte connecté sur l'appareil) répondait 500 (index unique sur le token). Le token appartient désormais au compte connecté : l'ancien enregistrement est supprimé (l'appareil ne reçoit plus les notifications de l'ancien compte) et un nouveau est créé, sans rien reprendre de l'ancien ; la réponse est celle d'un premier enregistrement (rien ne révèle que le token était connu). La suppression est ensembliste : pas de 500 si l'ancien enregistrement disparaît pendant la requête. Modèle de confiance : posséder le token vaut preuve de présence sur l'appareil (un token divulgué permet de détacher l'appareil d'un compte et d'y faire afficher les notifications d'un autre).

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
