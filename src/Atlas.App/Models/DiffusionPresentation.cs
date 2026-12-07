using System.Linq;

namespace Atlas.App.Models;

/// <summary>
/// Libellés d'une fiche en diffusion restreinte (doc 04 §12.5, doc 12 §4). L'API envoie une fiche déjà masquée : ce
/// client n'ajoute ni ne retire aucune donnée, il dit pourquoi une information manque, <b>sans en affirmer la cause</b>
/// (une opposition peut porter sur l'identité de la personne — al. 2 de l'art. R. 123-232-1 du code de commerce — ou
/// sur le siège ou un établissement — al. 3). Même logique que <c>Atlas.Web.Client.Models.DiffusionPresentation</c>
/// (client Blazor transitoire) ; tests dans <c>Atlas.Clients.UnitTests</c>, qui compilent les deux copies.
/// </summary>
public static class DiffusionPresentation
{
    /// <summary>
    /// Fait de couverture de la recherche par nom (doc 12 §7) : statique, indépendant de la requête et vrai dans les
    /// deux modes (en mode strict, aucune entreprise restreinte n'est listée ; en mode minimal, aucun entrepreneur
    /// individuel restreint). La recherche par SIREN reste possible dans les deux têtes.
    /// </summary>
    public const string SearchCoverageNote =
        "Les entreprises en diffusion restreinte — dont les entrepreneurs individuels en diffusion partielle ou au "
        + "statut de diffusion non communiqué — peuvent ne pas apparaître dans la recherche par nom. "
        + "Recherchez-les par leur SIREN.";

    /// <summary>Niveau appliqué par l'API ; à défaut de bloc (API antérieure), déduit de l'ancien booléen.</summary>
    public static string Niveau(CompanyResponse company) =>
        company.Diffusion?.Niveau ?? (company.IsDiffusible ? "FicheComplete" : "SirenSeul");

    public static bool IsRestricted(CompanyResponse company) => Niveau(company) != "FicheComplete";

    public static bool IsMasked(CompanyResponse company, string path) =>
        company.Diffusion?.MaskedFields.Contains(path) ?? false;

    /// <summary>En-tête (h2) : la dénomination si elle est diffusée, sinon un libellé générique.</summary>
    public static string Heading(CompanyResponse company) => Niveau(company) switch
    {
        "IdentiteMasquee" => company.Diffusion?.TypePersonne == "Physique" ? "Entrepreneur individuel" : "Entreprise",
        "SirenSeul" => $"Entreprise {FormatSiren(company.Siren)}",
        _ => company.Denomination ?? "Dénomination non communiquée",
    };

    /// <summary>Sous-titre de l'en-tête quand l'identité est masquée.</summary>
    public static string? Subtitle(CompanyResponse company) =>
        Niveau(company) == "IdentiteMasquee" ? "Identité non diffusée" : null;

    /// <summary>Titre de page (historique du navigateur) : jamais un nom masqué.</summary>
    public static string PageName(CompanyResponse company) =>
        company.Denomination is { Length: > 0 } name && !IsMasked(company, "denomination")
            ? name
            : $"Entreprise {FormatSiren(company.Siren)}";

    /// <summary>
    /// Puce de statut (texte, jamais la couleur seule — doc 06) : le statut tel que l'API le communique, un statut
    /// inconnu se disant comme tel (doc 12 §4), quel que soit le niveau.
    /// </summary>
    public static string? StatusChip(CompanyResponse company)
    {
        if (!IsRestricted(company))
        {
            return null;
        }

        return company.Diffusion?.Statut switch
        {
            "Inconnu" => "Statut de diffusion inconnu",
            "Partielle" => "Diffusion partielle",
            _ => "Diffusion restreinte", // API antérieure : seul l'ancien booléen est connu.
        };
    }

    /// <summary>Puce d'un résultat de recherche (personne morale restreinte listée en mode minimal).</summary>
    public static string? StatusChip(CompanySummaryResponse company) => company.StatutDiffusion switch
    {
        null or "Diffusible" => null,
        "Inconnu" => "Statut de diffusion inconnu",
        _ => "Diffusion partielle",
    };

