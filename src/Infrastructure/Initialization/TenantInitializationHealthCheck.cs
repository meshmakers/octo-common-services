using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     AB#10297: readiness of the startup initialization pass. Tagged <c>ready</c>, so <c>/healthz/ready</c> answers
///     503 while the pass runs (tenant setup, CK model upgrades, bus start, tenant start) and after it failed; the
///     Kubernetes Service then routes no request to the pod. <c>/healthz/live</c> runs no check and is unaffected, so
///     the startup and liveness probes pass while the pass runs.
/// </summary>
/// <remarks>
///     A child tenant that failed its setup does not keep the pass running (it goes to the background retry and shows
///     in the <c>TenantSetup</c> check); this check only reports the pass as a whole.
/// </remarks>
public sealed class TenantInitializationHealthCheck(TenantInitializationState state, TimeProvider? timeProvider = null)
    : IHealthCheck
{
    /// <summary>Name the check is registered under.</summary>
    public const string Name = "TenantInitialization";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(state.Phase switch
        {
            TenantInitializationPhase.Completed => HealthCheckResult.Healthy("The tenant initialization pass completed."),
            TenantInitializationPhase.Failed => HealthCheckResult.Unhealthy(
                "The tenant initialization pass failed; the service is stopping."),
            _ => HealthCheckResult.Unhealthy(state.StartedAt is { } startedAt
                ? $"The tenant initialization pass is running since {(_time.GetUtcNow() - startedAt).TotalSeconds:F0}s."
                : "The tenant initialization pass has not started yet.")
        });
    }
}
