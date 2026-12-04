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
        // RunningBudget and ProgressLogInterval are read from the section TenantInitialization when the host has a
        // configuration (every service host does); without one (a bare ServiceCollection) the defaults and the code-set
        // options apply. RunInBackground stays code-only (RunTenantInitializationInBackground()): it is safe only for a
        // host whose hosted services were checked to await the pass, which configuration cannot know. Inserted FIRST:
        // configure callbacks run in registration order, so a value set in code wins over the section whether it was
        // registered before or after the first AddInitializationService call.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<TenantInitializationOptions>>(sp =>
            new ConfigureNamedOptions<TenantInitializationOptions>(Microsoft.Extensions.Options.Options.DefaultName,
                options => BindFromConfiguration(sp.GetService<IConfiguration>(), options))));
        services.AddHealthChecks().AddCheck<TenantInitializationHealthCheck>(TenantInitializationHealthCheck.Name,
            tags: ["ready"]);
        return services;
    }

    private static void BindFromConfiguration(IConfiguration? configuration, TenantInitializationOptions options)
    {
        var section = configuration?.GetSection(TenantInitializationOptions.SectionName);
        if (section is null)
        {
            return;
        }

        if (section[nameof(TenantInitializationOptions.RunningBudget)] is not null)
        {
            options.RunningBudget = section.GetValue<TimeSpan>(nameof(TenantInitializationOptions.RunningBudget));
        }

        if (section[nameof(TenantInitializationOptions.ProgressLogInterval)] is not null)
        {
            options.ProgressLogInterval =
                section.GetValue<TimeSpan>(nameof(TenantInitializationOptions.ProgressLogInterval));
        }
    }
}
