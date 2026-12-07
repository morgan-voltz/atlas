using Atlas.Domain.Companies;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Seule vue d'une unité légale qu'Atlas peut afficher, exporter, notifier ou conserver (doc 04 §12.5, glossaire
/// §5.15). Produite par <see cref="DiffusionPolicy.Apply"/> en recopiant <b>champ par champ, par liste blanche</b>
/// ce que le niveau de diffusion autorise : un champ ajouté demain à <see cref="UniteLegale"/> n'est jamais exposé
/// par défaut. Un champ masqué vaut <c>null</c> (ou une liste vide) et figure dans <see cref="Masked"/>.
/// </summary>
/// <remarks>
/// Seuls <see cref="DiffusionPolicy"/> et <see cref="DiffusableCompanyReader"/> lisent <see cref="UniteLegale"/> ;
/// règle vérifiée par les tests d'architecture.
/// </remarks>
internal sealed record UniteLegaleDiffusable(
    Siren Siren,
    StatutDiffusion StatutDiffusion,
    NiveauDiffusion Niveau,
    MaskedFields Masked,
    TypePersonne? TypePersonne,
    string? Denomination,
    string? FormeJuridique,
    Naf? ActivitePrincipale,
    Address? Adresse,
    DateOnly? DateCreation,
    IReadOnlyList<Dirigeant> Dirigeants,
    bool? OppositionProspection,
    UniteLegaleConservable Conservable)
{
    /// <summary>Entité en diffusion restreinte (statut autre que « O », ou opposition locale).</summary>
    public bool IsRestricted => StatutDiffusion != StatutDiffusion.Diffusible;

    /// <summary>
    /// Liste des pièces (type, date ; libellés neutres hors fiche complète) : refusée en mode strict.
    /// </summary>
    public bool CanListDocuments => Niveau != NiveauDiffusion.SirenSeul;

    /// <summary>
    /// Téléchargement des pièces (unitaire ou en masse) : réservé à la fiche complète, un PDF déposé ne se caviardant
    /// pas (statuts, adresse du siège, identité des dirigeants).
    /// </summary>
    public bool CanDownloadDocuments => Niveau == NiveauDiffusion.FicheComplete;

    /// <summary>Rapport PDF (F-022) : refusé en mode strict pour une entité restreinte.</summary>
    public bool CanRenderReport => Niveau != NiveauDiffusion.SirenSeul;

    public bool IsMasked(MaskedFields field) => (Masked & field) != 0;
}

/// <summary>
/// Part d'une unité légale qu'Atlas peut <b>conserver</b> dans une donnée dérivée (nom de favori, cliché F-019,
/// libellés d'événement) : indépendante du mode, pour qu'une bascule Minimale ↔ Stricte ne laisse rien à purger.
/// Entité diffusible : identité comprise ; entité restreinte (quel que soit le mode ou le type de personne) :
/// forme juridique et activité seulement, sans dénomination, adresse ni dirigeants.
/// </summary>
internal sealed record UniteLegaleConservable(
    bool IdentityWithheld,
    string? Denomination,
    string? FormeJuridique,
    string? NafCode,
    string? AdresseLine,
    IReadOnlyList<Dirigeant> Dirigeants);
