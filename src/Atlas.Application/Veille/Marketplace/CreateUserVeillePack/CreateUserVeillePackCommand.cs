using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.Marketplace.CreateUserVeillePack;

/// <summary>
/// Crée un nouveau <see cref="Atlas.Domain.Veille.VeillePack"/> à partir des abonnements actuels
/// de l'utilisateur (F-049 marketplace). Le pack est initialement en brouillon (<c>Private</c>).
/// <c>Code</c> : normalisé (Trim + minuscules), il doit être bien formé (minuscules, chiffres, tirets simples,
/// ≤ 64 caractères) et appartenir à l'espace de noms des packs utilisateurs (préfixe <c>u-</c>) — les autres codes
/// sont réservés au catalogue système (F-042).
/// </summary>
public sealed record CreateUserVeillePackCommand(
    Guid UserId,
    string Code,
    string Name,
    string Description,
    IReadOnlyList<Guid> SubscriptionIds) : IRequest<Result<VeillePackMarketplaceDto>>;
