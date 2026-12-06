using System.Reflection;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Veille;
using FluentAssertions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using NetArchTest.Rules;

namespace Atlas.Architecture.Tests;

/// <summary>
/// Politique de diffusion unique (doc 04 §12.5, ADR-030) verrouillée par l'architecture plutôt que par la revue :
/// <list type="bullet">
/// <item>lecture : seul le lecteur <c>DiffusableCompanyReader</c> interroge le fournisseur RNE, et seuls lui et
/// <c>DiffusionPolicy</c> voient les modèles bruts (<see cref="UniteLegale"/>, <see cref="CompanySummary"/>) — toute autre
/// sortie ne reçoit que des vues produites par la politique ;</item>
/// <item>écriture : les données dérivées qui conservent un nom (nom de favori, mention de veille, événement) ne sont
/// écrites que par des types revus, qui n'y mettent qu'un nom validé par la politique.</item>
/// </list>
/// Les types générés par le compilateur (machine à états <c>async</c>, closures) sont rattachés au type qui les déclare.
/// </summary>
public class DiffusionPolicyRuleTests
{
    private const string Reader = "Atlas.Application.Companies.Diffusion.DiffusableCompanyReader";
    private const string Policy = "Atlas.Application.Companies.Diffusion.DiffusionPolicy";

    private static readonly Assembly ApplicationAssembly = typeof(Atlas.Application.DependencyInjection).Assembly;
    private static readonly Assembly ApplicationPremiumAssembly = typeof(Atlas.Application.Premium.AssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;
    private static readonly Assembly[] OutputAssemblies = [ApplicationAssembly, ApplicationPremiumAssembly, ApiAssembly];

    [Fact]
    public void Only_the_diffusable_reader_queries_the_registry_provider()
    {
        List<string> dependents = DependentsOf(typeof(ICompanyDataProvider));

        dependents.Should().Contain(Reader, "témoin : la règle voit la dépendance du lecteur unique");
        dependents.Should().Equal([Reader],
            "seul DiffusableCompanyReader lit le RNE : les autres types reçoivent des vues de la politique de diffusion");
    }

    [Theory]
    [InlineData(typeof(UniteLegale))]
    [InlineData(typeof(CompanySummary))]
    public void Only_the_policy_and_the_reader_see_the_raw_registry_models(Type rawModel)
    {
        List<string> dependents = DependentsOf(rawModel);

        dependents.Should().Contain(Policy);
        dependents.Except([Policy, Reader]).Should().BeEmpty(
            $"{rawModel.Name} n'est jamais exposé, notifié ni conservé tel quel : passer par UniteLegaleDiffusable");
    }

    /// <summary>
    /// Invariant de <see cref="CompanyFavorite.NameSnapshot"/> (nom validé côté serveur) et des autres données dérivées
    /// nominatives : un nouvel écrivain doit être revu (il ne doit y mettre qu'un nom validé) puis ajouté ici.
    /// </summary>
    [Theory]
    [InlineData(typeof(CompanyFavorite), nameof(CompanyFavorite.Mark),
        "Atlas.Application.Favorites.AddCompanyFavorite.AddCompanyFavoriteHandler")]
    [InlineData(typeof(CompanyFavorite), nameof(CompanyFavorite.RefreshNameSnapshot),
        "Atlas.Application.Favorites.FavoriteRefresh.FavoriteDiffusionReconciler")]
    [InlineData(typeof(FeedItemFavoriteMatch), nameof(FeedItemFavoriteMatch.Create),
        "Atlas.Application.Veille.MatchFavoritesInFeedItems.MatchFavoritesInFeedItemsHandler")]
    [InlineData(typeof(FavoriteEvent), nameof(FavoriteEvent.Record),
        "Atlas.Application.Favorites.FavoriteRefresh.RecordFavoriteEventOnChangeHandler",
        "Atlas.Application.Favorites.PollBodacc.PollBodaccForFavoritesHandler")]
    [InlineData(typeof(CompanyFavoriteSnapshotValues), nameof(CompanyFavoriteSnapshotValues.Complete),
        "Atlas.Application.Favorites.FavoriteRefresh.FavoriteDiffusionReconciler")]
    public void Named_derived_data_is_written_only_by_reviewed_types(Type entity, string method, params string[] allowed)
    {
        allowed.Should().OnlyContain(name => ApplicationAssembly.GetType(name, false) != null);

        List<string> callers = CallersOf(entity, method);

        callers.Should().NotBeEmpty("témoin : la règle voit au moins un appel");
        callers.Except(allowed).Should().BeEmpty(
            $"{entity.Name}.{method} conserve un nom : seuls des types revus l'appellent, avec un nom validé par la "
            + "politique de diffusion (doc 04 §12.5)");
    }

    private static List<string> DependentsOf(Type type) =>
        Types.InAssemblies(OutputAssemblies)
            .That()
            .HaveDependencyOn(type.FullName!)
            .GetTypes()
            .Select(OutermostDeclaringType)
            .Select(dependent => dependent.FullName!)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Types (rattachés à leur type englobant) dont une méthode appelle <paramref name="method"/>.</summary>
    private static List<string> CallersOf(Type entity, string method)
    {
        var callers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Assembly assembly in OutputAssemblies)
        {
            using AssemblyDefinition definition = AssemblyDefinition.ReadAssembly(assembly.Location);
            foreach (TypeDefinition type in definition.MainModule.GetTypes())
            {
                foreach (MethodDefinition caller in type.Methods.Where(candidate => candidate.HasBody))
                {
                    bool calls = caller.Body.Instructions.Any(instruction =>
                        instruction.OpCode.FlowControl == FlowControl.Call
                        && instruction.Operand is MethodReference called
                        && called.Name == method
                        && called.DeclaringType.FullName == entity.FullName);
                    if (calls)
                    {
                        callers.Add(OutermostDeclaringType(type).FullName.Replace('/', '+'));
                    }
                }
            }
        }

        return [.. callers];
    }

    private static Type OutermostDeclaringType(Type type)
    {
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return type;
    }

    private static TypeDefinition OutermostDeclaringType(TypeDefinition type)
    {
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return type;
    }
}