    /// <summary>Note toujours visible (non repliable) expliquant ce qui n'est pas affiché.</summary>
    public static string? Caveat(CompanyResponse company)
    {
        string? statut = company.Diffusion?.Statut;
        bool partielle = statut == "Partielle";
        string entreprise = company.Diffusion?.TypePersonne == "Physique"
            ? "cet entrepreneur individuel"
            : "cette entreprise";
        return Niveau(company) switch
        {
            "FicheComplete" => null,
            "AdresseMasquee" when partielle =>
                "Diffusion partielle : l'adresse précise de cette entreprise n'est pas diffusée "
                + "(art. R. 123-232-1 du code de commerce).",
            "AdresseMasquee" =>
                "Statut de diffusion non communiqué par le registre : par précaution, Atlas n'affiche pas "
                + "l'adresse précise de cette entreprise.",
            "IdentiteMasquee" when partielle =>
                $"Diffusion partielle : l'identité de {entreprise} n'est pas diffusée (art. R. 123-232-1 du code "
                + "de commerce). Atlas n'affiche ni son nom, ni son nom commercial, ni son adresse précise, "
                + "ni ses dirigeants.",
            "IdentiteMasquee" =>
                "Statut de diffusion non communiqué par le registre : par précaution, Atlas n'affiche ni "
                + "l'identité, ni l'adresse précise, ni les dirigeants de cette entreprise.",
            _ when partielle =>
                "Diffusion partielle : les données de cette entreprise ne sont pas diffusées par Atlas. "
                + "Seul le SIREN est affiché.",
            _ when statut == "Inconnu" =>
                "Statut de diffusion non communiqué par le registre : par précaution, Atlas n'affiche que le SIREN "
                + "de cette entreprise.",
            _ => "Diffusion restreinte : les données de cette entreprise ne sont pas diffusées par Atlas. "
                + "Seul le SIREN est affiché.",
        };
    }

    /// <summary>Puce de l'opposition à la prospection (fait affiché, jamais exploité — doc 12 §4).</summary>
    public const string OppositionProspectionChip = "Opposition à la prospection";

    /// <summary>
    /// Référence légale affichée à côté de la puce d'opposition à la prospection : visible, jamais dans une seule
    /// infobulle (inaccessible au clavier et au tactile — doc 06).
    /// </summary>
    public const string OppositionProspectionReference = "art. R. 123-320 C. com.";

    /// <summary>
    /// Libellé du fait « adresse » : « Siège » en général, « Commune » quand seule la commune est diffusée.
    /// </summary>
    public static string AddressLabel(CompanyResponse company) =>
        Niveau(company) == "IdentiteMasquee" ? "Commune" : "Siège";

    /// <summary>Adresse affichée, avec la mention « adresse précise non diffusée » quand la voie est masquée.</summary>
    public static string? FormatAddress(CompanyResponse company)
    {
        AddressResponse? a = company.Adresse;
        bool lineMasked = IsMasked(company, "adresse.line");
        string[] parts =
        [
            lineMasked ? string.Empty : a?.Line ?? string.Empty,
            string.Join(' ', new[] { a?.PostalCode, a?.City }.Where(s => !string.IsNullOrWhiteSpace(s))),
            a?.Country ?? string.Empty,
        ];

        string joined = string.Join(", ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (lineMasked && Niveau(company) == "AdresseMasquee")
        {
            return string.IsNullOrWhiteSpace(joined)
                ? "Adresse précise non diffusée"
                : $"{joined} — adresse précise non diffusée";
        }

        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }

    /// <summary>
    /// Section « Dirigeants » : masquée en mode strict, « non diffusés » quand l'identité est masquée.
    /// </summary>
    public static bool ShowDirigeantsSection(CompanyResponse company) => Niveau(company) != "SirenSeul";

    public static string DirigeantsEmptyMessage(CompanyResponse company)
    {
        if (!IsMasked(company, "dirigeants"))
        {
            return "Aucun dirigeant publié au RNE pour cette entreprise.";
        }

        return company.Diffusion?.Statut == "Partielle"
            ? "Dirigeants non diffusés (diffusion partielle)."
            : "Dirigeants non diffusés (statut de diffusion non communiqué).";
    }

    /// <summary>
    /// Nom d'un favori : <c>null</c> = nom non validé ou non diffusé (entreprise restreinte, non évaluée).
    /// </summary>
    public static string FavoriteName(string? name) => string.IsNullOrWhiteSpace(name) ? "Nom non affiché" : name;

    /// <summary>Libellé accessible d'un favori sans nom : SIREN épelé par groupes.</summary>
    public static string FavoriteAccessibleName(string siren, string? name) =>
        string.IsNullOrWhiteSpace(name) ? $"Entreprise SIREN {FormatSiren(siren)}, nom non affiché" : name;

    /// <summary>Libellé accessible du bouton de retrait d'un favori (phrase complète, nom absent compris).</summary>
    public static string RemoveFavoriteLabel(string siren, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? $"Retirer du suivi l'entreprise SIREN {FormatSiren(siren)} (nom non affiché)"
            : $"Retirer {name} du suivi";

    public static string FormatSiren(string siren) =>
        siren.Length == 9 ? $"{siren[..3]} {siren[3..6]} {siren[6..]}" : siren;
}
