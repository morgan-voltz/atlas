using System.Reflection;
using Atlas.Application.Common.Behaviors;
using Atlas.Application.Common.Services;
using Atlas.Application.Users;
using Atlas.Application.Users.TwoFactor;
using Atlas.Application.Veille;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        Assembly assembly = typeof(DependencyInjection).Assembly;

        // Politique de diffusion RNE (doc 04 §12.5). Réglages par défaut (mode minimal) : l'hôte enregistre ensuite
        // ceux de sa configuration, validés au démarrage (le dernier enregistrement l'emporte).
        services.AddSingleton(Companies.Diffusion.DiffusionSettings.Default);
        services.AddSingleton<Companies.Diffusion.DiffusionPolicy>();
        services.AddScoped<Companies.Diffusion.DiffusableCompanyReader>();
        services.AddScoped<Favorites.FavoriteRefresh.FavoriteDiffusionReconciler>();

        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssembly(assembly);
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });

        services.AddValidatorsFromAssembly(assembly, includeInternalTypes: true);
        services.AddScoped<AuthTokenFactory>();
        services.AddScoped<TotpCodeVerifier>();
        services.AddScoped<VeillePackEnroller>();
        services.AddScoped<PerUserSaver>();

        return services;
    }
}
