namespace Atlas.Domain.Companies;

/// <summary>
/// Nature de la personne immatriculée au RNE (champ <c>typePersonne</c>, blocs <c>personnePhysique</c> /
/// <c>personneMorale</c>, forme juridique de la catégorie 1000), glossaire §5.13. Fail-closed : la politique de
/// diffusion traite <see cref="Inconnu"/> comme une personne physique (identité masquée).
/// </summary>
public enum TypePersonne
{
    /// <summary>Indéterminé (aucun indice, ou exploitation seule) : traité comme une personne physique.</summary>
    Inconnu = 0,

    /// <summary>Personne physique (entrepreneur individuel) : sa dénomination est son nom.</summary>
    Physique = 1,

    /// <summary>Personne morale (société, association…).</summary>
    Morale = 2,
}
