using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class CompanyFavoriteRepository(AtlasDbContext dbContext) : ICompanyFavoriteRepository
{
    public Task<CompanyFavorite?> GetByUserAndSirenAsync(UserId userId, Siren siren, CancellationToken ct = default) =>
        dbContext.CompanyFavorites
            .FirstOrDefaultAsync(favorite => favorite.UserId == userId && favorite.Siren == siren, ct);

    public async Task<IReadOnlyList<CompanyFavorite>> GetByUserAsync(UserId userId, CancellationToken ct = default) =>
        await dbContext.CompanyFavorites
            .Where(favorite => favorite.UserId == userId)
            .OrderByDescending(favorite => favorite.AddedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<CompanyFavorite>> GetAllAsync(CancellationToken ct = default) =>
        // Lecture seule (jobs BODACC / matching veille) : AsNoTracking évite de charger toute la
        // table dans le change-tracker (audit Lot 3, E4a).
        await dbContext.CompanyFavorites.AsNoTracking().ToListAsync(ct);

    public Task<int> CountByUserAsync(UserId userId, CancellationToken ct = default) =>
        dbContext.CompanyFavorites.CountAsync(favorite => favorite.UserId == userId, ct);

    public async Task AddAsync(CompanyFavorite favorite, CancellationToken ct = default) =>
        await dbContext.CompanyFavorites.AddAsync(favorite, ct);

    public Task RemoveAsync(CompanyFavorite favorite, CancellationToken ct = default)
    {
        dbContext.CompanyFavorites.Remove(favorite);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyCollection<Siren>> GetSirensWithNameAsync(
        UserId userId,
        CancellationToken ct = default) =>
        await dbContext.CompanyFavorites
            .AsNoTracking()
            .Where(favorite => favorite.UserId == userId && favorite.NameSnapshot != null)
            .Select(favorite => favorite.Siren)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<CompanyFavorite>> GetBySirensAsync(
        IReadOnlyCollection<Siren> sirens,
        CancellationToken ct = default) =>
        // Suivi volontaire : la retenue modifie ces favoris, enregistrés suiveur par suiveur.
        sirens.Count == 0
            ? []
            : await dbContext.CompanyFavorites
                .Where(favorite => sirens.Contains(favorite.Siren))
                .ToListAsync(ct);
}
