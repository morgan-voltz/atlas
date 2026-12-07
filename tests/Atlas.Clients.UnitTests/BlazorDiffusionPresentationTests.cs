using Atlas.Web.Client.Models;

namespace Atlas.Clients.UnitTests;

/// <summary>Contrat exécuté sur la copie du client Blazor transitoire (<c>Atlas.Web.Client</c>).</summary>
public sealed class BlazorDiffusionPresentationTests : DiffusionPresentationContract<CompanyResponse>
{
    protected override string SearchCoverageNote => DiffusionPresentation.SearchCoverageNote;

    protected override CompanyResponse Company(
        string? niveau,
        string? statut,
        string? typePersonne = null,
        string[]? masked = null,
        string? denomination = null,
        string? line = null,
        string? city = null,
        bool isDiffusible = false) =>
        new(
            Siren,
            denomination,
            "1000",
            "4322A",
            null,
            line is null && city is null ? null : new AddressResponse(line, null, city, null),
            null,
            isDiffusible || statut == "Diffusible",
            [],
            niveau is null
                ? null
                : new DiffusionResponse(
                    statut!,
                    niveau,
                    typePersonne,
                    masked ?? [],
                    DocumentsListable: niveau != "SirenSeul",
                    DocumentsDownloadable: niveau == "FicheComplete",
                    ReportAvailable: niveau != "SirenSeul",
                    OppositionProspection: null));

    protected override string Heading(CompanyResponse company) => DiffusionPresentation.Heading(company);

    protected override string? Subtitle(CompanyResponse company) => DiffusionPresentation.Subtitle(company);

    protected override string PageName(CompanyResponse company) => DiffusionPresentation.PageName(company);

    protected override string? StatusChip(CompanyResponse company) => DiffusionPresentation.StatusChip(company);

    protected override string? SummaryStatusChip(string? statut) =>
        DiffusionPresentation.StatusChip(new CompanySummaryResponse(Siren, "ZZSOCIETE", "Paris", null, statut));

    protected override string? Caveat(CompanyResponse company) => DiffusionPresentation.Caveat(company);

    protected override string AddressLabel(CompanyResponse company) => DiffusionPresentation.AddressLabel(company);

    protected override string? FormatAddress(CompanyResponse company) => DiffusionPresentation.FormatAddress(company);

    protected override bool ShowDirigeantsSection(CompanyResponse company) =>
        DiffusionPresentation.ShowDirigeantsSection(company);

    protected override string DirigeantsEmptyMessage(CompanyResponse company) =>
        DiffusionPresentation.DirigeantsEmptyMessage(company);

    protected override string FavoriteName(string? name) => DiffusionPresentation.FavoriteName(name);

    protected override string FavoriteAccessibleName(string? name) =>
        DiffusionPresentation.FavoriteAccessibleName(Siren, name);

    protected override string RemoveFavoriteLabel(string? name) =>
        DiffusionPresentation.RemoveFavoriteLabel(Siren, name);
}
