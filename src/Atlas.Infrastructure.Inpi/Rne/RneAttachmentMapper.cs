using System.Globalization;
using System.Text.Json;
using Atlas.Domain.Companies.Attachments;

namespace Atlas.Infrastructure.Inpi.Rne;

/// <summary>
/// Mappe la réponse INPI <c>GET /api/companies/{siren}/attachments</c> (F-013) vers des
/// <see cref="CompanyAttachment"/>, selon la structure documentée par l'INPI (cf. docs/03 §1.1) :
/// <c>{ "actes": [...], "bilans": [...], "bilansSaisis": [...] }</c>.
/// <list type="bullet">
/// <item><c>actes</c> → <see cref="AttachmentType.Acte"/> (« Accéder aux Actes d'une entreprise » v3.0, mai 2024, §C) ;</item>
/// <item><c>bilans</c> → <see cref="AttachmentType.Bilan"/> (« Accéder aux comptes annuels PDF et saisis » v4, mai 2024, §C) ;</item>
/// <item><c>bilansSaisis</c> ignorés : données financières saisies (JSON), pas un PDF — le PDF du même dépôt
/// figure déjà dans <c>bilans</c>.</item>
/// </list>
/// Fail-safe : toute valeur de <c>confidentiality</c> autre que <see cref="PublicConfidentiality"/> (absence
/// comprise) rend la pièce confidentielle ; les pièces <c>deleted</c> sont écartées (l'INPI impose au
/// rediffuseur de supprimer un document supprimé à la source).
/// </summary>
internal static class RneAttachmentMapper
{
    /// <summary>Seule valeur de <c>confidentiality</c> documentée comme publique par l'INPI.</summary>
    public const string PublicConfidentiality = "Public";

    private const string ActesField = "actes";
    private const string BilansField = "bilans";
    private const string BilansSaisisField = "bilansSaisis";

    /// <summary>
    /// Mappe le corps de réponse. Retourne <c>null</c> si la structure ne correspond pas au contrat documenté
    /// (cf. <see cref="FollowsTheDocumentedContract"/>) : l'appelant le traite comme une indisponibilité INPI
    /// plutôt que de rendre une liste vide — ou amputée — trompeuse. Un tableau vide est accepté comme
    /// « aucune pièce ».
    /// </summary>
    public static List<CompanyAttachment>? Map(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Array && body.GetArrayLength() == 0)
        {
            return [];
        }

        if (body.ValueKind != JsonValueKind.Object || !FollowsTheDocumentedContract(body))
        {
            return null;
        }

