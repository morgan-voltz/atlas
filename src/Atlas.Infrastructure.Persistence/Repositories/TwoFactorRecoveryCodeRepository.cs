using Atlas.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class TwoFactorRecoveryCodeRepository(AtlasDbContext dbContext) : ITwoFactorRecoveryCodeRepository
{
    public async Task AddRangeAsync(IEnumerable<TwoFactorRecoveryCode> codes, CancellationToken ct = default) =>
        await dbContext.TwoFactorRecoveryCodes.AddRangeAsync(codes, ct);

    // UPDATE two_factor_recovery_codes SET used_at = @now WHERE user_id = @u AND code_hash = @h AND used_at IS NULL,
    // validé aussitôt. Deux requêtes simultanées se sérialisent sur le verrou de la ligne ; sous READ COMMITTED, la
    // seconde réévalue la condition sur la ligne déjà mise à jour (used_at renseigné) et n'en touche aucune : un code
    // n'est accepté qu'une fois, quelle que soit l'instance. Pas de lecture préalable : rien à comparer en mémoire,
    // donc pas de fenêtre de course. Index (user_id, code_hash) : une ligne visée, jamais un balayage de la table.
    public async Task<bool> TryConsumeAsync(
        UserId userId,
        string codeHash,
        DateTimeOffset usedAt,
        CancellationToken ct = default)
    {
        int consumed = await dbContext.TwoFactorRecoveryCodes
            .Where(code => code.UserId == userId && code.CodeHash == codeHash && code.UsedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(code => code.UsedAt, (DateTimeOffset?)usedAt), ct);

        return consumed > 0;
    }

    // Projection scalaire (SELECT max(used_at) …) : rien n'est matérialisé ni suivi.
    public Task<DateTimeOffset?> GetUsedAtAsync(UserId userId, string codeHash, CancellationToken ct = default) =>
        dbContext.TwoFactorRecoveryCodes
            .Where(code => code.UserId == userId && code.CodeHash == codeHash && code.UsedAt != null)
            .MaxAsync(code => code.UsedAt, ct);

    public Task DeleteByUserAsync(UserId userId, CancellationToken ct = default) =>
        dbContext.TwoFactorRecoveryCodes
            .Where(code => code.UserId == userId)
            .ExecuteDeleteAsync(ct);
}
