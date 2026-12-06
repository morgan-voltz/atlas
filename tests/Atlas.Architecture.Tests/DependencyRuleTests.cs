using System.Reflection;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using FluentAssertions;
using NetArchTest.Rules;

namespace Atlas.Architecture.Tests;

/// <summary>
/// Vérifie les « règles d'or » de dépendance de l'architecture hexagonale (cf. CLAUDE.md et docs/09).
/// </summary>
public class DependencyRuleTests
{
    private const string ApplicationNamespace = "Atlas.Application";
    private const string ApplicationPremiumNamespace = "Atlas.Application.Premium";
    private const string InfrastructureNamespace = "Atlas.Infrastructure";
    private const string ApiNamespace = "Atlas.Api";

    private static readonly Assembly DomainAssembly = typeof(User).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(Atlas.Application.DependencyInjection).Assembly;
    private static readonly Assembly ApplicationPremiumAssembly = typeof(Atlas.Application.Premium.AssemblyMarker).Assembly;
    private static readonly Assembly PersistenceAssembly = typeof(Atlas.Infrastructure.Persistence.AtlasDbContext).Assembly;
    private static readonly Assembly SharedAssembly = typeof(Atlas.Shared.Result.Result).Assembly;
    private static readonly Assembly WebClientAssembly = typeof(Atlas.Web.Client.AssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;

    [Fact]
    public void Domain_should_not_depend_on_application_infrastructure_or_api()
    {
        TestResult result = Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(ApplicationNamespace, InfrastructureNamespace, ApiNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    [Fact]
    public void Domain_should_not_depend_on_external_infrastructure_libraries()
    {
        // MediatR (runtime) est exclu : seul MediatR.Contracts (interfaces marqueur INotification/IRequest)
        // est autorisé dans Atlas.Domain par CLAUDE.md. La distinction est vérifiée séparément ci-dessous
        // car NetArchTest matche les namespaces, et MediatR.Contracts utilise le namespace `MediatR`.
        TestResult result = Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "Npgsql")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    [Fact]
    public void Domain_should_only_reference_MediatR_Contracts_not_MediatR_runtime()
    {
        // CLAUDE.md autorise MediatR.Contracts (INotification, IRequest…) dans Atlas.Domain ;
        // l'assembly runtime MediatR (IPublisher, IMediator, Mediator…) reste interdite.
        AssemblyName[] referenced = DomainAssembly.GetReferencedAssemblies();

        referenced.Should().NotContain(name => name.Name == "MediatR",
            "Atlas.Domain doit éviter l'assembly runtime MediatR. " +
            "Seul le package MediatR.Contracts (interfaces marqueur pures) est autorisé.");
    }

    [Fact]
    public void Application_should_not_depend_on_infrastructure_or_api()
    {
        TestResult result = Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(InfrastructureNamespace, ApiNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    [Fact]
    public void Infrastructure_persistence_should_not_depend_on_api()
    {
        TestResult result = Types.InAssembly(PersistenceAssembly)
            .ShouldNot()
            .HaveDependencyOn(ApiNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    /// <summary>
    /// F-050 — Le cœur open source <c>Atlas.Application</c> ne doit JAMAIS référencer
    /// <c>Atlas.Application.Premium</c>. La séparation est la condition de la stratégie
    /// open core (cf. ADR-006) : la frontière premium se ferme côté hébergé via les ports
    /// déclarés dans <c>Atlas.Domain.Veille.Premium</c>, sans contamination du cœur.
    /// </summary>
    [Fact]
    public void Application_should_not_depend_on_application_premium()
    {
        TestResult result = Types.InAssembly(ApplicationAssembly)
            .ShouldNot()
            .HaveDependencyOn(ApplicationPremiumNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    /// <summary>
    /// F-050 — Le domaine ne dépend de rien (sauf <c>Atlas.Shared</c>) ; <c>Atlas.Application.Premium</c>
    /// y compris. Doublon défensif du test précédent côté domaine.
    /// </summary>
    [Fact]
    public void Domain_should_not_depend_on_application_premium()
    {
        TestResult result = Types.InAssembly(DomainAssembly)
            .ShouldNot()
            .HaveDependencyOn(ApplicationPremiumNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    /// <summary>
    /// F-050 — <c>Atlas.Application.Premium</c> est une couche de use cases : elle peut
    /// orchestrer le domaine et le cœur Application, mais ne doit jamais référencer un
    /// adapter d'infrastructure ni l'API. Les implémentations des ports premium vivront
    /// dans des projets <c>Atlas.Infrastructure.*Premium</c> dédiés, à câbler en DI dans
    /// la composition root (Atlas.Api).
    /// </summary>
    [Fact]
    public void Application_premium_should_not_depend_on_infrastructure_or_api()
    {
        TestResult result = Types.InAssembly(ApplicationPremiumAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(InfrastructureNamespace, ApiNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    /// <summary>
    /// <c>Atlas.Shared</c> est le noyau : aucun autre projet de la solution ne doit y figurer
    /// dans ses dépendances. Seuls les libs de base .NET sont autorisées.
    /// Empêche toute fuite progressive (logging, mediator, EF) dans le bas de l'hexagone.
    /// </summary>
    [Fact]
    public void Shared_should_not_depend_on_any_atlas_project_or_external_lib()
    {
        AssemblyName[] referenced = SharedAssembly.GetReferencedAssemblies();

        IEnumerable<string> illegal = referenced
            .Select(a => a.Name ?? string.Empty)
            .Where(name =>
                name.StartsWith("Atlas.", StringComparison.Ordinal)
                || name.StartsWith("MediatR", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                || name.StartsWith("Serilog", StringComparison.Ordinal)
                || name.StartsWith("Polly", StringComparison.Ordinal)
                || name.StartsWith("FluentValidation", StringComparison.Ordinal)
                || name.StartsWith("Npgsql", StringComparison.Ordinal));

        illegal.Should().BeEmpty("Atlas.Shared est le noyau : aucune dépendance projet ou tierce, hors BCL.");
    }

    /// <summary>
    /// ADR-017 — <c>Atlas.Web.Client</c> (assembly d'interactivité Blazor WASM) part dans le navigateur
    /// et est donc décompilable : même contrainte que <c>Atlas.Maui</c>. Il ne référence que
    /// <c>Atlas.Domain</c> + <c>Atlas.Shared</c>, jamais <c>Application</c>, <c>Infrastructure</c> ni
    /// <c>Api</c> (zéro logique sensible, zéro credential côté client). L'hôte <c>Atlas.Web</c>, lui,
    /// peut référencer davantage (composition root, comme <c>Atlas.Api</c>).
    /// </summary>
    [Fact]
    public void Web_client_should_only_depend_on_domain_and_shared()
    {
        TestResult result = Types.InAssembly(WebClientAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(ApplicationNamespace, ApplicationPremiumNamespace, InfrastructureNamespace, ApiNamespace)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Describe(result));
    }

    /// <summary>
    /// Anti-rejeu TOTP (RFC 6238 §5.2, docs/17 §11.1) : <c>ITotpProvider.TryVerifyCode</c> ne contrôle que la
    /// correspondance cryptographique ; c'est <c>TotpCodeVerifier</c> qui consomme ensuite le pas du code
    /// (<c>IUserRepository.TryAcceptTwoFactorStepAsync</c>). Un handler ou un endpoint qui vérifierait un code avec
    /// le port lui-même rouvrirait le rejeu sans faire échouer aucun autre test. Hors de l'adapter qui l'implémente
    /// (<c>Atlas.Infrastructure.Security</c>), seuls <c>TotpCodeVerifier</c> (vérification, point unique) et
    /// <c>SetupTwoFactorHandler</c> (génération du secret et de l'URI de provisioning) dépendent du port. Les types
    /// générés par le compilateur (machine à états d'une méthode <c>async</c>, closures) sont rattachés au type qui
    /// les déclare.
    /// </summary>
    [Fact]
    public void Only_the_totp_code_verifier_and_the_setup_handler_depend_on_the_totp_provider()
    {
        const string verifier = "Atlas.Application.Users.TwoFactor.TotpCodeVerifier";
        string[] allowed = [verifier, "Atlas.Application.Users.TwoFactor.SetupTwoFactorHandler"];

        // Un renommage ne doit pas vider la règle en silence : les types autorisés existent.
        allowed.Should().OnlyContain(name => ApplicationAssembly.GetType(name, false) != null);

        List<string> dependents = Types.InAssemblies([ApplicationAssembly, ApplicationPremiumAssembly, ApiAssembly])
            .That()
            .HaveDependencyOn(typeof(ITotpProvider).FullName!)
            .GetTypes()
            .Select(OutermostDeclaringType)
            .Select(type => type.FullName!)
            .Distinct()
            .ToList();

        // Témoin : la règle voit bien la dépendance du point de vérification unique.
        dependents.Should().Contain(verifier);
        dependents.Except(allowed).Should().BeEmpty(
            "seul TotpCodeVerifier vérifie un code TOTP (il en consomme le pas : anti-rejeu) ; " +
            "les autres types doivent l'injecter au lieu d'ITotpProvider");
    }

    /// <summary>
    /// Codes de secours à usage unique (docs/17 §15) : un code de secours ne s'accepte qu'en le consommant
    /// (<c>ITwoFactorRecoveryCodeRepository.TryConsumeAsync</c>, compare-and-set atomique), et seul
    /// <c>RecoveryCodeVerifier</c>, point d'acceptation unique, appelle cette consommation : il hache le code saisi et
    /// trace le refus d'un code déjà consommé. Un handler ou un endpoint qui consommerait un code lui-même ouvrirait un
    /// point d'acceptation hors de l'inventaire (docs/17 §15), sans cette trace. Règle au niveau de la méthode (corps
    /// IL), pas du type : les handlers d'activation (génération des codes) et de désactivation (suppression)
    /// dépendent légitimement du même port. Appels portés par un type généré (machine à états d'une méthode
    /// <c>async</c>, closure) rattachés au type qui le déclare.
    /// </summary>
    [Fact]
    public void Only_the_recovery_code_verifier_consumes_recovery_codes()
    {
        const string verifier = "Atlas.Application.Users.TwoFactor.RecoveryCodeVerifier";

        // Un renommage ne doit pas vider la règle en silence.
        ApplicationAssembly.GetType(verifier, false).Should().NotBeNull();

        MethodInfo consume = typeof(ITwoFactorRecoveryCodeRepository)
            .GetMethod(nameof(ITwoFactorRecoveryCodeRepository.TryConsumeAsync))!;

        List<string> consumers = MethodReferences
            .MethodsReferencing(consume, ApplicationAssembly, ApplicationPremiumAssembly, ApiAssembly)
            .Select(method => OutermostDeclaringType(method.DeclaringType!).FullName!)
            .Distinct()
            .ToList();

        // Témoin : la lecture de l'IL voit bien l'appel du point unique (porté par sa machine à états async).
        consumers.Should().Contain(verifier);
        consumers.Except([verifier]).Should().BeEmpty(
            "seul RecoveryCodeVerifier consomme un code de secours (il trace les rejeux) ; " +
            "les autres types doivent l'injecter au lieu d'appeler ITwoFactorRecoveryCodeRepository.TryConsumeAsync");
    }

    private static Type OutermostDeclaringType(Type type)
    {
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return type;
    }

    private static string Describe(TestResult result) =>
        result.IsSuccessful
            ? string.Empty
            : "Types en violation : " + string.Join(", ", result.FailingTypeNames ?? []);
}
