using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.SetFeedItemState;

internal sealed class SetFeedItemStateHandler(
    IFeedItemRepository itemRepository,
    IFeedItemUserStateRepository stateRepository,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork)
    : IRequestHandler<SetFeedItemStateCommand, Result<FeedItemStateDto>>
{
    public async Task<Result<FeedItemStateDto>> Handle(
        SetFeedItemStateCommand request,
        CancellationToken cancellationToken)
    {
        var feedItemId = new FeedItemId(request.FeedItemId);
        if (!await itemRepository.ExistsAsync(feedItemId, cancellationToken))
        {
            return Result<FeedItemStateDto>.Fail(VeilleErrors.FeedItemNotFound);
        }

        var userId = new UserId(request.UserId);
        DateTimeOffset now = clock.UtcNow;

        FeedItemUserState state = await ApplyAsync(request, userId, feedItemId, now, cancellationToken);

        // Course : un premier changement d'état simultané du même item (autre onglet, double clic) a créé l'état que
        // celui-ci croyait absent ; l'index unique (compte × item) garde le premier validé. On rejoue une fois sur
        // l'état relu : seuls nos drapeaux y sont écrits (Update n'écrit que les drapeaux modifiés d'un état relu), si
        // bien que ceux des autres requêtes — la gagnante comme les perdantes rejouées au même instant — sont
        // conservés (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.FeedItemUserStateUserItem], cancellationToken)
            is not null)
        {
            state = await ApplyAsync(request, userId, feedItemId, now, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result<FeedItemStateDto>.Ok(
            new FeedItemStateDto(feedItemId.Value, state.IsRead, state.IsFavorite, state.IsArchived));
    }

    /// <summary>
    /// Applique les drapeaux fournis à l'état du compte sur l'item (relu, ou créé s'il n'existe pas), sans enregistrer.
    /// </summary>
    private async Task<FeedItemUserState> ApplyAsync(
        SetFeedItemStateCommand request,
        UserId userId,
        FeedItemId feedItemId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        FeedItemUserState? state = await stateRepository.GetAsync(userId, feedItemId, cancellationToken);
        bool isNew = state is null;
        state ??= FeedItemUserState.Create(userId, feedItemId, now);

        if (request.IsRead is { } isRead)
        {
            state.SetRead(isRead, now);
        }

        if (request.IsFavorite is { } isFavorite)
        {
            state.SetFavorite(isFavorite, now);
        }

        if (request.IsArchived is { } isArchived)
        {
            state.SetArchived(isArchived, now);
        }

        if (isNew)
        {
            await stateRepository.AddAsync(state, cancellationToken);
        }
        else
        {
            stateRepository.Update(state);
        }

        return state;
    }
}
