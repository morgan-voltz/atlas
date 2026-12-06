namespace Atlas.Domain.Common;

/// <summary>
/// Règle d'unicité portée par un index unique de la base, nommée côté domaine. Une seule instance de l'API ne peut pas
/// garantir seule ces règles : deux requêtes concurrentes passent toutes deux le contrôle préalable (« vérifier puis
/// insérer ») et c'est l'index qui tranche à l'enregistrement. <see cref="IUnitOfWork.TrySaveChangesAsync"/> rend la
/// règle violée quand l'appelant l'attendait, pour qu'il réponde comme son contrôle préalable (409, succès idempotent
/// ou nouvel essai sur l'état relu) au lieu d'une erreur 500 (<c>docs/17</c> §16).
/// </summary>
/// <remarks>
/// Recense <b>tous</b> les index uniques du modèle (clés primaires exclues : identifiants générés, jamais vérifiés
/// avant insertion). La correspondance avec les noms d'index est tenue par la persistance et verrouillée par test dans
/// les deux sens : un index unique ajouté sans valeur ici, ou une valeur sans index, fait échouer la CI. Commence à 1 :
/// <c>default</c> ne désigne aucune règle.
/// </remarks>
public enum UniqueConstraint
{
    /// <summary>Un compte par email (normalisé).</summary>
    UserEmail = 1,

    /// <summary>Un <c>Account</c> par utilisateur.</summary>
    AccountUserId,

    /// <summary>Empreinte d'un refresh token (jeton aléatoire : aucune vérification préalable).</summary>
    RefreshTokenHash,

    /// <summary>Un jeu d'identifiants INPI par compte.</summary>
    InpiCredentialsUserId,

    /// <summary>Une entreprise (SIREN) en favori une seule fois par compte.</summary>
    CompanyFavoriteUserSiren,

    /// <summary>Une marque (numéro de dépôt) en favori une seule fois par compte.</summary>
    TrademarkFavoriteUserDepositNumber,

    /// <summary>Un brevet (numéro de publication) en favori une seule fois par compte.</summary>
    PatentFavoriteUserPublicationNumber,

    /// <summary>Un instantané RNE par favori entreprise (compte × SIREN), job <c>favorite-refresh</c>.</summary>
    CompanyFavoriteSnapshotUserSiren,

    /// <summary>Un événement par annonce externe et par compte (index partiel), job <c>bodacc-polling</c>.</summary>
    FavoriteEventUserExternalId,

    /// <summary>Un token push n'appartient qu'à un enregistrement d'appareil, tous comptes confondus.</summary>
    DeviceRegistrationToken,

    /// <summary>Une source de veille par URL canonique (sources partagées entre comptes).</summary>
    FeedSourceUrl,

    /// <summary>Un item par contenu (empreinte) et par source, job <c>feed-polling</c>.</summary>
    FeedItemSourceContentHash,

    /// <summary>Un état (lu, favori, archivé) par compte et par item de veille.</summary>
    FeedItemUserStateUserItem,

    /// <summary>Une mention par compte, item et SIREN (étape <c>favorite-matching</c> de <c>feed-polling</c>).</summary>
    FeedItemFavoriteMatchUserItemSiren,

    /// <summary>Un abonnement par compte et par source de veille.</summary>
    VeilleSubscriptionUserSource,

    /// <summary>Un code par pack de veille (packs système et utilisateurs).</summary>
    VeillePackCode,

    /// <summary>Une inscription par compte et par pack de veille.</summary>
    VeillePackEnrollmentUserPack,

    /// <summary>Un like par compte et par pack de veille.</summary>
    VeillePackLikeUserPack,
}
