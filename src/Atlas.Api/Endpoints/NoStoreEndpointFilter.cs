namespace Atlas.Api.Endpoints;

/// <summary>
/// <c>Cache-Control: no-store</c> sur les réponses d'un endpoint ou d'un groupe (doc 04 §12.5) : fiches, résultats,
/// documents et exports issus du RNE ne doivent être conservés par aucun cache (navigateur, proxy), le statut de
/// diffusion d'une entreprise pouvant changer.
/// </summary>
internal static class NoStoreEndpointFilter
{
    public static TBuilder WithNoStore<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
}
