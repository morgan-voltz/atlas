namespace Atlas.Domain.Users;

public interface ITwoFactorRecoveryCodeRepository
{
    Task AddRangeAsync(IEnumerable<TwoFactorRecoveryCode> codes, CancellationToken ct = default);

    /// <summary>
    /// Consomme le code de secours du compte dont le hash est <paramref name="codeHash"/>, à la seule condition qu'il
    /// ne soit pas déjà utilisé : compare-and-set atomique en base, exécuté aussitôt (hors unité de travail). Entre
    /// requêtes simultanées, y compris sur plusieurs instances, une seule consomme un code donné. Renvoie <c>false</c>
    /// — le code doit alors être refusé — si aucun code inutilisé de ce compte n'a ce hash : code faux, déjà consommé
    /// (rejeu, ou requête concurrente admise la première), ou compte supprimé. Seule façon d'accepter un code de
    /// secours : le port n'offre aucune lecture d'un code encore valable qu'un appelant marquerait puis enregistrerait
    /// (lecture puis écriture : des requêtes simultanées acceptaient toutes le même code, docs/17 §15).
    /// </summary>
    Task<bool> TryConsumeAsync(UserId userId, string codeHash, DateTimeOffset usedAt, CancellationToken ct = default);

    /// <summary>
    /// Date de consommation du code de secours du compte dont le hash est <paramref name="codeHash"/>, s'il a déjà
    /// servi ; <c>null</c> sinon (code inconnu ou encore inutilisé). Lecture seule, sans rien consommer : sert à tracer
    /// le refus d'un code déjà consommé.
    /// </summary>
    Task<DateTimeOffset?> GetUsedAtAsync(UserId userId, string codeHash, CancellationToken ct = default);

    Task DeleteByUserAsync(UserId userId, CancellationToken ct = default);
}
