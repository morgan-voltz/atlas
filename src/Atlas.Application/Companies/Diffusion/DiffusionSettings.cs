using Atlas.Domain.Companies;
using Atlas.Shared.Result;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Configuration de la politique de diffusion (section <c>Diffusion</c>, doc 04 §12.5). Construite par
/// <see cref="Create"/>, qui refuse toute valeur invalide : l'API ne démarre pas plutôt que d'appliquer en silence un
/// mode moins protecteur.
/// </summary>
public sealed class DiffusionSettings
{
    private DiffusionSettings(DiffusionMode mode, IReadOnlySet<Siren> sirensRestreints)
    {
        Mode = mode;
        SirensRestreints = sirensRestreints;
    }

    /// <summary>Configuration par défaut (section absente) : mode minimal, aucune opposition locale.</summary>
    public static DiffusionSettings Default { get; } = new(DiffusionMode.Minimale, new HashSet<Siren>());

    public DiffusionMode Mode { get; }

    /// <summary>
    /// Liste d'opposition locale (<c>Diffusion:SirensRestreints</c>) : SIREN traités comme en diffusion partielle et
    /// comme des personnes physiques quel que soit le JSON du RNE (relais RNE en retard sur Sirene, opposition
    /// adressée directement à Atlas). Données personnelles : renseignée par variable d'environnement, jamais commitée.
    /// </summary>
    public IReadOnlySet<Siren> SirensRestreints { get; }

    /// <summary>
    /// Valide les valeurs brutes de configuration. <paramref name="mode"/> absent (<c>null</c>) = mode minimal ; toute
    /// autre valeur doit être exactement « Minimale » ou « Stricte » (casse ignorée) — une valeur vide, numérique
    /// (« 2 », « -1 »), combinée (« Minimale,Stricte ») ou mal orthographiée est refusée. Chaque entrée de
    /// <paramref name="sirensRestreints"/> doit être un SIREN valide ; une entrée peut en porter plusieurs, séparés par
    /// des virgules, points-virgules ou espaces.
    /// </summary>
    public static Result<DiffusionSettings> Create(string? mode, IEnumerable<string?> sirensRestreints)
    {
        ArgumentNullException.ThrowIfNull(sirensRestreints);

        DiffusionMode parsedMode;
        if (mode is null)
        {
            parsedMode = DiffusionMode.Minimale;
        }
        else if (string.Equals(mode.Trim(), nameof(DiffusionMode.Minimale), StringComparison.OrdinalIgnoreCase))
        {
            parsedMode = DiffusionMode.Minimale;
        }
        else if (string.Equals(mode.Trim(), nameof(DiffusionMode.Stricte), StringComparison.OrdinalIgnoreCase))
        {
            parsedMode = DiffusionMode.Stricte;
        }
        else
        {
            return Result<DiffusionSettings>.Fail(new InvalidDiffusionSettingsError(
                $"Diffusion:Mode « {mode} » invalide : valeurs admises « Minimale » ou « Stricte »."));
        }

        var sirens = new HashSet<Siren>();
        foreach (string? entry in sirensRestreints)
        {
            foreach (string raw in (entry ?? string.Empty).Split(
                         [',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                Result<Siren> siren = Siren.Create(raw);
                if (siren.IsFailure)
                {
                    // La valeur fautive n'est pas recopiée : c'est l'identifiant d'une personne en opposition.
                    return Result<DiffusionSettings>.Fail(new InvalidDiffusionSettingsError(
                        "Diffusion:SirensRestreints contient une valeur qui n'est pas un SIREN valide."));
                }

                sirens.Add(siren.Value);
            }
        }

        return Result<DiffusionSettings>.Ok(new DiffusionSettings(parsedMode, sirens));
    }

    private sealed record InvalidDiffusionSettingsError(string Detail)
        : Error("configuration.diffusion_invalide", Detail);
}
