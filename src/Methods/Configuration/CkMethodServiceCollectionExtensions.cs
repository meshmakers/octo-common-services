using Meshmakers.Octo.Common.DistributionEventHub.Configuration;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of CK method handlers (remote bus transport).</summary>
public static class CkMethodServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the handlers of this service: the host consumes the method queues, announces the handlers after the
    ///     endpoints are ready, heartbeats and withdraws on graceful shutdown. Requires the distribution event hub
    ///     (<c>AddDistributionEventHub</c> with <see cref="AddCkMethodHandlerDiscovery" />) and the CK cache.
    ///     May be called more than once with the same service name; method ids are unique per service.
    ///     The service itself calls the methods it hosts in-process (AB#8411): <see cref="ICkMethodDispatcher" /> in this
    ///     process runs them through the local transport (transport <c>in-process</c>), nothing goes to the broker. A method
    ///     registered with <see cref="ICkMethodHandlerRegistrationBuilder.HandleLocalOnly{THandler}" /> is not announced and
    ///     has no queue; only this process can call it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceName">Name of the service in the registry, e.g. <c>identity-services</c>.</param>
    /// <param name="configure">Registers one handler per method: <c>m.Handle&lt;MyHandler&gt;(MethodId)</c>.</param>
    public static IServiceCollection AddCkMethodHandlers(this IServiceCollection services, string serviceName,
        Action<ICkMethodHandlerRegistrationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var registrations = GetOrAddRegistrations(services);
        registrations.SetServiceName(serviceName);
        configure(new RegistrationBuilder(services, registrations,
            CkInProcessMethodServiceCollectionExtensions.GetOrAddInProcessRegistrations(services)));

        // AB#7838: an interval of 0 would crash the heartbeat loop and a TTL below two intervals expires live handlers
        services.AddOptions<CkMethodHandlerOptions>().BindConfiguration(CkMethodHandlerOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<CkMethodHandlerOptions>, CkMethodHandlerOptionsValidator>());
        services.AddOptions<CkMethodLimitsOptions>().BindConfiguration(CkMethodLimitsOptions.SectionName);
        services.AddOptions<CkMethodDispatcherOptions>().BindConfiguration(CkMethodDispatcherOptions.SectionName);
        services.AddCkMethodAnnouncements();
        services.TryAddSingleton<ICkMethodValidationCacheLoader, CkMethodValidationCacheLoader>();
        services.TryAddSingleton<ICkMethodDefinitionSource, CkCacheMethodDefinitionSource>();
        services.TryAddSingleton<CkMethodRegistrationValidator>();
        services.TryAddSingleton<CkMethodHandlerInstance>();
        // the host enforces the declared authorization with the evaluator the gateway uses (AB#7664)
        services.AddOptions<CkMethodAuthorizationOptions>().BindConfiguration(CkMethodAuthorizationOptions.SectionName);
        services.TryAddSingleton<ICkMethodAuthorizationEvaluator, CkMethodAuthorizationEvaluator>();
        services.TryAddSingleton<CkMethodHandlerInvoker>();
        services.TryAddSingleton<ICkMethodHandlerInvoker>(sp => sp.GetRequiredService<CkMethodHandlerInvoker>());
        services.TryAddSingleton<CkMethodBusConsumer>();
        // AB#8411: the service calls the methods it hosts in-process (no bus hop), and runs the local-only ones
        services.AddCkLocalMethodTransport();
        if (services.All(d => d.ImplementationType != typeof(CkMethodHandlerStartupService)))
        {
            services.AddInitializationService<CkMethodHandlerValidationService>();
            services.AddInitializationService<CkMethodHandlerStartupService>();
            services.AddHostedService<CkMethodHandlerHeartbeatService>();
        }

        return services;
    }

    /// <summary>
    ///     Registers <see cref="CkMethodAnnouncementPublisher" /> and the health check <c>CkMethodAnnouncements</c>
    ///     (Degraded while announcements fail, no <c>ready</c> tag). <see cref="AddCkMethodHandlers" /> includes it; a host
    ///     that announces methods it only knows at run time calls it itself. May be called more than once.
    /// </summary>
    public static IServiceCollection AddCkMethodAnnouncements(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CkMethodAnnouncementPublisher)))
        {
            return services;
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<CkMethodAnnouncementPublisher>();
        services.AddHealthChecks().AddCheck<CkMethodAnnouncementHealthCheck>(CkMethodAnnouncementHealthCheck.Name,
            HealthStatus.Degraded, ["eventhub"]);
        return services;
    }

    /// <summary>
    ///     Lets this service answer discovery requests of dispatchers with an immediate announcement. Call it in the
    ///     <c>AddDistributionEventHub</c> configuration of every service that hosts method handlers.
    /// </summary>
    public static void AddCkMethodHandlerDiscovery(this IDistributionEventHubConfiguration configuration)
    {
        configuration.AddBroadcastEventConsumer<CkMethodHandlerDiscoveryConsumer, CkMethodHandlerDiscoveryRequested>();
    }

    private static CkMethodHandlerRegistrations GetOrAddRegistrations(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(CkMethodHandlerRegistrations))
            ?.ImplementationInstance as CkMethodHandlerRegistrations;
        if (existing != null)
        {
            return existing;
        }

        var registrations = new CkMethodHandlerRegistrations();
        services.AddSingleton(registrations);
        return registrations;
    }

    private sealed class RegistrationBuilder(
        IServiceCollection services,
        CkMethodHandlerRegistrations registrations,
        CkInProcessMethodRegistrations localOnly) : ICkMethodHandlerRegistrationBuilder
    {
        public ICkMethodHandlerRegistrationBuilder Handle<THandler>(string qualifiedMethodId)
            where THandler : class, ICkMethodHandler
        {
            registrations.Add(qualifiedMethodId, typeof(THandler));
            services.TryAddScoped<THandler>();
            return this;
        }

        // not announced, no queue: the in-process registrations; the startup validation refuses a method in both places
        public ICkMethodHandlerRegistrationBuilder HandleLocalOnly<THandler>(string qualifiedMethodId)
            where THandler : class, ICkMethodHandler
        {
            localOnly.Add(qualifiedMethodId, typeof(THandler));
            services.TryAddScoped<THandler>();
            return this;
        }
    }
}
