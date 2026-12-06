using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Configurations;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Anti-rejeu TOTP (RFC 6238 §5.2) : <see cref="IUserRepository.TryAcceptTwoFactorStepAsync"/> n'accepte qu'une fois
/// un pas de temps donné — et jamais un pas antérieur —, y compris entre requêtes simultanées, et aucun enregistrement
/// ordinaire du compte ne fait reculer le dernier pas accepté.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class TwoFactorStepReplayTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    // Ordre de grandeur réel : ⌊temps Unix / 30⌋ en décembre 2026.
    private const long Step = 59_400_000;

    [Fact]
    public async Task A_step_is_accepted_once_then_only_later_steps_are()
    {
        User user = await InsertUserAsync();

        (await AcceptAsync(user.Id, Step)).Should().BeTrue("premier code accepté pour ce compte");
        (await AcceptAsync(user.Id, Step)).Should().BeFalse("même pas : rejeu du même code");
        (await AcceptAsync(user.Id, Step - 1)).Should().BeFalse("pas antérieur, encore dans la fenêtre de tolérance");
        (await AcceptAsync(user.Id, Step + 1)).Should().BeTrue("code du pas suivant");
        (await AcceptAsync(user.Id, Step + 1)).Should().BeFalse();

        (await ReadLastAcceptedStepAsync(user.Id)).Should().Be(Step + 1);
    }

    [Fact]
    public async Task Steps_are_tracked_per_account()
    {
        User first = await InsertUserAsync();
        User second = await InsertUserAsync();

        (await AcceptAsync(first.Id, Step)).Should().BeTrue();
        (await AcceptAsync(second.Id, Step)).Should().BeTrue("le pas consommé par un compte ne bloque pas les autres");
    }

    [Fact]
    public async Task Unknown_account_accepts_nothing()
    {
        (await AcceptAsync(UserId.New(), Step)).Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_acceptances_of_the_same_step_let_exactly_one_through()
    {
        User user = await InsertUserAsync();
        const int contenders = 16;
        int ready = 0;
        var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Un DbContext (donc une connexion) par requête simulée, toutes ouvertes puis lâchées ensemble : le
        // compare-and-set doit tenir sans aucune coordination applicative, comme entre deux instances de l'API.
        Task<bool>[] attempts = Enumerable.Range(0, contenders)
            .Select(_ => Task.Run(async () =>
            {
                await using AtlasDbContext context = fixture.CreateContext();
                await context.Database.OpenConnectionAsync();
                if (Interlocked.Increment(ref ready) == contenders)
                {
                    allReady.SetResult();
                }

                await go.Task;
                return await new UserRepository(context).TryAcceptTwoFactorStepAsync(user.Id, Step);
            }))
            .ToArray();

        await allReady.Task;
        go.SetResult();
        bool[] outcomes = await Task.WhenAll(attempts);

        outcomes.Count(accepted => accepted).Should().Be(1);
        (await ReadLastAcceptedStepAsync(user.Id)).Should().Be(Step);
    }

    [Fact]
    public async Task Saving_the_account_loaded_before_an_acceptance_does_not_roll_the_step_back()
    {
        User user = await InsertUserAsync();

        // Requête A (ex. connexion par mot de passe) : charge le compte avant l'acceptation d'un code TOTP…
        await using AtlasDbContext staleContext = fixture.CreateContext();
        var staleRepository = new UserRepository(staleContext);
        User stale = (await staleRepository.GetByIdAsync(user.Id))!;

        // …requête B : accepte un code pendant ce temps…
        (await AcceptAsync(user.Id, Step)).Should().BeTrue();

        // …puis A enregistre l'agrégat entier (Update marque toutes les propriétés modifiées).
        stale.RegisterSuccessfulLogin();
        staleRepository.Update(stale);
        await staleContext.SaveChangesAsync();

        (await ReadLastAcceptedStepAsync(user.Id)).Should().Be(Step, "le dernier pas accepté ne recule jamais");
        (await AcceptAsync(user.Id, Step)).Should().BeFalse("le code de B reste consommé");
    }

    [Fact]
    public async Task A_new_account_has_no_accepted_step()
    {
        User user = await InsertUserAsync();

        (await ReadLastAcceptedStepAsync(user.Id)).Should().BeNull();
    }

    private async Task<User> InsertUserAsync()
    {
        EmailAddress email = EmailAddress.Create($"totp-{Guid.NewGuid():N}@example.com").Value!;
        PasswordHash hash = PasswordHash.FromHash("argon2-hash");
        var user = User.Register(UserId.New(), email, hash, "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.Users.AddAsync(user);
        await context.SaveChangesAsync();
        return user;
    }

    private async Task<bool> AcceptAsync(UserId id, long timeStep)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await new UserRepository(context).TryAcceptTwoFactorStepAsync(id, timeStep);
    }

    private async Task<long?> ReadLastAcceptedStepAsync(UserId id)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await context.Users
            .Where(user => user.Id == id)
            .Select(user => EF.Property<long?>(user, UserConfiguration.TwoFactorLastAcceptedStep))
            .SingleAsync();
    }
}
