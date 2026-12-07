using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Application.Favorites.PollBodacc;
using Atlas.Application.Users.Privacy;
using Atlas.Application.Veille.MatchFavoritesInFeedItems;
using Atlas.Application.Veille.Rules.EvaluateFeedRules;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Jobs de fond qui traitent plusieurs comptes à la suite (rafraîchissement des favoris F-019, matching F-047, règles
/// F-046, polling BODACC F-048) : un compte supprimé PENDANT le job (effacement RGPD en cascade) est ignoré, les autres
/// comptes sont traités. La suppression est déclenchée par une vraie <see cref="DeleteAccountCommand"/> juste avant le
/// premier enregistrement des écritures de ce compte (le pire moment), sur PostgreSQL réel : violation de clé étrangère
/// pour une insertion, aucune ligne touchée pour une mise à jour ou une suppression. Avant correctif, l'exception
/// interrompait tout le job. Couvre aussi une contrainte d'unicité que le polling BODACC pouvait violer de lui-même
/// (annonce remontée par deux SIREN suivis).
/// </summary>
/// <remarks>
/// Chaque scénario prépare deux comptes symétriques et efface celui dont les écritures sont enregistrées en premier
/// (<see cref="FirstWrittenAccountDeletion"/>) : l'autre est toujours traité après l'effacement, quel que soit l'ordre
/// de parcours du job (sans <c>ORDER BY</c>, identifiants aléatoires). Les tests détectent donc à coup sûr l'absence
/// d'abandon des écritures refusées (<c>DiscardPendingChanges</c>), que le compte suivant retenterait.
/// </remarks>
[Collection(ApiCollection.Name)]
public sealed class DeletedAccountDuringJobsTests(AtlasApiFactory factory)
{
    [Fact]
    public async Task Favorite_refresh_with_changes_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Favoris MODIFIÉS : l'alerte est publiée et RecordFavoriteEventOnChangeHandler enregistre pendant la
        // publication (enregistrement imbriqué). Snapshot remplacé déjà effacé en cascade → aucune ligne touchée ;
        // événement inséré pour le compte effacé → violation de clé étrangère. Fournisseur RNE simulé (aucun appel
        // réseau), identifiants INPI factices.
        Siren[] sirens = [Siren.Create("552032534").Value, Siren.Create("652014051").Value];
        string previousName = $"Ancien {UniqueCompanyName()}";
        string currentName = $"Nouveau {UniqueCompanyName()}";
        User first = NewUser();
        User second = NewUser();
        await SeedAsync(async (db, services) =>
        {
            ICryptoService crypto = services.GetRequiredService<ICryptoService>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (User user in new[] { first, second })
            {
                await db.Users.AddAsync(user);
                await db.InpiCredentials.AddAsync(InpiCredentials.Create(
                    user.Id, crypto.Encrypt("identifiant-factice"), crypto.Encrypt("mot-de-passe-factice"), now));
                foreach (Siren siren in sirens)
                {
                    await db.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, siren, previousName, now));
                    await db.CompanyFavoriteSnapshots.AddAsync(CompanyFavoriteSnapshot.Capture(
                        user.Id,
                        siren,
                        CompanyFavoriteSnapshotValues.Complete(previousName, "SAS", null, null, []),
                        now.AddDays(-1)));
                }
            }
        });
        var deletion = new FirstWrittenAccountDeletion(first, second);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion, services =>
        {
            services.RemoveAll<ICompanyDataProvider>();
            services.AddSingleton<ICompanyDataProvider>(new FakeRne(currentName));
        });

        Result<FavoriteRefreshSummary> result = await SendAsync(host, new RefreshFavoritesCommand());

        deletion.Consumed.Should().BeTrue("un des deux comptes doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersSkipped.Should().Be(1);
        User survivor = deletion.Survivor;
        (await QueryAsync(db => db.CompanyFavoriteSnapshots.CountAsync(
                snapshot => snapshot.UserId == survivor.Id && snapshot.Denomination == currentName)))
            .Should().Be(sirens.Length, "les snapshots de l'autre compte sont remplacés");
        (await QueryAsync(db => db.FavoriteEvents.CountAsync(
                favoriteEvent => favoriteEvent.UserId == survivor.Id
                    && favoriteEvent.Type == FavoriteEventType.RneChanged)))
            .Should().Be(sirens.Length, "un événement par favori modifié de l'autre compte");
        (await QueryAsync(db => db.Users.AnyAsync(u => u.Id == deletion.Deleted!.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Favorite_matching_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Insertion de mentions liées au compte effacé → violation de clé étrangère vers users.
        string company = UniqueCompanyName();
        Siren siren = Siren.Create("572015246").Value;
        User first = NewUser();
        User second = NewUser();
        FeedItem item = NewFeedItem($"{company} inaugure une nouvelle usine", out FeedSource source);
        await SeedAsync(async (db, _) =>
        {
            await db.Users.AddRangeAsync(first, second);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(first.Id, siren, company, DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(second.Id, siren, company, DateTimeOffset.UtcNow));
        });
        var deletion = new FirstWrittenAccountDeletion(first, second);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion);

        Result<FavoriteMatchSummary> result = await SendAsync(host, new MatchFavoritesInFeedItemsCommand());

        deletion.Consumed.Should().BeTrue("un des deux comptes doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersSkipped.Should().Be(1);
        (await QueryAsync(db => db.FeedItemFavoriteMatches.AnyAsync(
                match => match.UserId == deletion.Survivor.Id && match.FeedItemId == item.Id)))
            .Should().BeTrue("les mentions des autres comptes sont enregistrées");
        (await QueryAsync(db => db.Users.AnyAsync(u => u.Id == deletion.Deleted!.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Rule_evaluation_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Mise à jour du watermark de règles effacées en cascade → aucune ligne touchée (DbUpdateConcurrencyException).
        string keyword = UniqueCompanyName();
        DateTimeOffset createdAt = DateTimeOffset.UtcNow.AddHours(-1);
        User first = NewUser();
        User second = NewUser();
        FeedRule firstRule = FeedRule.Create(first.Id, "Règle", keyword, null, null, true, false, createdAt).Value!;
        FeedRule secondRule = FeedRule.Create(second.Id, "Règle", keyword, null, null, true, false, createdAt).Value!;
        FeedItem item = NewFeedItem($"Actualité : {keyword} lève 10 M€", out FeedSource source);
        await SeedAsync(async (db, _) =>
        {
            await db.Users.AddRangeAsync(first, second);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.FeedRules.AddRangeAsync(firstRule, secondRule);
        });
        var deletion = new FirstWrittenAccountDeletion(first, second);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion);

        Result<FeedRuleEvaluationSummary> result = await SendAsync(host, new EvaluateFeedRulesCommand());

        deletion.Consumed.Should().BeTrue("un des deux comptes doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersSkipped.Should().Be(1);
        FeedRuleId survivorRule = deletion.Survivor == first ? firstRule.Id : secondRule.Id;
        FeedRuleId deletedRule = deletion.Survivor == first ? secondRule.Id : firstRule.Id;
        FeedRule saved = await QueryAsync(db => db.FeedRules.SingleAsync(rule => rule.Id == survivorRule));
        saved.TimesTriggered.Should().Be(1, "les règles des autres comptes sont évaluées et enregistrées");
        saved.LastEvaluatedAt.Should().NotBeNull();
        (await QueryAsync(db => db.FeedRules.AnyAsync(rule => rule.Id == deletedRule))).Should().BeFalse();
    }

    [Fact]
    public async Task Bodacc_polling_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Insertion d'événements liés au compte effacé → violation de clé étrangère vers users.
        Siren followed = Siren.Create("303830244").Value;
        string announcementId = $"BODACC-{Guid.NewGuid():N}";
        var bodacc = new FakeBodaccProvider(announcementId, followed);
        User first = NewUser();
        User second = NewUser();
        await SeedAsync(async (db, _) =>
        {
            await db.Users.AddRangeAsync(first, second);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(first.Id, followed, "Alpha", DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(second.Id, followed, "Alpha", DateTimeOffset.UtcNow));
        });
        var deletion = new FirstWrittenAccountDeletion(first, second);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion, services =>
        {
            services.RemoveAll<IBodaccProvider>();
            services.AddSingleton<IBodaccProvider>(bodacc);
        });

        Result<BodaccPollSummary> result = await SendAsync(host, new PollBodaccForFavoritesCommand());

        deletion.Consumed.Should().BeTrue("un des deux comptes doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        result.Value!.UsersSkipped.Should().Be(1);
        (await QueryAsync(db => db.FavoriteEvents.CountAsync(
                favoriteEvent => favoriteEvent.UserId == deletion.Survivor.Id
                    && favoriteEvent.ExternalId == announcementId)))
            .Should().Be(1, "les événements des autres comptes sont enregistrés");
        (await QueryAsync(db => db.Users.AnyAsync(u => u.Id == deletion.Deleted!.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Bodacc_polling_creates_an_announcement_once_per_account_when_two_followed_sirens_return_it()
    {
        // Une même annonce (ex. fusion) peut remonter pour deux SIREN suivis par un même compte. Avant correctif, deux
        // événements de même ExternalId violaient l'index unique (user_id, external_id) : l'enregistrement du compte
        // échouait (23505) et, le compte existant, le job entier — à chaque exécution tant que l'annonce restait dans
        // la fenêtre de recherche.
        Siren firstSiren = Siren.Create("732829320").Value;
        Siren secondSiren = Siren.Create("356000000").Value;
        string announcementId = $"BODACC-{Guid.NewGuid():N}";
        User user = NewUser();
        await SeedAsync(async (db, _) =>
        {
            await db.Users.AddAsync(user);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(user.Id, firstSiren, "Alpha", DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(user.Id, secondSiren, "Beta", DateTimeOffset.UtcNow));
        });
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBodaccProvider>();
                services.AddSingleton<IBodaccProvider>(new FakeBodaccProvider(announcementId, firstSiren, secondSiren));
            }));

        Result<BodaccPollSummary> result = await SendAsync(host, new PollBodaccForFavoritesCommand());

        result.IsSuccess.Should().BeTrue();
        (await QueryAsync(db => db.FavoriteEvents.CountAsync(
                favoriteEvent => favoriteEvent.UserId == user.Id && favoriteEvent.ExternalId == announcementId)))
            .Should().Be(1);
    }

    private static async Task<TResponse> SendAsync<TResponse>(
        WebApplicationFactory<Program> host,
        IRequest<TResponse> command)
    {
        // Comme Hangfire : le job s'exécute dans sa propre portée DI (un seul contexte EF pour tout le job).
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(command);
    }

    private WebApplicationFactory<Program> HostDeletingAccountBeforeItsWrites(
        FirstWrittenAccountDeletion deletion,
        Action<IServiceCollection>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IUnitOfWork>();
                services.AddScoped<IUnitOfWork>(provider => new DeletingBeforeItsWritesUnitOfWork(
                    provider.GetRequiredService<AtlasDbContext>(),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    deletion));
                configure?.Invoke(services);
            }));

    private async Task SeedAsync(Func<AtlasDbContext, IServiceProvider, Task> seed)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        await seed(db, scope.ServiceProvider);
        await db.SaveChangesAsync();
    }

    private async Task<T> QueryAsync<T>(Func<AtlasDbContext, Task<T>> query)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AtlasDbContext>());
    }

    private static User NewUser()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        EmailAddress email = EmailAddress.Create($"job-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(
            UserId.New(), email, PasswordHash.FromHash("hash"), "tok", now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", now);
        return user;
    }

    private static FeedItem NewFeedItem(string title, out FeedSource source)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string sourceUrl = $"https://jobs.test/{Guid.NewGuid():N}/feed";
        source = FeedSource.Create("Source de test", sourceUrl, FeedSourceType.Rss, TimeSpan.FromMinutes(30), now)
            .Value!;
        return FeedItem.Create(source.Id, title, $"https://jobs.test/{Guid.NewGuid():N}", null, now, null, now);
    }

    /// <summary>Fiche d'une personne morale diffusible (statut « O ») : sa dénomination peut être conservée.</summary>
    private static UniteLegale Unite(Siren siren, string denomination) =>
        new(siren, denomination, "SAS", null, null, null, StatutDiffusion.Diffusible, TypePersonne.Morale,
            OppositionProspection: null, Dirigeants: []);

    /// <summary>Nom propre à un test : les jobs parcourent toute la base partagée par la collection.</summary>
    private static string UniqueCompanyName() => $"Societe{Guid.NewGuid():N}"[..20];

    /// <summary>
    /// Déclencheur à un coup : efface celui des deux comptes du scénario dont les écritures sont enregistrées en
    /// premier, juste avant cet enregistrement. L'autre (<see cref="Survivor"/>) est donc toujours traité après
    /// l'effacement.
    /// </summary>
    private sealed class FirstWrittenAccountDeletion(User first, User second)
    {
        // Propriété portant le compte sur toutes les entités écrites par ces jobs (FavoriteEvent, FeedRule, …).
        private const string OwnerProperty = nameof(FeedRule.UserId);

        public User? Deleted { get; private set; }

        public bool Consumed => Deleted is not null;

        public User Survivor => Deleted switch
        {
            null => throw new InvalidOperationException("Aucun compte n'a encore été effacé."),
            _ when Deleted == first => second,
            _ => first,
        };

        public bool TryConsume(AtlasDbContext context, out UserId target)
        {
            target = default;
            if (Consumed)
            {
                return false;
            }

            User? writer = new[] { first, second }.FirstOrDefault(user => HasPendingWritesOf(context, user.Id));
            if (writer is null)
            {
                return false;
            }

            Deleted = writer;
            target = writer.Id;
            return true;
        }

        private static bool HasPendingWritesOf(AtlasDbContext context, UserId userId) =>
            context.ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Any(entry => entry.Metadata.FindProperty(OwnerProperty) is not null
                    && Equals(entry.Property(OwnerProperty).CurrentValue, userId));
    }

    /// <summary>
    /// Double de test d'<see cref="IUnitOfWork"/> : avant d'enregistrer les écritures du compte visé, l'efface par une
    /// vraie <see cref="DeleteAccountCommand"/> dans sa propre portée (cascade + invalidation du cache d'état), comme
    /// un <c>DELETE /account</c> concurrent.
    /// </summary>
    private sealed class DeletingBeforeItsWritesUnitOfWork(
        AtlasDbContext context,
        IServiceScopeFactory scopes,
        FirstWrittenAccountDeletion deletion) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            await DeleteFirstWriterAsync(ct);
            return await context.SaveChangesAsync(ct);
        }

        public async Task<UniqueConstraint?> TrySaveChangesAsync(
            IReadOnlyCollection<UniqueConstraint> expected,
            CancellationToken ct = default)
        {
            await DeleteFirstWriterAsync(ct);
            return await context.TrySaveChangesAsync(expected, ct);
        }

        public void DiscardPendingChanges() => context.DiscardPendingChanges();

        private async Task DeleteFirstWriterAsync(CancellationToken ct)
        {
            if (deletion.TryConsume(context, out UserId target))
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                Result deleted = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new DeleteAccountCommand(target.Value), ct);
                deleted.IsSuccess.Should().BeTrue();
            }
        }
    }

    /// <summary>BODACC simulé : la même annonce pour chacun des SIREN donnés, rien pour les autres.</summary>
    private sealed class FakeBodaccProvider(string announcementId, params Siren[] sirens) : IBodaccProvider
    {
        public Task<Result<IReadOnlyList<BodaccAnnouncement>>> GetAnnouncementsAsync(
            Siren siren,
            DateTimeOffset since,
            int limit,
            CancellationToken ct = default)
        {
            DateTimeOffset publishedAt = DateTimeOffset.UtcNow.AddDays(-1);
            IReadOnlyList<BodaccAnnouncement> announcements = sirens.Contains(siren)
                ? [new BodaccAnnouncement(announcementId, publishedAt, "Fusion", null, "Fusion-absorption.")]
                : [];
            return Task.FromResult(Result<IReadOnlyList<BodaccAnnouncement>>.Ok(announcements));
        }
    }

    /// <summary>RNE simulé (aucun appel réseau) : toute fiche demandée revient sous la dénomination donnée.</summary>
    private sealed class FakeRne(string denomination) : ICompanyDataProvider
    {
        public Task<Result<UniteLegale>> GetBySirenAsync(
            Siren siren,
            InpiAccessCredentials credentials,
            CancellationToken ct = default) =>
            Task.FromResult(Result<UniteLegale>.Ok(Unite(siren, denomination)));

        public Task<Result<PagedResult<CompanySummary>>> SearchByNameAsync(
            CompanySearchQuery query,
            InpiAccessCredentials credentials,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<CompanyAttachment>>> GetAttachmentsAsync(
            Siren siren,
            InpiAccessCredentials credentials,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<AttachmentContent>> DownloadAttachmentAsync(
            Siren siren,
            CompanyAttachment attachment,
            InpiAccessCredentials credentials,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
