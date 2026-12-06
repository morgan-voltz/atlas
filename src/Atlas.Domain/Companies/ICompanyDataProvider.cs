using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Shared.Result;

namespace Atlas.Domain.Companies;

/// <summary>
/// Lecture des données entreprises depuis la source externe (INPI RNE).
/// L'authentification est assurée à partir des identifiants INPI de l'utilisateur (modèle multi-tenant).
/// </summary>
public interface ICompanyDataProvider
{
    Task<Result<UniteLegale>> GetBySirenAsync(
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct = default);

    Task<Result<PagedResult<CompanySummary>>> SearchByNameAsync(
        CompanySearchQuery query,
        InpiAccessCredentials credentials,
        CancellationToken ct = default);

    /// <summary>
    /// Liste des actes et bilans déposés par une entreprise (F-013). Les pièces supprimées à la source
    /// sont écartées ; une pièce dont la confidentialité n'est pas explicitement publique est marquée
    /// <see cref="CompanyAttachment.IsConfidential"/> (fail-safe).
    /// </summary>
    Task<Result<IReadOnlyList<CompanyAttachment>>> GetAttachmentsAsync(
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct = default);

    /// <summary>
    /// Téléchargement binaire d'une pièce obtenue par <see cref="GetAttachmentsAsync"/> (F-013). Sa famille
    /// (<see cref="CompanyAttachment.Type"/>) détermine la source : actes et bilans ont des routes INPI
    /// distinctes. Une pièce confidentielle n'est jamais téléchargée
    /// (<see cref="AttachmentErrors.Confidential"/>). Le caller doit disposer le
    /// <see cref="AttachmentContent.Stream"/>, remis dès que le début du document est vérifié : sa lecture peut encore
    /// échouer (<see cref="IOException"/>).
    /// </summary>
    Task<Result<AttachmentContent>> DownloadAttachmentAsync(
        Siren siren,
        CompanyAttachment attachment,
        InpiAccessCredentials credentials,
        CancellationToken ct = default);
}
