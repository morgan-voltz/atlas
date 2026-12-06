using Atlas.Domain.Favorites;

namespace Atlas.Application.Favorites;

/// <summary>
/// Libellés des événements de favoris (F-019, F-048), seul endroit qui les rédige — y compris leur version
/// <b>neutre</b> (doc 04 §12.5) : SIREN à la place du nom, type d'annonce BODACC conservé, extrait retiré.
/// </summary>
internal static class FavoriteEventTexts
{
    private const string BodaccPrefix = "BODACC : ";
    private const string Separator = " — ";

    /// <summary>
    /// Titre d'un changement RNE (F-019) : <paramref name="companyLabel"/> = nom validé ou, à défaut, SIREN.
    /// </summary>
    public static string RneChangedTitle(string companyLabel) => $"Mise à jour de {companyLabel}";

    /// <summary>
    /// Titre d'une annonce BODACC (F-048) : <paramref name="companyLabel"/> = nom validé ou, à défaut, SIREN.
    /// </summary>
    public static string BodaccTitle(string typeLabel, string companyLabel) =>
        $"{BodaccPrefix}{typeLabel}{Separator}{companyLabel}";

    /// <summary>
    /// Version neutre d'un événement déjà enregistré, pour une entreprise sans nom validé : titre au SIREN, résumé RNE
    /// conservé (il ne liste que des noms de champs), extrait BODACC retiré (il cite le commerçant, la ville…). Le type
    /// d'annonce BODACC est relu dans le titre (texte précédant le premier séparateur, jamais le nom qui le suit).
    /// </summary>
    public static (string Title, string? Summary) Neutral(FavoriteEvent favoriteEvent)
    {
        ArgumentNullException.ThrowIfNull(favoriteEvent);

        string siren = favoriteEvent.Siren.Value;
        return favoriteEvent.Type switch
        {
            FavoriteEventType.RneChanged => (RneChangedTitle(siren), favoriteEvent.Summary),
            FavoriteEventType.BodaccPublished => (BodaccTitle(BodaccType(favoriteEvent.Title), siren), null),
            _ => ($"Événement — {siren}", null),
        };
    }

    private static string BodaccType(string title)
    {
        if (title.StartsWith(BodaccPrefix, StringComparison.Ordinal))
        {
            int separator = title.IndexOf(Separator, BodaccPrefix.Length, StringComparison.Ordinal);
            if (separator > BodaccPrefix.Length)
            {
                return title[BodaccPrefix.Length..separator].Trim();
            }
        }

        return "annonce publiée";
    }
}
