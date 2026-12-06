using System.Linq.Expressions;
using Atlas.Domain.Users;

namespace Atlas.Architecture.Tests.Probes;

// Sondes des contre-épreuves de MethodReferencesTests : chacune atteint la consommation d'un code de secours
// (ITwoFactorRecoveryCodeRepository.TryConsumeAsync) d'une façon différente. Jamais exécutées, seulement lues (IL).
// Elles vivent dans ce projet de tests, que les règles de DependencyRuleTests n'analysent pas.

/// <summary>Appel direct, sur l'interface.</summary>
internal sealed class DirectCallProbe(ITwoFactorRecoveryCodeRepository repository)
{
    public Task<bool> RunAsync(UserId userId, string codeHash) =>
        repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>
/// Indirection par une méthode d'extension du port : le contournement relevé en revue, quand la règle ne lisait pas le
/// domaine. Signalée là où elle appelle la consommation ; ses propres appelants, eux, ne la référencent pas.
/// </summary>
internal static class ExtensionMethodProbe
{
    public static Task<bool> ConsumeAsync(this ITwoFactorRecoveryCodeRepository repository, UserId userId, string codeHash) =>
        repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>Appel dans une méthode <c>async</c> : porté par la machine à états générée, imbriquée dans la sonde.</summary>
internal sealed class AsyncMethodProbe(ITwoFactorRecoveryCodeRepository repository)
{
    public async Task<bool> RunAsync(UserId userId, string codeHash) =>
        await repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>Appel dans une lambda qui capture des variables : porté par la classe de closure générée.</summary>
internal static class ClosureProbe
{
    public static Func<Task<bool>> Run(ITwoFactorRecoveryCodeRepository repository, UserId userId, string codeHash) =>
        () => repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>Délégué créé sur le groupe de méthodes (<c>ldvirtftn</c>), sans appel écrit.</summary>
internal static class MethodGroupProbe
{
    public static Func<UserId, string, DateTimeOffset, CancellationToken, Task<bool>> Run(
        ITwoFactorRecoveryCodeRepository repository) =>
        repository.TryConsumeAsync;
}

/// <summary>Appel sur un paramètre de type générique contraint au port (<c>constrained. callvirt</c>).</summary>
internal static class ConstrainedGenericCallProbe
{
    public static Task<bool> RunAsync<TRepository>(TRepository repository, UserId userId, string codeHash)
        where TRepository : ITwoFactorRecoveryCodeRepository =>
        repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>Arbre d'expression (<c>ldtoken</c> de la méthode), sans appel exécuté.</summary>
internal static class ExpressionTreeProbe
{
    public static Expression<Func<ITwoFactorRecoveryCodeRepository, Task<bool>>> Run(UserId userId, string codeHash) =>
        repository => repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch, CancellationToken.None);
}

/// <summary>
/// Appel direct de la classe concrète qui implémente le port, sans passer par l'interface : ce que seul l'adapter qui
/// l'implémente peut écrire (classe <c>internal</c>).
/// </summary>
internal static class ConcreteClassCallProbe
{
    public static Task<bool> RunAsync(ProbeRecoveryCodeRepository repository, UserId userId, string codeHash) =>
        repository.TryConsumeAsync(userId, codeHash, DateTimeOffset.UnixEpoch);
}

/// <summary>Implémentation du port : la sienne de la consommation ne référence pas le port, elle n'est pas signalée.</summary>
internal sealed class ProbeRecoveryCodeRepository : ITwoFactorRecoveryCodeRepository
{
    public Task AddRangeAsync(IEnumerable<TwoFactorRecoveryCode> codes, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<bool> TryConsumeAsync(UserId userId, string codeHash, DateTimeOffset usedAt, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<DateTimeOffset?> GetUsedAtAsync(UserId userId, string codeHash, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task DeleteByUserAsync(UserId userId, CancellationToken ct = default) =>
        throw new NotSupportedException();
}
