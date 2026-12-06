namespace Atlas.Domain.Companies.Attachments;

/// <summary>
/// Catégorie d'un document déposé au RNE (F-013). Les deux familles correspondent aux deux collections
/// documentées par l'INPI (<c>actes</c> et <c>bilans</c>), chacune avec sa propre route de téléchargement ;
/// une pièce <see cref="Other"/> n'a pas de route connue et n'est donc pas téléchargeable.
/// </summary>
public enum AttachmentType
{
    /// <summary>Catégorie inconnue ou non mappée (non téléchargeable).</summary>
    Other = 0,

    /// <summary>Actes juridiques (statuts, procès-verbaux, décisions, …) — collection INPI <c>actes</c>.</summary>
    Acte = 1,

    /// <summary>Comptes annuels au format PDF (déclaration de confidentialité possible) — collection INPI <c>bilans</c>.</summary>
    Bilan = 2,
}
