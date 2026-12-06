namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Réponses INPI de <c>GET /api/companies/{siren}/attachments</c> reprises des exemples de la documentation
/// officielle (valeurs inchangées ; seule la syntaxe JSON, invalide dans les PDF, est réparée) :
/// <list type="bullet">
/// <item>« Accéder aux Actes d'une entreprise » v3.0 (mai 2024) — §C (liste) et §E (recherche différentielle) ;</item>
/// <item>« Accéder aux comptes annuels PDF et saisis associés à une entreprise » v4 (mai 2024) — §C et §H.</item>
/// </list>
/// Sources : https://www.inpi.fr/sites/default/files/documentation%20technique%20API%20Actes%20v3.0_1.pdf et
/// https://www.inpi.fr/sites/default/files/documentation%20technique%20API_comptes_annuels%20v4_0.pdf
/// </summary>
internal static class RneAttachmentFixtures
{
    /// <summary>Doc Actes v3.0, §C « Recherche des actes PDF » — exemple de résultat.</summary>
    public const string ActesDocExample = """
    {
      "actes": [
        {
          "updatedAt": "2024-04-19T06:02:36+02:00",
          "siren": "666666666",
          "denomination": "DENOMINATION",
          "dateDepot": "2024-04-11",
          "numChrono": "9999",
          "nomDocument": "abcdef_C0022A123456789D20240416H112200TPIJTES123PDBOR",
          "confidentiality": "Public",
          "deleted": false,
          "id": "idnumberxyz"
        },
        {
          "updatedAt": "2023-10-27T15:30:04+02:00",
          "siren": "666666666",
          "denomination": " DENOMINATION ",
          "dateDepot": "2023-05-12",
          "numChrono": "8888",
          "nomDocument": "ghijk_C0022A12345687987987746TPIJTES123PDBOR",
          "confidentiality": "Public",
          "deleted": false,
          "id": "idnumberabc",
          "typeRdd": [
            { "typeActe": "Décision(s) de l'actionnaire unique", "decision": "Modification(s) statutaire(s) " },
            { "typeActe": "Statuts mis à jour" }
          ]
        }
      ],
      "bilans": [],
      "bilansSaisis": []
    }
    """;

    /// <summary>
    /// Doc Actes v3.0, §E « Recherche différentielle » : forme d'un acte avec <c>typeDocument</c>/<c>libelle</c>,
    /// et d'un acte supprimé (<c>deleted: true</c>), replacés dans la collection <c>actes</c>.
    /// </summary>
    public const string ActesDiffDocExample = """
    {
      "actes": [
        {
          "updatedAt": "2024-04-26T15:47:21+02:00",
          "siren": "666666666",
          "dateDepot": "2024-04-24",
          "nomDocument": "nom_du_document_au_depot",
          "confidentiality": "Public",
          "deleted": false,
          "typeDocument": "PJ_92",
          "libelle": "Certificat de dépôt de fonds",
          "id": "idnum12f02t"
        },
        {
          "id": "idnumber1200gg12",
          "deleted": true,
          "updatedAt": "2023-10-26T15:30:14+02:00",
          "siren": "666666666"
        }
      ],
      "bilans": [],
      "bilansSaisis": []
    }
    """;

