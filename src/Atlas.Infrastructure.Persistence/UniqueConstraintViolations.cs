using System.Collections.Frozen;
using Atlas.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Atlas.Infrastructure.Persistence;

/// <summary>
/// Reconnaît, dans un enregistrement refusé, la violation d'un index unique (SQLSTATE 23505,
/// <c>unique_violation</c>) et la rattache à sa <see cref="UniqueConstraint"/> du domaine d'après le nom de l'index
/// violé (<see cref="PostgresException.ConstraintName"/>). Seul endroit qui connaît Npgsql pour cela : le domaine et
/// l'application ne manipulent que la règle d'unicité (<c>docs/17</c> §16).
/// </summary>
internal static class UniqueConstraintViolations
{
    /// <summary>
    /// Index uniques du schéma (noms générés par EF Core, <c>IX_{table}_{colonnes}</c>, figés par les migrations) →
    /// règle du domaine. Exhaustif dans les deux sens, verrouillé par test contre la base migrée : un index unique
    /// ajouté sans entrée ici fait échouer la CI, ce qui oblige à décider comment ses courses sont traduites.
    /// </summary>
    internal static readonly FrozenDictionary<string, UniqueConstraint> ByIndexName =
        new Dictionary<string, UniqueConstraint>(StringComparer.Ordinal)
        {
            ["IX_users_email"] = UniqueConstraint.UserEmail,
            ["IX_accounts_user_id"] = UniqueConstraint.AccountUserId,
            ["IX_refresh_tokens_token_hash"] = UniqueConstraint.RefreshTokenHash,
            ["IX_inpi_credentials_user_id"] = UniqueConstraint.InpiCredentialsUserId,
            ["IX_company_favorites_user_id_siren"] = UniqueConstraint.CompanyFavoriteUserSiren,
            ["IX_trademark_favorites_user_id_deposit_number"] = UniqueConstraint.TrademarkFavoriteUserDepositNumber,
            ["IX_patent_favorites_user_id_publication_number"] = UniqueConstraint.PatentFavoriteUserPublicationNumber,
            ["IX_company_favorite_snapshots_user_id_siren"] = UniqueConstraint.CompanyFavoriteSnapshotUserSiren,
            ["IX_favorite_events_user_id_external_id"] = UniqueConstraint.FavoriteEventUserExternalId,
            ["IX_device_registrations_token"] = UniqueConstraint.DeviceRegistrationToken,
            ["IX_feed_source_url"] = UniqueConstraint.FeedSourceUrl,
            ["IX_feed_item_source_id_content_hash"] = UniqueConstraint.FeedItemSourceContentHash,
            ["IX_feed_item_user_state_user_id_feed_item_id"] = UniqueConstraint.FeedItemUserStateUserItem,
            ["IX_feed_item_favorite_matches_user_id_feed_item_id_siren"] =
                UniqueConstraint.FeedItemFavoriteMatchUserItemSiren,
            ["IX_veille_subscription_user_id_source_id"] = UniqueConstraint.VeilleSubscriptionUserSource,
            ["IX_veille_pack_code"] = UniqueConstraint.VeillePackCode,
            ["IX_veille_pack_enrollment_user_id_pack_id"] = UniqueConstraint.VeillePackEnrollmentUserPack,
            ["IX_veille_pack_like_user_id_veille_pack_id"] = UniqueConstraint.VeillePackLikeUserPack,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Vrai si l'enregistrement a été refusé par un index unique connu : <paramref name="constraint"/> est sa règle et
    /// <paramref name="indexName"/> son nom. Faux pour toute autre cause (autre SQLSTATE, contrainte inconnue — clé
    /// primaire comprise —, échec sans exception du fournisseur comme une ligne disparue).
    /// </summary>
    public static bool TryResolve(DbUpdateException exception, out UniqueConstraint constraint, out string indexName)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } name }
                && ByIndexName.TryGetValue(name, out constraint))
            {
                indexName = name;
                return true;
            }
        }

        constraint = default;
        indexName = string.Empty;
        return false;
    }
}
