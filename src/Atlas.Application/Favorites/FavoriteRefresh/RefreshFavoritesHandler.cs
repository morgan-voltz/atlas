using System.Collections.Concurrent;
using Atlas.Application.Common.Services;
using Atlas.Application.Inpi;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Favorites.FavoriteRefresh;

internal sealed class RefreshFavoritesHandler(
    ICompanyFavoriteRepository favorites,
    ICompanyFavoriteSnapshotRepository snapshots,
    IUserRepository users,
    IInpiCredentialsRepository inpiCredentials,
    ICryptoService crypto,
    ICompanyDataProvider companyProvider,
    IDateTimeProvider clock,
    PerUserSaver userSaver,
    IPublisher publisher,
    ILogger<RefreshFavoritesHandler> logger)
    : IRequestHandler<RefreshFavoritesCommand, Result<FavoriteRefreshSummary>>
{
    // Parallélisme borné des appels INPI (audit Lot 3b, M5) : respecte les quotas INPI et le circuit
    // breaker (Lot 2) tout en accélérant le refresh d'un user à nombreux favoris.
    private const int MaxInpiConcurrency = 4;

    /// <summary>Étape nommée dans la journalisation d'un compte ignoré (<see cref="PerUserSaver"/>).</summary>
    private const string Operation = "favorite-refresh";

    public async Task<Result<FavoriteRefreshSummary>> Handle(
        RefreshFavoritesCommand request,
        CancellationToken cancellationToken)
    {
        int usersProcessed = 0;
        int favoritesProcessed = 0;
        int favoritesWithChanges = 0;
        int favoritesFailed = 0;
        int usersSkipped = 0;

        IReadOnlyList<UserId> userIds = await snapshots.GetUserIdsWithFavoritesAsync(cancellationToken);

        foreach (UserId userId in userIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Sans compte INPI connecté, on ne peut pas appeler le RNE pour ce user — on passe.
            Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
                inpiCredentials, crypto, userId.Value, cancellationToken);
            if (access.IsFailure)
            {
                continue;
            }

            User? user = await users.GetByIdAsync(userId, cancellationToken);
            if (user is null)
            {
                continue;
            }

            usersProcessed++;

            IReadOnlyList<CompanyFavorite> userFavorites = await favorites.GetByUserAsync(userId, cancellationToken);

            // Précharge tous les snapshots du user en une requête (audit Lot 3, E4b) : évite un
            // GetCurrentAsync par favori (N+1). Au plus un snapshot par siren.
            var snapshotsBySiren =
                (await snapshots.GetByUserAsync(userId, cancellationToken)).ToDictionary(snap => snap.Siren);

            // Phase 1 (audit Lot 3b, M5) : fetch INPI en parallèle borné. Appels HTTP uniquement —
            // on ne touche pas au DbContext ici (il n'est pas thread-safe).
            var fetched = new ConcurrentBag<(CompanyFavorite Favorite, Result<UniteLegale> Result)>();
            await Parallel.ForEachAsync(
                userFavorites,
                new ParallelOptions { MaxDegreeOfParallelism = MaxInpiConcurrency, CancellationToken = cancellationToken },
                async (favorite, token) =>
                {
                    Result<UniteLegale> companyResult =
                        await companyProvider.GetBySirenAsync(favorite.Siren, access.Value!, token);
                    fetched.Add((favorite, companyResult));
                });

            // Phase 2 : traitement séquentiel (snapshots + notifications) — écritures DbContext sûres.
            foreach ((CompanyFavorite favorite, Result<UniteLegale> companyResult) in fetched)
            {
                favoritesProcessed++;
                if (companyResult.IsFailure)
                {
                    favoritesFailed++;
                    if (logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(
                            "Favoris : impossible de re-fetcher {Siren} pour l'utilisateur {UserId} ({Code}).",
                            favorite.Siren.Value,
                            userId.Value,
                            companyResult.Error!.Code);
                    }
                    continue;
                }

                UniteLegale current = companyResult.Value!;
                snapshotsBySiren.TryGetValue(favorite.Siren, out CompanyFavoriteSnapshot? previous);

                if (previous is null)
                {
                    // Premier passage : on capture le snapshot initial sans publier d'alerte.
                    var initial = CompanyFavoriteSnapshot.Capture(userId, current, clock.UtcNow);
                    await snapshots.AddAsync(initial, cancellationToken);
                    continue;
                }

                IReadOnlyList<CompanyFavoriteChange> changes = previous.DiffWith(current);
                if (changes.Count == 0)
                {
                    continue;
                }

                favoritesWithChanges++;

                await snapshots.RemoveAsync(previous, cancellationToken);
                var refreshed = CompanyFavoriteSnapshot.Capture(userId, current, clock.UtcNow);
                await snapshots.AddAsync(refreshed, cancellationToken);

                await publisher.Publish(
                    new CompanyFavoriteChangedNotification(
                        userId,
                        user.Email,
                        favorite.Siren.Value,
                        current.Denomination,
                        changes),
                    cancellationToken);
            }

            // Un compte supprimé pendant son traitement (INPI interrogé entre-temps) est ignoré sans interrompre le
            // job : ses snapshots ne sont pas enregistrés, les comptes suivants sont traités.
            if (!await userSaver.TrySaveAsync(userId, Operation, cancellationToken))
            {
                usersSkipped++;
            }
        }

        return Result<FavoriteRefreshSummary>.Ok(new FavoriteRefreshSummary(
            usersProcessed,
            favoritesProcessed,
            favoritesWithChanges,
            favoritesFailed,
            usersSkipped));
    }
}
