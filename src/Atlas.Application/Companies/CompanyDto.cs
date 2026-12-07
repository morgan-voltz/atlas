namespace Atlas.Application.Companies;

/// <summary>
/// Fiche entreprise exposée par l'API (F-004), toujours issue de la vue de la politique de diffusion
/// (doc 04 §12.5) : un champ masqué vaut <c>null</c> (ou une liste vide) et figure dans
/// <see cref="DiffusionDto.MaskedFields"/>.
/// </summary>
/// <param name="Denomination">Dénomination ; <c>null</c> si masquée ou non fournie par le registre.</param>
/// <param name="IsDiffusible">
/// <b>Déprécié</b> (retrait à la release suivante) : <c>true</c> ssi <see cref="DiffusionDto.Statut"/> vaut
/// « Diffusible ». Lire le bloc <see cref="Diffusion"/>.
/// </param>
/// <param name="Diffusion">Statut, niveau de diffusion appliqué, champs masqués et capacités.</param>
public sealed record CompanyDto(
    string Siren,
    string? Denomination,
    string? FormeJuridique,
    string? NafCode,
    string? NafLabel,
    AddressDto? Adresse,
    DateOnly? DateCreation,
    bool IsDiffusible,
    IReadOnlyList<DirigeantDto> Dirigeants,
    DiffusionDto Diffusion);

public sealed record AddressDto(string? Line, string? PostalCode, string? City, string? Country);

public sealed record DirigeantDto(string Nom, string? Qualite);

/// <summary>
/// Bloc <c>diffusion</c> de la fiche (doc 11, doc 04 §12.5).
/// </summary>
/// <param name="Statut">« Diffusible », « Partielle » ou « Inconnu » (statut non communiqué, traité comme
/// restreint).</param>
/// <param name="Niveau">« FicheComplete », « AdresseMasquee », « IdentiteMasquee » ou « SirenSeul ».</param>
/// <param name="TypePersonne">« Physique », « Morale » ou « Inconnu » ; <c>null</c> si masqué (mode strict).</param>
/// <param name="MaskedFields">
/// Chemins JSON des catégories retenues par le niveau appliqué (<c>denomination</c>, <c>adresse.line</c>,
/// <c>dirigeants</c>…), qu'une valeur existe ou non au registre (leur existence n'est pas révélée). Un champ vide
/// hors de cette liste est absent du registre.
/// </param>
/// <param name="DocumentsListable">Liste des pièces disponible (type et date, libellés neutres hors fiche
/// complète).</param>
/// <param name="DocumentsDownloadable">Téléchargement des pièces autorisé (fiche complète seulement).</param>
/// <param name="ReportAvailable">Rapport PDF disponible.</param>
/// <param name="OppositionProspection">
/// Opposition à la prospection commerciale (art. R. 123-320 C. com.) ; <c>null</c> si non communiquée ou masquée.
/// </param>
public sealed record DiffusionDto(
    string Statut,
    string Niveau,
    string? TypePersonne,
    IReadOnlyList<string> MaskedFields,
    bool DocumentsListable,
    bool DocumentsDownloadable,
    bool ReportAvailable,
    bool? OppositionProspection);
