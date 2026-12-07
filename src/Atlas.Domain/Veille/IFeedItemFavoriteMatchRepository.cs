using Atlas.Domain.Companies;
using Atlas.Domain.Users;

namespace Atlas.Domain.Veille;

public interface IFeedItemFavoriteMatchRepository
{
    /// <summary>
    /// Renvoie les FeedItemId à scanner pour un user : les items récents (limite <paramref name="lookbackDays"/>)
    /// pour lesquels aucun match n'a encore été calculé pour ce user. Lecture seule : les items renvoyés ne sont pas
    /// suivis par l'unité de travail (une modification ne serait pas enregistrée).
    /// </summary>
    Task<IReadOnlyList<FeedItem>> GetCandidatesForUserAsync(
        UserId userId,
        int lookbackDays,
        CancellationToken ct = default);

    Task AddRangeAsync(IEnumerable<FeedItemFavoriteMatch> matches, CancellationToken ct = default);

    /// <summary>
    /// Renvoie les mentions de favoris pour ces items et ce user (jointure timeline F-047, règles F-046). Garde de
    /// lecture (doc 04 §12.5) : seules les mentions d'un favori <b>suivi au nom validé</b> sont renvoyées — une règle
    /// sur le SIREN d'une entreprise en diffusion restreinte ne se déclenche donc jamais.
    /// </summary>
    Task<IReadOnlyDictionary<FeedItemId, IReadOnlyList<FavoriteMention>>> GetMentionsForUserAsync(
        UserId userId,
        IReadOnlyCollection<FeedItemId> feedItemIds,
        CancellationToken ct = default);

    /// <summary>
    /// FeedItemId ayant au moins une mention pour ce user (filtre « favoris uniquement »), avec la même garde que
    /// <see cref="GetMentionsForUserAsync"/>.
    /// </summary>
    Task<IReadOnlyCollection<FeedItemId>> GetMentionedFeedItemIdsAsync(UserId userId, CancellationToken ct = default);

    /// <summary>
    /// Supprime immédiatement (hors unité de travail) les mentions d'un favori retiré. Idempotent ; ne touche ni les
    /// autres utilisateurs ni les autres SIREN.
    /// </summary>
    Task<int> RemoveForUserAndSirenAsync(UserId userId, Siren siren, CancellationToken ct = default);

    /// <summary>
    /// Supprime immédiatement les mentions dont le favori n'existe plus ou n'a pas de nom validé (entreprise en
    /// diffusion restreinte, non évaluée ou non réévaluable — doc 04 §12.5) : une mention conserve le nom recherché et
    /// lie un article à un SIREN. Recalculées par le matching dès qu'un nom validé revient. Idempotent.
    /// </summary>
    Task<int> RemoveWithoutValidatedNameAsync(CancellationToken ct = default);

    /// <summary>
    /// Supprime immédiatement (hors unité de travail) les mentions de ces SIREN, tous utilisateurs confondus :
    /// entreprises évaluées en diffusion restreinte, dont aucun suiveur ne garde le nom (doc 04 §12.5.4). Idempotent.
    /// </summary>
    Task<int> RemoveForSirensAsync(IReadOnlyCollection<Siren> sirens, CancellationToken ct = default);
}
