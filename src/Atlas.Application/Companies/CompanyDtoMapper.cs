using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Companies;

namespace Atlas.Application.Companies;

/// <summary>
/// Seul constructeur de <see cref="CompanyDto"/> et <see cref="CompanySummaryDto"/> : à partir des vues de la
/// politique de diffusion uniquement (doc 04 §12.5).
/// </summary>
internal static class CompanyDtoMapper
{
    public static CompanyDto From(UniteLegaleDiffusable view)
    {
        ArgumentNullException.ThrowIfNull(view);

        AddressDto? address = view.Adresse is null
            ? null
            : new AddressDto(view.Adresse.Line, view.Adresse.PostalCode, view.Adresse.City, view.Adresse.Country);

        return new CompanyDto(
            view.Siren.Value,
            view.Denomination,
            view.FormeJuridique,
            view.ActivitePrincipale?.Code,
            view.ActivitePrincipale?.Label,
            address,
            view.DateCreation,
            IsDiffusible: view.StatutDiffusion == StatutDiffusion.Diffusible,
            [.. view.Dirigeants.Select(dirigeant => new DirigeantDto(dirigeant.Nom, dirigeant.Qualite))],
            new DiffusionDto(
                view.StatutDiffusion.ToString(),
                view.Niveau.ToString(),
                view.TypePersonne?.ToString(),
                MaskedPaths(view.Masked),
                view.CanListDocuments,
                view.CanDownloadDocuments,
                view.CanRenderReport,
                view.OppositionProspection));
    }

    public static CompanySummaryDto From(CompanySummaryDiffusable view)
    {
        ArgumentNullException.ThrowIfNull(view);

        return new CompanySummaryDto(
            view.Siren.Value,
            view.Denomination,
            view.Ville,
            view.ActivitePrincipale?.Code,
            view.StatutDiffusion.ToString());
    }

    /// <summary>Chemins JSON (camelCase, ceux du contrat HTTP) des champs masqués, dans un ordre stable.</summary>
    internal static IReadOnlyList<string> MaskedPaths(MaskedFields masked)
    {
        var paths = new List<string>();
        Add(MaskedFields.Denomination, "denomination");
        Add(MaskedFields.FormeJuridique, "formeJuridique");
        Add(MaskedFields.ActivitePrincipale, "nafCode", "nafLabel");
        Add(MaskedFields.DateCreation, "dateCreation");
        Add(MaskedFields.AddressLine, "adresse.line");
        Add(MaskedFields.PostalCode, "adresse.postalCode");
        Add(MaskedFields.City, "adresse.city");
        Add(MaskedFields.Country, "adresse.country");
        Add(MaskedFields.Dirigeants, "dirigeants");
        Add(MaskedFields.TypePersonne, "diffusion.typePersonne");
        Add(MaskedFields.OppositionProspection, "diffusion.oppositionProspection");
        return paths;

        void Add(MaskedFields field, params string[] fieldPaths)
        {
            if ((masked & field) != 0)
            {
                paths.AddRange(fieldPaths);
            }
        }
    }
}
