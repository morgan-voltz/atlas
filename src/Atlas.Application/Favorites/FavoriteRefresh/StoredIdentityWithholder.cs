using Atlas.Application.Common.Services;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;

namespace Atlas.Application.Favorites.FavoriteRefresh;

/// <summary>
/// <b>Retenue de l'identité conservée</b> d'entreprises évaluées en diffusion restreinte, pour <b>tous leurs
/// suiveurs</b> (doc 04 §12.5.4, glossaire §12.14) : nom validé retiré, identité du cliché F-019 retenue, événements
/// neutralisés, mentions de veille supprimées. L'évaluation la plus restrictive l'emporte, sans attendre que chaque
/// suiveur soit réévalué avec son propre compte INPI.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Déclencheurs : fin de toute requête qui a lu une fiche restreinte — lecture en direct (fiche, rapport,
/// pièces, ajout de favori), job nocturne, téléchargement en masse — via
/// <see cref="Common.Behaviors.StoredIdentityWithholdingBehavior{TRequest, TResponse}"/> ; et démarrage de l'API pour
/// la liste d'opposition locale (<see cref="ApplyLocalOppositionList.ApplyLocalOppositionListCommand"/>).</item>
/// <item>Enregistrement <b>suiveur par suiveur</b> (<see cref="PerUserSaver"/>) : un compte supprimé pendant
/// l'opération est ignoré sans empêcher les autres. À appeler sans écriture en attente dans l'unité de
/// travail.</item>
/// <item>Idempotent : un suiveur déjà sans nom, cliché déjà retenu et événements déjà neutres n'est pas
/// réenregistré. Un nom revient au prochain job nocturne si l'entreprise y est évaluée diffusible ; les titres
/// d'événements neutralisés, eux, ne reviennent pas.</item>
/// </list>
/// </remarks>
internal sealed class StoredIdentityWithholder(
    ICompanyFavoriteRepository favorites,
    ICompanyFavoriteSnapshotRepository snapshots,
    IFavoriteEventRepository events,
    IFeedItemFavoriteMatchRepository mentions,
    PerUserSaver userSaver)
{
    /// <summary>Étape nommée dans la journalisation d'un compte ignoré (<see cref="PerUserSaver"/>).</summary>
    private const string Operation = "diffusion-withholding";

    /// <summary>
    /// Retient les données conservées de ces SIREN pour tous leurs suiveurs. Renvoie des compteurs (jamais un SIREN :
    /// ceux de la liste d'opposition locale ne doivent pas apparaître dans les journaux).
    /// </summary>
    public async Task<StoredIdentityWithholding> WithholdAsync(
        IReadOnlyCollection<Siren> sirens,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sirens);

        if (sirens.Count == 0)
        {
            return StoredIdentityWithholding.None;
        }

        // Une mention, un cliché ou un événement n'existe que pour un favori suivi (retrait = suppression en cascade
        // applicative, orphelins purgés) : sans suiveur, rien à retenir.
        IReadOnlyList<CompanyFavorite> followed = await favorites.GetBySirensAsync(sirens, cancellationToken);
        if (followed.Count == 0)
        {
            return StoredIdentityWithholding.None;
        }

        Dictionary<(UserId, Siren), CompanyFavoriteSnapshot> snapshotsByFavorite =
            (await snapshots.GetBySirensAsync(sirens, cancellationToken))
            .ToDictionary(snapshot => (snapshot.UserId, snapshot.Siren));
        ILookup<(UserId, Siren), FavoriteEvent> eventsByFavorite =
            (await events.GetBySirensAsync(sirens, cancellationToken))
            .ToLookup(favoriteEvent => (favoriteEvent.UserId, favoriteEvent.Siren));

        int favoritesWithheld = 0;
        int eventsNeutralized = 0;
        int usersSkipped = 0;

        // Tout est chargé d'avance mais modifié suiveur par suiveur : au moment d'enregistrer un compte, seules ses
        // écritures sont en attente (un abandon ne détache que les entrées modifiées, cf. PerUserSaver).
        foreach (IGrouping<UserId, CompanyFavorite> follower in followed.GroupBy(favorite => favorite.UserId))
        {
            cancellationToken.ThrowIfCancellationRequested();

            int withheld = 0;
            int neutralized = 0;
            foreach (CompanyFavorite favorite in follower)
            {
                (UserId, Siren) key = (favorite.UserId, favorite.Siren);
                snapshotsByFavorite.TryGetValue(key, out CompanyFavoriteSnapshot? snapshot);
                if (FavoriteDiffusionReconciler.Withhold(favorite, snapshot))
                {
                    withheld++;
                }

                neutralized += FavoriteDiffusionReconciler.Neutralize(eventsByFavorite[key]);
            }

            if (withheld == 0 && neutralized == 0)
            {
                continue;
            }

            if (await userSaver.TrySaveAsync(follower.Key, Operation, cancellationToken))
            {
                favoritesWithheld += withheld;
                eventsNeutralized += neutralized;
            }
            else
            {
                usersSkipped++;
            }
        }

        // Après les noms : le matching (toutes les 30 min) ne peut plus recréer ces mentions.
        int mentionsRemoved = await mentions.RemoveForSirensAsync(sirens, cancellationToken);

        return new StoredIdentityWithholding(favoritesWithheld, eventsNeutralized, mentionsRemoved, usersSkipped);
    }
}

/// <summary>Bilan d'une retenue (compteurs seulement).</summary>
/// <param name="FavoritesWithheld">Favoris dont le nom ou l'identité du cliché ont été retirés.</param>
/// <param name="EventsNeutralized">Événements réécrits en libellés neutres.</param>
/// <param name="MentionsRemoved">Mentions de veille supprimées.</param>
/// <param name="UsersSkipped">Suiveurs supprimés pendant l'opération (écritures abandonnées).</param>
internal sealed record StoredIdentityWithholding(
    int FavoritesWithheld,
    int EventsNeutralized,
    int MentionsRemoved,
    int UsersSkipped)
{
    public static StoredIdentityWithholding None { get; } = new(0, 0, 0, 0);

    /// <summary>Vrai si quelque chose a été retiré, neutralisé ou supprimé.</summary>
    public bool Changed => FavoritesWithheld + EventsNeutralized + MentionsRemoved > 0;
}
