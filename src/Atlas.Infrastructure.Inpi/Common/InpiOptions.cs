namespace Atlas.Infrastructure.Inpi.Common;

public sealed class InpiOptions
{
    public const string SectionName = "Inpi";

    /// <summary>URL de base de l'API RNE (les chemins sont relatifs, ex. <c>sso/login</c>).</summary>
    public string RneBaseUrl { get; set; } = "https://registre-national-entreprises.inpi.fr/api/";

    /// <summary>URL de base de l'API INPI PI / gateway (marques, brevets, D&amp;M).</summary>
    public string PiBaseUrl { get; set; } = "https://api-gateway.inpi.fr/";

    /// <summary>
    /// Délai d'une tentative jusqu'aux en-têtes de la réponse (pipeline de résilience : 4 × ce délai au total). Borne
    /// aussi la lecture des corps (docs/17 §17) : un corps JSON ou une image doit arriver en entier dans ce délai après
    /// ses en-têtes ; une pièce, elle, est abandonnée si l'INPI reste muet aussi longtemps.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Plafond d'un corps JSON lu de l'INPI : fiche, recherche et liste des pièces RNE, <c>sso/login</c>, recherches et
    /// notices PI. 64 Mio : une page de recherche RNE (jusqu'à 100 fiches complètes, établissements et historique
    /// compris) doit rester dessous, et la mémoire du serveur n'est plus exposée à un corps sans fin (2 Gio avant).
    /// </summary>
    public int MaxJsonBodyBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>Plafond d'une image de marque (PI), lue en mémoire avant d'être servie : 10 Mio.</summary>
    public int MaxImageBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Plafond d'une pièce (PDF d'acte ou de bilan, F-013/F-014) : 100 Mio — un bilan de RENAULT pèse 6,4 Mo. La pièce
    /// est servie en flux : ce plafond borne le transfert, pas la mémoire.
    /// </summary>
    public long MaxDocumentBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Budget de lecture d'une pièce, en secondes : temps cumulé passé à attendre l'INPI (5 min). Le temps que met le
    /// client ou l'archive F-014 à consommer la pièce n'est pas compté.
    /// </summary>
    public int DocumentTimeoutSeconds { get; set; } = 300;

    /// <summary>Durée de vie supposée du token si le JWT RNE n'expose pas d'expiration exploitable.</summary>
    public TimeSpan TokenLifetimeFallback { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Corps JSON : plafond JSON, lu en entier dans le délai d'une tentative.</summary>
    internal InpiReadLimits JsonReadLimits => new(MaxJsonBodyBytes, Timeout, Timeout);

    /// <summary>Image de marque : plafond image, lue en entier dans le délai d'une tentative.</summary>
    internal InpiReadLimits ImageReadLimits => new(MaxImageBytes, Timeout, Timeout);

    /// <summary>Pièce servie en flux : plafond pièce, inactivité au plus d'une tentative, budget cumulé.</summary>
    internal InpiReadLimits DocumentReadLimits =>
        new(MaxDocumentBytes, Timeout, TimeSpan.FromSeconds(DocumentTimeoutSeconds));

    /// <summary>Vrai si les délais et plafonds sont exploitables (tous strictement positifs).</summary>
    internal bool HasValidReadLimits =>
        TimeoutSeconds > 0 && MaxJsonBodyBytes > 0 && MaxImageBytes > 0 && MaxDocumentBytes > 0
        && DocumentTimeoutSeconds > 0;

    private TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);
}
