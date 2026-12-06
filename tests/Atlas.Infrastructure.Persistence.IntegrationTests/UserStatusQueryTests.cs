using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// <see cref="IUserRepository.GetStatusAsync"/> : projection du seul statut (conversion chaîne → enum comprise),
/// lue à chaque validation de session.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class UserStatusQueryTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Returns_the_status_of_an_existing_account()
    {
        User pending = NewUser();
        User active = NewUser();
        active.ConfirmEmail("tok", Now);

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddRangeAsync(pending, active);
            await context.SaveChangesAsync();
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            var repository = new UserRepository(context);

            (await repository.GetStatusAsync(pending.Id)).Should().Be(UserStatus.PendingEmailVerification);
            (await repository.GetStatusAsync(active.Id)).Should().Be(UserStatus.Active);
            context.ChangeTracker.Entries().Should().BeEmpty("la projection ne matérialise ni ne suit d'entité");
        }
    }

    [Fact]
    public async Task Returns_null_once_the_account_is_deleted()
    {
        User user = NewUser();
        user.ConfirmEmail("tok", Now);

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await context.Users.AddAsync(user);
            await context.SaveChangesAsync();
            await new UserRepository(context).DeleteAsync(user.Id);
        }

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            (await new UserRepository(context).GetStatusAsync(user.Id)).Should().BeNull();
            (await new UserRepository(context).GetStatusAsync(UserId.New())).Should().BeNull();
        }
    }

    private static User NewUser()
    {
        EmailAddress email = EmailAddress.Create($"status-{Guid.NewGuid():N}@example.com").Value!;
        PasswordHash hash = PasswordHash.FromHash("argon2-hash");
        return User.Register(UserId.New(), email, hash, "tok", Now, TimeSpan.FromHours(24));
    }
}
