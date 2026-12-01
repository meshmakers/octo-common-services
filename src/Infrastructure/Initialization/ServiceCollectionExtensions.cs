using Meshmakers.Octo.Services.Infrastructure.Initialization;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection.Extensions;

public static class ServiceCollectionExtensions
{
    public static void AddInitializationService<TService>(this IServiceCollection services)
        where TService : class, IAsyncInitializationService
    {
        services.AddTransient<IAsyncInitializationService, TService>();
        services.AddHostedService<HostedInitializer>();
        services.AddTenantInitializationState();
    }

    /// <summary>
    ///     AB#10297: the state of the startup initialization pass, its options and the readiness check
    ///     <see cref="TenantInitializationHealthCheck" /> (tag <c>ready</c>). Registered once, however often
    ///     <see cref="AddInitializationService{TService}" /> is called.
    /// </summary>
    internal static IServiceCollection AddTenantInitializationState(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(TenantInitializationState)))
        {
            return services;
        }

        services.AddSingleton<TenantInitializationState>();
        services.AddOptions<TenantInitializationOptions>();
        services.AddHealthChecks().AddCheck<TenantInitializationHealthCheck>(TenantInitializationHealthCheck.Name,
            tags: ["ready"]);
        return services;
    }
}