    /// <summary>
    /// Doc comptes annuels v4, §C « Recherche des documents associés à une entreprise » — exemple de résultat
    /// (le bloc <c>bilanSaisi</c>, tronqué par « ..... » dans la doc, est réduit à son identité).
    /// </summary>
    public const string ComptesAnnuelsDocExample = """
    {
      "actes": [],
      "bilans": [
        {
          "createdAt": "2022-12-23T12:33:04+01:00",
          "siren": "123456789",
          "denomination": "DENOMINATION",
          "dateDepot": "2020-11-16",
          "numChrono": "12345",
          "nomDocument": " CA_123456789_7501_2222B1111_2019_123456",
          "confidentiality": "Public",
          "deleted": false,
          "id": "idnumberxyz",
          "dateCloture": "2019-09-30",
          "typeBilan": "C",
          "version": "2.0"
        }
      ],
      "bilansSaisis": [
        {
          "updatedAt": "2022-12-23T12:33:05+01:00",
          "siren": "123456789",
          "denomination": "DENOMINATION",
          "dateDepot": "2020-11-16",
          "numChrono": "123456",
          "confidentiality": "Public",
          "deleted": false,
          "id": "idnumberzzz",
          "bilanSaisi": {
            "bilan": {
              "identite": {
                "siren": "555555555",
                "dateClotureExercice": "2021-12-31",
                "codeTypeBilan": "C",
                "codeConfidentialite": "0"
              },
              "detail": { "pages": [] }
            }
          }
        }
      ]
    }
    """;

    /// <summary>
    /// Doc comptes annuels v4, §H « Recherche différentielle » (bilans) : un bilan avec <c>numNat</c> et
    /// un bilan supprimé, replacés dans la collection <c>bilans</c>.
    /// </summary>
    public const string ComptesAnnuelsDiffDocExample = """
    {
      "bilans": [
        {
          "updatedAt": "2024-02-14T17:59:50+01:00",
          "siren": "555555555",
          "denomination": "DENOMINATION",
          "dateDepot": "2023-08-24",
          "nomDocument": "CA_555555555_7702_CAE23-123456789_2023_C",
          "confidentiality": "Public",
          "deleted": false,
          "numNat": "CAE23-123456789",
          "id": "idnumberxyz123",
          "dateCloture": "2023-03-31",
          "typeBilan": "C",
          "version": "2.0"
        },
        {
          "id": " idnumberxyz456",
          "deleted": true,
          "updatedAt": "2024-02-14T17:59:50+01:00",
          "siren": "555555555"
        }
      ]
    }
    """;

    /// <summary>
    /// Réponse type d'une grande entreprise (forme documentée, ids réels de RENAULT relevés le 06/12/2026) :
    /// actes publics (libellé de pièce / <c>typeRdd</c>), un acte supprimé, un bilan public, un bilan non public
    /// et un bilan saisi (ignoré).
    /// </summary>
    public const string CompanyExample = """
    {
      "actes": [
        {
          "id": "6a8c2d0c78bc80869c012039",
          "siren": "552032534",
          "dateDepot": "2026-08-13",
          "nomDocument": "statuts_a_jour_2026.pdf",
          "confidentiality": "Public",
          "deleted": false,
          "typeDocument": "PJ_25",
          "libelle": "Copie des statuts mis à jour"
        },
        {
          "id": "acte-typerdd",
          "siren": "552032534",
          "dateDepot": "2023-05-12",
          "confidentiality": "Public",
          "deleted": false,
          "typeRdd": [ { "typeActe": "Statuts mis à jour" } ]
        },
        {
          "id": "acte-supprime",
          "deleted": true,
          "siren": "552032534"
        }
      ],
      "bilans": [
        {
          "id": "6a33a929f9e4b401ad07b51a",
          "siren": "552032534",
          "dateDepot": "2026-05-27",
          "nomDocument": "CA_552032534_9201_2001B00001_2025_B2026012345",
          "confidentiality": "Public",
          "deleted": false,
          "dateCloture": "2025-12-31",
          "typeBilan": "K"
        },
        {
          "id": "bilan-confidentiel",
          "siren": "552032534",
          "dateDepot": "2025-06-30",
          "confidentiality": "Confidentiel",
          "deleted": false,
          "dateCloture": "2024-12-31",
          "typeBilan": "S"
        }
      ],
      "bilansSaisis": [
        {
          "id": "bilan-saisi-1",
          "confidentiality": "Public",
          "deleted": false,
          "bilanSaisi": { "bilan": { "identite": { "siren": "552032534" } } }
        }
      ]
    }
    """;
}
