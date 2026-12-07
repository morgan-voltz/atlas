using Atlas.Domain.Companies;

namespace Atlas.Domain.Favorites;

/// <summary>
/// Valeurs qu'un cliché F-019 peut conserver, préparées par la politique de diffusion de l'Application
/// (doc 04 §12.5) : identité comprise pour une entité diffusible (<see cref="Complete"/>), forme juridique et activité
/// seulement pour une entité restreinte (<see cref="WithIdentityWithheld"/>) — cette dernière variante ne peut pas
/// porter d'identité.
/// </summary>
public sealed record CompanyFavoriteSnapshotValues
{
    private CompanyFavoriteSnapshotValues(
        bool identityWithheld,
        string? denomination,
        string? formeJuridique,
        string? nafCode,
        string? adresseLine,
        IReadOnlyList<Dirigeant> dirigeants)
    {
        IdentityWithheld = identityWithheld;
        Denomination = denomination;
        FormeJuridique = formeJuridique;
        NafCode = nafCode;
        AdresseLine = adresseLine;
        Dirigeants = dirigeants;
    }

    /// <summary>
    /// Identité (dénomination, ligne d'adresse, dirigeants) retenue : entité en diffusion restreinte.
    /// </summary>
    public bool IdentityWithheld { get; }

    public string? Denomination { get; }

    public string? FormeJuridique { get; }

    public string? NafCode { get; }

    public string? AdresseLine { get; }

    public IReadOnlyList<Dirigeant> Dirigeants { get; }

    /// <summary>Entité diffusible : toutes les valeurs suivies, identité comprise.</summary>
    public static CompanyFavoriteSnapshotValues Complete(
        string? denomination,
        string? formeJuridique,
        string? nafCode,
        string? adresseLine,
        IReadOnlyList<Dirigeant> dirigeants)
    {
        ArgumentNullException.ThrowIfNull(dirigeants);
        return new CompanyFavoriteSnapshotValues(false, denomination, formeJuridique, nafCode, adresseLine, dirigeants);
    }

    /// <summary>Entité restreinte : forme juridique et activité seulement, jamais d'identité.</summary>
    public static CompanyFavoriteSnapshotValues WithIdentityWithheld(string? formeJuridique, string? nafCode) =>
        new(true, null, formeJuridique, nafCode, null, []);
}
