using System.Reflection;
using Atlas.Architecture.Tests.Probes;
using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Architecture.Tests;

/// <summary>
/// Contre-épreuves permanentes de <see cref="MethodReferences"/>, sur qui reposent les règles « seul X vérifie ou
/// consomme un code 2FA » de <see cref="DependencyRuleTests"/> (docs/17 §15) : chaque façon d'atteindre la
/// consommation d'un code de secours — appel direct ou caché derrière une indirection, porté ou non par un type généré
/// par le compilateur — est signalée et rattachée au type qui l'écrit. Les sondes (<c>Probes/</c>) vivent dans ce
/// projet de tests, que ces règles n'analysent pas.
/// </summary>
public class MethodReferencesTests
{
    private static readonly Assembly ProbeAssembly = typeof(MethodReferencesTests).Assembly;

    private static readonly MethodInfo Consume = typeof(ITwoFactorRecoveryCodeRepository)
        .GetMethod(nameof(ITwoFactorRecoveryCodeRepository.TryConsumeAsync))!;

    [Fact]
    public void Every_way_of_reaching_the_consumption_is_reported_at_the_type_that_writes_it()
    {
        IReadOnlyList<MethodInfo> targets = MethodReferences.WithImplementations(Consume, [ProbeAssembly]);

        MethodReferences.TypesReferencing(targets, [ProbeAssembly]).Select(type => type.Name).Should().BeEquivalentTo(
        [
            nameof(DirectCallProbe),
            nameof(ExtensionMethodProbe),
            nameof(AsyncMethodProbe),
            nameof(ClosureProbe),
            nameof(MethodGroupProbe),
            nameof(ConstrainedGenericCallProbe),
            nameof(ExpressionTreeProbe),
            nameof(ConcreteClassCallProbe),
        ]);
    }

    [Fact]
    public void The_implementations_of_the_port_are_targeted_along_with_the_interface_method()
    {
        MethodReferences.WithImplementations(Consume, [ProbeAssembly])
            .Select(method => method.DeclaringType!.Name)
            .Should().BeEquivalentTo([nameof(ITwoFactorRecoveryCodeRepository), nameof(ProbeRecoveryCodeRepository)]);
    }

    [Fact]
    public void On_the_interface_method_alone_a_call_on_the_concrete_class_would_go_unseen()
    {
        // Raison d'être de WithImplementations : sans elles, l'appel direct de la classe concrète échappe à la règle.
        MethodReferences.TypesReferencing([Consume], [ProbeAssembly]).Select(type => type.Name)
            .Should().NotContain(nameof(ConcreteClassCallProbe))
            .And.Contain(nameof(DirectCallProbe));
    }
}
