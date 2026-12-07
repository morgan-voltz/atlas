using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;

namespace Atlas.Application.Favorites.FavoriteRefresh;

/// <summary>
/// Applique la politique de diffusion aux données <b>conservées</b> d'un favori (doc 04 §12.5) lors du
/// rafraîchissement nocturne : nom validé, cliché F-019, événements, mentions de veille.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Entreprise évaluée : nom validé = dénomination si diffusible, <c>null</c> sinon (quel que soit le mode) ;
/// cliché sans identité si restreinte ; événements d'une entreprise restreinte neutralisés ; alertes sans
/// valeurs.</item>
/// <item>Entreprise non réévaluable (compte INPI absent ou refusé, SIREN introuvable, échecs transitoires au-delà de
/// <see cref="MaxEvaluationAge"/>) : nom retiré et identité du cliché retenue, qui reviennent sans alerte quand
/// l'évaluation redevient possible ; les événements restent en base, affichés neutres par la garde de lecture.</item>
/// <item>Mentions : supprimées dès qu'elles ne visent plus un favori au nom validé
/// (<see cref="PurgeMentionsWithoutValidatedNameAsync"/>, après l'enregistrement des noms) — y compris pour un favori
/// non réévaluable. Au retour du nom, le matching ne recalcule que celles des 30 derniers jours (sa fenêtre) : les
/// plus anciennes sont perdues.</item>
/// <item>Une évaluation « restreinte » vaut pour <b>tous</b> les suiveurs du SIREN : en fin de traitement, les
/// observations du lecteur sont appliquées à chacun par <see cref="StoredIdentityWithholder"/>.</item>
/// </list>
/// </remarks>
internal sealed class FavoriteDiffusionReconciler(
    ICompanyFavoriteSnapshotRepository snapshots,
    IFavoriteEventRepository events,
    IFeedItemFavoriteMatchRepository mentions,
    IDateTimeProvider clock)
{
    /// <summary>
    /// Durée pendant laquelle un nom validé survit à des échecs transitoires de l'INPI (<c>inpi.unavailable</c>) :
    /// au-delà, le statut de diffusion n'est plus « le plus récent » (INSEE) et le favori est traité comme non
    /// réévaluable.
    /// </summary>
    public static readonly TimeSpan MaxEvaluationAge = TimeSpan.FromDays(7);

    /// <summary>
    /// Réconcilie un favori évalué. Renvoie les changements à alerter, déjà soumis à la politique (sans valeurs pour
    /// une entité restreinte) ; vide au premier passage ou quand seule la disponibilité de l'identité a changé.
    /// </summary>
    public async Task<FavoriteReconciliation> ReconcileAsync(
        UserId userId,
        CompanyFavorite favorite,
        CompanyFavoriteSnapshot? previous,
        UniteLegaleDiffusable view,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(favorite);
        ArgumentNullException.ThrowIfNull(view);

        UniteLegaleConservable conservable = view.Conservable;
        string? validatedName = conservable.IdentityWithheld ? null : conservable.Denomination;
        bool nameWithdrawn = favorite.RefreshNameSnapshot(validatedName) && favorite.NameSnapshot is null;

        if (conservable.IdentityWithheld)
        {
            await NeutralizeEventsAsync(userId, favorite.Siren, ct);
        }

        CompanyFavoriteSnapshotValues values = conservable.IdentityWithheld
            ? CompanyFavoriteSnapshotValues.WithIdentityWithheld(conservable.FormeJuridique, conservable.NafCode)
            : CompanyFavoriteSnapshotValues.Complete(
                conservable.Denomination,
                conservable.FormeJuridique,
                conservable.NafCode,
                conservable.AdresseLine,
                conservable.Dirigeants);

        DateTimeOffset now = clock.UtcNow;
        if (previous is null)
        {
            // Premier passage : capture initiale, sans alerte.
            await snapshots.AddAsync(CompanyFavoriteSnapshot.Capture(userId, favorite.Siren, values, now), ct);
            return new FavoriteReconciliation([], nameWithdrawn);
        }

        IReadOnlyList<CompanyFavoriteChange> changes = previous.DiffWith(values);
        if (!previous.RequiresRecapture(values, changes))
        {
            previous.ConfirmEvaluated(now);
            return new FavoriteReconciliation([], nameWithdrawn);
        }

        await snapshots.RemoveAsync(previous, ct);
        await snapshots.AddAsync(CompanyFavoriteSnapshot.Capture(userId, favorite.Siren, values, now), ct);

        bool identityWithdrawn = !previous.IdentityWithheld && values.IdentityWithheld;
        return new FavoriteReconciliation(
            changes.Count == 0 ? [] : DiffusionPolicy.ForAlert(view, changes),
            nameWithdrawn || identityWithdrawn);
    }

    /// <summary>
    /// Vrai si l'échec de l'évaluation doit retirer le nom et l'identité conservés : toute erreur durable, et une
    /// indisponibilité de l'INPI dont la dernière évaluation réussie date de plus de <see cref="MaxEvaluationAge"/>.
    /// </summary>
    public bool ShouldWithhold(Error error, CompanyFavorite favorite, CompanyFavoriteSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(favorite);

        if (error.Code != "inpi.unavailable")
        {
            return true;
        }

        DateTimeOffset lastEvaluation = snapshot?.EvaluatedAt ?? favorite.AddedAt;
        return lastEvaluation < clock.UtcNow - MaxEvaluationAge;
    }

    /// <summary>
    /// Favori non réévaluable (ou entreprise évaluée restreinte pour un autre suiveur) : nom retiré, identité du
    /// cliché retenue. Les événements ne sont pas touchés ici ; les mentions sont purgées ensuite faute de nom validé.
    /// Renvoie <c>true</c> si quelque chose a été retiré.
    /// </summary>
    public static bool Withhold(CompanyFavorite favorite, CompanyFavoriteSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(favorite);

        bool nameWithdrawn = favorite.RefreshNameSnapshot(null);
        bool identityWithdrawn = snapshot?.WithholdIdentity() ?? false;
        return nameWithdrawn || identityWithdrawn;
    }

    /// <summary>
    /// Neutralise des événements déjà enregistrés d'une entreprise restreinte (libellés de
    /// <see cref="FavoriteEventTexts.Neutral"/>). Renvoie le nombre d'événements modifiés.
    /// </summary>
    public static int Neutralize(IEnumerable<FavoriteEvent> favoriteEvents)
    {
        ArgumentNullException.ThrowIfNull(favoriteEvents);

        int neutralized = 0;
        foreach (FavoriteEvent favoriteEvent in favoriteEvents)
        {
            (string title, string? summary) = FavoriteEventTexts.Neutral(favoriteEvent);
            if (favoriteEvent.Neutralize(title, summary))
            {
                neutralized++;
            }
        }

        return neutralized;
    }

    /// <summary>
    /// Supprime les mentions qui ne visent plus un favori au nom validé (à appeler après l'enregistrement).
    /// </summary>
    public Task<int> PurgeMentionsWithoutValidatedNameAsync(CancellationToken ct) =>
        mentions.RemoveWithoutValidatedNameAsync(ct);

    private async Task NeutralizeEventsAsync(UserId userId, Siren siren, CancellationToken ct)
    {
        Neutralize(await events.GetForUserAndSirenAsync(userId, siren, ct));
    }
}

/// <summary>Issue de la réconciliation d'un favori évalué.</summary>
/// <param name="Changes">Changements à alerter (déjà sans valeurs pour une entité restreinte).</param>
/// <param name="Withheld">Nom ou identité conservés retirés par cette réconciliation.</param>
internal sealed record FavoriteReconciliation(IReadOnlyList<CompanyFavoriteChange> Changes, bool Withheld);
