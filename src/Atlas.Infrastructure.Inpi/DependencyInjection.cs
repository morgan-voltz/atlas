using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Domain.IntellectualProperty;
using Atlas.Infrastructure.Inpi.Authentication;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Infrastructure.Inpi.Pi;
using Atlas.Infrastructure.Inpi.Rne;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace Atlas.Infrastructure.Inpi;

public static class DependencyInjection
{
    public static IServiceCollection AddInpiInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Délais et plafonds de lecture des corps (docs/17 §17) : une valeur nulle ou négative couperait toutes les
        // lectures INPI — refusée au démarrage plutôt qu'en 502 à chaque appel. La durée de transfert d'une pièce est
        // aussi plafonnée (24 h) : une valeur démesurée rendrait la borne illusoire, voire invalide pour le minuteur du
        // transfert (CancelAfter : 49 jours au plus) — une exception à chaque téléchargement.
        services.AddOptions<InpiOptions>()
            .Bind(configuration.GetSection(InpiOptions.SectionName))
            .Validate(
                options => options.HasValidReadLimits,
                "Inpi : TimeoutSeconds, MaxJsonBodyBytes, MaxImageBytes, MaxDocumentBytes, DocumentTimeoutSeconds et "
                + "MaxDocumentTransferSeconds doivent être strictement positifs, MaxDocumentTransferSeconds au plus "
                + "86400 (24 h).")
            .ValidateOnStart();
        services.AddMemoryCache();
        // Jetons RNE par compte, partagés entre le test de connexion (F-003) et le client RNE.
        services.AddSingleton<InpiTokenCache>();

        // Résilience (audit Lot 2, ADR-007) : retry exponentiel + circuit breaker + timeout par tentative
        // sur tous les appels INPI, pour absorber les hoquets transitoires et éviter le fail-storm si l'INPI
        // est indisponible. Le retry standard ne cible que les erreurs transitoires (5xx/408/429/timeout).
        services.AddHttpClient<IInpiAuthenticationProvider, InpiAuthenticationProvider>(ConfigureRneClient)
            .AddStandardResilienceHandler().Configure(ConfigureResilience);
        services.AddHttpClient<ICompanyDataProvider, RneCompanyProvider>(ConfigureRneClient)
            .AddStandardResilienceHandler().Configure(ConfigureResilience);

        services
            .AddHttpClient<IIntellectualPropertyProvider, InpiPiTrademarkProvider>(ConfigurePiClient)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                // Multi-tenant : on gère les cookies (access_token / XSRF) manuellement, pas de container partagé.
                UseCookies = false,
                AllowAutoRedirect = false,
            })
            .AddStandardResilienceHandler().Configure(ConfigureResilience);

        return services;
    }

    private static void ConfigureRneClient(IServiceProvider provider, HttpClient client)
    {
        InpiOptions options = provider.GetRequiredService<IOptions<InpiOptions>>().Value;
        client.BaseAddress = new Uri(options.RneBaseUrl);
        // Le timeout est géré par le pipeline de résilience (par tentative + total) jusqu'aux en-têtes, puis par la
        // lecture bornée des corps (InpiBodyStream, docs/17 §17) : les adapters n'attendent que les en-têtes.
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    private static void ConfigurePiClient(IServiceProvider provider, HttpClient client)
    {
        InpiOptions options = provider.GetRequiredService<IOptions<InpiOptions>>().Value;
        client.BaseAddress = new Uri(options.PiBaseUrl);
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    private static void ConfigureResilience(HttpStandardResilienceOptions options, IServiceProvider provider)
    {
        int seconds = provider.GetRequiredService<IOptions<InpiOptions>>().Value.TimeoutSeconds;
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(seconds);
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(seconds * 4);
        // Contrainte du handler standard : SamplingDuration >= 2 × AttemptTimeout.
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(seconds * 2);
    }
}
