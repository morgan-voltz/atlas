using Atlas.Domain.Users;
using Atlas.Infrastructure.Cache.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Infrastructure.Cache;

public static class DependencyInjection
{
    /// <summary>
    /// Caches applicatifs. Backend mémoire (par instance) : suffisant en instance unique (préprod, ADR-019) ;
    /// un backend partagé (Redis) sera requis pour une prod multi-instance (cf. <c>docs/17</c> §10).
    /// </summary>
    public static IServiceCollection AddCacheInfrastructure(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<IUserStatusCache, InMemoryUserStatusCache>();

        return services;
    }
}
