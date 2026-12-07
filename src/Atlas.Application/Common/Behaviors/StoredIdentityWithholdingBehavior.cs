using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites.FavoriteRefresh;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Common.Behaviors;

/// <summary>
/// Applique aux données conservées les <b>SIREN observés restreints</b> (doc 04 §12.5.4) : à la fin de la requête
/// MediatR la plus externe d'une portée (requête HTTP, job), chaque SIREN dont le lecteur unique a produit une fiche
/// restreinte est retenu pour tous ses suiveurs (<see cref="StoredIdentityWithholder"/>). Une entreprise passée de
/// « O » à « P » cesse ainsi d'être nommée dans les favoris, l'export, les mentions de veille et la timeline dès
/// qu'une fiche la lit — fiche, rapport, pièces, ajout de favori, job nocturne, téléchargement en masse — quel que soit
/// l'utilisateur dont l'évaluation dit « restreint ».
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Défense en profondeur : un échec de cette retenue ne fait jamais échouer la requête qui l'a déclenchée
/// (écritures abandonnées, journal Warning sans SIREN) ; le job nocturne la refait.</item>
/// <item>Rien n'est appliqué si le handler lève une exception, ni à la fin d'une requête imbriquée (ses écritures ne
/// sont pas forcément enregistrées) : la requête externe s'en charge.</item>
/// <item>Les services de retenue ne sont résolus qu'en présence d'observations : aucun coût pour les autres
/// requêtes.</item>
/// </list>
/// </remarks>
internal sealed class StoredIdentityWithholdingBehavior<TRequest, TResponse>(
    RestrictedSirenObservations observations,
    IServiceProvider services,
    ILogger<StoredIdentityWithholdingBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        observations.Enter();
        TResponse response;
        bool outermost;
        try
        {
            response = await next(cancellationToken);
        }
        finally
        {
            outermost = observations.Exit();
        }

        if (outermost)
        {
            await WithholdObservedAsync(cancellationToken);
        }

        return response;
    }

    private async Task WithholdObservedAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Siren> observed = observations.Drain();
        if (observed.Count == 0)
        {
            return;
        }

        try
        {
            StoredIdentityWithholding withheld = await services
                .GetRequiredService<StoredIdentityWithholder>()
                .WithholdAsync(observed, cancellationToken);

            if (withheld.Changed && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Diffusion : {Observed} SIREN observé(s) restreint(s) — {Favorites} favori(s) retenu(s), "
                    + "{Events} événement(s) neutralisé(s), {Mentions} mention(s) supprimée(s), "
                    + "{Skipped} suiveur(s) ignoré(s).",
                    observed.Count,
                    withheld.FavoritesWithheld,
                    withheld.EventsNeutralized,
                    withheld.MentionsRemoved,
                    withheld.UsersSkipped);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Sans cet abandon, la prochaine écriture de la portée retenterait ces modifications.
            services.GetRequiredService<IUnitOfWork>().DiscardPendingChanges();

            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Diffusion : retenue des données conservées de {Observed} SIREN observé(s) restreint(s) reportée "
                    + "au prochain rafraîchissement ({ExceptionType}).",
                    observed.Count,
                    exception.GetType().Name);
            }
        }
    }
}
