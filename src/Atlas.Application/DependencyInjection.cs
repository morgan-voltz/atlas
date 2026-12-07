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

        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssembly(assembly);
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });

        services.AddValidatorsFromAssembly(assembly, includeInternalTypes: true);
        services.AddScoped<AuthTokenFactory>();
        services.AddScoped<TotpCodeVerifier>();
        services.AddScoped<RecoveryCodeVerifier>();
        services.AddScoped<VeillePackEnroller>();
        services.AddScoped<PerUserSaver>();

        return services;
    }
}
