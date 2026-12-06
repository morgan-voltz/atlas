using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Infrastructure.Persistence.Repositories;
using Atlas.Shared.Result;
using FluentAssertions;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Valide contre PostgreSQL réel le filtrage par visibilité des deux catalogues (F-042 / F-049) : le catalogue
/// des packs système ne doit jamais renvoyer de pack utilisateur (il listait auparavant tous les packs actifs,
/// brouillons d'autrui compris), et le catalogue communautaire uniquement les packs publiés actifs.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class VeillePackVisibilityQueriesTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Catalogs_filter_packs_by_visibility_and_activity()
    {
        User author = NewUser();
        string suffix = Guid.NewGuid().ToString("N")[..8];

        VeillePack system = VeillePack.Create($"sys-{suffix}", "Système", "desc", Now).Value!;
        VeillePack inactiveSystem = VeillePack.Create($"sys-off-{suffix}", "Système retiré", "desc", Now).Value!;
        inactiveSystem.Deactivate();
        VeillePack draft = VeillePack.CreateUserPack(author.Id, $"u-draft-{suffix}", "Brouillon", "desc", Now).Value!;
        VeillePack published = VeillePack.CreateUserPack(author.Id, $"u-pub-{suffix}", "Publié", "desc", Now).Value!;
        published.Publish();
        VeillePack inactivePublished = VeillePack.CreateUserPack(author.Id, $"u-pub-off-{suffix}", "Publié retiré", "desc", Now).Value!;
        inactivePublished.Publish();
        inactivePublished.Deactivate();

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddAsync(author);
            await context.VeillePacks.AddRangeAsync(system, inactiveSystem, draft, published, inactivePublished);
            await context.SaveChangesAsync();
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            var repository = new VeillePackRepository(context);

            IReadOnlyList<VeillePack> systemCatalog = await repository.GetActiveSystemPacksAsync();
            PagedResult<VeillePack> community = await repository.GetPublicMarketplaceAsync(page: 1, pageSize: 1000);

            // La base est partagée par la collection : on ne raisonne que sur les packs de ce test.
            HashSet<string> mine = [system.Code, inactiveSystem.Code, draft.Code, published.Code, inactivePublished.Code];
            systemCatalog.Select(pack => pack.Code).Where(mine.Contains).Should().Equal(system.Code);
            community.Items.Select(pack => pack.Code).Where(mine.Contains).Should().Equal(published.Code);
        }
    }

    private static User NewUser()
    {
        EmailAddress email = EmailAddress.Create($"author-{Guid.NewGuid():N}@example.com").Value!;
        User user = User.Register(UserId.New(), email, PasswordHash.FromHash("argon2-hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }
}
