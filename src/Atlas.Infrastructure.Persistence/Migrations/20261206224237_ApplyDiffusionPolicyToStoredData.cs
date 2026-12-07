using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Atlas.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Politique de diffusion appliquée aux données déjà stockées (doc 04 §12.5), sans attendre le premier
    /// rafraîchissement nocturne : remise à zéro ponctuelle, exécutée une seule fois au déploiement (migration).
    /// Avant le correctif, rien ne distinguait un nom de favori envoyé par le client d'un nom validé, ni un cliché
    /// capturé sans politique : tout est ramené à l'état « non évalué », que le job <c>favorite-refresh</c> revalide.
    /// <list type="number">
    /// <item>Clichés F-019 : colonnes <c>identity_withheld</c> et <c>evaluated_at</c> ; orphelins supprimés ; identité
    /// des clichés hérités retenue (forme juridique et activité restent suivies, l'identité revient sans alerte).</item>
    /// <item>Noms de favoris hérités retirés (jamais validés côté serveur).</item>
    /// <item>Mentions de veille supprimées (calculées depuis ces noms) : le matching les recalcule.</item>
    /// <item>Événements de favoris retirés supprimés ; les autres restent, neutralisés à la lecture tant que le nom
    /// n'est pas revalidé, puis réécrits par le job pour une entreprise restreinte.</item>
    /// <item>Archives F-014 déjà produites (sans politique) expirées : plus servies, supprimées par le job de purge.</item>
    /// </list>
    /// Les effacements de données ne sont pas réversibles : <see cref="Down"/> ne retire que les colonnes.
    /// </summary>
    public partial class ApplyDiffusionPolicyToStoredData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "evaluated_at",
                table: "company_favorite_snapshots",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<bool>(
                name: "identity_withheld",
                table: "company_favorite_snapshots",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // 1. Clichés : dernière évaluation connue = capture ; orphelins supprimés ; identité héritée retenue.
            migrationBuilder.Sql("UPDATE company_favorite_snapshots SET evaluated_at = captured_at;");
            migrationBuilder.Sql(
                """
                DELETE FROM company_favorite_snapshots s
                WHERE NOT EXISTS (
                    SELECT 1 FROM company_favorites f WHERE f.user_id = s.user_id AND f.siren = s.siren);
                """);
            migrationBuilder.Sql(
                """
                UPDATE company_favorite_snapshots
                SET denomination = NULL, adresse_line = NULL, dirigeants_hash = '', identity_withheld = TRUE;
                """);

            // 2. Noms de favoris hérités : non validés, retirés jusqu'à leur revalidation par le job nocturne.
            migrationBuilder.Sql("UPDATE company_favorites SET name_snapshot = NULL;");

            // 3. Mentions de veille calculées depuis ces noms : supprimées, recalculées par le matching.
            migrationBuilder.Sql("DELETE FROM feed_item_favorite_matches;");

            // 4. Événements d'un favori retiré (orphelins) : supprimés.
            migrationBuilder.Sql(
                """
                DELETE FROM favorite_events e
                WHERE NOT EXISTS (
                    SELECT 1 FROM company_favorites f WHERE f.user_id = e.user_id AND f.siren = e.siren);
                """);

            // 5. Archives F-014 produites sans politique : expirées (410), supprimées par le job de purge.
            migrationBuilder.Sql(
                "UPDATE bulk_download_jobs SET expires_at = LEAST(expires_at, now()) WHERE archive_key IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "evaluated_at",
                table: "company_favorite_snapshots");

            migrationBuilder.DropColumn(
                name: "identity_withheld",
                table: "company_favorite_snapshots");
        }
    }
}
