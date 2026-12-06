using System.Globalization;
using System.Text.Json;
using Atlas.Domain.Companies;
using Atlas.Shared.Result;

namespace Atlas.Infrastructure.Inpi.Rne;

/// <summary>
/// Mappe la réponse JSON du RNE vers le domaine, par navigation défensive : pour chaque champ, plusieurs
/// chemins candidats sont essayés (chemins de la doc technique INPI en primaire, variantes en repli),
/// afin de rester robuste à la forme exacte renvoyée. ⚠️ À confirmer par un appel authentifié réel.
/// Structure : <c>{ siren, formality: { diffusionINSEE, typePersonne, diffusionCommerciale, content: {
/// personneMorale | personnePhysique: { identite, entreprise, adresseEntreprise, composition } } } }</c> — la
/// « Racine » de l'annexe 1 de la doc « formalités données saisies JSON » v3.0 est l'objet <c>formality</c>.
/// </summary>
/// <remarks>
/// <b>Statut de diffusion, lecture fail-closed</b> (doc 04 §12.5) : seul « O » est diffusible ; « P » et « N » (ancien
/// code) valent diffusion partielle ; un champ absent, vide, non textuel ou de valeur inconnue vaut
/// <see cref="StatutDiffusion.Inconnu"/>, que la politique traite comme une diffusion restreinte. Plusieurs chemins
/// sont lus et <b>la valeur la plus restrictive l'emporte</b>. Le mapper reste statique et sans journal : la
/// journalisation des statuts inconnus est faite par la politique de diffusion (Application).
/// </remarks>
internal static class RneCompanyMapper
{
    /// <summary>Chemins du statut de diffusion, du plus documenté au repli historique (fixtures antérieures).</summary>
    private static readonly string[][] StatutDiffusionRootPaths =
    [
        ["formality", "diffusionINSEE"],
        ["diffusionINSEE"],
        ["formality", "content", "diffusionINSEE"],
    ];

    private static readonly string[][] TypePersonnePaths =
    [
        ["formality", "typePersonne"],
        ["typePersonne"],
    ];

    private static readonly string[][] DiffusionCommercialePaths =
    [
        ["formality", "diffusionCommerciale"],
        ["diffusionCommerciale"],
    ];

    public static UniteLegale Map(Siren siren, JsonElement root)
    {
        JsonElement entity = ResolveEntity(root);

        string? denomination = FirstString(
            entity,
            ["identite", "denomination"],
            ["identite", "entreprise", "denomination"],
            ["identite", "entrepreneur", "descriptionPersonne", "nom"]);

        string? formeJuridique = FirstString(
            entity,
            ["identite", "formeJuridique"],
            ["identite", "entreprise", "formeJuridique"]);

        string? codeNaf = FirstString(
            entity,
            ["entreprise", "activitePrincipale", "codeNAF"],
            ["identite", "entreprise", "activitePrincipale", "codeNAF"],
            ["identite", "entreprise", "codeApe"]);

        string? dateImmatriculation = FirstString(
            entity,
            ["identite", "dateImmatriculation"],
            ["identite", "entreprise", "dateImmatriculation"]);

        return new UniteLegale(
            Siren: siren,
            Denomination: NullIfBlank(denomination),
            FormeJuridique: formeJuridique,
            ActivitePrincipale: string.IsNullOrWhiteSpace(codeNaf) ? null : new Naf(codeNaf!, Label: null),
            Adresse: MapAddress(entity),
            DateCreation: ParseDate(dateImmatriculation),
            StatutDiffusion: ReadStatutDiffusion(root, entity),
            TypePersonne: ReadTypePersonne(root, entity),
            OppositionProspection: ReadOppositionProspection(root),
            Dirigeants: MapDirigeants(entity));
    }

    public static CompanySummary? MapSummary(JsonElement root)
    {
        Result<Siren> siren = Siren.Create(FirstString(root, ["siren"]));
        if (siren.IsFailure)
        {
            return null;
        }

        JsonElement entity = ResolveEntity(root);

        string? denomination = FirstString(
            entity,
            ["identite", "denomination"],
            ["identite", "entreprise", "denomination"],
            ["identite", "entrepreneur", "descriptionPersonne", "nom"]);

        string? ville = FirstString(
            entity,
            ["entreprise", "adresseEntreprise", "commune"],
            ["adresseEntreprise", "adresse", "commune"],
            ["adresseEntreprise", "commune"]);

        string? codeNaf = FirstString(
            entity,
            ["entreprise", "activitePrincipale", "codeNAF"],
            ["identite", "entreprise", "codeApe"]);

        return new CompanySummary(
            siren.Value!,
            NullIfBlank(denomination),
            ville,
            string.IsNullOrWhiteSpace(codeNaf) ? null : new Naf(codeNaf!, Label: null),
            ReadStatutDiffusion(root, entity),
            ReadTypePersonne(root, entity));
    }

