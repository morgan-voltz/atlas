using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Configurations;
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

    // UPDATE users SET pas = @pas WHERE id = @id AND (pas IS NULL OR pas < @pas), validé aussitôt. Deux requêtes
    // simultanées se sérialisent sur le verrou de la ligne ; sous READ COMMITTED, la seconde réévalue la condition sur
    // la ligne déjà mise à jour et n'en touche aucune : un pas donné n'est accepté qu'une fois, quelle que soit
    // l'instance. Pas de lecture préalable : rien à comparer en mémoire, donc pas de fenêtre de course.
    public async Task<bool> TryAcceptTwoFactorStepAsync(UserId id, long timeStep, CancellationToken ct = default)
    {
        int accepted = await dbContext.Users
            .Where(user => user.Id == id
                           && (EF.Property<long?>(user, UserConfiguration.TwoFactorLastAcceptedStep) == null
                               || EF.Property<long?>(user, UserConfiguration.TwoFactorLastAcceptedStep) < timeStep))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    user => EF.Property<long?>(user, UserConfiguration.TwoFactorLastAcceptedStep),
                    timeStep),
                ct);

        return accepted == 1;
    }

    public async Task DeleteAsync(UserId id, CancellationToken ct = default)
    {
        // Les écritures réussissent ou échouent ensemble : pas de compteur décrémenté pour un compte conservé,
        // ni de compte effacé en laissant les compteurs gonflés.
        await using IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync(ct);

        // Verrou sur la ligne du compte AVANT le décrément (UPDATE sans effet : verrou de ligne posé en LINQ, sans
        // SQL brut). Les suppressions concurrentes d'un même compte (double clic, rejeu client) sont ainsi
        // sérialisées : la suivante attend que la première valide, ne trouve plus le compte et s'arrête sans rien
        // décrémenter. Sans ce verrou, en READ COMMITTED, une suppression bloquée sur la ligne d'un pack réévaluait
        // ensuite cette ligne avec son propre instantané, où le like du compte existe encore : un décrément par
        // suppression, chacun en trop retirant du compteur le like d'un autre utilisateur.
        int lockedAccounts = await dbContext.Users
            .Where(user => user.Id == id)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(user => user.FailedLoginAttempts, user => user.FailedLoginAttempts),
                ct);
        if (lockedAccounts == 0)
        {
            // Compte inexistant ou déjà effacé (suppression concurrente validée entre-temps) : rien à faire.
            return;
        }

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
