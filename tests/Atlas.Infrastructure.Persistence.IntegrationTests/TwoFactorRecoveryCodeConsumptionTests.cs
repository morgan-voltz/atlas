using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// Codes de secours 2FA à usage unique (docs/17 §15) : <see cref="ITwoFactorRecoveryCodeRepository.TryConsumeAsync"/>
/// ne consomme qu'une fois un code donné — y compris entre requêtes simultanées, chacune avec son contexte et sa
/// connexion, comme entre deux instances de l'API —, et seulement un code inutilisé du compte.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class TwoFactorRecoveryCodeConsumptionTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_code_is_consumed_once_and_the_other_codes_stay_usable()
    {
        User user = await InsertUserWithCodesAsync("hash-a", "hash-b");

        (await ConsumeAsync(user.Id, "hash-a", Now)).Should().BeTrue("premier usage du code");
        (await ConsumeAsync(user.Id, "hash-a", Now.AddMinutes(1))).Should().BeFalse("code déjà consommé : rejeu");

        IReadOnlyDictionary<string, DateTimeOffset?> usedAt = await ReadUsedAtAsync(user.Id);
        usedAt["hash-a"].Should().Be(Now, "la date de la première consommation n'est pas écrasée par le rejeu");
        usedAt["hash-b"].Should().BeNull();
        (await ConsumeAsync(user.Id, "hash-b", Now)).Should().BeTrue("chaque code sert une fois");
    }

    [Fact]
    public async Task The_consumption_date_is_known_only_for_a_consumed_code()
    {
        User user = await InsertUserWithCodesAsync("hash-a", "hash-b");
        (await ConsumeAsync(user.Id, "hash-a", Now)).Should().BeTrue();

        (await GetUsedAtAsync(user.Id, "hash-a")).Should().Be(Now);
        (await GetUsedAtAsync(user.Id, "hash-b")).Should().BeNull("code encore inutilisé");
        (await GetUsedAtAsync(user.Id, "hash-inconnu")).Should().BeNull("code jamais émis");
    }

    [Fact]
    public async Task A_code_is_only_consumable_by_its_own_account()
    {
        User owner = await InsertUserWithCodesAsync("hash-a");
        User other = await InsertUserWithCodesAsync();

        (await ConsumeAsync(other.Id, "hash-a", Now)).Should().BeFalse("code d'un autre compte");
        (await ConsumeAsync(UserId.New(), "hash-a", Now)).Should().BeFalse("compte inconnu");
        (await ConsumeAsync(owner.Id, "hash-inconnu", Now)).Should().BeFalse("code jamais émis");

        (await ReadUsedAtAsync(owner.Id))["hash-a"].Should().BeNull();
        (await ConsumeAsync(owner.Id, "hash-a", Now)).Should().BeTrue();
    }

    [Fact]
    public async Task Deleted_codes_are_no_longer_consumable()
    {
        // Désactivation du 2FA (ou nouvelle activation) : les codes du compte sont supprimés.
        User user = await InsertUserWithCodesAsync("hash-a");

        await using (AtlasDbContext context = fixture.CreateContext())
        {
            await new TwoFactorRecoveryCodeRepository(context).DeleteByUserAsync(user.Id);
        }

        (await ConsumeAsync(user.Id, "hash-a", Now)).Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_consumptions_of_the_same_code_let_exactly_one_through()
    {
        User user = await InsertUserWithCodesAsync("hash-a", "hash-b");
        const int contenders = 16;
        int ready = 0;
        var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Un DbContext (donc une connexion) par requête simulée, toutes ouvertes puis lâchées ensemble : le
        // compare-and-set doit tenir sans aucune coordination applicative. Chaque concurrent date sa consommation
        // différemment, pour vérifier que seule celle du gagnant est enregistrée.
        Task<(bool Consumed, DateTimeOffset UsedAt)>[] attempts = Enumerable.Range(0, contenders)
            .Select(index => Task.Run(async () =>
            {
                DateTimeOffset usedAt = Now.AddSeconds(index);
                await using AtlasDbContext context = fixture.CreateContext();
                var repository = new TwoFactorRecoveryCodeRepository(context);
                await context.Database.OpenConnectionAsync();

                // Comme sur une API déjà en service : requête déjà compilée par EF Core (sa première exécution compile
                // sous un verrou, qui échelonnerait les concurrents et masquerait une lecture puis écriture).
                (await repository.TryConsumeAsync(user.Id, "hash-inconnu", usedAt)).Should().BeFalse();
                if (Interlocked.Increment(ref ready) == contenders)
                {
                    allReady.SetResult();
                }

                await go.Task;
                bool consumed = await repository.TryConsumeAsync(user.Id, "hash-a", usedAt);
                return (consumed, usedAt);
            }))
            .ToArray();

        await allReady.Task;
        go.SetResult();
        (bool Consumed, DateTimeOffset UsedAt)[] outcomes = await Task.WhenAll(attempts);

        outcomes.Count(outcome => outcome.Consumed).Should().Be(1);
        IReadOnlyDictionary<string, DateTimeOffset?> usedAt = await ReadUsedAtAsync(user.Id);
        usedAt["hash-a"].Should().Be(outcomes.Single(outcome => outcome.Consumed).UsedAt);
        usedAt["hash-b"].Should().BeNull("la course ne touche que le code présenté");
    }

    private async Task<User> InsertUserWithCodesAsync(params string[] codeHashes)
    {
        EmailAddress email = EmailAddress.Create($"recovery-{Guid.NewGuid():N}@example.com").Value!;
        PasswordHash hash = PasswordHash.FromHash("argon2-hash");
        var user = User.Register(UserId.New(), email, hash, "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.Users.AddAsync(user);
        await context.TwoFactorRecoveryCodes.AddRangeAsync(
            codeHashes.Select(codeHash => TwoFactorRecoveryCode.Create(user.Id, codeHash, Now)));
        await context.SaveChangesAsync();
        return user;
    }

    private async Task<bool> ConsumeAsync(UserId userId, string codeHash, DateTimeOffset usedAt)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await new TwoFactorRecoveryCodeRepository(context).TryConsumeAsync(userId, codeHash, usedAt);
    }

    private async Task<DateTimeOffset?> GetUsedAtAsync(UserId userId, string codeHash)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await new TwoFactorRecoveryCodeRepository(context).GetUsedAtAsync(userId, codeHash);
    }

    private async Task<IReadOnlyDictionary<string, DateTimeOffset?>> ReadUsedAtAsync(UserId userId)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await context.TwoFactorRecoveryCodes
            .AsNoTracking()
            .Where(code => code.UserId == userId)
            .ToDictionaryAsync(code => code.CodeHash, code => code.UsedAt);
    }
}
