using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class FeedItemUserStateRepository(AtlasDbContext dbContext) : IFeedItemUserStateRepository
{
    public async Task<FeedItemUserState?> GetAsync(UserId userId, FeedItemId feedItemId, CancellationToken ct = default) =>
        await dbContext.FeedItemUserStates
            .FirstOrDefaultAsync(state => state.UserId == userId && state.FeedItemId == feedItemId, ct);

    public async Task AddAsync(FeedItemUserState state, CancellationToken ct = default) =>
        await dbContext.FeedItemUserStates.AddAsync(state, ct);

    /// <remarks>
    /// Un état relu par <see cref="GetAsync"/> est déjà suivi : le change-tracker n'en écrira que les colonnes
    /// modifiées. <c>DbSet.Update</c> les marquerait toutes modifiées : deux changements d'état simultanés posant des
    /// drapeaux différents s'écraseraient, le dernier enregistré réécrivant — depuis sa propre lecture — le drapeau
    /// acquitté à l'autre (<c>docs/17</c> §16). Seul un état détaché (non suivi par ce contexte) est attaché, toutes
    /// colonnes à écrire.
    /// </remarks>
    public void Update(FeedItemUserState state)
    {
        if (dbContext.Entry(state).State == EntityState.Detached)
        {
            dbContext.FeedItemUserStates.Update(state);
        }
    }
}
