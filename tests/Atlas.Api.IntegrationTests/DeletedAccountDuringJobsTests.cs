using Atlas.Application.Favorites.PollBodacc;
using Atlas.Application.Users.Privacy;
using Atlas.Application.Veille.MatchFavoritesInFeedItems;
using Atlas.Application.Veille.Rules.EvaluateFeedRules;
using Atlas.Domain.Bodacc;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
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
/// Jobs de fond qui traitent plusieurs comptes à la suite (matching F-047, règles F-046, polling BODACC F-048) : un
/// compte supprimé PENDANT le job (effacement RGPD en cascade) est ignoré, les autres comptes sont traités. La
/// suppression est déclenchée par une vraie <see cref="DeleteAccountCommand"/> juste avant l'enregistrement des
/// écritures de ce compte (le pire moment), sur PostgreSQL réel : violation de clé étrangère pour une insertion,
/// aucune ligne touchée pour une mise à jour. Avant correctif, l'exception interrompait tout le job. Couvre aussi une
/// contrainte d'unicité que le polling BODACC pouvait violer de lui-même (annonce remontée par deux SIREN suivis).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class DeletedAccountDuringJobsTests(AtlasApiFactory factory)
{
    [Fact]
    public async Task Favorite_matching_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Insertion de mentions liées au compte effacé → violation de clé étrangère vers users.
        string company = UniqueCompanyName();
        Siren siren = Siren.Create("572015246").Value;
        User deleted = NewUser();
        User other = NewUser();
        FeedItem item = NewFeedItem($"{company} inaugure une nouvelle usine", out FeedSource source);
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(deleted, other);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(deleted.Id, siren, company, DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(other.Id, siren, company, DateTimeOffset.UtcNow));
        });
        var deletion = new AccountDeletionBeforeItsWrites(deleted.Id);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion);

        Result<FavoriteMatchSummary> result = await SendAsync(host, new MatchFavoritesInFeedItemsCommand());

        deletion.Consumed.Should().BeTrue("le compte doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        (await QueryAsync(db => db.FeedItemFavoriteMatches.AnyAsync(
                match => match.UserId == other.Id && match.FeedItemId == item.Id)))
            .Should().BeTrue("les mentions des autres comptes sont enregistrées");
        (await QueryAsync(db => db.Users.AnyAsync(u => u.Id == deleted.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Rule_evaluation_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Mise à jour du watermark de règles effacées en cascade → aucune ligne touchée (DbUpdateConcurrencyException).
        string keyword = UniqueCompanyName();
        DateTimeOffset createdAt = DateTimeOffset.UtcNow.AddHours(-1);
        User deleted = NewUser();
        User other = NewUser();
        FeedRule deletedRule = FeedRule.Create(deleted.Id, "Règle", keyword, null, null, true, false, createdAt).Value!;
        FeedRule otherRule = FeedRule.Create(other.Id, "Règle", keyword, null, null, true, false, createdAt).Value!;
        FeedItem item = NewFeedItem($"Actualité : {keyword} lève 10 M€", out FeedSource source);
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(deleted, other);
            await db.FeedSources.AddAsync(source);
            await db.FeedItems.AddAsync(item);
            await db.FeedRules.AddRangeAsync(deletedRule, otherRule);
        });
        var deletion = new AccountDeletionBeforeItsWrites(deleted.Id);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion);

        Result<FeedRuleEvaluationSummary> result = await SendAsync(host, new EvaluateFeedRulesCommand());

        deletion.Consumed.Should().BeTrue("le compte doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        FeedRule saved = await QueryAsync(db => db.FeedRules.SingleAsync(rule => rule.Id == otherRule.Id));
        saved.TimesTriggered.Should().Be(1, "les règles des autres comptes sont évaluées et enregistrées");
        saved.LastEvaluatedAt.Should().NotBeNull();
        (await QueryAsync(db => db.FeedRules.AnyAsync(rule => rule.Id == deletedRule.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Bodacc_polling_skips_an_account_deleted_during_the_run_and_saves_the_others()
    {
        // Insertion d'événements liés au compte effacé → violation de clé étrangère vers users.
        Siren first = Siren.Create("303830244").Value;
        string announcementId = $"BODACC-{Guid.NewGuid():N}";
        var bodacc = new FakeBodaccProvider(announcementId, first);
        User deleted = NewUser();
        User other = NewUser();
        await SeedAsync(async db =>
        {
            await db.Users.AddRangeAsync(deleted, other);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(deleted.Id, first, "Alpha", DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(other.Id, first, "Alpha", DateTimeOffset.UtcNow));
        });
        var deletion = new AccountDeletionBeforeItsWrites(deleted.Id);
        await using WebApplicationFactory<Program> host = HostDeletingAccountBeforeItsWrites(deletion, services =>
        {
            services.RemoveAll<IBodaccProvider>();
            services.AddSingleton<IBodaccProvider>(bodacc);
        });

        Result<BodaccPollSummary> result = await SendAsync(host, new PollBodaccForFavoritesCommand());

        deletion.Consumed.Should().BeTrue("le compte doit avoir été effacé pendant le job");
        result.IsSuccess.Should().BeTrue();
        (await QueryAsync(db => db.FavoriteEvents.CountAsync(
                favoriteEvent => favoriteEvent.UserId == other.Id && favoriteEvent.ExternalId == announcementId)))
            .Should().Be(1, "les événements des autres comptes sont enregistrés");
        (await QueryAsync(db => db.Users.AnyAsync(u => u.Id == deleted.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Bodacc_polling_creates_an_announcement_once_per_account_when_two_followed_sirens_return_it()
    {
        // Une même annonce (ex. fusion) peut remonter pour deux SIREN suivis par un même compte. Avant correctif, deux
        // événements de même ExternalId violaient l'index unique (user_id, external_id) : l'enregistrement du compte
        // échouait (23505) et, le compte existant, le job entier — à chaque exécution tant que l'annonce restait dans
        // la fenêtre de recherche.
        Siren first = Siren.Create("732829320").Value;
        Siren second = Siren.Create("356000000").Value;
        string announcementId = $"BODACC-{Guid.NewGuid():N}";
        User user = NewUser();
        await SeedAsync(async db =>
        {
            await db.Users.AddAsync(user);
            await db.CompanyFavorites.AddRangeAsync(
                CompanyFavorite.Mark(user.Id, first, "Alpha", DateTimeOffset.UtcNow),
                CompanyFavorite.Mark(user.Id, second, "Beta", DateTimeOffset.UtcNow));
        });
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBodaccProvider>();
                services.AddSingleton<IBodaccProvider>(new FakeBodaccProvider(announcementId, first, second));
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
        AccountDeletionBeforeItsWrites deletion,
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

    private async Task SeedAsync(Func<AtlasDbContext, Task> seed)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AtlasDbContext db = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        await seed(db);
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

    /// <summary>Nom propre à un test : les jobs parcourent toute la base partagée par la collection.</summary>
    private static string UniqueCompanyName() => $"Societe{Guid.NewGuid():N}"[..20];

    /// <summary>Déclencheur à un coup : efface le compte visé juste avant l'enregistrement de SES écritures.</summary>
    private sealed class AccountDeletionBeforeItsWrites(UserId target)
    {
        // Propriété portant le compte sur toutes les entités écrites par ces jobs (FavoriteEvent, FeedRule, …).
        private const string OwnerProperty = nameof(FeedRule.UserId);

        public UserId Target { get; } = target;

        public bool Consumed { get; private set; }

        public bool TryConsume(AtlasDbContext context)
        {
            if (Consumed || !HasPendingWritesOfTarget(context))
            {
                return false;
            }

            Consumed = true;
            return true;
        }

        private bool HasPendingWritesOfTarget(AtlasDbContext context) =>
            context.ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Any(entry => entry.Metadata.FindProperty(OwnerProperty) is not null
                    && Equals(entry.Property(OwnerProperty).CurrentValue, Target));
    }

    /// <summary>
    /// Double de test d'<see cref="IUnitOfWork"/> : avant d'enregistrer des écritures du compte visé, l'efface par une
    /// vraie <see cref="DeleteAccountCommand"/> dans sa propre portée (cascade + invalidation du cache d'état), comme
    /// un <c>DELETE /account</c> concurrent.
    /// </summary>
    private sealed class DeletingBeforeItsWritesUnitOfWork(
        AtlasDbContext context,
        IServiceScopeFactory scopes,
        AccountDeletionBeforeItsWrites deletion) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            if (deletion.TryConsume(context))
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                Result deleted = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new DeleteAccountCommand(deletion.Target.Value), ct);
                deleted.IsSuccess.Should().BeTrue();
            }

            return await context.SaveChangesAsync(ct);
        }

        public void DiscardPendingChanges() => context.DiscardPendingChanges();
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
}
