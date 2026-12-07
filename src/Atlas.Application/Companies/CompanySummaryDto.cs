namespace Atlas.Application.Companies;

/// <summary>
/// Résultat de recherche par nom (F-005), issu de la vue de la politique de diffusion : les entrepreneurs individuels
/// en diffusion restreinte n'y figurent jamais (doc 04 §12.5).
/// </summary>
/// <param name="Denomination">Dénomination ; <c>null</c> si non fournie par le registre.</param>
/// <param name="StatutDiffusion">« Diffusible », « Partielle » ou « Inconnu » (personne morale listée en mode
/// minimal).</param>
public sealed record CompanySummaryDto(
    string Siren,
    string? Denomination,
    string? Ville,
    string? NafCode,
    string StatutDiffusion);
