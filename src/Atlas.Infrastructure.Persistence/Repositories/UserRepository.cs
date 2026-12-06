using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;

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

    public Task DeleteAsync(UserId id, CancellationToken ct = default) =>
        dbContext.Users.Where(user => user.Id == id).ExecuteDeleteAsync(ct);
}
