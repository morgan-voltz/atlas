using System.Data.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Downloads;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.IntellectualProperty;
using Atlas.Domain.Notifications;
using Atlas.Domain.Search;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Valide l'effacement RGPD (F-012) : la suppression d'un utilisateur cascade sur toutes ses données.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class UserCascadeDeleteTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 5, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Deleting_user_cascades_to_all_related_data()
    {
        EmailAddress email = EmailAddress.Create($"gdpr-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(UserId.New(), email, PasswordHash.FromHash("stored"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddAsync(user);
            await context.Accounts.AddAsync(Account.Create(AccountId.New(), user.Id, Now));
            await context.RefreshTokens.AddAsync(
                RefreshToken.Issue(RefreshTokenId.New(), user.Id, "hash-" + Guid.NewGuid().ToString("N"), Now, TimeSpan.FromDays(30)));
            await context.InpiCredentials.AddAsync(InpiCredentials.Create(user.Id, "enc-u", "enc-p", Now));
            await context.SearchHistory.AddAsync(
                SearchHistoryEntry.Record(user.Id, SearchType.CompanyBySiren, "552032534", Now));

            // Données de veille (F-041 à F-044) : doivent aussi être effacées (RGPD art. 17).
            FeedSource source = FeedSource.Create("Src", $"https://x.test/{Guid.NewGuid():N}", FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now).Value!;
            FeedItem item = FeedItem.Create(source.Id, "Titre", "https://x.test/a", "r", Now, null, Now);
            VeillePack pack = VeillePack.Create($"pack-{Guid.NewGuid():N}", "Pack", "desc", Now).Value!;
            await context.FeedSources.AddAsync(source);
            await context.FeedItems.AddAsync(item);
            await context.VeillePacks.AddAsync(pack);
            await context.VeilleSubscriptions.AddAsync(VeilleSubscription.Create(user.Id, source.Id, Now));
            await context.VeillePackEnrollments.AddAsync(VeillePackEnrollment.Create(user.Id, pack.Id, pack.Version, Now));
            await context.FeedItemUserStates.AddAsync(FeedItemUserState.Create(user.Id, item.Id, Now));

            // Favoris d'entreprises (F-017) : également effacés par cascade RGPD.
            Siren siren = Siren.Create("552032534").Value;
            await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, siren, "Renault", Now));

            // Snapshot favori (F-019) + device push (F-020) : également cascadés.
            UniteLegale snap = new(
                siren, "Renault", "SAS", null, null, null, StatutDiffusion.Diffusible, TypePersonne.Morale, null, []);
            await context.CompanyFavoriteSnapshots.AddAsync(CompanyFavoriteSnapshot.Capture(user.Id, snap, Now));
            await context.DeviceRegistrations.AddAsync(
                DeviceRegistration.Register(user.Id, DevicePlatform.FcmAndroid, $"tok-{Guid.NewGuid():N}", "Pixel", Now));

            // Mentions de favoris dans la timeline (F-047) : cascade aussi.
            await context.FeedItemFavoriteMatches.AddAsync(
                FeedItemFavoriteMatch.Create(item.Id, user.Id, siren, "Renault", Now));

            // Événements de favoris (F-047 volet 2) : cascade aussi.
            await context.FavoriteEvents.AddAsync(FavoriteEvent.Record(
                user.Id, siren, FavoriteEventType.RneChanged, "Mise à jour de Renault", "Adresse modifiée.", Now));

            // Favoris PI (F-018) : marques + brevets.
            await context.TrademarkFavorites.AddAsync(
                TrademarkFavorite.Mark(user.Id, new DepositNumber("4567890"), "Nike", Now));
            await context.PatentFavorites.AddAsync(
                PatentFavorite.Mark(user.Id, PublicationNumber.FromTrustedValue("FR3045678B1"), "Système de freinage", Now));

            // Jobs de téléchargement en masse (F-014) : cascade aussi.
            await context.BulkDownloadJobs.AddAsync(
                BulkDownloadJob.Request(user.Id, ["552032534"], Now, TimeSpan.FromHours(24)));

            await context.SaveChangesAsync();
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await new UserRepository(context).DeleteAsync(user.Id, CancellationToken.None);
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await context.Users.CountAsync(u => u.Id == user.Id)).Should().Be(0);
            (await context.Accounts.CountAsync(a => a.UserId == user.Id)).Should().Be(0);
            (await context.RefreshTokens.CountAsync(t => t.UserId == user.Id)).Should().Be(0);
            (await context.InpiCredentials.CountAsync(c => c.UserId == user.Id)).Should().Be(0);
            (await context.SearchHistory.CountAsync(e => e.UserId == user.Id)).Should().Be(0);
            (await context.VeilleSubscriptions.CountAsync(s => s.UserId == user.Id)).Should().Be(0);
            (await context.VeillePackEnrollments.CountAsync(en => en.UserId == user.Id)).Should().Be(0);
            (await context.FeedItemUserStates.CountAsync(st => st.UserId == user.Id)).Should().Be(0);
            (await context.CompanyFavorites.CountAsync(f => f.UserId == user.Id)).Should().Be(0);
            (await context.CompanyFavoriteSnapshots.CountAsync(s => s.UserId == user.Id)).Should().Be(0);
            (await context.DeviceRegistrations.CountAsync(d => d.UserId == user.Id)).Should().Be(0);
            (await context.FeedItemFavoriteMatches.CountAsync(m => m.UserId == user.Id)).Should().Be(0);
            (await context.FavoriteEvents.CountAsync(e => e.UserId == user.Id)).Should().Be(0);
            (await context.TrademarkFavorites.CountAsync(f => f.UserId == user.Id)).Should().Be(0);
            (await context.PatentFavorites.CountAsync(f => f.UserId == user.Id)).Should().Be(0);
            (await context.BulkDownloadJobs.CountAsync(j => j.UserId == user.Id)).Should().Be(0);
        }
    }

    [Fact]
    public async Task Deleting_user_decrements_likes_count_of_the_packs_they_liked()
    {
        // F-049 : la cascade FK efface les likes du compte (veille_pack_like) ; le compteur dénormalisé
        // veille_pack.likes_count des packs qu'il aimait doit suivre, sinon il reste gonflé à jamais.
        User author = NewUser("auteur");
        User leaver = NewUser("partant");
        User stayer = NewUser("restant");
        VeillePack likedByBoth = PublishedPack(author, "u-aime-par-deux");
        VeillePack likedByLeaverOnly = PublishedPack(author, "u-aime-par-un");
        VeillePack authoredByLeaver = PublishedPack(leaver, "u-pack-du-partant");

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddRangeAsync(author, leaver, stayer);
            await context.VeillePacks.AddRangeAsync(likedByBoth, likedByLeaverOnly, authoredByLeaver);
            await context.SaveChangesAsync();
            await LikeAsync(context, likedByBoth, leaver, stayer);
            await LikeAsync(context, likedByLeaverOnly, leaver);
            await LikeAsync(context, authoredByLeaver, stayer);
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await new UserRepository(context).DeleteAsync(leaver.Id, CancellationToken.None);
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await LikesCountAsync(context, likedByBoth)).Should().Be(1, "seul le like du compte restant subsiste");
            (await context.VeillePackLikes.CountAsync(like => like.VeillePackId == likedByBoth.Id)).Should().Be(1);
            (await LikesCountAsync(context, likedByLeaverOnly)).Should().Be(0);
            (await context.VeillePackLikes.CountAsync(like => like.UserId == leaver.Id)).Should().Be(0);
            (await context.VeillePacks.CountAsync(pack => pack.Id == authoredByLeaver.Id))
                .Should().Be(0, "les packs du compte supprimé partent avec lui (cascade)");
        }
    }

    [Fact]
    public async Task Likes_decrement_is_rolled_back_when_the_user_deletion_fails()
    {
        // Atomicité : le décrément et l'effacement sont dans la même transaction. On fait échouer l'effacement
        // APRÈS le décrément (trigger de test refusant la suppression des comptes « refus-suppression-* ») :
        // le compteur ne doit pas avoir bougé.
        User author = NewUser("auteur");
        User leaver = NewUser("refus-suppression");
        VeillePack pack = PublishedPack(author, "u-rollback");

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddRangeAsync(author, leaver);
            await context.VeillePacks.AddAsync(pack);
            await context.SaveChangesAsync();
            await LikeAsync(context, pack, leaver);
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "CREATE FUNCTION test_refuse_suppression_compte() RETURNS trigger LANGUAGE plpgsql "
                + "AS $$ BEGIN RAISE EXCEPTION 'suppression de compte refusée (test)'; END $$;");
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER test_refuse_suppression_compte BEFORE DELETE ON users FOR EACH ROW "
                + "WHEN (OLD.email LIKE 'refus-suppression-%') EXECUTE FUNCTION test_refuse_suppression_compte();");
        }

        try
        {
            await using (AtlasDbContext context = fixture.CreateContext())
            {
                Func<Task> deletion = () => new UserRepository(context).DeleteAsync(leaver.Id, CancellationToken.None);
                await deletion.Should().ThrowAsync<DbException>();
            }

            await using (AtlasDbContext context = fixture.CreateContext())
            {
                (await LikesCountAsync(context, pack)).Should().Be(1, "le décrément est annulé avec l'effacement échoué");
                (await context.Users.CountAsync(user => user.Id == leaver.Id)).Should().Be(1);
                (await context.VeillePackLikes.CountAsync(like => like.UserId == leaver.Id)).Should().Be(1);
            }
        }
        finally
        {
            await using AtlasDbContext context = fixture.CreateContext();
            await context.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER IF EXISTS test_refuse_suppression_compte ON users; "
                + "DROP FUNCTION IF EXISTS test_refuse_suppression_compte();");
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task Concurrent_deletions_of_the_same_account_decrement_likes_count_only_once(int concurrentDeletions)
    {
        // Double clic, rejeu client après un délai dépassé : plusieurs suppressions du même compte, validées avant
        // l'effacement, s'exécutent en même temps. Une seule doit décrémenter : chaque décrément en trop retirerait
        // du compteur le like d'un AUTRE utilisateur (classement du catalogue communautaire faussé).
        User author = NewUser("auteur");
        User leaver = NewUser("partant");
        User[] stayers = [NewUser("restant"), NewUser("restant"), NewUser("restant")];
        VeillePack pack = PublishedPack(author, "u-concurrence");

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddRangeAsync([author, leaver, .. stayers]);
            await context.VeillePacks.AddAsync(pack);
            await context.SaveChangesAsync();
            await LikeAsync(context, pack, [leaver, .. stayers]);
        }

        // Une transaction tierce tient la ligne du pack (comme un like concurrent d'un autre compte) : toutes les
        // suppressions démarrent avant que l'une d'elles ne valide. Sans verrou sur la ligne du compte, chaque UPDATE
        // bloqué sur le pack réévaluait ensuite la ligne avec son propre instantané (READ COMMITTED), où le like du
        // compte existe encore : un décrément par suppression.
        await using AtlasDbContext lockHolder = fixture.CreateContext();
        await using IDbContextTransaction packLock = await lockHolder.Database.BeginTransactionAsync();
        await lockHolder.VeillePacks
            .Where(candidate => candidate.Id == pack.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(held => held.LikesCount, held => held.LikesCount));

        Task[] deletions = Enumerable.Range(0, concurrentDeletions)
            .Select(_ => Task.Run(async () =>
            {
                await using AtlasDbContext context = fixture.CreateContext();
                await new UserRepository(context).DeleteAsync(leaver.Id, CancellationToken.None);
            }))
            .ToArray();

        (await WaitForLockWaitersAsync(concurrentDeletions))
            .Should().BeTrue("toutes les suppressions doivent attendre un verrou avant la libération du pack");
        await packLock.CommitAsync();
        await Task.WhenAll(deletions);

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await context.Users.CountAsync(user => user.Id == leaver.Id)).Should().Be(0);
            int remainingLikes = await context.VeillePackLikes.CountAsync(like => like.VeillePackId == pack.Id);
            remainingLikes.Should().Be(stayers.Length);
            (await LikesCountAsync(context, pack))
                .Should().Be(remainingLikes, "un compte supprimé plusieurs fois ne retire que son propre like");
        }
    }

    private static User NewUser(string label)
    {
        EmailAddress email = EmailAddress.Create($"{label}-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(UserId.New(), email, PasswordHash.FromHash("stored"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }

    private static VeillePack PublishedPack(User author, string codePrefix)
    {
        VeillePack pack = VeillePack.CreateUserPack(
            author.Id, $"{codePrefix}-{Guid.NewGuid():N}", "Pack publié", "desc", Now).Value!;
        pack.Publish();
        return pack;
    }

    /// <summary>Like comme le handler : ligne de like persistée, puis incrément atomique du compteur.</summary>
    private static async Task LikeAsync(AtlasDbContext context, VeillePack pack, params User[] likers)
    {
        foreach (User liker in likers)
        {
            await context.VeillePackLikes.AddAsync(VeillePackLike.Create(pack.Id, liker.Id, Now));
            await context.SaveChangesAsync();
            await new VeillePackRepository(context).IncrementLikesAsync(pack.Id);
        }
    }

    private static Task<int> LikesCountAsync(AtlasDbContext context, VeillePack pack) =>
        context.VeillePacks.Where(candidate => candidate.Id == pack.Id).Select(candidate => candidate.LikesCount).SingleAsync();

    /// <summary>
    /// Attend (10 s au plus) qu'au moins <paramref name="expected"/> sessions de la base de test soient bloquées sur un
    /// verrou.
    /// </summary>
    private async Task<bool> WaitForLockWaitersAsync(int expected)
    {
        await using AtlasDbContext probe = fixture.CreateContext();
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int waiting = await probe.Database
                .SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity "
                    + "WHERE wait_event_type = 'Lock' AND datname = current_database()")
                .SingleAsync();
            if (waiting >= expected)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }
}
