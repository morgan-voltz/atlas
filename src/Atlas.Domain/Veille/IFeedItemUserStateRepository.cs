using Atlas.Domain.Users;

namespace Atlas.Domain.Veille;

public interface IFeedItemUserStateRepository
{
    Task<FeedItemUserState?> GetAsync(UserId userId, FeedItemId feedItemId, CancellationToken ct = default);

    Task AddAsync(FeedItemUserState state, CancellationToken ct = default);

    /// <summary>
    /// Enregistre, au prochain enregistrement de l'unité de travail, les changements d'un état existant. Pour un état
    /// relu par <see cref="GetAsync"/>, seuls les drapeaux modifiés sont écrits : deux changements simultanés de
    /// drapeaux différents se cumulent au lieu de s'écraser (<c>docs/17</c> §16).
    /// </summary>
    void Update(FeedItemUserState state);
}
