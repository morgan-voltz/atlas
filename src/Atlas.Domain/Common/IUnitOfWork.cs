namespace Atlas.Domain.Common;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken ct = default);

    /// <summary>
    /// Abandonne les écritures en attente (ajouts, modifications, suppressions) sans rien envoyer à la base : elles
    /// cessent d'être suivies, si bien que le prochain <see cref="SaveChangesAsync"/> ne les retente pas. Les entités
    /// chargées et restées inchangées restent suivies. Sert après un enregistrement en échec qu'un traitement par lots
    /// choisit d'écarter pour continuer avec les éléments suivants (job de fond : compte supprimé en cours de route).
    /// </summary>
    void DiscardPendingChanges();
}
