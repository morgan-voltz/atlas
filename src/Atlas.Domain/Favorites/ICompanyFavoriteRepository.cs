using Atlas.Domain.Companies;
using Atlas.Domain.Users;

namespace Atlas.Domain.Favorites;

/// <summary>
/// Port d'accès aux entreprises favorites des utilisateurs (F-017).
/// </summary>
public interface ICompanyFavoriteRepository
{
    Task<CompanyFavorite?> GetByUserAndSirenAsync(UserId userId, Siren siren, CancellationToken ct = default);

    Task<IReadOnlyList<CompanyFavorite>> GetByUserAsync(UserId userId, CancellationToken ct = default);

    /// <summary>Charge tous les favoris (tous users) pour les jobs cross-user (F-047 matching).</summary>
    Task<IReadOnlyList<CompanyFavorite>> GetAllAsync(CancellationToken ct = default);

    Task<int> CountByUserAsync(UserId userId, CancellationToken ct = default);

    Task AddAsync(CompanyFavorite favorite, CancellationToken ct = default);

    Task RemoveAsync(CompanyFavorite favorite, CancellationToken ct = default);

    /// <summary>
    /// SIREN des favoris de l'utilisateur dont le nom est <b>validé</b> (<see cref="CompanyFavorite.NameSnapshot"/> non
    /// nul : entité diffusible à la dernière évaluation, doc 04 §12.5). Garde de lecture de la timeline : un événement
    /// d'un autre SIREN est affiché neutre. Lecture seule.
    /// </summary>
    Task<IReadOnlyCollection<Siren>> GetSirensWithNameAsync(UserId userId, CancellationToken ct = default);

    /// <summary>
    /// Favoris de ces SIREN, <b>tous utilisateurs confondus</b>, suivis par l'unité de travail : retenue des données
    /// conservées d'une entreprise évaluée en diffusion restreinte, pour tous ses suiveurs (doc 04 §12.5.4).
    /// </summary>
    Task<IReadOnlyList<CompanyFavorite>> GetBySirensAsync(
        IReadOnlyCollection<Siren> sirens,
        CancellationToken ct = default);
}
