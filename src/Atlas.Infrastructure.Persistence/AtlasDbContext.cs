using Atlas.Domain.Common;
using Atlas.Domain.Downloads;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Notifications;
using Atlas.Domain.Search;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Persistence;

public sealed class AtlasDbContext(
    DbContextOptions<AtlasDbContext> options,
    IPublisher? domainEventPublisher = null,
    ILogger<AtlasDbContext>? logger = null)
    : DbContext(options), IUnitOfWork
{
    private readonly IPublisher? _domainEventPublisher = domainEventPublisher;

    private readonly ILogger<AtlasDbContext>? _logger = logger;

    public DbSet<User> Users => Set<User>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<TwoFactorRecoveryCode> TwoFactorRecoveryCodes => Set<TwoFactorRecoveryCode>();

    public DbSet<InpiCredentials> InpiCredentials => Set<InpiCredentials>();

    public DbSet<SearchHistoryEntry> SearchHistory => Set<SearchHistoryEntry>();

    public DbSet<FeedSource> FeedSources => Set<FeedSource>();

    public DbSet<FeedItem> FeedItems => Set<FeedItem>();

    public DbSet<FeedItemCluster> FeedItemClusters => Set<FeedItemCluster>();

    public DbSet<VeilleSubscription> VeilleSubscriptions => Set<VeilleSubscription>();

    public DbSet<FeedItemUserState> FeedItemUserStates => Set<FeedItemUserState>();

    public DbSet<VeillePack> VeillePacks => Set<VeillePack>();

    public DbSet<VeillePackEnrollment> VeillePackEnrollments => Set<VeillePackEnrollment>();

    public DbSet<CompanyFavorite> CompanyFavorites => Set<CompanyFavorite>();

    public DbSet<CompanyFavoriteSnapshot> CompanyFavoriteSnapshots => Set<CompanyFavoriteSnapshot>();

    public DbSet<DeviceRegistration> DeviceRegistrations => Set<DeviceRegistration>();

    public DbSet<FeedItemFavoriteMatch> FeedItemFavoriteMatches => Set<FeedItemFavoriteMatch>();

    public DbSet<FavoriteEvent> FavoriteEvents => Set<FavoriteEvent>();

    public DbSet<TrademarkFavorite> TrademarkFavorites => Set<TrademarkFavorite>();

    public DbSet<PatentFavorite> PatentFavorites => Set<PatentFavorite>();

    public DbSet<BulkDownloadJob> BulkDownloadJobs => Set<BulkDownloadJob>();

    public DbSet<FeedRule> FeedRules => Set<FeedRule>();

    public DbSet<VeillePackLike> VeillePackLikes => Set<VeillePackLike>();

    public DbSet<VeillePackReport> VeillePackReports => Set<VeillePackReport>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AtlasDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }

    /// <summary>
    /// Sémantique « after-commit » : les événements domaine sont collectés depuis les entités tracked,
    /// nettoyés, puis publiés via <see cref="IPublisher"/> après le <c>SaveChangesAsync</c> EF Core réussi.
    /// Si la transaction échoue, aucun événement n'est publié — pas de fuite vers les handlers.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        List<IDomainEvent> events = CollectAndClearDomainEvents();

        int affected = await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await PublishAsync(events, cancellationToken).ConfigureAwait(false);
        return affected;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Seule l'écriture elle-même est examinée, pas la publication des événements qui la suit : la violation levée par
    /// un gestionnaire d'événement qui enregistre à son tour n'est jamais prise pour un refus de cet enregistrement-ci.
    /// La violation reconnue est rattachée à sa règle par <see cref="UniqueConstraintViolations"/> (nom de l'index).
    /// EF Core journalise quand même l'échec de la commande en <c>Error</c> (<c>Failed executing DbCommand</c>,
    /// <c>An exception occurred in the database while saving changes…</c>) : la ligne <c>Information</c> écrite ici,
    /// juste après, signale que ce refus était attendu (<c>docs/17</c> §16).
    /// </remarks>
    public async Task<UniqueConstraint?> TrySaveChangesAsync(
        IReadOnlyCollection<UniqueConstraint> expected,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected);

        List<IDomainEvent> events = CollectAndClearDomainEvents();

        try
        {
            await base.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException exception)
            when (UniqueConstraintViolations.TryResolve(exception, out UniqueConstraint violated, out string indexName)
                  && expected.Contains(violated))
        {
            // Rien n'a été écrit (transaction annulée) : sans cet abandon, le prochain enregistrement de ce contexte
            // retenterait ces insertions et échouerait de nouveau sur le même index.
            DiscardPendingChanges();

            if (_logger?.IsEnabled(LogLevel.Information) == true)
            {
                _logger.LogInformation(
                    "Écriture concurrente : enregistrement refusé par l'index unique {IndexName} "
                    + "(règle {UniqueConstraint}), attendu par l'appelant — écritures abandonnées, "
                    + "réponse métier rendue au lieu d'une erreur 500.",
                    indexName,
                    violated);
            }

            return violated;
        }

        await PublishAsync(events, ct).ConfigureAwait(false);
        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Après un <c>SaveChanges</c> en échec, EF Core garde les entrées en attente : sans cet abandon, chaque
    /// enregistrement suivant du même contexte les retenterait (et échouerait de nouveau). Les entrées sont détachées,
    /// pas remises dans leur état d'origine : réservé aux entités que l'appelant ne réutilise plus.
    /// </remarks>
    public void DiscardPendingChanges()
    {
        // Copie préalable : on modifie l'état des entrées pendant le parcours. Entries() détecte d'abord les
        // modifications des entités suivies, qui sont donc abandonnées elles aussi.
        List<EntityEntry> pending =
        [
            .. ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted),
        ];

        foreach (EntityEntry entry in pending)
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task PublishAsync(List<IDomainEvent> events, CancellationToken cancellationToken)
    {
        if (events.Count == 0 || _domainEventPublisher is null)
        {
            return;
        }

        foreach (IDomainEvent domainEvent in events)
        {
            await _domainEventPublisher.Publish(domainEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    private List<IDomainEvent> CollectAndClearDomainEvents()
    {
        List<IDomainEvent> events = [];

        foreach (EntityEntry entry in ChangeTracker.Entries())
        {
            if (entry.Entity is not IHasDomainEvents holder || holder.DomainEvents.Count == 0)
            {
                continue;
            }

            events.AddRange(holder.DomainEvents);
            holder.ClearDomainEvents();
        }

        return events;
    }
}
