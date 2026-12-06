namespace Atlas.Domain.Companies.Attachments;

/// <summary>
/// Document (acte ou bilan) déposé au RNE par une entreprise et téléchargeable via l'INPI (F-013).
/// Modèle de lecture : non persisté côté Atlas (proxy direct).
/// </summary>
/// <param name="Id">Identifiant INPI du document (utilisé pour le téléchargement).</param>
/// <param name="Type">Catégorie (acte / bilan / autre) : détermine la route INPI de téléchargement.</param>
/// <param name="Name">
/// Libellé lisible (ex. « Statuts mis à jour », « Comptes annuels complets — exercice clos le 31/12/2024 »).
/// </param>
/// <param name="DepositedAt">Date de dépôt si fournie par l'INPI.</param>
/// <param name="SizeBytes">Taille en octets si fournie.</param>
/// <param name="IsConfidential">
/// Pièce non publique : <c>true</c> dès que la confidentialité déclarée à l'INPI n'est pas explicitement
/// publique (y compris valeur absente ou inconnue — fail-safe) → téléchargement refusé.
/// </param>
public sealed record CompanyAttachment(
    string Id,
    AttachmentType Type,
    string Name,
    DateOnly? DepositedAt,
    long? SizeBytes,
    bool IsConfidential);
