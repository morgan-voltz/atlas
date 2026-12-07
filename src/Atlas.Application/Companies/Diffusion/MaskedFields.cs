namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Catégories de champs <b>retenues</b> par le niveau de diffusion appliqué, qu'une valeur existe ou non au registre :
/// leur existence n'est pas révélée (un champ retenu vaut <c>null</c> ou une liste vide, comme un champ absent).
/// Seul un champ vide <b>hors</b> de ces catégories est réellement absent du registre.
/// </summary>
[Flags]
internal enum MaskedFields
{
    None = 0,
    Denomination = 1 << 0,
    FormeJuridique = 1 << 1,
    ActivitePrincipale = 1 << 2,
    DateCreation = 1 << 3,
    AddressLine = 1 << 4,
    PostalCode = 1 << 5,
    City = 1 << 6,
    Country = 1 << 7,
    Dirigeants = 1 << 8,
    TypePersonne = 1 << 9,
    OppositionProspection = 1 << 10,
}
