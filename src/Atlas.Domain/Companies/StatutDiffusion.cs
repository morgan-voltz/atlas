namespace Atlas.Domain.Companies;

/// <summary>
/// Statut de diffusion d'une unité légale au répertoire Sirene (INSEE), relayé par le RNE dans le champ
/// <c>diffusionINSEE</c> (glossaire §5.12, doc 04 §12.5). Lecture <b>fail-closed</b> : seule la valeur « O » est
/// diffusible ; toute autre valeur, et l'absence du champ, est traitée comme une diffusion restreinte.
/// </summary>
public enum StatutDiffusion
{
    /// <summary>
    /// Champ absent, vide, non textuel ou valeur non reconnue : traité comme une diffusion restreinte (jamais comme
    /// une diffusion complète) et journalisé par la politique de diffusion.
    /// </summary>
    Inconnu = 0,

    /// <summary>« O » : diffusion complète.</summary>
    Diffusible = 1,

    /// <summary>
    /// « P » (diffusion partielle, art. R. 123-232-1 du code de commerce) ou « N » (ancien code, converti en « P » par
    /// l'INSEE).
    /// </summary>
    Partielle = 2,
}
