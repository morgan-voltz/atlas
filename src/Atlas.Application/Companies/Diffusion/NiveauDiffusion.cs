namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Niveau de diffusion qu'Atlas applique à une unité légale, décidé par <see cref="DiffusionPolicy"/> à partir du
/// statut de diffusion, du type de personne et du mode (doc 04 §12.5, glossaire §5.15).
/// </summary>
internal enum NiveauDiffusion
{
    /// <summary>Statut « O » : fiche complète.</summary>
    FicheComplete = 0,

    /// <summary>
    /// Personne morale restreinte, mode minimal (R. 123-232-1 al. 3) : adresse précise (voie, code postal) masquée,
    /// documents non téléchargeables.
    /// </summary>
    AdresseMasquee = 1,

    /// <summary>
    /// Personne physique (ou type inconnu) restreinte, mode minimal (al. 2) : identité, adresse précise et dirigeants
    /// masqués ; SIREN, commune, forme juridique, activité et dates conservés.
    /// </summary>
    IdentiteMasquee = 2,

    /// <summary>Toute entité restreinte en mode strict : SIREN et statut seulement.</summary>
    SirenSeul = 3,
}
