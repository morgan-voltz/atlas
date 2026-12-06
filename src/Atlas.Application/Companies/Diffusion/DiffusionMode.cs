namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Mode de la politique de diffusion (configuration <c>Diffusion:Mode</c>, doc 04 §12.5, glossaire §12.14).
/// Le mode ne change que les sorties calculées à la demande (fiche, rapport PDF, recherche, pièces) : les données
/// conservées (favoris, clichés, événements, mentions) ne gardent jamais l'identité d'une entité restreinte, quel que
/// soit le mode, si bien qu'une bascule de mode ne laisse rien à purger.
/// </summary>
public enum DiffusionMode
{
    /// <summary>
    /// Lecture de l'art. R. 123-232-1 du code de commerce (défaut) : entrepreneur individuel restreint réduit au SIREN,
    /// à la commune et aux informations non identifiantes ; personne morale restreinte sans adresse précise.
    /// </summary>
    Minimale = 0,

    /// <summary>
    /// Lecture littérale de la doc INPI (« un rediffuseur ne peut donc pas les rediffuser ») : toute entité restreinte
    /// est réduite à son SIREN, exclue de la recherche par nom, sans pièce ni rapport.
    /// </summary>
    Stricte = 1,
}
