using System.Collections.Concurrent;
using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Inpi;
using Atlas.Domain.Common;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Favorites.FavoriteRefresh;

/// <summary>
/// Rafraîchissement nocturne des favoris (F-019) : re-fetch RNE, détection de changements, alertes. Chaque favori est
/// aussi <b>réévalué par la politique de diffusion</b> (doc 04 §12.5, <see cref="FavoriteDiffusionReconciler"/>) : nom
/// validé, cliché sans identité pour une entité restreinte, alertes sans valeurs, événements neutralisés, et retrait
/// du nom et de l'identité conservés quand l'entreprise ne peut pas être réévaluée.
/// </summary>
internal sealed class RefreshFavoritesHandler(
    ICompanyFavoriteRepository favorites,
    ICompanyFavoriteSnapshotRepository snapshots,
    FavoriteDiffusionReconciler reconciler,
    IUserRepository users,
    IInpiCredentialsRepository inpiCredentials,
    ICryptoService crypto,
    DiffusableCompanyReader companyReader,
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
        int favoritesWithheld = 0;

        IReadOnlyList<UserId> userIds = await snapshots.GetUserIdsWithFavoritesAsync(cancellationToken);

        foreach (UserId userId in userIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Sans compte INPI utilisable, le RNE n'est pas interrogé pour ce user. Son statut de diffusion n'étant
            // plus réévaluable, noms et identités conservés sont retirés (fail-closed), sans rien détruire : ils
            // reviennent au retour de l'accès.
            Result<InpiAccessCredentials> access = await InpiAccessResolver.ResolveAsync(
                inpiCredentials, crypto, userId.Value, cancellationToken);
            if (access.IsFailure)
            {
                int withheld = await WithholdAllAsync(userId, cancellationToken);
                if (withheld > 0)
                {
                    favoritesWithheld += withheld;
                    if (!await userSaver.TrySaveAsync(userId, Operation, cancellationToken))
                    {
                        usersSkipped++;
                    }
                }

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
            var fetched = new ConcurrentBag<(CompanyFavorite Favorite, Result<UniteLegaleDiffusable> Result)>();
            await Parallel.ForEachAsync(
                userFavorites,
                new ParallelOptions { MaxDegreeOfParallelism = MaxInpiConcurrency, CancellationToken = cancellationToken },
                async (favorite, token) =>
                {
                    Result<UniteLegaleDiffusable> companyResult =
                        await companyReader.GetAsync(favorite.Siren, access.Value!, token);
                    fetched.Add((favorite, companyResult));
                });

            // Phase 2 : traitement séquentiel (snapshots + notifications) — écritures DbContext sûres.
            foreach ((CompanyFavorite favorite, Result<UniteLegaleDiffusable> companyResult) in fetched)
            {
                favoritesProcessed++;
                snapshotsBySiren.TryGetValue(favorite.Siren, out CompanyFavoriteSnapshot? previous);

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

                    // Erreur durable, ou indisponibilité prolongée : statut de diffusion non réévaluable.
                    if (reconciler.ShouldWithhold(companyResult.Error!, favorite, previous)
                        && FavoriteDiffusionReconciler.Withhold(favorite, previous))
                    {
                        favoritesWithheld++;
                    }

                    continue;
                }

                FavoriteReconciliation reconciliation = await reconciler.ReconcileAsync(
                    userId, favorite, previous, companyResult.Value!, cancellationToken);
                if (reconciliation.Withheld)
                {
                    favoritesWithheld++;
                }

                if (reconciliation.Changes.Count == 0)
                {
                    continue;
                }

                favoritesWithChanges++;

                // Nom validé seulement (null pour une entité restreinte) : titres d'alerte au SIREN, valeurs retenues.
                await publisher.Publish(
                    new CompanyFavoriteChangedNotification(
                        userId,
                        user.Email,
                        favorite.Siren.Value,
                        favorite.NameSnapshot,
                        reconciliation.Changes),
                    cancellationToken);
            }

            // Un compte supprimé pendant son traitement (INPI interrogé entre-temps) est ignoré sans interrompre le
            // job : ses snapshots ne sont pas enregistrés, les comptes suivants sont traités.
            if (!await userSaver.TrySaveAsync(userId, Operation, cancellationToken))
            {
                usersSkipped++;
            }
        }

        // Noms enregistrés d'abord, puis purge : une mention qui ne vise plus un favori au nom validé est supprimée.
        int mentionsPurged = await reconciler.PurgeMentionsWithoutValidatedNameAsync(cancellationToken);

        return Result<FavoriteRefreshSummary>.Ok(new FavoriteRefreshSummary(
            usersProcessed,
            favoritesProcessed,
            favoritesWithChanges,
            favoritesFailed,
            usersSkipped,
            favoritesWithheld,
            mentionsPurged));
    }

    /// <summary>Compte sans accès INPI : retire noms et identités conservés de tous ses favoris.</summary>
    private async Task<int> WithholdAllAsync(UserId userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<CompanyFavorite> userFavorites = await favorites.GetByUserAsync(userId, cancellationToken);
        var snapshotsBySiren =
            (await snapshots.GetByUserAsync(userId, cancellationToken)).ToDictionary(snap => snap.Siren);

        int withheld = 0;
        foreach (CompanyFavorite favorite in userFavorites)
        {
            snapshotsBySiren.TryGetValue(favorite.Siren, out CompanyFavoriteSnapshot? snapshot);
            if (FavoriteDiffusionReconciler.Withhold(favorite, snapshot))
            {
                withheld++;
            }
        }

        return withheld;
    }
}
