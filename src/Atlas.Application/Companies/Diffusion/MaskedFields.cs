namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Champs d'une unité légale masqués par la politique de diffusion : distingue « masqué » de « absent du registre »
/// (un champ masqué vaut <c>null</c> ou une liste vide, comme un champ absent).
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
