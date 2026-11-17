using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of CK method handlers that run in the same process as their caller (no bus hop).</summary>
public static class CkInProcessMethodServiceCollectionExtensions
{
    /// <summary>
    ///     Registers handlers for methods that this service owns and calls itself. The handler classes are the same typed
    ///     handlers as for <c>AddCkMethodHandlers</c> (one class works under either transport). In-process handlers are not
    ///     announced, have no bus queue and need no event hub. Inject <see cref="ICkInProcessMethodTransport" /> to call them.
    ///     A method is registered in exactly one of the two places; startup fails otherwise. A handler that a service hosts
    ///     on the bus (<c>AddCkMethodHandlers</c>) is called in-process by the same service anyway (AB#8411); register it here
    ///     only when the service does not host it on the bus at all.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Registers one handler per method: <c>m.Handle&lt;MyHandler&gt;(MethodId)</c>.</param>
    public static IServiceCollection AddCkInProcessMethodHandlers(this IServiceCollection services,
        Action<ICkMethodHandlerRegistrationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        configure(new RegistrationBuilder(services, GetOrAddInProcessRegistrations(services)));
        services.AddCkLocalMethodTransport();
        return services;
    }

    /// <summary>
    ///     The registrations of the methods that run only in this process: those of <see cref="AddCkInProcessMethodHandlers" />
    ///     and the local-only ones of <c>AddCkMethodHandlers</c> (<see cref="ICkMethodHandlerRegistrationBuilder.HandleLocalOnly{THandler}" />).
    /// </summary>
    internal static CkInProcessMethodRegistrations GetOrAddInProcessRegistrations(IServiceCollection services)
    {
        var registrations = services.FirstOrDefault(d => d.ServiceType == typeof(CkInProcessMethodRegistrations))
            ?.ImplementationInstance as CkInProcessMethodRegistrations;
        if (registrations == null)
        {
            registrations = new CkInProcessMethodRegistrations();
            services.AddSingleton(registrations);
        }

        return registrations;
    }

