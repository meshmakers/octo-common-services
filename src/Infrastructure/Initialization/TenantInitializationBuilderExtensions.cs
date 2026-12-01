using Meshmakers.Octo.Services.Infrastructure.Configuration.DependencyInjection;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Microsoft.Extensions.DependencyInjection.Extensions;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     AB#10297: opt-in to the background startup initialization pass.
/// </summary>
public static class TenantInitializationBuilderExtensions
{
    /// <summary>
    ///     Runs the startup initialization pass (tenant setup with CK model upgrades, bus start, tenant start, service
    ///     initializers) in the background: Kestrel binds at once and <c>/healthz/live</c> answers, while
    ///     <c>/healthz/ready</c> stays 503 until the pass ended. A failure of the pass as a whole stops the host with exit
    ///     code 1. Call it only when every hosted service registered after the initializer either awaits
    ///     <see cref="TenantInitializationState.WhenCompleted" /> before it touches tenants or the bus, or needs neither;
    ///     the same holds for <c>IHostApplicationLifetime.ApplicationStarted</c> callbacks, which fire during the pass
    ///     (see <c>docs/tenant-setup.md</c>, "Startup initialization and readiness").
    /// </summary>
    public static IOctoInfrastructureBuilder RunTenantInitializationInBackground(this IOctoInfrastructureBuilder builder)
    {
        builder.Services.AddTenantInitializationState();
        builder.Services.Configure<TenantInitializationOptions>(o => o.RunInBackground = true);
        return builder;
    }
}
