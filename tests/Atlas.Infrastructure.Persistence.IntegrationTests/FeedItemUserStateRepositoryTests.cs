using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Enregistrement d'un état d'item de la timeline (F-044, <c>docs/17</c> §16) : un état relu dans l'unité de travail
/// est déjà suivi, et <c>Update</c> n'en écrit que les drapeaux modifiés. Deux changements concurrents de drapeaux
/// différents se cumulent : le dernier enregistré ne réécrit plus, depuis sa propre lecture, le drapeau posé par
/// l'autre (<i>lost update</i>, que le nouvel essai d'un premier PATCH perdant rendait visible dès trois requêtes).
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class FeedItemUserStateRepositoryTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Updating_a_state_read_in_the_unit_of_work_writes_only_its_modified_flags()
    {
        (UserId userId, FeedItemId itemId) = await AddReadStateAsync();

        // Deux unités de travail lisent le même état (lu), puis posent chacune un autre drapeau.
        await using AtlasDbContext first = fixture.CreateContext();
        await using AtlasDbContext second = fixture.CreateContext();
        var firstRepository = new FeedItemUserStateRepository(first);
        var secondRepository = new FeedItemUserStateRepository(second);
        FeedItemUserState firstRead = (await firstRepository.GetAsync(userId, itemId))!;
        FeedItemUserState secondRead = (await secondRepository.GetAsync(userId, itemId))!;

        firstRead.SetFavorite(true, Now.AddMinutes(1));
        firstRepository.Update(firstRead);
        secondRead.SetArchived(true, Now.AddMinutes(2));
        secondRepository.Update(secondRead);
        (await first.SaveChangesAsync()).Should().Be(1);
        (await second.SaveChangesAsync()).Should().Be(1);

        FeedItemUserState stored = await ReadAsync(userId, itemId);
        stored.IsRead.Should().BeTrue();
        stored.IsFavorite.Should().BeTrue("la seconde écriture ne réécrit pas le drapeau qu'elle n'a pas modifié");
        stored.IsArchived.Should().BeTrue();
        stored.UpdatedAt.Should().Be(Now.AddMinutes(2));
    }

    [Fact]
    public async Task Updating_a_detached_state_writes_it_entirely()
    {
        // État modifié hors de l'unité de travail qui l'enregistre (non suivi par elle) : Update l'y attache, toutes
        // ses colonnes à écrire.
        (UserId userId, FeedItemId itemId) = await AddReadStateAsync();
        FeedItemUserState detached;
        await using (AtlasDbContext reading = fixture.CreateContext())
        {
            detached = (await new FeedItemUserStateRepository(reading).GetAsync(userId, itemId))!;
        }

        detached.SetRead(false, Now.AddMinutes(1));
        detached.SetFavorite(true, Now.AddMinutes(1));
        await using (AtlasDbContext writing = fixture.CreateContext())
        {
            new FeedItemUserStateRepository(writing).Update(detached);
            (await writing.SaveChangesAsync()).Should().Be(1);
        }

        FeedItemUserState stored = await ReadAsync(userId, itemId);
        stored.IsRead.Should().BeFalse();
        stored.IsFavorite.Should().BeTrue();
        stored.IsArchived.Should().BeFalse();
    }

    /// <summary>Un compte, un item de veille et l'état « lu » de ce compte sur cet item.</summary>
    private async Task<(UserId UserId, FeedItemId ItemId)> AddReadStateAsync()
    {
        EmailAddress email = EmailAddress.Create($"state-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(
            UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        FeedSource source = FeedSource.Create(
            "Source", $"https://state.test/{Guid.NewGuid():N}/feed", FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now)
            .Value!;
        var item = FeedItem.Create(
            source.Id, "Item", $"https://state.test/{Guid.NewGuid():N}", null, Now, null, Now);
        var state = FeedItemUserState.Create(user.Id, item.Id, Now);
        state.SetRead(true, Now);

        await using AtlasDbContext seed = fixture.CreateContext();
        await seed.Users.AddAsync(user);
        await seed.FeedSources.AddAsync(source);
        await seed.FeedItems.AddAsync(item);
        await seed.FeedItemUserStates.AddAsync(state);
        await seed.SaveChangesAsync();
        return (user.Id, item.Id);
    }

    private async Task<FeedItemUserState> ReadAsync(UserId userId, FeedItemId itemId)
    {
        await using AtlasDbContext check = fixture.CreateContext();
        return await check.FeedItemUserStates
            .AsNoTracking()
            .SingleAsync(state => state.UserId == userId && state.FeedItemId == itemId);
    }
}
