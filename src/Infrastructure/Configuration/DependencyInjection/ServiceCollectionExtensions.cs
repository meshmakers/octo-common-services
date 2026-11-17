using Meshmakers.Octo.Services.Infrastructure.Middleware;
using Microsoft.AspNetCore.Hosting;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration;
using Meshmakers.Octo.Common.DistributionEventHub.Repository;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Sdk.ServiceClient.Authorization;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Configuration.DependencyInjection;
using Meshmakers.Octo.Services.Infrastructure.Consumers;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Infrastructure.Routing;
using Meshmakers.Octo.Services.Infrastructure.Cors;
using Meshmakers.Octo.Services.Infrastructure.DistributionEventHub;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Infrastructure.TenantGeneration;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extensions for dependency injection's service collection
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     AB#8228: the outermost middleware and the MVC exception filter that evict a tenant's stale pooled MongoDB
    ///     clients on an authentication failure (the exception handler does it too, see <c>OctoExceptionHandler</c>).
    /// </summary>
    internal static IServiceCollection AddTenantPoolEviction(this IServiceCollection services)
    {
        services.AddTransient<IStartupFilter, TenantPoolEvictionStartupFilter>();
        services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => {
            o.Filters.Add<TenantPoolEvictionExceptionFilter>();
            o.Filters.Add<TenantPoolEvictionResultFilter>();
        });
        return services;
    }

    /// <summary>
    ///     Adds infrastructure components to all octo services
    /// </summary>
    /// <param name="services"></param>
    public static IOctoInfrastructureBuilder AddOctoServiceInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<ITenantNotifications, DistributedTenantNotifications>();
        services.TryAddSingleton<IDistributedCacheService, DistributedCacheService>();
        services.AddSingleton<IRepositoryClient, OctoRepositoryClient>();
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<IOctoHttpContextAccessor, OctoHttpContextAccessor>();
        services.AddScoped<IMultiTenancyResolverService, MultiTenancyResolverService>();
        services.AddScoped<IKnownOriginsProvider, KnownOriginsProvider>();
        services.AddScoped<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<ITenantCapabilityStateReader, TenantCapabilityStateReader>();
        // Singleton because it owns the parent/child cache that keeps the parent-tenant
        // administration rule (AB#5060) off the database on every request.
        services.TryAddSingleton<ITenantHierarchyReader, TenantHierarchyReader>();
        // AB#8999: the tenant generation (tenant_gen) check of TenantAuthorizationMiddleware, with its cache.
        services.AddOctoTenantGenerationCheck();
        // The decision counter of TenantAuthorizationMiddleware (octo.tenant_auth.decisions).
        services.AddTenantAuthorizationMetrics();
        services.AddOptions<OctoCorsOptions>();
        services.AddSingletonMultipleInterfaces<CorsPolicyProvider, ICorsPolicyProvider>();
        services.AddExceptionHandler<OctoExceptionHandler>();
        // AB#8228: evict a tenant's stale pooled MongoDB clients on an authentication failure (outermost middleware).
        services.AddTenantPoolEviction();
        return new OctoInfrastructureBuilder(services);
    }

    /// <summary>
    ///     Adds infrastructure components to all octo services
    /// </summary>
    /// <param name="services"></param>
    /// <param name="uniqueBrokerServiceAddress">A unique address for the distribution event hub</param>
    /// <param name="configureDistributionEventHub">Optional configuration of the distribution event hub</param>
    public static IOctoInfrastructureBuilder AddOctoServiceInfrastructure(this IServiceCollection services, string uniqueBrokerServiceAddress,
        Action<IDistributionEventHubConfiguration>? configureDistributionEventHub = null)
    {
        var builder = AddOctoServiceInfrastructure(services);

        // Adding dependent octo modules
        services.AddDistributionEventHub(c =>
        {
            c.UniqueServiceAddress = uniqueBrokerServiceAddress;

            // Defer bus startup until after tenant initialization is complete.
            // The bus is started by EventHubStartupService (Order = 20) after
            // DefaultConfigurationInitializationService (Order = 10) completes.
            // This prevents MongoDB lock contention caused by message consumers
            // processing tenant events while the initial tenant setup is still running.
            c.AutomaticallyStartBusDuringStartup = false;

            configureDistributionEventHub?.Invoke(c);

            c.AddBroadcastEventConsumer<CorsClientsUpdateConsumer, CorsClientsUpdate>();
            c.AddBroadcastEventConsumer<PreUpdatePreDeleteTenantConsumer, PreUpdateTenant>();
            c.AddBroadcastEventConsumer<PreUpdatePreDeleteTenantConsumer, PreDeleteTenant>();
            c.AddBroadcastEventConsumer<PosCreatePosUpdateTenantConsumer, PosCreateTenant>();
            c.AddBroadcastEventConsumer<PosCreatePosUpdateTenantConsumer, PosUpdateTenant>();
        });

        // Initialization order:
        // 1. DefaultConfigurationInitializationService (Order=10): Setup tenants (CK model import, identity data, migrations)
        //    - Sets DeferTenantStart=true so StartTenantAsync is NOT called during setup
        // 2. EventHubStartupService (Order=20): Start the distribution event hub
        // 3. TenantStartupInitializationService (Order=30): Call StartTenantAsync for all deferred tenants
        //    - Now safe because the bus is available for sending commands
        services.AddInitializationService<DefaultConfigurationInitializationService>();
        services.AddInitializationService<EventHubStartupService>();
        services.AddInitializationService<TenantStartupInitializationService>();

        // Background retry for tenants that failed during setup or deferred startup. Not a hosted service:
        // HostedInitializer starts it BEFORE the startup pass so retries are not held back by the slowest tenant
        // (AB#7271).
        services.AddTenantSetupRetry();
        services.AddSingleton<FailedTenantRetryLoop>();

        return builder;
    }

    /// <summary>
    ///     Tenant setup retry (AB#7249): options from the section <c>TenantSetupRetry</c>, the process-wide in-memory
    ///     queue (<see cref="TenantSetupRetryTracker.Default" />), the deferred-start registry, metrics (meter
    ///     <c>Meshmakers.Octo.TenantSetup</c>) and a health check that turns Degraded when a tenant stays
    ///     "not enabled" for longer than <see cref="TenantSetupRetryOptions.DegradedAfter" />. Deliberately NOT tagged
    ///     "ready": a service that serves its healthy tenants must stay in the load balancer.
    /// </summary>
    internal static IServiceCollection AddTenantSetupRetry(this IServiceCollection services)
    {
        services.AddOptions<TenantSetupRetryOptions>().BindConfiguration(TenantSetupRetryOptions.SectionName);
        services.AddSingleton(sp =>
        {
            var tracker = TenantSetupRetryTracker.Default;
            tracker.Configure(sp.GetRequiredService<IOptions<TenantSetupRetryOptions>>().Value);
            return tracker;
        });
        // Stalled-tenant reconciler minimum age (AB#8117): bound once, published process-wide for the scoped creators.
        services.AddOptions<TenantReconcilerOptions>().BindConfiguration(TenantReconcilerOptions.SectionName);
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TenantReconcilerOptions>>().Value;
            TenantReconcilerOptions.Current = options;
            return options;
        });
        services.AddSingleton<FailedTenantRegistry>();
        services.AddSingleton<TenantSetupMetrics>();
        services.AddHealthChecks().AddCheck<TenantSetupHealthCheck>("TenantSetup");
        return services;
    }

    /// <summary>
    ///     Binds <see cref="TenantAuthorizationOptions" /> from configuration section
    ///     <see cref="TenantAuthorizationOptions.SectionName" /> (AB#5032), so an operator can narrow
    ///     the client-credentials exemption of <c>UseOctoTenantAuthorization()</c> per environment.
    /// </summary>
    /// <remarks>
    ///     Optional. Without this call the middleware runs on the defaults, which reproduce the request
    ///     behaviour of every release before AB#5032 (service tokens pass) and only add the audit log.
    ///     Also registers <see cref="TenantAuthorizationMetrics" /> (counter <c>octo.tenant_auth.decisions</c>).
    /// </remarks>
    public static IServiceCollection AddOctoTenantAuthorization(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<TenantAuthorizationOptions>(
            configuration.GetSection(TenantAuthorizationOptions.SectionName));
        return services.AddTenantAuthorizationMetrics();
    }

    /// <summary>
    ///     Registers the tenant generation check (AB#8999): <see cref="ITenantGenerationCheck" />, the cached
    ///     <see cref="ITenantGenerationReader" /> and <see cref="TenantGenerationMetrics" />, all singletons, added only
    ///     when not registered yet. Called by <c>AddOctoServiceInfrastructure()</c> and by the CK method registrations;
    ///     identity calls it for its grants (AB#9017). The mode comes from
    ///     <c>TenantAuthorization:TenantGenerationEnforcement</c> (bind with <c>AddOctoTenantAuthorization</c>).
    /// </summary>
    public static IServiceCollection AddOctoTenantGenerationCheck(this IServiceCollection services)
    {
        services.AddOptions<TenantAuthorizationOptions>();
        services.AddTenantAuthorizationSystemTenant();
        services.TryAddSingleton<TenantGenerationMetrics>();
        services.TryAddSingleton<ITenantGenerationReader, TenantGenerationReader>();
        services.TryAddSingleton<ITenantGenerationCheck, TenantGenerationCheck>();
        return services;
    }

    /// <summary>
    ///     Configures <see cref="TenantAuthorizationOptions" /> in code (AB#5032) and registers
    ///     <see cref="TenantAuthorizationMetrics" /> (counter <c>octo.tenant_auth.decisions</c>).
    /// </summary>
    public static IServiceCollection AddOctoTenantAuthorization(this IServiceCollection services,
        Action<TenantAuthorizationOptions> configure)
    {
        services.Configure(configure);
        return services.AddTenantAuthorizationMetrics();
    }

    /// <summary>
    ///     Registers <see cref="TenantIdRouteConstraint" /> under the key <c>tenantId</c>, so route
    ///     templates can be written as <c>{tenantId:tenantId}</c> (AB#5060).
    /// </summary>
    /// <remarks>
    ///     🔴 <b>Every host that serves a tenant-addressed route must call this.</b> Without the
    ///     registration the constraint key is unknown and ASP.NET throws at startup — loudly, which is
    ///     the intended failure. The silent one to avoid is the opposite: dropping the constraint from
    ///     a template to make the error go away, which leaves the route matching segments that can
    ///     never name a tenant.
    ///     <para>
    ///         Until AB#5060 each host carried its own <c>internal</c> copy of the constraint and its
    ///         own <c>ConstraintMap.Add</c> line, and the copies had drifted apart. This is the single
    ///         registration they were all approximating.
    ///     </para>
    /// </remarks>
    public static IServiceCollection AddOctoTenantIdRouteConstraint(this IServiceCollection services)
    {
        services.Configure<RouteOptions>(options =>
            options.ConstraintMap[InfrastructureCommon.TenantIdRoute] = typeof(TenantIdRouteConstraint));
        return services;
    }

    /// <summary>
    ///     Adds user info middleware components
    /// </summary>
    /// <param name="builder"></param>
    public static void AddAuthorizationUserInfo(this IOctoInfrastructureBuilder builder)
    {
        builder.Services.AddSingleton<IUserInfoCache, UserInfoCache>();
        builder.Services.AddSingleton<IAuthorizationClient, AuthorizationClient>();
    }

    /// <summary>The decision counter of <c>TenantAuthorizationMiddleware</c>, a singleton, added once.</summary>
    private static IServiceCollection AddTenantAuthorizationMetrics(this IServiceCollection services)
    {
        services.TryAddSingleton<TenantAuthorizationMetrics>();
        return services.AddTenantAuthorizationSystemTenant();
    }

    /// <summary>
    ///     Binds the issuer of <see cref="TenantAuthorizationOptions.CrossTenantServiceClientIds" /> entries without an
    ///     issuer tenant to the system tenant (<see cref="TenantAuthorizationSystemTenantConfigurator" />). Idempotent.
    /// </summary>
    public static IServiceCollection AddTenantAuthorizationSystemTenant(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor
            .Singleton<IPostConfigureOptions<TenantAuthorizationOptions>, TenantAuthorizationSystemTenantConfigurator>());
        return services;
    }
}
