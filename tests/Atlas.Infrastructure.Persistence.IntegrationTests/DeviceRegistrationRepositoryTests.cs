using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Transfert d'un token push au compte connecté sur l'appareil (F-020, <c>docs/17</c> §12) : l'enregistrement de
/// l'ancien compte est supprimé par une requête ensembliste, qui ne touche que le token donné détenu par un AUTRE
/// compte et n'échoue pas si l'enregistrement lu a disparu entre-temps.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DeviceRegistrationRepositoryTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Deleting_by_token_of_other_users_spares_the_given_user_and_the_other_tokens()
    {
        User alice = await AddUserAsync();
        User bob = await AddUserAsync();
        string shared = NewToken();
        DeviceRegistration aliceShared = await AddDeviceAsync(alice.Id, shared);
        DeviceRegistration aliceOther = await AddDeviceAsync(alice.Id, NewToken());

        // Le token appartient déjà au compte donné : rien à supprimer.
        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await new DeviceRegistrationRepository(context).DeleteByTokenOfOtherUsersAsync(shared, alice.Id);
        }

        (await DeviceIdsOfAsync(alice.Id)).Should().BeEquivalentTo([aliceShared.Id, aliceOther.Id]);

        // Transfert à Bob : seul l'enregistrement de ce token par Alice disparaît.
        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await new DeviceRegistrationRepository(context).DeleteByTokenOfOtherUsersAsync(shared, bob.Id);
        }

        (await DeviceIdsOfAsync(alice.Id)).Should().Equal(aliceOther.Id);
    }

    [Fact]
    public async Task Transfer_succeeds_when_the_registration_read_has_vanished_before_the_write()
    {
        // Course : l'enregistrement de l'ancien compte disparaît entre sa lecture et le transfert (compte effacé en
        // cascade, appareil retiré, token mort nettoyé). Supprimer l'entité lue échouait (aucune ligne touchée →
        // DbUpdateConcurrencyException → 500) ; la suppression ensembliste ne trouve simplement rien à supprimer.
        User alice = await AddUserAsync();
        User bob = await AddUserAsync();
        string shared = NewToken();
        await AddDeviceAsync(alice.Id, shared);

        await using AtlasDbContext context = fixture.CreateContext();
        var repository = new DeviceRegistrationRepository(context);
        DeviceRegistration? read = await repository.GetByTokenAsync(shared);
        read.Should().NotBeNull();

        await using (AtlasDbContext concurrent = fixture.CreateContext())
        {
            await new UserRepository(concurrent).DeleteAsync(alice.Id);
        }

        await repository.DeleteByTokenOfOtherUsersAsync(shared, bob.Id);
        DeviceRegistration transferred =
            DeviceRegistration.Register(bob.Id, DevicePlatform.FcmAndroid, shared, null, Now);
        await repository.AddAsync(transferred);
        (await context.SaveChangesAsync()).Should().Be(1);

        await using AtlasDbContext check = fixture.CreateContext();
        (await check.DeviceRegistrations.Where(d => d.Token == shared).Select(d => d.Id).ToListAsync())
            .Should().Equal(transferred.Id);
    }

    private async Task<User> AddUserAsync()
    {
        EmailAddress email = EmailAddress.Create($"device-{Guid.NewGuid():N}@example.com").Value!;
        var user = User.Register(
            UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.Users.AddAsync(user);
        await context.SaveChangesAsync();
        return user;
    }

    private async Task<DeviceRegistration> AddDeviceAsync(UserId userId, string token)
    {
        DeviceRegistration device = DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, token, null, Now);
        await using AtlasDbContext context = fixture.CreateContext();
        await context.DeviceRegistrations.AddAsync(device);
        await context.SaveChangesAsync();
        return device;
    }

    private async Task<List<DeviceRegistrationId>> DeviceIdsOfAsync(UserId userId)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await context.DeviceRegistrations.Where(d => d.UserId == userId).Select(d => d.Id).ToListAsync();
    }

    private static string NewToken() => $"fcm-{Guid.NewGuid():N}";
}
