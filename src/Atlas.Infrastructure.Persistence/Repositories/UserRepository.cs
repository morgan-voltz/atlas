using Atlas.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Infrastructure.Persistence.Repositories;

internal sealed class UserRepository(AtlasDbContext dbContext) : IUserRepository
{
    public Task<User?> GetByIdAsync(UserId id, CancellationToken ct = default) =>
        dbContext.Users.FirstOrDefaultAsync(user => user.Id == id, ct);

    public Task<User?> GetByEmailAsync(EmailAddress email, CancellationToken ct = default) =>
        dbContext.Users.FirstOrDefaultAsync(user => user.Email == email, ct);

    // Projection scalaire (SELECT status … WHERE id = @id) : pas d'entité matérialisée ni suivie, donc ni hash
    // de mot de passe ni secret TOTP chargés en mémoire à chaque requête authentifiée.
    public Task<UserStatus?> GetStatusAsync(UserId id, CancellationToken ct = default) =>
        dbContext.Users
            .Where(user => user.Id == id)
            .Select(user => (UserStatus?)user.Status)
            .FirstOrDefaultAsync(ct);

    public Task<bool> ExistsByEmailAsync(EmailAddress email, CancellationToken ct = default) =>
        dbContext.Users.AnyAsync(user => user.Email == email, ct);

    public async Task AddAsync(User user, CancellationToken ct = default) =>
        await dbContext.Users.AddAsync(user, ct);

    public void Update(User user) => dbContext.Users.Update(user);

    public async Task DeleteAsync(UserId id, CancellationToken ct = default)
    {
        // Les deux écritures réussissent ou échouent ensemble : pas de compteur décrémenté pour un compte conservé,
        // ni de compte effacé en laissant les compteurs gonflés.
        await using IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync(ct);

        // La cascade FK efface les likes du compte (veille_pack_like) mais pas le compteur dénormalisé
        // veille_pack.likes_count des packs qu'il aimait (F-049) : on le décrémente ici, côté serveur comme
        // Like / Unlike (UPDATE … GREATEST(likes_count - 1, 0), sans read-modify-write — audit M7). Un seul like
        // par (utilisateur, pack) (index unique) : −1 par pack aimé. Les packs dont il est l'auteur sont de toute
        // façon supprimés par la cascade qui suit.
        await dbContext.VeillePacks
            .Where(pack => dbContext.VeillePackLikes.Any(like => like.UserId == id && like.VeillePackId == pack.Id))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(pack => pack.LikesCount, pack => Math.Max(0, pack.LikesCount - 1)),
                ct);

        await dbContext.Users.Where(user => user.Id == id).ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
    }
}
