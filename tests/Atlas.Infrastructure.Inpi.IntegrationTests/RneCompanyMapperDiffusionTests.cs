using System.Text.Json;
using Atlas.Domain.Companies;
using Atlas.Infrastructure.Inpi.Rne;
using FluentAssertions;
using static Atlas.Infrastructure.Inpi.IntegrationTests.RneDiffusionFixtures;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Lecture fail-closed du statut de diffusion, du type de personne et de l'opposition à la prospection
/// (doc 04 §12.5) : seul « O » est diffusible, la valeur la plus restrictive l'emporte entre plusieurs chemins, et un
/// statut absent ou illisible n'est jamais lu comme diffusible.
/// </summary>
public sealed class RneCompanyMapperDiffusionTests
{
    private static readonly Siren Ei = Siren.Create(EiSiren).Value;

    [Theory]
    [InlineData("O", StatutDiffusion.Diffusible)]
    [InlineData("P", StatutDiffusion.Partielle)]
    [InlineData("N", StatutDiffusion.Partielle)]
    [InlineData(" p ", StatutDiffusion.Partielle)]
    [InlineData("o", StatutDiffusion.Diffusible)]
    [InlineData("", StatutDiffusion.Inconnu)]
    [InlineData("X", StatutDiffusion.Inconnu)]
    [InlineData("OUI", StatutDiffusion.Inconnu)]
    [InlineData(JsonNull, StatutDiffusion.Inconnu)]
    [InlineData(Absent, StatutDiffusion.Inconnu)]
    public void The_incident_shape_is_read_fail_closed(string? rawStatut, StatutDiffusion expected)
    {
        // Forme qui a fuité le 06/12 (bloc personnePhysique sans clé personneMorale) : avant correctif, seul « N »
        // restreignait, et seulement sur le premier chemin lu — le nom était servi pour « P » ou un statut absent.
        UniteLegale company = Map(IncidentEntrepreneurIndividuel(rawStatut));

        company.StatutDiffusion.Should().Be(expected);
        company.TypePersonne.Should().Be(TypePersonne.Physique);
        company.Denomination.Should().Be("ZZSENTINELLE");
        company.FormeJuridique.Should().Be("1000");
        company.Adresse.Should().BeNull();
        company.Dirigeants.Should().BeEmpty();
    }

    [Fact]
    public void A_non_textual_status_is_unknown()
    {
        UniteLegale company = Map("""
            { "formality": { "diffusionINSEE": 1, "content": { "personneMorale": { "identite": { "denomination": "ZZ" } } } } }
            """);

        company.StatutDiffusion.Should().Be(StatutDiffusion.Inconnu);
    }

    [Fact]
    public void The_status_is_also_read_at_the_root_of_the_response()
    {
        UniteLegale company = Map("""
            { "diffusionINSEE": "P", "formality": { "content": { "personneMorale": { "identite": { "denomination": "ZZ" } } } } }
            """);

        company.StatutDiffusion.Should().Be(StatutDiffusion.Partielle);
    }

    [Fact]
    public void The_status_property_name_is_matched_ignoring_case()
    {
        UniteLegale company = Map("""
            { "formality": { "diffusionInsee": "P", "content": { "personneMorale": { "identite": { "denomination": "ZZ" } } } } }
            """);

        company.StatutDiffusion.Should().Be(StatutDiffusion.Partielle);
    }

    [Fact]
    public void The_legacy_entity_indicator_is_still_read()
    {
        UniteLegale company = Map("""
            { "formality": { "content": { "personneMorale": { "indicateurDiffusionINSEE": "N", "identite": { "denomination": "ZZ" } } } } }
            """);

        company.StatutDiffusion.Should().Be(StatutDiffusion.Partielle);
    }

    [Theory]
    [InlineData("O", "P", StatutDiffusion.Partielle)]
    [InlineData("P", "O", StatutDiffusion.Partielle)]
    [InlineData("O", "X", StatutDiffusion.Inconnu)]
    [InlineData("O", "O", StatutDiffusion.Diffusible)]
    public void The_most_restrictive_value_wins_between_paths(string formality, string entity, StatutDiffusion expected)
    {
        UniteLegale company = Map($$"""
            { "formality": { "diffusionINSEE": "{{formality}}", "content": { "personneMorale": {
                "indicateurDiffusionINSEE": "{{entity}}", "identite": { "denomination": "ZZ" } } } } }
            """);

        company.StatutDiffusion.Should().Be(expected);
    }

    [Fact]
    public void One_readable_path_is_enough_when_the_others_are_absent()
    {
        UniteLegale company = Map(PersonneMorale("O"));

        company.StatutDiffusion.Should().Be(StatutDiffusion.Diffusible);
        company.TypePersonne.Should().Be(TypePersonne.Morale);
    }

