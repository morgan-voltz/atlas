using System.Text.Json;
using Atlas.Domain.Companies.Attachments;
using Atlas.Infrastructure.Inpi.Rne;
using FluentAssertions;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Tests unitaires (sans HTTP) du mapping de <c>GET /api/companies/{siren}/attachments</c>, sur les exemples
/// de la documentation INPI (cf. <see cref="RneAttachmentFixtures"/>) et sur les cas fail-safe.
/// </summary>
public sealed class RneAttachmentMapperTests
{
    [Fact]
    public void Map_reads_the_actes_example_of_the_inpi_documentation()
    {
        List<CompanyAttachment> attachments = Map(RneAttachmentFixtures.ActesDocExample);

        attachments.Should().HaveCount(2);
        attachments.Should().OnlyContain(a => a.Type == AttachmentType.Acte && !a.IsConfidential);

        // Ni libelle ni typeRdd : repli sur nomDocument (nom du fichier au dépôt).
        attachments[0].Should().Be(new CompanyAttachment(
            "idnumberxyz",
            AttachmentType.Acte,
            "abcdef_C0022A123456789D20240416H112200TPIJTES123PDBOR",
            new DateOnly(2024, 4, 11),
            null,
            false));

        // typeRdd est un tableau d'objets { typeActe, decision? } (et non une chaîne).
        attachments[1].Id.Should().Be("idnumberabc");
        attachments[1].Name.Should()
            .Be("Décision(s) de l'actionnaire unique — Modification(s) statutaire(s) ; Statuts mis à jour");
        attachments[1].DepositedAt.Should().Be(new DateOnly(2023, 5, 12));
    }

    [Fact]
    public void Map_uses_the_libelle_and_drops_deleted_actes()
    {
        List<CompanyAttachment> attachments = Map(RneAttachmentFixtures.ActesDiffDocExample);

        // L'acte « deleted: true » est écarté : l'INPI impose au rediffuseur de supprimer ces documents.
        attachments.Should().ContainSingle();
        attachments[0].Id.Should().Be("idnum12f02t");
        attachments[0].Name.Should().Be("Certificat de dépôt de fonds");
        attachments[0].DepositedAt.Should().Be(new DateOnly(2024, 4, 24));
        attachments[0].IsConfidential.Should().BeFalse();
    }

    [Fact]
    public void Map_reads_the_bilans_example_and_ignores_bilans_saisis()
    {
        List<CompanyAttachment> attachments = Map(RneAttachmentFixtures.ComptesAnnuelsDocExample);

        // bilansSaisis = données saisies (JSON), pas un PDF : seule la pièce de « bilans » est téléchargeable.
        attachments.Should().ContainSingle();
        attachments[0].Should().Be(new CompanyAttachment(
            "idnumberxyz",
            AttachmentType.Bilan,
            "Comptes annuels complets — exercice clos le 30/09/2019",
            new DateOnly(2020, 11, 16),
            null,
            false));
    }

    [Fact]
    public void Map_drops_deleted_bilans_of_the_differential_example()
    {
        List<CompanyAttachment> attachments = Map(RneAttachmentFixtures.ComptesAnnuelsDiffDocExample);

        attachments.Should().ContainSingle();
        attachments[0].Id.Should().Be("idnumberxyz123");
        attachments[0].Name.Should().Be("Comptes annuels complets — exercice clos le 31/03/2023");
    }

    [Theory]
    [InlineData("\"confidentiality\": \"Confidentiel\"")]
    [InlineData("\"confidentiality\": \"Partiellement confidentiel\"")]
    [InlineData("\"confidentiality\": \"Non public\"")]
    [InlineData("\"confidentiality\": \"Publique\"")]
    [InlineData("\"confidentiality\": \"\"")]
    [InlineData("\"confidentiality\": null")]
    [InlineData("\"confidentiality\": true")]
    [InlineData("\"confidentiality\": 0")]
    [InlineData("\"confidentialite\": false")]
    [InlineData("\"other\": \"no confidentiality field\"")]
    public void Map_treats_any_value_other_than_public_as_confidential(string confidentialityField)
    {
        string json = $$"""
        { "bilans": [ { "id": "b1", "typeBilan": "S", {{confidentialityField}} } ] }
        """;

        CompanyAttachment attachment = Map(json).Should().ContainSingle().Subject;

        attachment.IsConfidential.Should().BeTrue();
    }

    [Theory]
    [InlineData("Public")]
    [InlineData("public")]
    [InlineData(" PUBLIC ")]
    public void Map_treats_the_documented_public_value_as_public(string confidentiality)
    {
        string json = $$"""
        { "actes": [ { "id": "a1", "confidentiality": "{{confidentiality}}" } ] }
        """;

        Map(json).Should().ContainSingle().Which.IsConfidential.Should().BeFalse();
    }

    [Theory]
    [InlineData("\"deleted\": true", false)]
    [InlineData("\"deleted\": \"true\"", false)]
    [InlineData("\"deleted\": 1", false)]
    [InlineData("\"deleted\": false", true)]
    [InlineData("\"deleted\": \"false\"", true)]
    [InlineData("\"deleted\": null", true)]
    [InlineData("\"siren\": \"552032534\"", true)]
    public void Map_keeps_only_attachments_explicitly_not_deleted(string deletedField, bool kept)
    {
        string json = $$"""
        { "actes": [ { "id": "a1", "confidentiality": "Public", {{deletedField}} } ] }
        """;

        Map(json).Should().HaveCount(kept ? 1 : 0);
    }

