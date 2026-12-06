using Atlas.Domain.Favorites;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atlas.Infrastructure.Messaging.Email;

/// <summary>
/// Adapter d'email de DÉVELOPPEMENT : écrit le lien de vérification dans les logs au lieu d'envoyer un email.
/// À remplacer par l'adapter Brevo (provider France RGPD-compliant) avant toute mise en production.
/// </summary>
internal sealed class LoggingEmailSender(
    ILogger<LoggingEmailSender> logger,
    IOptions<EmailOptions> options) : IEmailSender
{
    public Task SendEmailVerificationAsync(
        EmailAddress recipient,
        UserId userId,
        string verificationToken,
        CancellationToken ct = default)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            string link = $"{options.Value.VerificationBaseUrl}" +
                $"?userId={userId.Value}&token={Uri.EscapeDataString(verificationToken)}";

            logger.LogInformation(
                "[DEV] Email de vérification pour {Recipient}. Lien de vérification : {VerificationLink}",
                recipient.Value,
                link);
        }

        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(
        EmailAddress recipient,
        UserId userId,
        string resetToken,
        CancellationToken ct = default)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            string link = $"{options.Value.PasswordResetBaseUrl}" +
                $"?userId={userId.Value}&token={Uri.EscapeDataString(resetToken)}";

            logger.LogInformation(
                "[DEV] Réinitialisation de mot de passe pour {Recipient}. Lien : {ResetLink}",
                recipient.Value,
                link);
        }

        return Task.CompletedTask;
    }

    public Task SendFavoriteChangeAsync(
        EmailAddress recipient,
        string sirenValue,
        string? denomination,
        IReadOnlyList<CompanyFavoriteChange> changes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(changes);

        // Repli actif en production si Brevo n'est pas configuré : jamais la dénomination ni les valeurs (une entité
        // en diffusion restreinte ne doit apparaître dans aucun journal, doc 04 §5.7) — SIREN et noms de champs.
        if (logger.IsEnabled(LogLevel.Information))
        {
            string summary = string.Join("; ", changes.Select(c => c.Field));
            logger.LogInformation(
                "[DEV] Alerte favori pour {Recipient} : SIREN {Siren} — {ChangeCount} changement(s) : {Changes}",
                recipient.Value,
                sirenValue,
                changes.Count,
                summary);
        }

        return Task.CompletedTask;
    }

    public Task SendFeedRuleMatchedAsync(
        EmailAddress recipient,
        string ruleName,
        IReadOnlyList<FeedRuleMatch> matches,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(matches);

        // Pas de titre d'article (il peut nommer une personne) : nombre de correspondances seulement.
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "[DEV] Règle de veille {RuleName} pour {Recipient} — {MatchCount} match(s).",
                ruleName,
                recipient.Value,
                matches.Count);
        }

        return Task.CompletedTask;
    }
}
