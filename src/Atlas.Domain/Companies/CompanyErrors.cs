using Atlas.Domain.Common;

namespace Atlas.Domain.Companies;

public static class CompanyErrors
{
    public static DomainError InvalidSiren(string value) => new InvalidSirenError(value);

    public static DomainError NotFound(Siren siren) => new CompanyNotFoundError(siren.Value);

    /// <summary>
    /// Contenu refusé parce que l'entreprise est en diffusion restreinte (statut de diffusion autre que « O », ou non
    /// communiqué) : documents, rapport PDF, liste des pièces en mode strict (doc 04 §12.5). Le message ne cite que le
    /// SIREN, jamais une dénomination.
    /// </summary>
    public static DomainError DiffusionRestreinte(Siren siren) => new DiffusionRestreinteError(siren.Value);

    private sealed record InvalidSirenError(string Value)
        : DomainError("companies.invalid_siren", $"Le SIREN « {Value} » est invalide (9 chiffres, contrôle Luhn).");

    private sealed record CompanyNotFoundError(string Siren)
        : DomainError("companies.not_found", $"Aucune entreprise trouvée pour le SIREN {Siren}.");

    private sealed record DiffusionRestreinteError(string Siren)
        : DomainError(
            "companies.diffusion_restreinte",
            $"Les données de l'entreprise {Siren} sont en diffusion restreinte (statut de diffusion partielle ou non "
            + "communiqué) : ce contenu n'est pas disponible dans Atlas.");
}
