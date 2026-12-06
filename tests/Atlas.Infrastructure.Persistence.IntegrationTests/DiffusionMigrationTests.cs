using Atlas.Domain.Companies;
using Atlas.Domain.Downloads;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Migration <c>ApplyDiffusionPolicyToStoredData</c> (doc 04 §12.5) sur une base séparée, peuplée avec des données
/// <b>antérieures au correctif</b> : noms de favoris envoyés par le client, clichés nominatifs, mentions, événements
/// orphelins, archive F-014 prête. Tout doit revenir à l'état « non évalué », sans attendre le job nocturne.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DiffusionMigrationTests(PostgresFixture fixture)
{
    private const string PreviousMigration = "20261206202053_AddTwoFactorLastAcceptedStep";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Stored_data_written_before_the_fix_is_reset_to_not_evaluated()
    {
        string connectionString = await CreateDatabaseAsync();
        await using (AtlasDbContext context = CreateContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        }

        Siren followed = Siren.Create("000000018").Value;
        Siren removed = Siren.Create("000000026").Value;
        User user = NewUser();
        FeedSource source = FeedSource.Create(
            "Source", $"https://mig.test/{Guid.NewGuid():N}/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now).Value!;
        FeedItem item = FeedItem.Create(source.Id, "ZZSENTINELLE ouvre", "https://mig.test/1", null, Now, null, Now);
        FavoriteEvent kept = FavoriteEvent.Record(
            user.Id, followed, FavoriteEventType.RneChanged, "Mise à jour de ZZSENTINELLE", "Champ modifié : NafCode.", Now);
        FavoriteEvent orphan = FavoriteEvent.Record(
            user.Id, removed, FavoriteEventType.BodaccPublished, "BODACC : Vente — ZZORPHELIN", "Commerçant", Now, "A-1");
        BulkDownloadJob bulk = BulkDownloadJob.Request(user.Id, [followed.Value], Now, TimeSpan.FromDays(365));
        bulk.MarkAsReady("bulk/legacy.zip", Now);

        // Schéma de la migration précédente : seuls les clichés ont changé, ils sont insérés en SQL.
        await using (AtlasDbContext context = CreateContext(connectionString))
        {
            await context.Users.AddAsync(user);
            await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, followed, "ZZSENTINELLE", Now));
            await context.FeedSources.AddAsync(source);
            await context.FeedItems.AddAsync(item);
            await context.FeedItemFavoriteMatches.AddAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, followed, "ZZSENTINELLE", Now));
            await context.FavoriteEvents.AddRangeAsync(kept, orphan);
            await context.BulkDownloadJobs.AddAsync(bulk);
            await context.SaveChangesAsync();

            foreach (Siren siren in new[] { followed, removed })
            {
                await context.Database.ExecuteSqlAsync($"""
                    INSERT INTO company_favorite_snapshots
                        (id, user_id, siren, denomination, forme_juridique, naf_code, adresse_line, dirigeants_hash, captured_at)
                    VALUES ({Guid.NewGuid()}, {user.Id.Value}, {siren.Value}, 'ZZSENTINELLE', '1000', '4322A',
                            '12 RUE ZZRUE', 'ABCDEF', {Now.AddDays(-3)})
                    """);
            }
        }

        await using (AtlasDbContext context = CreateContext(connectionString))
        {
            await context.Database.MigrateAsync();
        }

        await using AtlasDbContext check = CreateContext(connectionString);
        (await check.CompanyFavorites.SingleAsync(f => f.UserId == user.Id)).NameSnapshot.Should().BeNull();
        CompanyFavoriteSnapshot snapshot = await check.CompanyFavoriteSnapshots.SingleAsync(s => s.UserId == user.Id);
        snapshot.Siren.Should().Be(followed, "le cliché orphelin est supprimé");
        snapshot.IdentityWithheld.Should().BeTrue();
        snapshot.Denomination.Should().BeNull();
        snapshot.AdresseLine.Should().BeNull();
        snapshot.DirigeantsHash.Should().BeEmpty();
        snapshot.FormeJuridique.Should().Be("1000");
        snapshot.NafCode.Should().Be("4322A");
        snapshot.EvaluatedAt.Should().Be(Now.AddDays(-3));
        (await check.FeedItemFavoriteMatches.CountAsync()).Should().Be(0);
        (await check.FavoriteEvents.Select(e => e.Id).ToListAsync()).Should().Equal(kept.Id);
        (await check.BulkDownloadJobs.SingleAsync(j => j.Id == bulk.Id)).IsExpired(DateTimeOffset.UtcNow).Should().BeTrue();
    }

    private async Task<string> CreateDatabaseAsync()
    {
        string database = $"atlas_diffusion_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(fixture.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {database}";
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(fixture.GetConnectionString()) { Database = database }.ConnectionString;
    }

    private static AtlasDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<AtlasDbContext>().UseNpgsql(connectionString).Options);

    private static User NewUser()
    {
        EmailAddress email = EmailAddress.Create($"mig-{Guid.NewGuid():N}@example.com").Value!;
        User user = User.Register(UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }
}
