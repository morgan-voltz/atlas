using Atlas.Domain.Companies;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Résultat de recherche par nom autorisé par la politique de diffusion (liste blanche, doc 04 §12.5) : seuls les
/// niveaux <see cref="NiveauDiffusion.FicheComplete"/> et <see cref="NiveauDiffusion.AdresseMasquee"/> sont listés
/// (même masqué, un résultat d'entrepreneur individuel confirmerait le lien nom ↔ SIREN que l'opposition interdit).
/// La commune (<see cref="Ville"/>) est diffusable à ces deux niveaux.
/// </summary>
internal sealed record CompanySummaryDiffusable(
    Siren Siren,
    StatutDiffusion StatutDiffusion,
    NiveauDiffusion Niveau,
    string? Denomination,
    string? Ville,
    Naf? ActivitePrincipale);
