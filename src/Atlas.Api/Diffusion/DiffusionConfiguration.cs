using Atlas.Application.Companies.Diffusion;
using Atlas.Shared.Result;

namespace Atlas.Api.Diffusion;

/// <summary>
/// Lecture de la section <c>Diffusion</c> (doc 04 §12.5) : <c>Mode</c> (« Minimale » par défaut, ou « Stricte ») et
/// <c>SirensRestreints</c> (liste d'opposition locale, tableau ou chaîne séparée par des virgules). Toute valeur
/// invalide <b>bloque le démarrage</b> : jamais de repli silencieux vers un mode moins protecteur.
/// </summary>
internal static class DiffusionConfiguration
{
    public const string SectionName = "Diffusion";

    /// <exception cref="InvalidOperationException">Section invalide (mode inconnu, vide, numérique ; SIREN
    /// invalide).</exception>
    public static DiffusionSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        IConfigurationSection section = configuration.GetSection(SectionName);
        IConfigurationSection sirens = section.GetSection("SirensRestreints");

        // Tableau (Diffusion__SirensRestreints__0=…) ou valeur unique (Diffusion__SirensRestreints=a,b) : les deux
        // formes sont lues, pour qu'une variable d'environnement mal formée ne soit jamais ignorée en silence.
        IEnumerable<string?> rawSirens = sirens.GetChildren().Select(child => child.Value).Append(sirens.Value);

        Result<DiffusionSettings> settings = DiffusionSettings.Create(section["Mode"], rawSirens);
        if (settings.IsFailure)
        {
            throw new InvalidOperationException(
                $"Configuration « {SectionName} » invalide : {settings.Error!.Message} "
                + "L'API ne démarre pas (doc 04 §12.5).");
        }

        return settings.Value!;
    }
}
