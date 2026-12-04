using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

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
    ///     The state of the startup initialization pass, its options and the readiness check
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
        // Bound from the section TenantInitialization when the host has a configuration (every service host does);
        // without one (a bare ServiceCollection) the defaults and the code-set options apply. Inserted FIRST: configure
        // callbacks run in registration order, so a value set in code (Configure<TenantInitializationOptions>,
        // RunTenantInitializationInBackground()) wins over the section whether it was registered before or after the
        // first AddInitializationService call.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<TenantInitializationOptions>>(sp =>
            new ConfigureNamedOptions<TenantInitializationOptions>(Microsoft.Extensions.Options.Options.DefaultName, options =>
                sp.GetService<IConfiguration>()?.GetSection(TenantInitializationOptions.SectionName).Bind(options))));
        services.AddHealthChecks().AddCheck<TenantInitializationHealthCheck>(TenantInitializationHealthCheck.Name,
            tags: ["ready"]);
        return services;
    }
}
