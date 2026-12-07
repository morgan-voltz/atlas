using Atlas.Application.Veille.GetMySubscriptions;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Application.Veille.AddUserFeedSource;

internal sealed class AddUserFeedSourceHandler(
    IFeedSourceRepository sourceRepository,
    IVeilleSubscriptionRepository subscriptionRepository,
    IEnumerable<IExternalContentSource> contentSources,
    IFeedSubscriptionPolicy policy,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork)
    : IRequestHandler<AddUserFeedSourceCommand, Result<VeilleSubscriptionDto>>
{
    public async Task<Result<VeilleSubscriptionDto>> Handle(
        AddUserFeedSourceCommand request,
        CancellationToken cancellationToken)
    {
        var userId = new UserId(request.UserId);
        string url = request.Url?.Trim() ?? string.Empty;

        // 1. Modération : la source n'est pas dans la bibliothèque d'URLs interdites.
        if (!policy.IsUrlAllowed(url))
        {
            return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.SourceBlocked);
        }

        // 2. Limite d'abonnements par compte (plafonnée en hébergé, illimitée en self-hosted).
        if (policy.MaxSubscriptionsPerUser is { } max)
        {
            int count = await subscriptionRepository.CountByUserAsync(userId, cancellationToken);
            if (count >= max)
            {
                return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.SubscriptionLimitReached(max));
            }
        }

        DateTimeOffset now = clock.UtcNow;

        // 3. Construire la source candidate (valide et canonicalise l'URL).
        string name = string.IsNullOrWhiteSpace(request.Name) ? DeriveName(url) : request.Name!.Trim();
        Result<FeedSource> created = FeedSource.Create(name, url, FeedSourceType.Rss, policy.UserFeedPollingInterval, now);
        if (created.IsFailure)
        {
            return Result<VeilleSubscriptionDto>.Fail(created.Error!);
        }

        FeedSource candidate = created.Value!;

        // 4. Dédup par URL canonique : les sources sont partagées entre utilisateurs.
        FeedSource? source = await sourceRepository.GetByUrlAsync(candidate.Url, cancellationToken);
        if (source is not null)
        {
            return await SubscribeAsync(userId, source, now, cancellationToken);
        }

        // Test de fetch/parsing avant de persister une source jamais vue (F-043 : validation).
        IExternalContentSource? provider = contentSources.FirstOrDefault(c => c.CanHandle(candidate.Type));
        if (provider is null)
        {
            return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.FeedUnreachable);
        }

        Result<IReadOnlyList<FeedItemDraft>> fetch = await provider.FetchAsync(candidate, null, cancellationToken);
        if (fetch.IsFailure)
        {
            return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.FeedUnreachable);
        }

        await sourceRepository.AddAsync(candidate, cancellationToken);
        var subscription = VeilleSubscription.Create(userId, candidate.Id, now);
        await subscriptionRepository.AddAsync(subscription, cancellationToken);

        // Course : la même URL, nouvelle, ajoutée au même instant par une autre requête (de ce compte ou d'un autre ;
        // fenêtre : le fetch ci-dessus) ; l'index unique garde la source validée la première. On s'abonne alors à
        // celle-ci, comme si elle avait existé au contrôle de l'étape 4 (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.FeedSourceUrl], cancellationToken) is null)
        {
            return Result<VeilleSubscriptionDto>.Ok(VeilleSubscriptionDto.From(subscription, candidate));
        }

        // Les sources ne sont jamais supprimées : celle qui a gagné la course est visible dès cette relecture.
        source = await sourceRepository.GetByUrlAsync(candidate.Url, cancellationToken)
            ?? throw new InvalidOperationException(
                "Source de veille introuvable juste après une violation de l'index unique sur son URL.");
        return await SubscribeAsync(userId, source, now, cancellationToken);
    }

    /// <summary>Abonne le compte à une source déjà enregistrée (sans nouveau fetch).</summary>
    private async Task<Result<VeilleSubscriptionDto>> SubscribeAsync(
        UserId userId,
        FeedSource source,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await subscriptionRepository.ExistsAsync(userId, source.Id, cancellationToken))
        {
            // Déjà abonné à une source existante.
            return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.AlreadySubscribed);
        }

        var subscription = VeilleSubscription.Create(userId, source.Id, now);
        await subscriptionRepository.AddAsync(subscription, cancellationToken);

        // Course (double clic) : le même abonnement, ajouté au même instant, a passé le même contrôle → même réponse.
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.VeilleSubscriptionUserSource], cancellationToken)
            is not null)
        {
            return Result<VeilleSubscriptionDto>.Fail(VeilleErrors.AlreadySubscribed);
        }

        return Result<VeilleSubscriptionDto>.Ok(VeilleSubscriptionDto.From(subscription, source));
    }

    private static string DeriveName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;
}