    /// <summary>
    /// Statut de diffusion : <c>formality.diffusionINSEE</c> (doc v3.0), puis la racine, puis
    /// <c>indicateurDiffusionINSEE</c> de l'entité (repli historique). La valeur la plus restrictive l'emporte :
    /// une valeur partielle sur un chemin suffit ; un chemin illisible rend le statut inconnu ; aucun chemin
    /// renseigné = inconnu.
    /// </summary>
    internal static StatutDiffusion ReadStatutDiffusion(JsonElement root, JsonElement entity)
    {
        var values = new List<JsonElement>(4);
        foreach (string[] path in StatutDiffusionRootPaths)
        {
            if (NavigateIgnoreCase(root, path) is { ValueKind: not JsonValueKind.Null } value)
            {
                values.Add(value);
            }
        }

        if (NavigateIgnoreCase(entity, ["indicateurDiffusionINSEE"]) is { ValueKind: not JsonValueKind.Null } legacy)
        {
            values.Add(legacy);
        }

        if (values.Count == 0)
        {
            return StatutDiffusion.Inconnu;
        }

        bool partielle = false;
        bool inconnu = false;
        foreach (JsonElement value in values)
        {
            switch (ParseStatutDiffusion(value))
            {
                case StatutDiffusion.Partielle:
                    partielle = true;
                    break;
                case StatutDiffusion.Inconnu:
                    inconnu = true;
                    break;
            }
        }

        if (partielle)
        {
            return StatutDiffusion.Partielle;
        }

        return inconnu ? StatutDiffusion.Inconnu : StatutDiffusion.Diffusible;
    }

    private static StatutDiffusion ParseStatutDiffusion(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return StatutDiffusion.Inconnu;
        }