    [Theory]
    [InlineData("C", "Comptes annuels complets")]
    [InlineData("S", "Comptes annuels simplifiés")]
    [InlineData("K", "Comptes consolidés")]
    [InlineData("B", "Comptes annuels de banques")]
    [InlineData("AC", "Comptes annuels agricoles complets")]
    [InlineData("AS", "Comptes annuels agricoles simplifiés")]
    [InlineData("ZZ", "Comptes annuels")]
    public void Map_names_bilans_after_their_documented_type(string typeBilan, string expectedName)
    {
        string json = $$"""
        { "bilans": [ { "id": "b1", "confidentiality": "Public", "typeBilan": "{{typeBilan}}" } ] }
        """;

        Map(json).Should().ContainSingle().Which.Name.Should().Be(expectedName);
    }

    [Fact]
    public void Map_falls_back_to_generic_names_when_nothing_describes_the_attachment()
    {
        const string json = """
        { "actes": [ { "id": "a1" } ], "bilans": [ { "id": "b1" } ] }
        """;

        List<CompanyAttachment> attachments = Map(json);

        attachments.Select(a => a.Name).Should().Equal("Acte", "Comptes annuels");
        attachments.Should().OnlyContain(a => a.DepositedAt == null && a.SizeBytes == null);
    }

    [Fact]
    public void Map_prefers_the_libelle_then_nom_then_typeRdd_then_nomDocument()
    {
        // « nom » (non documenté) reste lu en repli : l'ancien mapper le lisait en premier et des libellés réels
        // en venaient peut-être (cf. F-013, revalidation réelle).
        const string json = """
        {
          "actes": [
            { "id": "a1", "libelle": "Procès-verbal d'assemblée", "nom": "Autre", "typeRdd": [ { "typeActe": "Statuts" } ], "nomDocument": "x.pdf" },
            { "id": "a2", "typeRdd": [ { "typeActe": "Statuts" }, { "typeActe": "Statuts" }, { "decision": "Transfert de siège" } ], "nomDocument": "x.pdf" },
            { "id": "a3", "typeRdd": "Acte de cession", "nomDocument": "x.pdf" },
            { "id": "a4", "typeRdd": [], "libelle": "  ", "nomDocument": " x.pdf " },
            { "id": "a5", "nom": " Copie des statuts mis à jour ", "typeRdd": [ { "typeActe": "Statuts" } ], "nomDocument": "x.pdf" }
          ]
        }
        """;

        Map(json).Select(a => a.Name).Should().Equal(
            "Procès-verbal d'assemblée",
            "Statuts ; Transfert de siège",
            "Acte de cession",
            "x.pdf",
            "Copie des statuts mis à jour");
    }

    [Fact]
    public void Map_skips_items_without_a_usable_id_and_trims_ids()
    {
        const string json = """
        { "actes": [ { "libelle": "sans id" }, { "id": "  " }, { "id": 42 }, "pas un objet", { "id": " a1 " } ] }
        """;

        Map(json).Should().ContainSingle().Which.Id.Should().Be("a1");
    }

    [Theory]
    [InlineData("""{ "actes": [], "bilans": [], "bilansSaisis": [] }""")]
    [InlineData("""{ "bilansSaisis": [] }""")]
    [InlineData("""{ "actes": [] }""")]
    [InlineData("""{ "bilans": [], "bilansSaisis": null }""")]
    [InlineData("[]")]
    public void Map_accepts_empty_documented_collections_or_an_empty_array_as_no_attachment(string json)
    {
        Map(json).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""[ { "id": "a1", "type": "acte" } ]""")]
    [InlineData("\"unexpected\"")]
    [InlineData("null")]
    [InlineData("42")]
    // Objets sans collection documentée : sinon une liste vide trompeuse (archives F-014 vides, 404 au téléchargement).
    [InlineData("{}")]
    [InlineData("""{ "message": "erreur interne" }""")]
    [InlineData("""{ "comptesAnnuels": [ { "id": "x", "confidentiality": "Public" } ] }""")]
    [InlineData("""{ "bilansSaisis": null }""")]
    // Collection documentée lue sous une autre forme : sinon une liste amputée en silence.
    [InlineData("""{ "actes": null, "bilans": {} }""")]
    [InlineData("""{ "actes": [], "bilans": null }""")]
    [InlineData("""{ "actes": { "id": "a1" }, "bilansSaisis": [] }""")]
    public void Map_returns_null_when_the_body_is_not_the_documented_object(string json)
    {
        using var document = JsonDocument.Parse(json);

        RneAttachmentMapper.Map(document.RootElement).Should().BeNull();
    }

    private static List<CompanyAttachment> Map(string json)
    {
        using var document = JsonDocument.Parse(json);
        List<CompanyAttachment>? attachments = RneAttachmentMapper.Map(document.RootElement);
        attachments.Should().NotBeNull();
        return attachments!;
    }
}
