using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Users;

namespace Atlas.Domain.Favorites;

/// <summary>
/// Entreprise marquée comme favorite par un utilisateur (F-017). Pose les bases du
/// tableau de bord et des alertes (F-019), et de la timeline mixte veille+favoris (F-047).
/// </summary>
public sealed class CompanyFavorite : Entity<CompanyFavoriteId>
{
    public const int MaxNameSnapshotLength = 256;

    private CompanyFavorite()
        : base(default)
    {
        // Constructeur de réhydratation EF Core.
    }

    private CompanyFavorite(
        CompanyFavoriteId id,
        UserId userId,
        Siren siren,
        string? nameSnapshot,
        DateTimeOffset addedAt)
        : base(id)
    {
        UserId = userId;
        Siren = siren;
        NameSnapshot = nameSnapshot;
        AddedAt = addedAt;
    }

    public UserId UserId { get; private set; }

    public Siren Siren { get; private set; }

    /// <summary>
    /// Dénomination <b>validée côté serveur</b> (doc 04 §12.5), pour afficher la liste sans re-fetch RNE et nommer
    /// l'entreprise dans les données dérivées (titres BODACC, mentions de veille, export CSV). Invariant : elle n'est
    /// renseignée que pour une entité dont la dernière évaluation par la politique de diffusion était
    /// <b>diffusible</b> ; elle vaut <c>null</c> pour une entité en diffusion restreinte, non évaluée ou non
    /// réévaluable. Jamais alimentée par un nom fourni par le client.
    /// </summary>
    public string? NameSnapshot { get; private set; }

    public DateTimeOffset AddedAt { get; private set; }

    /// <param name="nameSnapshot">
    /// Dénomination diffusable issue de la politique de diffusion (Application), ou <c>null</c> : jamais un nom fourni
    /// par le client (invariant de <see cref="NameSnapshot"/>).
    /// </param>
    public static CompanyFavorite Mark(UserId userId, Siren siren, string? nameSnapshot, DateTimeOffset now) =>
        new(CompanyFavoriteId.New(), userId, siren, NormalizeName(nameSnapshot), now);

    /// <summary>
    /// Remplace la dénomination conservée après une réévaluation par la politique de diffusion (job nocturne) :
    /// <paramref name="diffusableName"/> vaut <c>null</c> si l'entité est restreinte ou ne peut pas être réévaluée.
    /// Même normalisation que <see cref="Mark"/>.
    /// </summary>
    /// <returns><c>true</c> si la valeur conservée a changé.</returns>
    public bool RefreshNameSnapshot(string? diffusableName)
    {
        string? normalized = NormalizeName(diffusableName);
        if (string.Equals(NameSnapshot, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        NameSnapshot = normalized;
        return true;
    }

    /// <summary>
    /// Espaces retirés, chaîne vide ramenée à <c>null</c> (un nom vide n'est pas un nom validé), tronquée.
    /// </summary>
    private static string? NormalizeName(string? name)
    {
        string? normalized = name?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return normalized.Length > MaxNameSnapshotLength ? normalized[..MaxNameSnapshotLength] : normalized;
    }
}
