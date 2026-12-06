namespace Atlas.Domain.Companies;

/// <summary>
/// Vue allégée d'une unité légale pour les listes de résultats de recherche (cf. F-005). Comme
/// <see cref="UniteLegale"/>, elle n'est jamais exposée telle quelle : la politique de diffusion décide si le résultat
/// est listé (un entrepreneur individuel en diffusion restreinte ne l'est jamais) et quels champs il montre.
/// </summary>
/// <param name="Denomination">Dénomination ; <c>null</c> si le registre ne la fournit pas.</param>
/// <param name="StatutDiffusion">Statut de diffusion de l'élément, lu fail-closed comme pour la fiche.</param>
/// <param name="TypePersonne">Nature de la personne, lue fail-closed comme pour la fiche.</param>
public sealed record CompanySummary(
    Siren Siren,
    string? Denomination,
    string? Ville,
    Naf? ActivitePrincipale,
    StatutDiffusion StatutDiffusion,
    TypePersonne TypePersonne);
