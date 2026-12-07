using System.Reflection;
using System.Text.Json;
using Atlas.Application.Companies;
using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Favorites;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies.Diffusion;

/// <summary>
/// Politique de diffusion unique (doc 04 §12.5) : table de décision des niveaux, vue par liste blanche, capacités,
/// part conservable indépendante du mode, recherche, alertes, libellés de pièces, opposition locale, journaux.
/// </summary>
public sealed class DiffusionPolicyTests
{
    [Theory]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Diffusible, TypePersonne.Physique, "FicheComplete")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Diffusible, TypePersonne.Morale, "FicheComplete")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Morale, "AdresseMasquee")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Morale, "AdresseMasquee")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Physique, "IdentiteMasquee")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Inconnu, "IdentiteMasquee")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Physique, "IdentiteMasquee")]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Inconnu, "IdentiteMasquee")]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Diffusible, TypePersonne.Physique, "FicheComplete")]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Partielle, TypePersonne.Morale, "SirenSeul")]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Partielle, TypePersonne.Physique, "SirenSeul")]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Inconnu, TypePersonne.Morale, "SirenSeul")]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Inconnu, TypePersonne.Inconnu, "SirenSeul")]
    public void The_level_follows_the_decision_table(
        DiffusionMode mode, StatutDiffusion statut, TypePersonne type, string expected)
    {
        Policy(mode).NiveauFor(statut, type).ToString().Should().Be(expected);
    }

    [Fact]
    public void A_full_sheet_copies_every_field()
    {
        UniteLegaleDiffusable view = Policy().Apply(Company(DiffusibleSiren, StatutDiffusion.Diffusible, TypePersonne.Morale));

        view.Niveau.Should().Be(NiveauDiffusion.FicheComplete);
        view.Masked.Should().Be(MaskedFields.None);
        view.Denomination.Should().Be(Sentinel);
        view.Adresse.Should().Be(new Address(SentinelStreet, "69001", "Lyon", "France"));
        view.Dirigeants.Should().ContainSingle(d => d.Nom == SentinelDirigeant);
        view.CanListDocuments.Should().BeTrue();
        view.CanDownloadDocuments.Should().BeTrue();
        view.CanRenderReport.Should().BeTrue();
    }

    [Theory]
    [InlineData(StatutDiffusion.Partielle, TypePersonne.Physique)]
    [InlineData(StatutDiffusion.Partielle, TypePersonne.Inconnu)]
    [InlineData(StatutDiffusion.Inconnu, TypePersonne.Physique)]
    public void A_restricted_natural_person_keeps_only_non_identifying_information_in_minimal_mode(
        StatutDiffusion statut, TypePersonne type)
    {
        UniteLegaleDiffusable view = Policy().Apply(Company(EiSiren, statut, type, oppositionProspection: true));

        view.Niveau.Should().Be(NiveauDiffusion.IdentiteMasquee);
        view.Denomination.Should().BeNull();
        view.Dirigeants.Should().BeEmpty();
        view.Adresse.Should().Be(new Address(null, null, "Lyon", "France"), "seule la commune est diffusable");
        view.FormeJuridique.Should().Be("1000");
        view.ActivitePrincipale!.Value.Code.Should().Be("4322A");
        view.DateCreation.Should().Be(new DateOnly(2019, 3, 1));
        view.OppositionProspection.Should().BeTrue();
        view.Masked.Should().Be(MaskedFields.Denomination | MaskedFields.Dirigeants
            | MaskedFields.AddressLine | MaskedFields.PostalCode);
        view.CanListDocuments.Should().BeTrue();
        view.CanDownloadDocuments.Should().BeFalse();
        view.CanRenderReport.Should().BeTrue();
        DisplayedJson(view).Should().NotContainAny(Sentinel, "ZZRUE", SentinelDirigeant, "69001");
    }

    [Fact]
    public void A_restricted_legal_person_only_loses_its_precise_address_in_minimal_mode()
    {
        UniteLegaleDiffusable view = Policy().Apply(Company(PmSiren, StatutDiffusion.Partielle, TypePersonne.Morale));

        view.Niveau.Should().Be(NiveauDiffusion.AdresseMasquee);
        view.Denomination.Should().Be(Sentinel, "R. 123-232-1 al. 3 : dénomination diffusable");
        view.Dirigeants.Should().ContainSingle();
        view.Adresse.Should().Be(new Address(null, null, "Lyon", "France"));
        view.Masked.Should().Be(MaskedFields.AddressLine | MaskedFields.PostalCode);
        view.CanDownloadDocuments.Should().BeFalse("un PDF déposé ne se caviarde pas (adresse du siège)");
        view.CanListDocuments.Should().BeTrue();
    }

    [Theory]
    [InlineData(TypePersonne.Physique)]
    [InlineData(TypePersonne.Morale)]
    public void A_restricted_entity_is_reduced_to_its_siren_in_strict_mode(TypePersonne type)
    {
        UniteLegaleDiffusable view = Policy(DiffusionMode.Stricte)
            .Apply(Company(EiSiren, StatutDiffusion.Partielle, type, oppositionProspection: true));

        view.Niveau.Should().Be(NiveauDiffusion.SirenSeul);
        view.Siren.Should().Be(EiSiren);
        view.StatutDiffusion.Should().Be(StatutDiffusion.Partielle);
        view.Denomination.Should().BeNull();
        view.FormeJuridique.Should().BeNull();
        view.ActivitePrincipale.Should().BeNull();
        view.DateCreation.Should().BeNull();
        view.Adresse.Should().BeNull();
        view.Dirigeants.Should().BeEmpty();
        view.TypePersonne.Should().BeNull();
        view.OppositionProspection.Should().BeNull();
        view.CanListDocuments.Should().BeFalse();
        view.CanDownloadDocuments.Should().BeFalse();
        view.CanRenderReport.Should().BeFalse();
        DisplayedJson(view).Should().NotContainAny(Sentinel, "ZZRUE", SentinelDirigeant, "Lyon", "4322A", "1000");
    }

    [Theory]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Morale)]
    [InlineData(DiffusionMode.Stricte, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Stricte, TypePersonne.Morale)]
    public void The_storable_part_of_a_restricted_entity_never_holds_identity_whatever_the_mode(
        DiffusionMode mode, TypePersonne type)
    {
        UniteLegaleConservable conservable =
            Policy(mode).Apply(Company(PmSiren, StatutDiffusion.Partielle, type)).Conservable;

        // Indépendante du mode : une bascule Minimale ↔ Stricte ne laisse rien à purger ni d'alerte parasite.
        conservable.Should().BeEquivalentTo(new UniteLegaleConservable(
            IdentityWithheld: true,
            Denomination: null,
            type == TypePersonne.Morale ? "5499" : "1000",
            "4322A",
            AdresseLine: null,
            Dirigeants: []));
    }

    [Fact]
    public void The_storable_part_of_a_diffusible_entity_holds_its_identity()
    {
        UniteLegaleConservable conservable =
            Policy(DiffusionMode.Stricte).Apply(Company(DiffusibleSiren, StatutDiffusion.Diffusible, TypePersonne.Morale))
                .Conservable;

        conservable.IdentityWithheld.Should().BeFalse();
        conservable.Denomination.Should().Be(Sentinel);
        conservable.AdresseLine.Should().Be(SentinelStreet);
        conservable.Dirigeants.Should().ContainSingle(d => d.Nom == SentinelDirigeant);
    }

    [Fact]
    public void The_local_opposition_list_restricts_a_siren_whatever_the_registry_says()
    {
        // Relais RNE en retard sur Sirene (« O » partout) ou opposition adressée directement à Atlas.
        DiffusionPolicy policy = Policy(DiffusionMode.Minimale, logger: null, EiSiren.Value);

        UniteLegaleDiffusable view = policy.Apply(Company(EiSiren, StatutDiffusion.Diffusible, TypePersonne.Morale));

        view.StatutDiffusion.Should().Be(StatutDiffusion.Partielle);
        view.Niveau.Should().Be(NiveauDiffusion.IdentiteMasquee, "traité comme une personne physique");
        view.Denomination.Should().BeNull();
        view.Conservable.IdentityWithheld.Should().BeTrue();
        policy.ApplyToSummary(Summary(EiSiren, StatutDiffusion.Diffusible, TypePersonne.Morale)).Should().BeNull();
    }

    [Theory]
    [InlineData(TypePersonne.Morale)]
    [InlineData(TypePersonne.Physique)]
    [InlineData(TypePersonne.Inconnu)]
    public void The_local_opposition_list_exposes_the_type_read_from_the_registry(TypePersonne registryType)
    {
        // Le niveau d'une personne physique est imposé, mais une société de la liste n'est pas présentée comme un
        // « entrepreneur individuel » (licence RNE art. 4.4 : ne pas induire en erreur).
        DiffusionPolicy policy = Policy(DiffusionMode.Minimale, logger: null, EiSiren.Value);

        UniteLegaleDiffusable view = policy.Apply(Company(EiSiren, StatutDiffusion.Diffusible, registryType));

        view.Niveau.Should().Be(NiveauDiffusion.IdentiteMasquee);
        view.TypePersonne.Should().Be(registryType);
    }

    [Fact]
    public void Membership_of_the_local_opposition_list_is_never_logged()
    {
        var logger = new RecordingLogger<DiffusionPolicy>();
        DiffusionPolicy policy = Policy(DiffusionMode.Minimale, logger, EiSiren.Value);

        policy.Apply(Company(EiSiren, StatutDiffusion.Inconnu, TypePersonne.Physique));
        policy.ApplyToSummary(Summary(EiSiren, StatutDiffusion.Diffusible, TypePersonne.Physique));

        logger.Mentions(EiSiren.Value).Should().BeFalse("seule la taille de la liste est journalisée, au démarrage");
    }

    [Theory]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Diffusible, TypePersonne.Physique, true)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Morale, true)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Morale, true)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Physique, false)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Inconnu, false)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Physique, false)]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Partielle, TypePersonne.Morale, false)]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Diffusible, TypePersonne.Morale, true)]
    public void Name_search_lists_a_result_only_when_its_level_allows_it(
        DiffusionMode mode, StatutDiffusion statut, TypePersonne type, bool listed)
    {
        CompanySummaryDiffusable? view = Policy(mode).ApplyToSummary(Summary(EiSiren, statut, type));

        (view is not null).Should().Be(listed);
    }

    [Fact]
    public void Alerts_for_a_restricted_entity_carry_no_value()
    {
        UniteLegaleDiffusable view = Policy().Apply(Company(PmSiren, StatutDiffusion.Partielle, TypePersonne.Morale));
        CompanyFavoriteChange[] changes = [new("NafCode", "4322A", "4321A"), new("Denomination", Sentinel, "ZZAUTRE")];

        IReadOnlyList<CompanyFavoriteChange> alert = DiffusionPolicy.ForAlert(view, changes);

        alert.Should().BeEquivalentTo([CompanyFavoriteChange.Withheld("NafCode"), CompanyFavoriteChange.Withheld("Denomination")]);
    }

    [Theory]
    [InlineData(TypePersonne.Morale)]
    [InlineData(TypePersonne.Physique)]
    public void An_entity_reduced_to_its_siren_produces_no_alert(TypePersonne type)
    {
        // Mode strict : seuls SIREN et statut sont diffusés ; dire qu'un champ masqué a changé en diffuserait déjà
        // une information (le cliché continue de suivre forme et activité, sans alerte).
        UniteLegaleDiffusable view =
            Policy(DiffusionMode.Stricte).Apply(Company(PmSiren, StatutDiffusion.Partielle, type));
        CompanyFavoriteChange[] changes = [new("NafCode", "4322A", "4321A")];

        view.Niveau.Should().Be(NiveauDiffusion.SirenSeul);
        DiffusionPolicy.ForAlert(view, changes).Should().BeEmpty();
    }

    [Fact]
    public void Alerts_for_a_diffusible_entity_keep_their_values()
    {
        UniteLegaleDiffusable view = Policy().Apply(Diffusible(DiffusibleSiren));
        CompanyFavoriteChange[] changes = [new("Denomination", "RENAULT", "RENAULT SAS")];

        DiffusionPolicy.ForAlert(view, changes).Should().Equal(changes);
    }

    [Theory]
    [InlineData(AttachmentType.Acte, "Acte")]
    [InlineData(AttachmentType.Bilan, "Comptes annuels")]
    [InlineData(AttachmentType.Other, "Document")]
    public void Attachment_labels_are_neutral_outside_a_full_sheet(AttachmentType type, string expected)
    {
        UniteLegaleDiffusable restricted = Policy().Apply(Company(PmSiren, StatutDiffusion.Partielle, TypePersonne.Morale));
        UniteLegaleDiffusable full = Policy().Apply(Diffusible(DiffusibleSiren));
        var attachment = new CompanyAttachment("a-1", type, $"{Sentinel}_statuts.pdf", null, null, false);

        DiffusionPolicy.AttachmentLabel(restricted, attachment).Should().Be(expected);
        DiffusionPolicy.AttachmentLabel(full, attachment).Should().Be($"{Sentinel}_statuts.pdf");
    }

    [Fact]
    public void An_unknown_status_is_logged_with_the_siren_but_never_a_name()
    {
        var logger = new RecordingLogger<DiffusionPolicy>();

        Policy(DiffusionMode.Minimale, logger).Apply(Company(EiSiren, StatutDiffusion.Inconnu, TypePersonne.Physique));

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(EiSiren.Value);
        logger.Mentions(Sentinel).Should().BeFalse();
        logger.Mentions("ZZRUE").Should().BeFalse();
    }

    /// <summary>
    /// Classification exhaustive (liste blanche) : toute propriété publique des modèles de lecture RNE doit être
    /// classée dans la table de doc 04 §12.5. Un champ ajouté demain (enseigne, nom commercial, date de naissance d'un
    /// dirigeant…) fait échouer ce test tant qu'il n'est pas classé — il n'est jamais exposé par défaut.
    /// </summary>
    [Fact]
    public void Every_field_of_the_registry_read_models_is_classified()
    {
        var classified = new Dictionary<Type, string[]>
        {
            [typeof(UniteLegale)] =
            [
                "Siren", "Denomination", "FormeJuridique", "ActivitePrincipale", "Adresse", "DateCreation",
                "StatutDiffusion", "TypePersonne", "OppositionProspection", "Dirigeants",
            ],
            [typeof(CompanySummary)] =
                ["Siren", "Denomination", "Ville", "ActivitePrincipale", "StatutDiffusion", "TypePersonne"],
            [typeof(Address)] = ["Line", "PostalCode", "City", "Country"],
            [typeof(Dirigeant)] = ["Nom", "Qualite"],
            [typeof(Naf)] = ["Code", "Label"],
        };

        foreach ((Type type, string[] fields) in classified)
        {
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.Name != "EqualityContract")
                .Select(property => property.Name)
                .Should().BeEquivalentTo(fields, $"tout champ de {type.Name} doit être classé par DiffusionPolicy");
        }
    }

    /// <summary>Ce qu'un client verrait : la fiche API construite depuis la vue.</summary>
    private static string DisplayedJson(UniteLegaleDiffusable view) =>
        JsonSerializer.Serialize(CompanyDtoMapper.From(view));
}
