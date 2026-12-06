using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Users;

namespace Atlas.Domain.Favorites;

/// <summary>
/// Événement chronologique attaché à une entreprise favorite d'un utilisateur (F-047 volet 2).
/// Apparaît dans la timeline aux côtés des items RSS, trié par <see cref="OccurredAt"/>.
/// Produit notamment par F-019 (changement RNE) et F-048 (annonce BODACC).
/// </summary>
public sealed class FavoriteEvent : Entity<FavoriteEventId>
{
    public const int MaxTitleLength = 256;
    public const int MaxSummaryLength = 2000;
    public const int MaxExternalIdLength = 128;

    private FavoriteEvent()
        : base(default)
    {
        // Réhydratation EF Core.
    }

    private FavoriteEvent(
        FavoriteEventId id,
        UserId userId,
        Siren siren,
        FavoriteEventType type,
        string title,
        string? summary,
        DateTimeOffset occurredAt,
        string? externalId)
        : base(id)
    {
        UserId = userId;
        Siren = siren;
        Type = type;
        Title = title;
        Summary = summary;
        OccurredAt = occurredAt;
        ExternalId = externalId;
    }

    public UserId UserId { get; private set; }

    public Siren Siren { get; private set; }

    public FavoriteEventType Type { get; private set; }

    public string Title { get; private set; } = null!;

    public string? Summary { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>
    /// Identifiant externe de l'événement source quand applicable (F-048 BODACC : numéro d'annonce).
    /// Utilisé pour la déduplication via index unique partiel sur <c>(UserId, ExternalId)</c>.
    /// <c>null</c> pour les événements internes (F-019) qui n'ont pas besoin de dédup externe.
    /// </summary>
    public string? ExternalId { get; private set; }

    public static FavoriteEvent Record(
        UserId userId,
        Siren siren,
        FavoriteEventType type,
        string title,
        string? summary,
        DateTimeOffset now,
        string? externalId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        string normalizedTitle = NormalizeTitle(title);
        string? normalizedSummary = NormalizeSummary(summary);

        string? normalizedExternalId = externalId?.Trim();
        if (!string.IsNullOrEmpty(normalizedExternalId) && normalizedExternalId.Length > MaxExternalIdLength)
        {
            normalizedExternalId = normalizedExternalId[..MaxExternalIdLength];
        }

        return new FavoriteEvent(
            FavoriteEventId.New(),
            userId,
            siren,
            type,
            normalizedTitle,
            normalizedSummary,
            now,
            normalizedExternalId);
    }

    /// <summary>
    /// Neutralisation (doc 04 §12.5) : remplace le titre et le résumé d'un événement déjà enregistré par des libellés
    /// sans identité, quand l'entreprise est en diffusion restreinte. Les libellés neutres sont rédigés par
    /// l'Application ; le type, la date et l'identifiant externe (déduplication BODACC) sont conservés. Idempotent.
    /// </summary>
    /// <returns><c>true</c> si le titre ou le résumé a changé.</returns>
    public bool Neutralize(string neutralTitle, string? neutralSummary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(neutralTitle);

        string title = NormalizeTitle(neutralTitle);
        string? summary = NormalizeSummary(neutralSummary);
        if (string.Equals(Title, title, StringComparison.Ordinal)
            && string.Equals(Summary, summary, StringComparison.Ordinal))
        {
            return false;
        }

        Title = title;
        Summary = summary;
        return true;
    }

    private static string NormalizeTitle(string title)
    {
        string normalized = title.Trim();
        return normalized.Length > MaxTitleLength ? normalized[..MaxTitleLength] : normalized;
    }

    private static string? NormalizeSummary(string? summary)
    {
        string? normalized = summary?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return normalized.Length > MaxSummaryLength ? normalized[..MaxSummaryLength] : normalized;
    }
}
