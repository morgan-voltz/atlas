using FluentAssertions;

namespace Atlas.Clients.UnitTests;

/// <summary>
/// Contrat des libellés d'une entreprise en diffusion restreinte (doc 04 §12.5, doc 12 §4/§7), exécuté sur chacune des
/// deux copies de <c>DiffusionPresentation</c> (tête Uno, client Blazor transitoire). L'API envoie une fiche déjà
/// masquée : ces fonctions ne doivent jamais remettre un nom masqué dans un titre, ni affirmer une cause, ni taire un
/// statut inconnu, ni présenter comme entrepreneur individuel une entité dont le type n'est pas lu comme tel.
/// </summary>
/// <typeparam name="TCompany">Type de fiche de la tête testée.</typeparam>
public abstract class DiffusionPresentationContract<TCompany>
{
    protected const string Siren = "000000018";
    protected const string SirenGroups = "000 000 018";

    /// <summary>
    /// Fiche d'une tête, telle que l'API l'envoie (bloc <c>diffusion</c> ou, s'il manque, API antérieure).
    /// </summary>
    protected abstract TCompany Company(
        string? niveau,
        string? statut,
        string? typePersonne = null,
        string[]? masked = null,
        string? denomination = null,
        string? line = null,
        string? city = null,
        bool isDiffusible = false);

    protected abstract string SearchCoverageNote { get; }

    protected abstract string Heading(TCompany company);

    protected abstract string? Subtitle(TCompany company);

    protected abstract string PageName(TCompany company);

    protected abstract string? StatusChip(TCompany company);

    protected abstract string? SummaryStatusChip(string? statut);

    protected abstract string? Caveat(TCompany company);

    protected abstract string AddressLabel(TCompany company);

    protected abstract string? FormatAddress(TCompany company);

    protected abstract bool ShowDirigeantsSection(TCompany company);

    protected abstract string DirigeantsEmptyMessage(TCompany company);

    protected abstract string FavoriteName(string? name);

    protected abstract string FavoriteAccessibleName(string? name);

    protected abstract string RemoveFavoriteLabel(string? name);

    private static readonly string[] IdentityMasked =
        ["denomination", "adresse.line", "adresse.postalCode", "dirigeants"];
    private static readonly string[] AddressMasked = ["adresse.line", "adresse.postalCode"];

    [Theory]
    [InlineData("FicheComplete", "Diffusible", "Morale", "RENAULT")]
    [InlineData("AdresseMasquee", "Partielle", "Morale", "ZZSOCIETE")]
    [InlineData("IdentiteMasquee", "Partielle", "Physique", "Entrepreneur individuel")]
    [InlineData("IdentiteMasquee", "Inconnu", "Inconnu", "Entreprise")]
    [InlineData("IdentiteMasquee", "Partielle", "Morale", "Entreprise")] // SIREN de la liste d'opposition locale
    [InlineData("SirenSeul", "Partielle", null, $"Entreprise {SirenGroups}")]
    public void The_heading_names_only_a_diffused_identity(string niveau, string statut, string? type, string expected)
    {
        string? denomination = niveau is "FicheComplete" or "AdresseMasquee" ? expected : null;

        Heading(Company(niveau, statut, type, denomination: denomination)).Should().Be(expected);
    }

    [Fact]
    public void A_masked_identity_gets_a_subtitle_only_at_its_level()
    {
        Subtitle(Company("IdentiteMasquee", "Partielle", "Physique", IdentityMasked))
            .Should().Be("Identité non diffusée");
        Subtitle(Company("AdresseMasquee", "Partielle", "Morale", AddressMasked, denomination: "ZZSOCIETE"))
            .Should().BeNull();
    }

    [Fact]
    public void The_page_title_never_carries_a_masked_name()
    {
        // Défense en profondeur : même si une dénomination arrivait avec un champ masqué, l'historique du navigateur
        // n'en garde pas trace.
        PageName(Company("IdentiteMasquee", "Partielle", "Physique", IdentityMasked, denomination: "ZZSENTINELLE"))
            .Should().Be($"Entreprise {SirenGroups}");
        PageName(Company("SirenSeul", "Partielle")).Should().Be($"Entreprise {SirenGroups}");
        PageName(Company("FicheComplete", "Diffusible", "Morale", denomination: "RENAULT")).Should().Be("RENAULT");
    }

    [Theory]
    [InlineData("FicheComplete", "Diffusible", null)]
    [InlineData("AdresseMasquee", "Partielle", "Diffusion partielle")]
    [InlineData("IdentiteMasquee", "Inconnu", "Statut de diffusion inconnu")]
    [InlineData("SirenSeul", "Partielle", "Diffusion partielle")]
    [InlineData("SirenSeul", "Inconnu", "Statut de diffusion inconnu")] // un statut inconnu se dit comme tel
    public void The_status_chip_states_the_status_whatever_the_level(string niveau, string statut, string? expected) =>
        StatusChip(Company(niveau, statut)).Should().Be(expected);