        var attachments = new List<CompanyAttachment>();
        AppendCollection(body, ActesField, AttachmentType.Acte, attachments);
        AppendCollection(body, BilansField, AttachmentType.Bilan, attachments);
        return attachments;
    }

    /// <summary>
    /// Contrat documenté : <c>actes</c> et <c>bilans</c> sont des tableaux lorsqu'ils sont présents, et au moins une
    /// des collections <c>actes</c> / <c>bilans</c> / <c>bilansSaisis</c> est présente sous forme de tableau. Sont
    /// donc rejetés un objet sans collection documentée (<c>{}</c>, message d'erreur servi en 200, ancienne clé
    /// non documentée <c>comptesAnnuels</c> seule) et une collection lue d'une autre forme (<c>null</c>, objet…).
    /// </summary>
    private static bool FollowsTheDocumentedContract(JsonElement body)
    {
        bool? actes = IsArray(body, ActesField);
        bool? bilans = IsArray(body, BilansField);
        if (actes == false || bilans == false)
        {
            return false;
        }

        return actes == true || bilans == true || IsArray(body, BilansSaisisField) == true;
    }

    /// <summary><c>null</c> si le champ est absent ; sinon, vrai si c'est un tableau JSON.</summary>
    private static bool? IsArray(JsonElement body, string field) =>
        body.TryGetProperty(field, out JsonElement value) ? value.ValueKind == JsonValueKind.Array : null;

    private static void AppendCollection(
        JsonElement body,
        string field,
        AttachmentType type,
        List<CompanyAttachment> sink)
    {
        if (!body.TryGetProperty(field, out JsonElement collection) || collection.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in collection.EnumerateArray())
        {
            if (MapItem(item, type) is { } attachment)
            {
                sink.Add(attachment);
            }
        }
    }

    private static CompanyAttachment? MapItem(JsonElement item, AttachmentType type)
    {
        if (item.ValueKind != JsonValueKind.Object || IsDeleted(item))
        {
            return null;
        }

        string? id = Clean(ReadString(item, "id"));
        if (id is null)
        {
            return null;
        }

        string name = type == AttachmentType.Bilan ? BilanName(item) : ActeName(item);
        return new CompanyAttachment(
            id,
            type,
            name,
            ReadDate(item, "dateDepot"),
            SizeBytes: null,
            IsConfidential: !IsPublic(item));
    }

    /// <summary>
    /// Libellé d'un acte : <c>libelle</c> (type de pièce du dépôt, ex. « Copie des statuts mis à jour »), sinon
    /// <c>nom</c>, sinon les types d'acte de <c>typeRdd</c>, sinon <c>nomDocument</c> (nom du fichier au dépôt),
    /// sinon « Acte ». <c>nom</c> n'est pas documenté mais l'ancien mapper le lisait en premier : 17 pièces réelles
    /// de RENAULT ont reçu un vrai libellé de <c>nom</c> ou de <c>libelle</c>, sans qu'on sache encore lequel.
    /// Ce repli (sans coût) est conservé jusqu'à la revalidation réelle (cf. F-013).
    /// </summary>
    private static string ActeName(JsonElement item) =>
        Clean(ReadString(item, "libelle"))
        ?? Clean(ReadString(item, "nom"))
        ?? TypeRddLabel(item)
        ?? Clean(ReadString(item, "nomDocument"))
        ?? "Acte";

    /// <summary>
    /// Libellé d'un bilan : type de comptes (<c>typeBilan</c>) et date de clôture (<c>dateCloture</c>),
    /// ex. « Comptes annuels complets — exercice clos le 31/12/2024 ». Codes de la doc comptes annuels v4, §E
    /// (les comptes d'assurances n'y ont pas de code : libellé générique).
    /// </summary>
    private static string BilanName(JsonElement item)
    {
        string label = Clean(ReadString(item, "typeBilan"))?.ToUpperInvariant() switch
        {
            "C" => "Comptes annuels complets",
            "S" => "Comptes annuels simplifiés",
            "K" => "Comptes consolidés",
            "B" => "Comptes annuels de banques",
            "AC" => "Comptes annuels agricoles complets",
            "AS" => "Comptes annuels agricoles simplifiés",
            _ => "Comptes annuels",
        };

        return ReadDate(item, "dateCloture") is { } closedAt
            ? $"{label} — exercice clos le {closedAt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
            : label;
    }

    /// <summary>
    /// Libellé tiré de <c>typeRdd</c>, documenté comme un tableau d'objets <c>{ typeActe, decision? }</c>,
    /// ex. « Décision(s) de l'actionnaire unique — Modification(s) statutaire(s) ; Statuts mis à jour ».
    /// </summary>
    private static string? TypeRddLabel(JsonElement item)
    {
        if (!item.TryGetProperty("typeRdd", out JsonElement typeRdd))
        {
            return null;
        }

        var labels = new List<string>();
        if (typeRdd.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in typeRdd.EnumerateArray())
            {
                AddDistinct(labels, TypeRddEntryLabel(entry));
            }
        }
        else
        {
            AddDistinct(labels, TypeRddEntryLabel(typeRdd));
        }

        return labels.Count == 0 ? null : string.Join(" ; ", labels);
    }

    private static string? TypeRddEntryLabel(JsonElement entry)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            return Clean(entry.GetString());
        }

        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? typeActe = Clean(ReadString(entry, "typeActe"));
        string? decision = Clean(ReadString(entry, "decision"));
        if (typeActe is null)
        {
            return decision;
        }

        return decision is null ? typeActe : $"{typeActe} — {decision}";
    }

    private static void AddDistinct(List<string> labels, string? label)
    {
        if (label is not null && !labels.Contains(label))
        {
            labels.Add(label);
        }
    }

    /// <summary>Publique seulement si <c>confidentiality</c> vaut « Public » (casse et espaces ignorés).</summary>
    private static bool IsPublic(JsonElement item) =>
        Clean(ReadString(item, "confidentiality")) is { } confidentiality
        && string.Equals(confidentiality, PublicConfidentiality, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pièce supprimée à la source (<c>deleted</c>, booléen documenté). Fail-safe : seules l'absence,
    /// <c>null</c> et <c>false</c> (booléen ou chaîne) valent « non supprimée ».
    /// </summary>
    private static bool IsDeleted(JsonElement item)
    {
        if (!item.TryGetProperty("deleted", out JsonElement deleted))
        {
            return false;
        }

        return deleted.ValueKind switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => !string.Equals(
                deleted.GetString()?.Trim(), "false", StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    private static string? ReadString(JsonElement element, string field) =>
        element.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateOnly? ReadDate(JsonElement element, string field) =>
        Clean(ReadString(element, field)) is { } raw
        && DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out DateOnly value)
            ? value
            : null;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
