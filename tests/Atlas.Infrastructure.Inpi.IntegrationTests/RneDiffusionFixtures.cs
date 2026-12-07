namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Réponses RNE de test pour la politique de diffusion (doc 04 §12.5). Les identités sont des <b>sentinelles</b>
/// (<c>ZZSENTINELLE</c>, <c>ZZPRENOM</c>, <c>ZZRUE</c>, <c>ZZDIRIGEANT</c>) et les SIREN, des numéros jamais attribués
/// (préfixe 000, clé de Luhn valide) : aucun SIREN réel d'entrepreneur individuel ne doit figurer dans le dépôt.
/// </summary>
internal static class RneDiffusionFixtures
{
    /// <summary>SIREN fictif d'entrepreneur individuel.</summary>
    public const string EiSiren = "000000018";

    /// <summary>SIREN fictif de personne morale.</summary>
    public const string PmSiren = "000000026";

    /// <summary>Marqueur d'absence du champ <c>diffusionINSEE</c> dans les fabriques ci-dessous.</summary>
    public const string? Absent = null;

    /// <summary>Marqueur d'un <c>diffusionINSEE</c> présent mais valant le <c>null</c> JSON.</summary>
    public const string JsonNull = "null";

    /// <summary>
    /// Forme <b>supposée</b> (non constatée : le JSON réel n'a pas été conservé) de la fiche de l'incident du
    /// 06/12/2026 — entrepreneur individuel en diffusion partielle. Elle reproduit ce que l'ancien adaptateur a servi :
    /// dénomination = nom de la personne (bloc <c>entrepreneur</c>), forme juridique 1000, aucune adresse, aucun
    /// dirigeant. Le bloc <c>personnePhysique</c> n'est accompagné d'<b>aucune</b> clé <c>personneMorale</c> : avec
    /// <c>"personneMorale": null</c> (annexe 2 de la doc INPI, cf. <see cref="EntrepreneurIndividuel"/>), l'ancien
    /// adaptateur ne lisait rien et n'aurait pas pu servir ce nom. <paramref name="statut"/> est la valeur brute de
    /// <c>formality.diffusionINSEE</c> (<see cref="Absent"/> = champ omis).
    /// </summary>
    public static string IncidentEntrepreneurIndividuel(string? statut, string siren = EiSiren) => $$"""
    {
      "siren": "{{siren}}",
      "formality": {
        {{StatutProperty(statut)}}
        "content": {
          "natureCreation": { "formeJuridique": "1000" },
          "personnePhysique": {
            "identite": {
              "entreprise": null,
              "entrepreneur": {
                "descriptionPersonne": { "nom": "ZZSENTINELLE", "prenoms": ["ZZPRENOM"] }
              },
              "formeJuridique": "1000"
            }
          }
        }
      }
    }
    """;

    /// <summary>
    /// Entrepreneur individuel complet (adresse, activité, dirigeant), <c>typePersonne</c> « P » et opposition à la
    /// prospection (<c>diffusionCommerciale</c> à <c>false</c>), avec les blocs nuls de l'annexe 2 de la doc INPI
    /// (<c>"personneMorale": null</c>, <c>"exploitation": null</c>) placés avant <c>personnePhysique</c>.
    /// </summary>
    public static string EntrepreneurIndividuel(string? statut, string siren = EiSiren) => $$"""
    {
      "siren": "{{siren}}",
      "formality": {
        {{StatutProperty(statut)}}
        "typePersonne": "P",
        "diffusionCommerciale": false,
        "content": {
          "personneMorale": null,
          "exploitation": null,
          "personnePhysique": {
            "identite": {
              "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE", "prenoms": ["ZZPRENOM"] } },
              "entreprise": { "formeJuridique": "1000", "dateImmatriculation": "2019-03-01" }
            },
            "entreprise": {
              "activitePrincipale": { "codeNAF": "4322A" },
              "adresseEntreprise": {
                "numVoie": "12", "typeVoie": "RUE", "voie": "ZZRUE",
                "codePostal": "69001", "commune": "Lyon", "pays": "France"
              }
            },
            "composition": { "pouvoirs": [ { "individu": { "descriptionPersonne": { "nom": "ZZDIRIGEANT" } } } ] }
          }
        }
      }
    }
    """;

    /// <summary>Personne morale (<c>typePersonne</c> « M »), statut brut <paramref name="statut"/>.</summary>
    public static string PersonneMorale(string? statut, string siren = PmSiren) => $$"""
    {
      "siren": "{{siren}}",
      "formality": {
        {{StatutProperty(statut)}}
        "typePersonne": "M",
        "diffusionCommerciale": true,
        "content": {
          "personnePhysique": null,
          "personneMorale": {
            "identite": {
              "entreprise": { "denomination": "ZZSOCIETE", "formeJuridique": "5499", "codeApe": "6201Z" }
            },
            "adresseEntreprise": {
              "adresse": { "numVoie": "3", "typeVoie": "BD", "voie": "ZZRUE", "codePostal": "75001", "commune": "Paris" }
            },
            "composition": { "pouvoirs": [ { "individu": { "descriptionPersonne": { "nom": "ZZDIRIGEANT" } } } ] }
          }
        }
      }
    }
    """;

    /// <summary>Page de recherche : trois éléments « O », « P » et sans statut (entrepreneurs individuels).</summary>
    public const string SearchPage = """
    [
      { "siren": "000000034", "formality": { "diffusionINSEE": "O", "typePersonne": "M", "content": { "personneMorale": {
          "identite": { "denomination": "ZZDIFFUSIBLE" },
          "entreprise": { "adresseEntreprise": { "commune": "Nantes" } } } } } },
      { "siren": "000000018", "formality": { "diffusionINSEE": "P", "typePersonne": "P", "content": { "personnePhysique": {
          "identite": { "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE" } } },
          "entreprise": { "adresseEntreprise": { "commune": "Lyon" } } } } } },
      { "siren": "000000042", "formality": { "content": { "personnePhysique": {
          "identite": { "entrepreneur": { "descriptionPersonne": { "nom": "ZZSENTINELLE" } } } } } } }
    ]
    """;

    private static string StatutProperty(string? statut) =>
        statut is null ? string.Empty : $"\"diffusionINSEE\": {(statut == JsonNull ? "null" : $"\"{statut}\"")},";
}