    /// <summary>
    ///     Registers the local transport (<see cref="ICkInProcessMethodTransport" />) with the invocation pipeline, the
    ///     caller-tenant filter (<see cref="CkMethodCallerTenantFilter" />, AB#8711), the authorization evaluator and the startup validation of the in-process registrations (AB#8411). The transport serves
    ///     the in-process registrations and, when the service hosts bus handlers (<c>AddCkMethodHandlers</c>), those too, so a
    ///     service calls the methods it hosts without a bus hop. Idempotent.
    /// </summary>
    internal static IServiceCollection AddCkLocalMethodTransport(this IServiceCollection services)
    {
        GetOrAddInProcessRegistrations(services);
        services.AddOptions<CkMethodHandlerOptions>().BindConfiguration(CkMethodHandlerOptions.SectionName);
        // AB#8969: an in-process-only host validates Methods:CacheLoadTimeout too (idempotent with AddCkMethodHandlers)
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<CkMethodHandlerOptions>, CkMethodHandlerOptionsValidator>());
        services.AddOptions<CkMethodLimitsOptions>().BindConfiguration(CkMethodLimitsOptions.SectionName);
        services.AddOptions<CkMethodDispatcherOptions>().BindConfiguration(CkMethodDispatcherOptions.SectionName);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ICkMethodValidationCacheLoader, CkMethodValidationCacheLoader>();
        services.TryAddSingleton<ICkMethodDefinitionSource, CkCacheMethodDefinitionSource>();
        services.TryAddSingleton<CkMethodRegistrationValidator>();
        services.AddCkMethodInvocationPipeline();
        // AB#8711: the caller-tenant check of every in-process call; always on, independent of the HTTP tenant gate's mode
        services.AddOptions<TenantAuthorizationOptions>().BindConfiguration(TenantAuthorizationOptions.SectionName);
        services.AddTenantAuthorizationSystemTenant();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICkMethodInvocationFilter, CkMethodCallerTenantFilter>());
        // AB#8999: the tenant generation step of the caller-tenant rule (shared singletons with the HTTP middleware).
        services.AddOctoTenantGenerationCheck();
        services.AddOptions<CkMethodAuthorizationOptions>().BindConfiguration(CkMethodAuthorizationOptions.SectionName);
        services.TryAddSingleton<ICkMethodAuthorizationEvaluator, CkMethodAuthorizationEvaluator>();
        services.TryAddSingleton<CkInProcessMethodTransport>();
        services.TryAddSingleton<ICkInProcessMethodTransport>(sp => sp.GetRequiredService<CkInProcessMethodTransport>());
        if (services.All(d => d.ImplementationType != typeof(CkInProcessMethodValidationService)))
        {
            services.AddInitializationService<CkInProcessMethodValidationService>();
        }

        return services;
    }

    /// <summary>
    ///     Registers a tripwire probe (<see cref="ICkInProcessAmbientStateProbe" />) for the in-process transport: when it
    ///     reports request-bound ambient state at handler entry, the call fails with <c>METHOD_HANDLER_FAILED</c> and the
    ///     handler does not run. Any number of probes may be registered; the probe is a singleton.
    /// </summary>
    public static IServiceCollection AddCkInProcessAmbientStateProbe<TProbe>(this IServiceCollection services)
        where TProbe : class, ICkInProcessAmbientStateProbe
    {
        services.AddSingleton<ICkInProcessAmbientStateProbe, TProbe>();
        return services;
    }

    /// <summary>
    ///     Registers the invocation pipeline (<see cref="ICkMethodInvocationPipeline" />) that the in-process transport and
    ///     the bus dispatcher both run, and the <see cref="ICkMethodSensitivityResolver" /> behind the redacted request view
    ///     (it uses the registered <c>ICkMethodAuthorizationDefinitionSource</c>, else the CK cache; with neither, every
    ///     parameter value is redacted). Idempotent; called by <see cref="AddCkInProcessMethodHandlers" />.
    /// </summary>
    public static IServiceCollection AddCkMethodInvocationPipeline(this IServiceCollection services)
    {
        services.TryAddSingleton<ICkMethodSensitivityResolver>(sp => new CkMethodSensitivityResolver(
            sp.GetService<ICkMethodAuthorizationDefinitionSource>() ??
            (sp.GetService<ICkCacheService>() is { } ckCache
                ? new CkCacheMethodAuthorizationDefinitionSource(ckCache,
                    sp.GetRequiredService<ILogger<CkCacheMethodAuthorizationDefinitionSource>>())
                : null)));
        services.TryAddSingleton<ICkMethodInvocationPipeline, CkMethodInvocationPipeline>();
        return services;
    }

    /// <summary>
    ///     Adds a step to the invocation pipeline (authorization, audit, idempotency). The filter is a singleton; it must
    ///     be thread-safe and take scoped services from a scope it creates itself.
    /// </summary>
    public static IServiceCollection AddCkMethodInvocationFilter<TFilter>(this IServiceCollection services)
        where TFilter : class, ICkMethodInvocationFilter
    {
        services.AddCkMethodInvocationPipeline();
        services.AddSingleton<ICkMethodInvocationFilter, TFilter>();
        return services;
    }

    private sealed class RegistrationBuilder(IServiceCollection services, CkMethodHandlerRegistrations registrations)
        : ICkMethodHandlerRegistrationBuilder
    {
        public ICkMethodHandlerRegistrationBuilder Handle<THandler>(string qualifiedMethodId)
            where THandler : class, ICkMethodHandler
        {
            registrations.Add(qualifiedMethodId, typeof(THandler));
            services.TryAddScoped<THandler>();
            return this;
        }

        // every in-process registration is local only
        public ICkMethodHandlerRegistrationBuilder HandleLocalOnly<THandler>(string qualifiedMethodId)
            where THandler : class, ICkMethodHandler => Handle<THandler>(qualifiedMethodId);
    }
}
