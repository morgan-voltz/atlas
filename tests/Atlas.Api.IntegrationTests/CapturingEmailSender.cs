using System.Collections.Concurrent;
using Atlas.Domain.Favorites;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Double de test de <see cref="IEmailSender"/> : capture le dernier token de vérification émis,
/// afin que le test e2e puisse appeler /auth/verify-email (le token n'est pas exposé par l'API).
/// </summary>
public sealed class CapturingEmailSender : IEmailSender
{
    public Guid LastUserId { get; private set; }

    public string? LastVerificationToken { get; private set; }

    public string? LastPasswordResetToken { get; private set; }

    public Task SendEmailVerificationAsync(
        EmailAddress recipient,
        UserId userId,
        string verificationToken,
        CancellationToken ct = default)
    {
        LastUserId = userId.Value;
        LastVerificationToken = verificationToken;
        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(
        EmailAddress recipient,
        UserId userId,
        string resetToken,
        CancellationToken ct = default)
    {
        LastUserId = userId.Value;
        LastPasswordResetToken = resetToken;
        return Task.CompletedTask;
    }

    /// <summary>Alertes F-019 envoyées (SIREN, dénomination, changements), pour les tests de non-fuite.</summary>
    public ConcurrentQueue<SentFavoriteChange> FavoriteChanges { get; } = new();

    public Task SendFavoriteChangeAsync(
        EmailAddress recipient,
        string sirenValue,
        string? denomination,
        IReadOnlyList<CompanyFavoriteChange> changes,
        CancellationToken ct = default)
    {
        FavoriteChanges.Enqueue(new SentFavoriteChange(sirenValue, denomination, changes));
        return Task.CompletedTask;
    }

    public Task SendFeedRuleMatchedAsync(
        EmailAddress recipient,
        string ruleName,
        IReadOnlyList<FeedRuleMatch> matches,
        CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Alerte F-019 capturée : SIREN, dénomination transmise et changements.</summary>
public sealed record SentFavoriteChange(
    string Siren,
    string? Denomination,
    IReadOnlyList<CompanyFavoriteChange> Changes);
