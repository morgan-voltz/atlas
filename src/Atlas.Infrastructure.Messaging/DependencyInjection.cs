using System.Net;
using Atlas.Domain.Notifications;
using Atlas.Infrastructure.Messaging.Email;
using Atlas.Infrastructure.Messaging.Email.Brevo;
using Atlas.Infrastructure.Messaging.Push;
using Atlas.Infrastructure.Messaging.Push.Apns;
using Atlas.Infrastructure.Messaging.Push.Fcm;
using Atlas.Infrastructure.Messaging.Push.Wns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Atlas.Infrastructure.Messaging;

public static class DependencyInjection
{
    // Libellés des plateformes push dans les journaux et les erreurs des clients HTTP.
    private const string FcmPlatform = "FCM";
    private const string ApnsPlatform = "APNs";
    private const string WnsPlatform = "WNS";

    public static IServiceCollection AddMessagingInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        services.Configure<BrevoOptions>(configuration.GetSection(BrevoOptions.SectionName));

        // Switch DI : si une ApiKey Brevo est configurée, on câble l'adapter HTTP Brevo
        // (provider France RGPD-compliant). Sans clé, fallback LoggingEmailSender (mode dev).
        BrevoOptions brevo = configuration.GetSection(BrevoOptions.SectionName).Get<BrevoOptions>() ?? new BrevoOptions();
        bool brevoEnabled = !string.IsNullOrWhiteSpace(brevo.ApiKey);

        if (brevoEnabled)
        {
            services.AddHttpClient<IEmailSender, BrevoEmailSender>((provider, client) =>
            {
                BrevoOptions runtime = provider.GetRequiredService<IOptions<BrevoOptions>>().Value;
                client.BaseAddress = new Uri(runtime.BaseUrl);
                client.Timeout = TimeSpan.FromSeconds(runtime.TimeoutSeconds);
                client.DefaultRequestHeaders.Add("api-key", runtime.ApiKey);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            });
        }
        else
        {
            services.AddSingleton<IEmailSender, LoggingEmailSender>();
        }

        // ── Push (F-020) ──────────────────────────────────────────────────────────────
        // Chaque plateforme configurée enregistre son IPlatformPushDispatcher ;
        // CompositeNotificationDispatcher les appelle l'un après l'autre. En l'absence de
        // plateforme configurée : fallback LoggingNotificationDispatcher (dev).
        // Sécurité (docs/17 §14) : un client HTTP nommé par usage (PushHttpClients), durci (aucune
        // redirection, journalisation HTTP sans URL) ; les clients d'envoi n'émettent que vers les
        // destinations de leur plateforme (PushEndpoints), où partent leurs identifiants.

        services.Configure<FcmOptions>(configuration.GetSection(FcmOptions.SectionName));
        services.Configure<ApnsOptions>(configuration.GetSection(ApnsOptions.SectionName));
        services.Configure<WnsOptions>(configuration.GetSection(WnsOptions.SectionName));

        FcmOptions fcm = configuration.GetSection(FcmOptions.SectionName).Get<FcmOptions>() ?? new FcmOptions();
        ApnsOptions apns = configuration.GetSection(ApnsOptions.SectionName).Get<ApnsOptions>() ?? new ApnsOptions();
        WnsOptions wns = configuration.GetSection(WnsOptions.SectionName).Get<WnsOptions>() ?? new WnsOptions();

        bool fcmEnabled = !string.IsNullOrWhiteSpace(fcm.ProjectId)
            && !string.IsNullOrWhiteSpace(fcm.ServiceAccountJson);
        bool apnsEnabled = !string.IsNullOrWhiteSpace(apns.TeamId)
            && !string.IsNullOrWhiteSpace(apns.KeyId)
            && !string.IsNullOrWhiteSpace(apns.PrivateKeyPem)
            && !string.IsNullOrWhiteSpace(apns.BundleId);
        bool wnsEnabled = !string.IsNullOrWhiteSpace(wns.PackageSid)
            && !string.IsNullOrWhiteSpace(wns.ClientSecret);

        if (fcmEnabled)
        {
            services
                .AddHttpClient<IFcmAccessTokenProvider, FcmAccessTokenProvider>(
                    PushHttpClients.FcmToken,
                    (_, client) => client.Timeout = TimeSpan.FromSeconds(fcm.TimeoutSeconds))
                .HardenForPush(FcmPlatform);

            services
                .AddHttpClient<IPlatformPushDispatcher, FcmNotificationDispatcher>(
                    PushHttpClients.Fcm,
                    (provider, client) =>
                    {
                        FcmOptions runtime = provider.GetRequiredService<IOptions<FcmOptions>>().Value;
                        client.BaseAddress = PushEndpoints.FcmBaseAddress;
                        client.Timeout = TimeSpan.FromSeconds(runtime.TimeoutSeconds);
                    })
                .HardenForPush(FcmPlatform)
                .RestrictToPushEndpoints(FcmPlatform, PushEndpoints.IsFcm);
        }

        if (apnsEnabled)
        {
            services.AddSingleton<IApnsAccessTokenProvider, ApnsAccessTokenProvider>();

            services
                .AddHttpClient<IPlatformPushDispatcher, ApnsNotificationDispatcher>(
                    PushHttpClients.Apns,
                    (provider, client) =>
                    {
                        ApnsOptions runtime = provider.GetRequiredService<IOptions<ApnsOptions>>().Value;
                        client.BaseAddress = runtime.UseSandbox
                            ? PushEndpoints.ApnsSandboxBaseAddress
                            : PushEndpoints.ApnsBaseAddress;
                        client.Timeout = TimeSpan.FromSeconds(runtime.TimeoutSeconds);
                        client.DefaultRequestVersion = HttpVersion.Version20;
                        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                    })
                .HardenForPush(ApnsPlatform)
                .RestrictToPushEndpoints(ApnsPlatform, PushEndpoints.IsApns);
        }

        if (wnsEnabled)
        {
            services
                .AddHttpClient<IWnsAccessTokenProvider, WnsAccessTokenProvider>(
                    PushHttpClients.WnsToken,
                    (_, client) => client.Timeout = TimeSpan.FromSeconds(wns.TimeoutSeconds))
                .HardenForPush(WnsPlatform);

            // L'URL du push WNS est le ChannelUri de chaque device — pas de BaseAddress partagée ; seul le domaine
            // notify.windows.com est joignable (le jeton d'accès WNS du serveur part dans l'en-tête Authorization).
            services
                .AddHttpClient<IPlatformPushDispatcher, WnsNotificationDispatcher>(
                    PushHttpClients.Wns,
                    (_, client) => client.Timeout = TimeSpan.FromSeconds(wns.TimeoutSeconds))
                .HardenForPush(WnsPlatform)
                .RestrictToPushEndpoints(WnsPlatform, PushEndpoints.IsWns);
        }

        if (fcmEnabled || apnsEnabled || wnsEnabled)
        {
            services.AddScoped<INotificationDispatcher, CompositeNotificationDispatcher>();
        }
        else
        {
            services.AddScoped<INotificationDispatcher, LoggingNotificationDispatcher>();
        }

        return services;
    }
}
