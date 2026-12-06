using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// <c>IUnitOfWork.DiscardPendingChanges</c> (<see cref="AtlasDbContext.DiscardPendingChanges"/>) : après un
/// enregistrement en échec parce que le compte concerné a été effacé entre-temps (cascade RGPD), les jobs de fond
/// abandonnent ses écritures et continuent avec les comptes suivants, sur le MÊME contexte. Vérifie sur PostgreSQL
/// réel les deux symptômes (clé étrangère, ligne disparue) et ce qui reste suivi après l'abandon.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DiscardPendingChangesTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Siren Renault = Siren.Create("552032534").Value;

    [Fact]
    public async Task Discarding_a_rejected_insert_lets_the_next_save_of_the_same_context_succeed()
    {
        User deleted = await AddUserAsync();
        User other = await AddUserAsync();
        await DeleteUserAsync(deleted.Id);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.FavoriteEvents.AddAsync(NewEvent(deleted.Id));

        // Insertion liée à un compte effacé : violation de clé étrangère (SQLSTATE 23503)…
        Func<Task> save = () => context.SaveChangesAsync();
        await save.Should().ThrowAsync<DbUpdateException>();

        // … qu'EF Core retente à chaque enregistrement suivant tant que l'écriture reste en attente.
        await context.FavoriteEvents.AddAsync(NewEvent(other.Id));
        await save.Should().ThrowAsync<DbUpdateException>("l'écriture refusée est encore en attente");

        context.DiscardPendingChanges();
        context.ChangeTracker.Entries().Should().BeEmpty();

        FavoriteEvent kept = NewEvent(other.Id);
        await context.FavoriteEvents.AddAsync(kept);
        (await context.SaveChangesAsync()).Should().Be(1);

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.FavoriteEvents.Where(e => e.UserId == other.Id).Select(e => e.Id).ToListAsync())
            .Should().Equal(kept.Id);
        (await check.FavoriteEvents.AnyAsync(e => e.UserId == deleted.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Discarding_a_rejected_update_keeps_the_unchanged_entities_tracked_and_saveable()
    {
        User deleted = await AddUserAsync();
        User other = await AddUserAsync();
        FeedRule deletedRule = NewRule(deleted.Id);
        FeedRule otherRule = NewRule(other.Id);
        await using (AtlasDbContext seed = fixture.CreateContext())
        {
            await seed.FeedRules.AddRangeAsync(deletedRule, otherRule);
            await seed.SaveChangesAsync();
        }

        // Comme EvaluateFeedRules : toutes les règles sont chargées (et suivies) en début de job.
        await using AtlasDbContext context = fixture.CreateContext();
        List<FeedRule> rules = await context.FeedRules
            .Where(rule => rule.Id == deletedRule.Id || rule.Id == otherRule.Id)
            .ToListAsync();
        FeedRule trackedDeletedRule = rules.Single(rule => rule.Id == deletedRule.Id);
        FeedRule trackedOtherRule = rules.Single(rule => rule.Id == otherRule.Id);

        // Compte effacé pendant le job : ses règles disparaissent en cascade, la mise à jour ne touche aucune ligne.
        await DeleteUserAsync(deleted.Id);
        trackedDeletedRule.RegisterEvaluation(Now);
        Func<Task> save = () => context.SaveChangesAsync();
        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();

        context.DiscardPendingChanges();

        // La règle du compte restant est toujours suivie : sa modification ultérieure est bien enregistrée.
        context.Entry(trackedDeletedRule).State.Should().Be(EntityState.Detached);
        context.Entry(trackedOtherRule).State.Should().Be(EntityState.Unchanged);
        trackedOtherRule.RegisterEvaluation(Now);
        (await context.SaveChangesAsync()).Should().Be(1);

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.FeedRules.SingleAsync(rule => rule.Id == otherRule.Id)).LastEvaluatedAt.Should().Be(Now);
    }

    private async Task<User> AddUserAsync()
    {
        EmailAddress email = EmailAddress.Create($"discard-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(
            UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.Users.AddAsync(user);
        await context.SaveChangesAsync();
        return user;
    }

    /// <summary>Effacement RGPD (cascade) par une autre connexion, comme un DELETE /account concurrent.</summary>
    private async Task DeleteUserAsync(UserId userId)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        await new UserRepository(context).DeleteAsync(userId);
    }

    private static FavoriteEvent NewEvent(UserId userId) =>
        FavoriteEvent.Record(userId, Renault, FavoriteEventType.RneChanged, "Mise à jour de Renault", "Adresse.", Now);

    private static FeedRule NewRule(UserId userId) =>
        FeedRule.Create(userId, "Mention RGPD", "RGPD", null, null, true, false, Now.AddDays(-1)).Value!;
}
