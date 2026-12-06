namespace Atlas.Domain.Common;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken ct = default);

    /// <summary>
    /// Enregistre comme <see cref="SaveChangesAsync"/>, sauf si la base refuse l'écriture parce qu'elle viole l'une des
    /// règles d'unicité <paramref name="expected"/> : rien n'est alors écrit (l'enregistrement est atomique), les
    /// écritures en attente sont abandonnées (<see cref="DiscardPendingChanges"/>), les événements domaine de cet
    /// enregistrement ne sont pas publiés, et la règle violée est rendue. <c>null</c> : tout est enregistré.
    /// </summary>
    /// <remarks>
    /// Sert aux courses « vérifier puis insérer » : la requête concurrente qui a inséré la même valeur unique l'a
    /// <b>validée</b> avant que la violation ne soit levée (PostgreSQL attend l'issue de sa transaction), si bien que
    /// l'appelant la voit à sa relecture suivante — pour répondre comme son contrôle préalable, ou rejouer son
    /// opération sur l'état relu. Pour rejouer, relire ce que l'on modifie : les entités ajoutées, modifiées ou
    /// supprimées ne sont plus suivies (leurs instances sont écartées) et une relecture les recharge depuis la base ;
    /// en revanche, une entité chargée et restée inchangée reste suivie, et sa relecture rend l'instance déjà en
    /// mémoire, <b>sans</b> la rafraîchir (lecture sans suivi nécessaire si sa valeur courante compte). Ne pas rejouer
    /// sur un agrégat à entités possédées dont seule une partie a été modifiée : sa racine, encore suivie,
    /// réintroduirait au prochain enregistrement les entités possédées écartées (<c>docs/17</c> §12, limites).
    /// Toute autre erreur — règle non attendue, index inconnu, autre violation (clé étrangère…) — est relancée telle
    /// quelle : une violation inattendue reste une erreur 500 journalisée (<c>docs/17</c> §16).
    /// </remarks>
    /// <param name="expected">
    /// Règles d'unicité que l'appelant sait traduire. Vide : équivaut à <see cref="SaveChangesAsync"/>.
    /// </param>
    /// <param name="ct">Annulation.</param>
    Task<UniqueConstraint?> TrySaveChangesAsync(
        IReadOnlyCollection<UniqueConstraint> expected,
        CancellationToken ct = default);

    /// <summary>
    /// Abandonne les écritures en attente (ajouts, modifications, suppressions) sans rien envoyer à la base : elles
    /// cessent d'être suivies, si bien que le prochain <see cref="SaveChangesAsync"/> ne les retente pas. Les entités
    /// chargées et restées inchangées restent suivies. Sert après un enregistrement en échec qu'un traitement par lots
    /// choisit d'écarter pour continuer avec les éléments suivants (job de fond : compte supprimé en cours de route).
    /// </summary>
    void DiscardPendingChanges();
}
