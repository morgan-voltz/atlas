namespace Atlas.Web.Client.Models;

// Contrats HTTP du client web. Records redéclarés ici (et non importés d'Atlas.Application)
// parce que l'assembly interactif part dans le navigateur et ne référence que Domain + Shared
// (ADR-017, vérifié par NetArchTest). Ils reflètent les réponses d'Atlas.Api.
// Le PagedResult<T> de résultats de recherche réutilise Atlas.Shared.Result.PagedResult<T>.

/// <summary>Corps de <c>POST /auth/login</c>.</summary>
public sealed record LoginRequest(string Email, string Password);

/// <summary>Corps de <c>POST /auth/register</c> (F-001 / onboarding M7).</summary>
public sealed record RegisterRequest(string Email, string Password);

/// <summary>
/// Corps de <c>POST /auth/2fa/verify</c> : échange le jeton de défi + un code (TOTP 6 chiffres
/// <b>ou</b> code de secours — le backend essaie le TOTP puis retombe sur les codes de récupération).
/// </summary>
public sealed record VerifyTwoFactorRequest(string ChallengeToken, string Code);

/// <summary>
/// Réponse de <c>POST /auth/login</c> et <c>/auth/refresh</c>. Superset des deux formes possibles :
/// authentification réussie (<see cref="AccessToken"/> + <see cref="ExpiresAt"/>) ou défi 2FA requis
/// (<see cref="TwoFactorRequired"/> + <see cref="ChallengeToken"/>). Les champs absents restent nuls.
/// </summary>
public sealed record LoginResponse(
    string? AccessToken,
    DateTimeOffset? ExpiresAt,
    bool? TwoFactorRequired,
    string? ChallengeToken);

/// <summary>
/// Réponse de <c>GET /companies/{siren}</c> (fiche entreprise — utilisée à partir de M2). Une entreprise en diffusion
/// restreinte arrive déjà masquée par l'API (doc 04 §12.5) : champ masqué = <c>null</c>, listé dans
/// <see cref="DiffusionResponse.MaskedFields"/>. <see cref="IsDiffusible"/> est déprécié côté API.
/// </summary>
public sealed record CompanyResponse(
    string Siren,
    string? Denomination,
    string? FormeJuridique,
    string? NafCode,
    string? NafLabel,
    AddressResponse? Adresse,
    DateOnly? DateCreation,
    bool IsDiffusible,
    IReadOnlyList<DirigeantResponse> Dirigeants,
    DiffusionResponse? Diffusion = null);

/// <summary>Bloc <c>diffusion</c> de la fiche : statut, niveau appliqué, champs masqués, capacités.</summary>
public sealed record DiffusionResponse(
    string Statut,
    string Niveau,
    string? TypePersonne,
    IReadOnlyList<string> MaskedFields,
    bool DocumentsListable,
    bool DocumentsDownloadable,
    bool ReportAvailable,
    bool? OppositionProspection);

public sealed record AddressResponse(string? Line, string? PostalCode, string? City, string? Country);

public sealed record DirigeantResponse(string Nom, string? Qualite);

/// <summary>
/// Élément de <c>GET /companies?name=…</c> (carte-aperçu de résultat de recherche). <see cref="StatutDiffusion"/> :
/// « Diffusible », « Partielle » ou « Inconnu » (personne morale restreinte listée en mode minimal).
/// </summary>
public sealed record CompanySummaryResponse(
    string Siren,
    string? Denomination,
    string? Ville,
    string? NafCode,
    string? StatutDiffusion = null);

/// <summary>Élément de <c>GET /favorites/companies</c> (entreprise suivie — F-017).</summary>
public sealed record CompanyFavoriteResponse(string Siren, string? Name, DateTimeOffset AddedAt);

/// <summary>
/// Corps de <c>POST /favorites/companies</c>. <see cref="Name"/> est ignoré par l'API (nom relu côté serveur, doc 04
/// §12.5) : le client envoie <c>null</c>.
/// </summary>
public sealed record AddCompanyFavoriteRequest(string Siren, string? Name);

/// <summary>
/// Réponse de <c>GET /inpi/connection</c> (statut de connexion INPI — F-003). Ne contient
/// <b>jamais</b> les identifiants : seuls l'état, le statut technique et la date du dernier test.
/// </summary>
public sealed record InpiConnectionStatusResponse(bool Connected, string? Status, DateTimeOffset? LastTestedAt);

/// <summary>Corps de <c>POST /inpi/connection</c>. Identifiants techniques INPI (jamais relus côté client).</summary>
public sealed record ConnectInpiRequest(string Username, string Password);

/// <summary>F-047 : entreprise favorite mentionnée dans un item de timeline.</summary>
public sealed record FavoriteMentionResponse(string Siren, string Name);

/// <summary>
/// Élément de la timeline unifiée (<c>GET /feed/timeline</c>, F-044 + F-047). <see cref="Kind"/>
/// discrimine <c>"RssItem"</c> (item de flux) et <c>"FavoriteEvent"</c> (mouvement RNE/BODACC d'un
/// favori). Les champs non applicables au kind valent null / défaut. L'Accueil filtre sur les
/// mouvements des entités suivies (<c>mentionsFavoritesOnly=true</c>, doc 12 §6).
/// </summary>
public sealed record TimelineItemResponse(
    string Kind,
    Guid Id,
    string Title,
    string? Url,
    string? Summary,
    DateTimeOffset OccurredAt,
    bool IsRead,
    bool IsFavorite,
    bool IsArchived,
    Guid? SourceId,
    IReadOnlyList<string> Categories,
    int SourceCount,
    IReadOnlyList<FavoriteMentionResponse> MentionedFavorites,
    string? EventType,
    string? EventSiren);

/// <summary>
/// Extrait de ProblemDetails (RFC 9457) renvoyé par l'API en cas d'erreur. Le champ <c>code</c>
/// (extension projet) porte le code métier stable utilisé pour choisir le bon message côté UI.
/// </summary>
public sealed record ApiProblem(string? Code, string? Detail, int? Status);