    [Fact]
    public void A_null_personne_morale_block_no_longer_hides_the_personne_physique_block()
    {
        // Annexe 2 de la doc INPI : "personneMorale": null (et "exploitation": null) avant le bloc personnePhysique.
        // Avant correctif, l'entité résolue était ce null JSON et aucun champ n'était lu (ni nom, ni adresse, ni NAF).
        UniteLegale company = Map(EntrepreneurIndividuel("P"));

        company.Denomination.Should().Be("ZZSENTINELLE");
        company.Adresse!.Line.Should().Be("12 RUE ZZRUE");
        company.Adresse.City.Should().Be("Lyon");
        company.ActivitePrincipale!.Value.Code.Should().Be("4322A");
        company.Dirigeants.Should().ContainSingle(dirigeant => dirigeant.Nom == "ZZDIRIGEANT");
    }

    [Theory]
    [InlineData("""{ "formality": { "typePersonne": "P", "content": {} } }""", TypePersonne.Physique)]
    [InlineData("""{ "formality": { "typePersonne": "M", "content": {} } }""", TypePersonne.Morale)]
    [InlineData("""{ "formality": { "typePersonne": "E", "content": {} } }""", TypePersonne.Inconnu)]
    [InlineData("""{ "formality": { "content": { "personnePhysique": { "identite": {} } } } }""", TypePersonne.Physique)]
    [InlineData("""{ "formality": { "content": { "personneMorale": { "identite": {} } } } }""", TypePersonne.Morale)]
    [InlineData("""{ "formality": { "content": { "personneMorale": null, "personnePhysique": null } } }""", TypePersonne.Inconnu)]
    [InlineData("""{ "formality": { "content": {} } }""", TypePersonne.Inconnu)]
    public void The_type_of_person_is_read_from_the_indicator_or_the_blocks(string json, TypePersonne expected)
    {
        Map(json).TypePersonne.Should().Be(expected);
    }

    [Fact]
    public void A_category_1_legal_form_makes_a_natural_person_even_under_a_personne_morale_block()
    {
        // Fail-closed : un seul indice de personne physique suffit.
        UniteLegale company = Map("""
            { "formality": { "typePersonne": "M", "content": { "personneMorale": { "identite": {
                "denomination": "ZZ", "formeJuridique": "1000" } } } } }
            """);

        company.TypePersonne.Should().Be(TypePersonne.Physique);
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    [InlineData("\"false\"", true)]
    [InlineData("\"TRUE\"", false)]
    [InlineData("null", null)]
    [InlineData("\"peut-être\"", null)]
    public void The_opposition_to_prospecting_comes_from_diffusionCommerciale(string raw, bool? expected)
    {
        UniteLegale company = Map($$"""
            { "formality": { "diffusionCommerciale": {{raw}}, "content": { "personneMorale": { "identite": {} } } } }
            """);

        company.OppositionProspection.Should().Be(expected);
    }

    [Fact]
    public void An_opposition_on_one_path_wins()
    {
        UniteLegale company = Map("""
            { "diffusionCommerciale": false, "formality": { "diffusionCommerciale": true, "content": {} } }
            """);

        company.OppositionProspection.Should().BeTrue();
    }

    [Fact]
    public void A_missing_denomination_is_null_rather_than_an_invented_label()
    {
        // L'ancien repli « (dénomination non disponible) » servait d'aiguille de matching et de libellé conservé.
        UniteLegale company = Map("""{ "formality": { "diffusionINSEE": "O", "content": { "personneMorale": { "identite": {} } } } }""");

        company.Denomination.Should().BeNull();
    }

    [Fact]
    public void Search_items_carry_their_own_status_and_type()
    {
        using JsonDocument page = JsonDocument.Parse(SearchPage);

        List<CompanySummary> summaries = page.RootElement.EnumerateArray()
            .Select(item => RneCompanyMapper.MapSummary(item)!)
            .ToList();

        summaries.Select(summary => (summary.Siren.Value, summary.StatutDiffusion, summary.TypePersonne))
            .Should().Equal(
                ("000000034", StatutDiffusion.Diffusible, TypePersonne.Morale),
                ("000000018", StatutDiffusion.Partielle, TypePersonne.Physique),
                ("000000042", StatutDiffusion.Inconnu, TypePersonne.Physique));
        summaries[1].Denomination.Should().Be("ZZSENTINELLE", "le nom est lu ; c'est la politique qui l'exclut");
    }

    private static UniteLegale Map(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return RneCompanyMapper.Map(Ei, document.RootElement.Clone());
    }
}
