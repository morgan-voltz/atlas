using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Shared.Result;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Atlas.Application.UnitTests.Companies.Diffusion;

/// <summary>
/// Fabriques de test de la politique de diffusion (doc 04 §12.5). Identités <b>sentinelles</b> (<c>ZZSENTINELLE</c>,
/// <c>ZZRUE</c>, <c>ZZDIRIGEANT</c>) et SIREN jamais attribués : un test de fuite cherche ces chaînes partout.
/// </summary>
internal static class DiffusionTestKit
{
    public const string Sentinel = "ZZSENTINELLE";
    public const string SentinelStreet = "12 RUE ZZRUE";
    public const string SentinelDirigeant = "ZZDIRIGEANT";

    /// <summary>SIREN fictifs (préfixe 000, clé de Luhn valide).</summary>
    public static readonly Siren EiSiren = Siren.Create("000000018").Value;
    public static readonly Siren PmSiren = Siren.Create("000000026").Value;
    public static readonly Siren DiffusibleSiren = Siren.Create("552032534").Value;

    public static readonly InpiAccessCredentials Access = new("u", "p");

    public static UniteLegale Company(
        Siren siren,
        StatutDiffusion statut,
        TypePersonne type,
        string? denomination = Sentinel,
        bool? oppositionProspection = null) =>
        new(
            siren,
            denomination,
            type == TypePersonne.Morale ? "5499" : "1000",
            new Naf("4322A", "Travaux d'installation"),
            new Address(SentinelStreet, "69001", "Lyon", "France"),
            new DateOnly(2019, 3, 1),
            statut,
            type,
            oppositionProspection,
            [new Dirigeant(SentinelDirigeant, "Gérant")]);

    public static UniteLegale Diffusible(Siren siren, string denomination = "RENAULT") =>
        Company(siren, StatutDiffusion.Diffusible, TypePersonne.Morale, denomination);

    public static CompanySummary Summary(Siren siren, StatutDiffusion statut, TypePersonne type, string? name = Sentinel) =>
        new(siren, name, "Lyon", new Naf("4322A", null), statut, type);

    public static DiffusionPolicy Policy(
        DiffusionMode mode = DiffusionMode.Minimale,
        ILogger<DiffusionPolicy>? logger = null,
        params string[] sirensRestreints) =>
        new(Settings(mode, sirensRestreints), logger ?? NullLogger<DiffusionPolicy>.Instance);

    public static DiffusionSettings Settings(DiffusionMode mode = DiffusionMode.Minimale, params string[] sirensRestreints) =>
        DiffusionSettings.Create(mode.ToString(), sirensRestreints).Value!;

    public static DiffusableCompanyReader Reader(
        ICompanyDataProvider provider,
        DiffusionMode mode = DiffusionMode.Minimale,
        ILogger<DiffusableCompanyReader>? logger = null,
        RestrictedSirenObservations? observations = null) =>
        new(
            provider,
            Policy(mode),
            observations ?? new RestrictedSirenObservations(),
            logger ?? NullLogger<DiffusableCompanyReader>.Instance);

    /// <summary>Fiche renvoyée par le fournisseur simulé pour <paramref name="company"/>.Siren.</summary>
    public static void StubSheet(ICompanyDataProvider provider, UniteLegale company) =>
        provider.GetBySirenAsync(
                Arg.Is<Siren>(siren => siren == company.Siren), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Ok(company));

    /// <summary>Fournisseur simulé : toute fiche demandée est diffusible (statut « O », personne morale).</summary>
    public static ICompanyDataProvider ProviderWithDiffusibleSheets()
    {
        var provider = Substitute.For<ICompanyDataProvider>();
        provider.GetBySirenAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(call => Result<UniteLegale>.Ok(Diffusible(call.Arg<Siren>())));
        return provider;
    }
}

/// <summary>Journal de test : niveau, message formaté et propriétés structurées.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, string Properties)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        string properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join(" | ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
            : string.Empty;
        Entries.Add((logLevel, formatter(state, exception), properties));
    }

    /// <summary>Vrai si une ligne (message ou propriété) contient <paramref name="text"/>.</summary>
    public bool Mentions(string text) =>
        Entries.Any(entry => entry.Message.Contains(text, StringComparison.OrdinalIgnoreCase)
            || entry.Properties.Contains(text, StringComparison.OrdinalIgnoreCase));
}
