namespace Atlas.Domain.Companies;

/// <summary>
/// Vue complète d'une unité légale telle que renvoyée par le RNE (cf. glossaire 5.2).
/// Modèle de lecture construit par l'adapter INPI ; non persisté en MVP 1.
/// </summary>
/// <remarks>
/// <b>Ne jamais exposer, notifier ni conserver directement</b> : toute sortie et toute donnée dérivée passent par la
/// politique de diffusion de l'Application (doc 04 §12.5), seule à savoir quels champs une entité en diffusion
/// restreinte laisse voir. Il n'y a volontairement plus de raccourci booléen « diffusible ».
/// </remarks>
/// <param name="Denomination">
/// Dénomination (pour un entrepreneur individuel : son nom) ; <c>null</c> si le registre ne la fournit pas.
/// </param>
/// <param name="StatutDiffusion">Statut de diffusion lu fail-closed (champ <c>diffusionINSEE</c>).</param>
/// <param name="TypePersonne">Nature de la personne immatriculée (fail-closed : indéterminée = physique).</param>
/// <param name="OppositionProspection">
/// Opposition à la prospection commerciale (art. R. 123-320 C. com., champ <c>diffusionCommerciale</c> à
/// <c>false</c>) ; <c>null</c> si le registre ne la communique pas.
/// </param>
public sealed record UniteLegale(
    Siren Siren,
    string? Denomination,
    string? FormeJuridique,
    Naf? ActivitePrincipale,
    Address? Adresse,
    DateOnly? DateCreation,
    StatutDiffusion StatutDiffusion,
    TypePersonne TypePersonne,
    bool? OppositionProspection,
    IReadOnlyList<Dirigeant> Dirigeants);