    [Fact]
    public void Without_a_diffusion_block_the_former_boolean_still_restricts()
    {
        TCompany legacy = Company(niveau: null, statut: null, isDiffusible: false);

        StatusChip(legacy).Should().Be("Diffusion restreinte");
        Heading(legacy).Should().Be($"Entreprise {SirenGroups}");
        Caveat(legacy).Should().Contain("Seul le SIREN est affiché");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Diffusible", null)]
    [InlineData("Partielle", "Diffusion partielle")]
    [InlineData("Inconnu", "Statut de diffusion inconnu")]
    public void A_listed_search_result_states_its_status(string? statut, string? expected) =>
        SummaryStatusChip(statut).Should().Be(expected);

    [Theory]
    [InlineData("AdresseMasquee", "Partielle", "Morale", "Diffusion partielle : l'adresse précise", "R. 123-232-1")]
    [InlineData("AdresseMasquee", "Inconnu", "Morale", "Statut de diffusion non communiqué", "par précaution")]
    [InlineData("IdentiteMasquee", "Partielle", "Physique", "l'identité de cet entrepreneur", "R. 123-232-1")]
    [InlineData("IdentiteMasquee", "Partielle", "Morale", "l'identité de cette entreprise", "R. 123-232-1")]
    [InlineData("IdentiteMasquee", "Inconnu", "Physique", "Statut de diffusion non communiqué", "par précaution")]
    [InlineData("SirenSeul", "Partielle", null, "Diffusion partielle", "Seul le SIREN est affiché")]
    [InlineData("SirenSeul", "Inconnu", null, "Statut de diffusion non communiqué", "que le SIREN")]
    public void The_caveat_says_what_is_missing_and_whether_the_status_is_known(
        string niveau, string statut, string? type, string expectedStart, string expectedDetail)
    {
        string? caveat = Caveat(Company(niveau, statut, type));

        caveat.Should().Contain(expectedStart).And.Contain(expectedDetail);
        caveat.Should().NotContainAny(["opposé", "sécurité"], "la cause d'un statut partiel n'est jamais affirmée");
    }

    [Fact]
    public void A_full_sheet_has_no_caveat() =>
        Caveat(Company("FicheComplete", "Diffusible", "Morale", denomination: "RENAULT")).Should().BeNull();

    [Fact]
    public void A_masked_street_is_announced_and_only_the_commune_is_shown()
    {
        FormatAddress(Company("AdresseMasquee", "Partielle", "Morale", AddressMasked, "ZZSOCIETE", city: "Paris"))
            .Should().Be("Paris — adresse précise non diffusée");
        FormatAddress(Company("AdresseMasquee", "Partielle", "Morale", AddressMasked, "ZZSOCIETE"))
            .Should().Be("Adresse précise non diffusée", "les catégories masquées le sont qu'une valeur existe ou non");
        TCompany ei = Company("IdentiteMasquee", "Partielle", "Physique", IdentityMasked, city: "Lyon");
        FormatAddress(ei).Should().Be("Lyon");
        AddressLabel(ei).Should().Be("Commune");
        FormatAddress(Company("FicheComplete", "Diffusible", "Morale", line: "13 QUAI LE GALLO", city: "Boulogne"))
            .Should().Be("13 QUAI LE GALLO, Boulogne");
    }

    [Fact]
    public void Masked_officers_are_announced_with_the_status()
    {
        DirigeantsEmptyMessage(Company("IdentiteMasquee", "Partielle", "Physique", IdentityMasked))
            .Should().Be("Dirigeants non diffusés (diffusion partielle).");
        DirigeantsEmptyMessage(Company("IdentiteMasquee", "Inconnu", "Physique", IdentityMasked))
            .Should().Be("Dirigeants non diffusés (statut de diffusion non communiqué).");
        DirigeantsEmptyMessage(Company("FicheComplete", "Diffusible", "Morale"))
            .Should().Be("Aucun dirigeant publié au RNE pour cette entreprise.");
        ShowDirigeantsSection(Company("SirenSeul", "Partielle")).Should().BeFalse();
        ShowDirigeantsSection(Company("IdentiteMasquee", "Partielle", "Physique", IdentityMasked)).Should().BeTrue();
    }

    [Fact]
    public void A_favorite_without_validated_name_is_named_by_its_siren()
    {
        FavoriteName(null).Should().Be("Nom non affiché");
        FavoriteName("RENAULT").Should().Be("RENAULT");
        FavoriteAccessibleName(null).Should().Be($"Entreprise SIREN {SirenGroups}, nom non affiché");
        RemoveFavoriteLabel(null).Should().Be($"Retirer du suivi l'entreprise SIREN {SirenGroups} (nom non affiché)");
        RemoveFavoriteLabel("RENAULT").Should().Be("Retirer RENAULT du suivi");
    }

    [Fact]
    public void The_search_coverage_note_holds_in_both_modes()
    {
        // Mode strict : aucune entité restreinte listée ; mode minimal : aucun entrepreneur individuel restreint.
        SearchCoverageNote.Should().Contain("entreprises en diffusion restreinte")
            .And.Contain("entrepreneurs individuels")
            .And.Contain("Recherchez-les par leur SIREN");
    }
}
