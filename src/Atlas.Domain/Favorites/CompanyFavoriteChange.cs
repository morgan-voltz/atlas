namespace Atlas.Domain.Favorites;

/// <summary>Changement observé entre deux snapshots d'une entreprise favorite (F-019).</summary>
public sealed record CompanyFavoriteChange(string Field, string? OldValue, string? NewValue)
{
    /// <summary>
    /// Vrai quand les valeurs sont retenues (entité en diffusion restreinte, doc 04 §12.5) : l'alerte dit quel champ a
    /// changé, jamais ses valeurs. <see cref="OldValue"/> et <see cref="NewValue"/> valent alors <c>null</c>.
    /// </summary>
    public bool ValuesWithheld { get; init; }

    /// <summary>Changement d'un champ dont les valeurs ne sont pas communiquées (diffusion restreinte).</summary>
    public static CompanyFavoriteChange Withheld(string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return new CompanyFavoriteChange(field, null, null) { ValuesWithheld = true };
    }
}
