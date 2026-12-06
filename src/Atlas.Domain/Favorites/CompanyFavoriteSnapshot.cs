using System.Security.Cryptography;
using System.Text;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Users;

namespace Atlas.Domain.Favorites;

/// <summary>
/// Cliché d'une entreprise favorite à un instant T, utilisé pour détecter les changements
/// entre deux runs du job d'alerte (F-019). Un seul snapshot vivant par (User, Siren) — le
/// snapshot précédent est remplacé à chaque cycle.
/// </summary>
/// <remarks>
/// Ne conserve que des <see cref="CompanyFavoriteSnapshotValues"/> préparées par la politique de diffusion
/// (doc 04 §12.5) : pour une entité restreinte, l'identité (dénomination, ligne d'adresse, dirigeants) est
/// <b>retenue</b> (<see cref="IdentityWithheld"/>) et seules la forme juridique et l'activité sont suivies. Un champ
/// retenu n'est jamais comparé : passer de « retenu » à « connu » (ou l'inverse) n'est pas un changement de
/// l'entreprise et ne produit aucune alerte.
/// </remarks>
public sealed class CompanyFavoriteSnapshot : Entity<CompanyFavoriteSnapshotId>
{
    public const int MaxFieldLength = 512;

    private CompanyFavoriteSnapshot()
        : base(default)
    {
        // Réhydratation EF Core.
    }

    private CompanyFavoriteSnapshot(
        CompanyFavoriteSnapshotId id,
        UserId userId,
        Siren siren,
        string? denomination,
        string? formeJuridique,
        string? nafCode,
        string? adresseLine,
        string dirigeantsHash,
        bool identityWithheld,
        DateTimeOffset capturedAt)
        : base(id)
    {
        UserId = userId;
        Siren = siren;
        Denomination = denomination;
        FormeJuridique = formeJuridique;
        NafCode = nafCode;
        AdresseLine = adresseLine;
        DirigeantsHash = dirigeantsHash;
        IdentityWithheld = identityWithheld;
        CapturedAt = capturedAt;
        EvaluatedAt = capturedAt;
    }

    public UserId UserId { get; private set; }

    public Siren Siren { get; private set; }

    public string? Denomination { get; private set; }

    public string? FormeJuridique { get; private set; }

    public string? NafCode { get; private set; }

    public string? AdresseLine { get; private set; }

    /// <summary>Hash SHA-256 de la liste des dirigeants (nom|qualité, ordonnés) pour détecter les changements de gouvernance.</summary>
    public string DirigeantsHash { get; private set; } = null!;

    /// <summary>
    /// Identité retenue (entité en diffusion restreinte, ou non réévaluable) : <see cref="Denomination"/>,
    /// <see cref="AdresseLine"/> et <see cref="DirigeantsHash"/> sont vides et ne sont pas comparés.
    /// </summary>
    public bool IdentityWithheld { get; private set; }

    public DateTimeOffset CapturedAt { get; private set; }

    /// <summary>
    /// Dernière évaluation réussie de l'entreprise par le job nocturne (capture ou confirmation sans changement) :
    /// borne la durée pendant laquelle un nom validé survit à des échecs transitoires de l'INPI.
    /// </summary>
    public DateTimeOffset EvaluatedAt { get; private set; }

    public static CompanyFavoriteSnapshot Capture(
        UserId userId,
        Siren siren,
        CompanyFavoriteSnapshotValues values,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(values);

        // Défense en profondeur : une variante « identité retenue » ne porte rien, mais on ne recopie de toute façon
        // aucune valeur d'identité quand elle est retenue.
        bool withheld = values.IdentityWithheld;
        return new CompanyFavoriteSnapshot(
            CompanyFavoriteSnapshotId.New(),
            userId,
            siren,
            withheld ? null : Truncate(values.Denomination),
            Truncate(values.FormeJuridique),
            Truncate(values.NafCode),
            withheld ? null : Truncate(values.AdresseLine),
            withheld ? string.Empty : HashDirigeants(values.Dirigeants),
            withheld,
            now);
    }

    /// <summary>
    /// Changements observés entre ce snapshot (ancien) et les valeurs actuelles. Forme juridique et activité sont
    /// toujours comparées ; l'identité ne l'est que si elle est connue des deux côtés.
    /// </summary>
    public IReadOnlyList<CompanyFavoriteChange> DiffWith(CompanyFavoriteSnapshotValues current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var changes = new List<CompanyFavoriteChange>(5);
        bool compareIdentity = !IdentityWithheld && !current.IdentityWithheld;

        if (compareIdentity)
        {
            AppendIfChanged(changes, "Denomination", Denomination, current.Denomination);
        }

        AppendIfChanged(changes, "FormeJuridique", FormeJuridique, current.FormeJuridique);
        AppendIfChanged(changes, "NafCode", NafCode, current.NafCode);

        if (compareIdentity)
        {
            AppendIfChanged(changes, "Adresse", AdresseLine, current.AdresseLine);

            string newDirigeantsHash = HashDirigeants(current.Dirigeants);
            if (!string.Equals(DirigeantsHash, newDirigeantsHash, StringComparison.Ordinal))
            {
                changes.Add(new CompanyFavoriteChange("Dirigeants", DirigeantsHash, newDirigeantsHash));
            }
        }

        return changes;
    }

    /// <summary>
    /// Vrai s'il faut remplacer ce snapshot par une capture de <paramref name="current"/> : changements observés, ou
    /// identité passée de « retenue » à « connue » (ou l'inverse : un snapshot ne garde jamais l'identité d'une entité
    /// devenue restreinte).
    /// </summary>
    public bool RequiresRecapture(CompanyFavoriteSnapshotValues current, IReadOnlyList<CompanyFavoriteChange> changes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        return changes.Count > 0 || IdentityWithheld != current.IdentityWithheld;
    }

    /// <summary>Évaluation réussie sans changement : le snapshot reste valable à <paramref name="now"/>.</summary>
    public void ConfirmEvaluated(DateTimeOffset now) => EvaluatedAt = now;

    /// <summary>
    /// Retient l'identité conservée quand l'entreprise ne peut pas être réévaluée (compte INPI absent ou refusé,
    /// SIREN introuvable, échecs prolongés) : forme juridique et activité restent suivies, aucune alerte n'est due au
    /// retour de l'identité. Idempotent.
    /// </summary>
    /// <returns><c>true</c> si de l'identité a été effacée.</returns>
    public bool WithholdIdentity()
    {
        if (IdentityWithheld)
        {
            return false;
        }

        Denomination = null;
        AdresseLine = null;
        DirigeantsHash = string.Empty;
        IdentityWithheld = true;
        return true;
    }

    private static void AppendIfChanged(List<CompanyFavoriteChange> changes, string field, string? oldValue, string? newValue)
    {
        if (!string.Equals(oldValue, Truncate(newValue), StringComparison.Ordinal))
        {
            changes.Add(new CompanyFavoriteChange(field, oldValue, Truncate(newValue)));
        }
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }
        return value.Length > MaxFieldLength ? value[..MaxFieldLength] : value;
    }

    private static string HashDirigeants(IReadOnlyList<Dirigeant> dirigeants)
    {
        if (dirigeants is null || dirigeants.Count == 0)
        {
            return string.Empty;
        }

        var ordered = dirigeants
            .Select(d => $"{d.Nom?.Trim() ?? string.Empty}|{d.Qualite?.Trim() ?? string.Empty}")
            .OrderBy(value => value, StringComparer.Ordinal);

        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", ordered));
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}
