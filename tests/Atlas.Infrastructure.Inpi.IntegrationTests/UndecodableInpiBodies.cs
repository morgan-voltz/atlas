using System.Text;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Corps 200 au JSON structurellement valide dont une chaîne n'est pas décodable en UTF-16. System.Text.Json valide la
/// structure à la lecture mais ne décode une chaîne qu'à l'accès : dans le mapper pour un <c>JsonElement</c> (RNE),
/// où l'<c>InvalidOperationException</c> remontait en HTTP 500, au parsing pour un DTO typé (<c>sso/login</c>, PI).
/// Toutes les lectures doivent donner <c>inpi.unavailable</c> (502) et un <c>Warning</c> sans le contenu du corps.
/// </summary>
internal static class UndecodableInpiBodies
{
    /// <summary>À placer dans un gabarit JSON, à la place d'une valeur de chaîne lue par le mapping.</summary>
    public const string Placeholder = "%VALEUR%";

    /// <summary>Texte accentué : encodé en Latin-1, ses octets ne sont pas de l'UTF-8 valide.</summary>
    public const string AccentedText = "Société Générale";

    /// <summary>Texte suivi d'un surrogate UTF-16 isolé (emoji tronqué), sous forme d'échappement JSON ASCII.</summary>
    public const string LoneSurrogateText = """ACME \ud83d""";

    public const string Latin1WithoutCharSet = "Latin-1 sans charset";
    public const string Latin1DeclaredAsUtf8 = "Latin-1 sous charset=utf-8";
    public const string LoneSurrogate = "surrogate UTF-16 isolé";

    public static TheoryData<string> Variants => new() { Latin1WithoutCharSet, Latin1DeclaredAsUtf8, LoneSurrogate };

    /// <summary>
    /// Corps (octets) et type de contenu de la variante, d'après un gabarit JSON contenant <see cref="Placeholder"/>.
    /// </summary>
    public static (byte[] Body, string ContentType) Build(string variant, string jsonTemplate) => variant switch
    {
        Latin1WithoutCharSet => (Encoding.Latin1.GetBytes(Fill(jsonTemplate, AccentedText)), "application/json"),
        Latin1DeclaredAsUtf8 => (
            Encoding.Latin1.GetBytes(Fill(jsonTemplate, AccentedText)), "application/json; charset=utf-8"),
        LoneSurrogate => (Encoding.UTF8.GetBytes(Fill(jsonTemplate, LoneSurrogateText)), "application/json"),
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Variante inconnue."),
    };

    private static string Fill(string jsonTemplate, string value) =>
        jsonTemplate.Replace(Placeholder, value, StringComparison.Ordinal);
}