        return value.GetString()?.Trim().ToUpperInvariant() switch
        {
            "O" => StatutDiffusion.Diffusible,
            "P" or "N" => StatutDiffusion.Partielle,
            _ => StatutDiffusion.Inconnu,
        };
    }

    /// <summary>
    /// Nature de la personne : <c>typePersonne</c> (« P » / « M »), blocs <c>personnePhysique</c> /
    /// <c>personneMorale</c> présents comme objets, forme juridique de la catégorie 1 (entrepreneur individuel,
    /// « 1000 »). Un seul indice de personne physique suffit (fail-closed) ; sans indice : inconnu.
    /// </summary>
    internal static TypePersonne ReadTypePersonne(JsonElement root, JsonElement entity)
    {
        bool physique = false;
        bool morale = false;

        foreach (string[] path in TypePersonnePaths)
        {
            if (NavigateIgnoreCase(root, path) is { ValueKind: JsonValueKind.String } value)
            {
                switch (ClassifyTypePersonne(value.GetString()))
                {
                    case TypePersonne.Physique:
                        physique = true;
                        break;
                    case TypePersonne.Morale:
                        morale = true;
                        break;
                }
            }
        }

        if (Content(root) is { } content)
        {
            physique |= NavigateObject(content, "personnePhysique") is not null;
            morale |= NavigateObject(content, "personneMorale") is not null;
        }

        string?[] formes =
        [
            FirstString(entity, ["identite", "formeJuridique"]),
            FirstString(entity, ["identite", "entreprise", "formeJuridique"]),
            Content(root) is { } natureContent
                ? FirstString(natureContent, ["natureCreation", "formeJuridique"])
                : null,
        ];
        physique |= formes.Any(forme => forme?.Trim().StartsWith('1') == true);

        if (physique)
        {
            return TypePersonne.Physique;
        }

        return morale ? TypePersonne.Morale : TypePersonne.Inconnu;
    }

    private static TypePersonne ClassifyTypePersonne(string? raw)
    {
        string normalized = raw?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalized is "P" or "PP" || normalized.Contains("PHYSIQUE", StringComparison.Ordinal))
        {
            return TypePersonne.Physique;
        }

        if (normalized is "M" or "PM" || normalized.Contains("MORALE", StringComparison.Ordinal))
        {
            return TypePersonne.Morale;
        }

        return TypePersonne.Inconnu;
    }

    /// <summary>
    /// Opposition à la prospection (art. R. 123-320 C. com.) : <c>diffusionCommerciale</c> à <c>false</c>. Booléens
    /// JSON et chaînes « true » / « false » acceptés ; une opposition sur un chemin l'emporte ; rien = <c>null</c>.
    /// </summary>
    internal static bool? ReadOppositionProspection(JsonElement root)
    {
        bool? opposition = null;
        foreach (string[] path in DiffusionCommercialePaths)
        {
            bool? diffusionCommerciale = NavigateIgnoreCase(root, path) switch
            {
                { ValueKind: JsonValueKind.True } => true,
                { ValueKind: JsonValueKind.False } => false,
                { ValueKind: JsonValueKind.String } text
                    when bool.TryParse(text.GetString()?.Trim(), out bool parsed) => parsed,
                _ => null,
            };

            if (diffusionCommerciale is false)
            {
                return true;
            }

            if (diffusionCommerciale is true)
            {
                opposition = false;
            }
        }

        return opposition;
    }

    /// <summary>
    /// Renvoie l'objet <c>personneMorale</c>, à défaut <c>personnePhysique</c> ou <c>exploitation</c>, sous
    /// <c>formality.content</c> ; à défaut le contenu, ou la racine. Seuls les <b>objets</b> sont retenus : un
    /// <c>"personneMorale": null</c> (forme documentée pour une personne physique) ne masque plus le bloc
    /// <c>personnePhysique</c>.
    /// </summary>
    private static JsonElement ResolveEntity(JsonElement root)
    {
        if (Content(root) is not { } content)
        {
            return root;
        }

        return NavigateObject(content, "personneMorale")
            ?? NavigateObject(content, "personnePhysique")
            ?? NavigateObject(content, "exploitation")
            ?? content;
    }

    private static JsonElement? Content(JsonElement root) => NavigateObject(root, "formality", "content");

    private static Address? MapAddress(JsonElement entity)
    {
        JsonElement? address =
            NavigateObject(entity, "entreprise", "adresseEntreprise")
            ?? NavigateObject(entity, "adresseEntreprise", "adresse")
            ?? NavigateObject(entity, "adresseEntreprise");
        if (address is null)
        {
            return null;
        }

        JsonElement value = address.Value;
        string line = string.Join(
            ' ',
            new[] { StringOrNull(value, "numVoie"), StringOrNull(value, "typeVoie"), StringOrNull(value, "voie") }
                .Where(part => !string.IsNullOrWhiteSpace(part)));

        return new Address(
            Line: string.IsNullOrWhiteSpace(line) ? null : line,
            PostalCode: StringOrNull(value, "codePostal"),
            City: StringOrNull(value, "commune"),
            Country: StringOrNull(value, "pays"));
    }

    private static List<Dirigeant> MapDirigeants(JsonElement entity)
    {
        JsonElement? composition = NavigateObject(entity, "composition");
        if (composition is null)
        {
            return [];
        }

        JsonElement? list = Navigate(composition.Value, "pouvoirs") ?? Navigate(composition.Value, "dirigeants");
        if (list is not { ValueKind: JsonValueKind.Array })
        {
            return [];
        }

        var dirigeants = new List<Dirigeant>();
        foreach (JsonElement item in list.Value.EnumerateArray())
        {
            string? nom =
                FirstString(item, ["individu", "descriptionPersonne", "nom"])
                ?? FirstString(item, ["entreprise", "denomination"])
                ?? FirstString(item, ["descriptionPersonne", "nom"])
                ?? FirstString(item, ["nom"]);

            if (string.IsNullOrWhiteSpace(nom))
            {
                continue;
            }

            string? qualite = FirstString(item, ["roleEntreprise"]) ?? FirstString(item, ["qualite"]);
            dirigeants.Add(new Dirigeant(nom!, qualite));
        }

        return dirigeants;
    }

    private static string? FirstString(JsonElement root, params string[][] paths)
    {
        foreach (string[] path in paths)
        {
            if (Navigate(root, path) is { ValueKind: JsonValueKind.String } value)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? StringOrNull(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement? Navigate(JsonElement root, params string[] path)
    {
        JsonElement current = root;
        foreach (string property in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(property, out JsonElement next))
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// Comme <see cref="Navigate"/>, mais ne renvoie que des objets JSON (jamais un <c>null</c> JSON).
    /// </summary>
    private static JsonElement? NavigateObject(JsonElement root, params string[] path) =>
        Navigate(root, path) is { ValueKind: JsonValueKind.Object } value ? value : null;

    /// <summary>
    /// Navigation dont les noms de propriétés ignorent la casse : réservée aux indicateurs de diffusion, pour qu'une
    /// variante de casse côté INPI (<c>diffusionInsee</c>…) ne fasse pas tomber le statut en « inconnu » sans raison.
    /// </summary>
    private static JsonElement? NavigateIgnoreCase(JsonElement root, string[] path)
    {
        JsonElement current = root;
        foreach (string property in path)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement? next = null;
            if (current.TryGetProperty(property, out JsonElement exact))
            {
                next = exact;
            }
            else
            {
                foreach (JsonProperty candidate in current.EnumerateObject())
                {
                    if (string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
                    {
                        next = candidate.Value;
                        break;
                    }
                }
            }

            if (next is null)
            {
                return null;
            }

            current = next.Value;
        }

        return current;
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            ? date
            : null;
}
