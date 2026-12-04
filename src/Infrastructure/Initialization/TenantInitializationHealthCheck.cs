using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     Readiness of the startup initialization pass. Tagged <c>ready</c>, so <c>/healthz/ready</c> answers
///     503 while the pass runs (tenant setup, CK model upgrades, bus start, tenant start) and after it failed; the
///     Kubernetes Service then routes no request to the pod. <c>/healthz/live</c> runs no check and is unaffected, so
///     the startup and liveness probes pass while the pass runs.
/// </summary>
/// <remarks>
///     <para>
///         A running pass is the normal start-up state, not an error (AB#10535): within
///         <see cref="TenantInitializationOptions.RunningBudget" /> the check reports <see cref="HealthStatus.Degraded" />
///         with the data entry <see cref="NotReadyDataKey" />. <c>DefaultHealthCheckService</c> logs that at Warning,
///         and the readiness endpoint of <c>MapObservability</c> answers 503 for it. A failed pass, or a pass that runs
///         longer than the budget, reports <see cref="HealthStatus.Unhealthy" /> (503, logged at Error).
///     </para>
///     <para>
///         A child tenant that failed its setup does not keep the pass running (it goes to the background retry and
///         shows in the <c>TenantSetup</c> check); this check only reports the pass as a whole.
///     </para>
/// </remarks>
public sealed class TenantInitializationHealthCheck(
    TenantInitializationState state,
    TimeProvider? timeProvider = null,
    IOptions<TenantInitializationOptions>? options = null)
    : IHealthCheck
{
    /// <summary>Name the check is registered under.</summary>
    public const string Name = "TenantInitialization";

    /// <summary>
    ///     Data key that marks a Degraded result as "not ready yet". Same literal as
    ///     <c>Meshmakers.Octo.Services.Observability.ReadinessHealthCheck.NotReadyDataKey</c> (this assembly does not
    ///     reference Observability; a test keeps both equal).
    /// </summary>
    public const string NotReadyDataKey = "octo.readiness.notReady";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _budget = (options?.Value ?? new TenantInitializationOptions()).RunningBudget;

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(state.Phase switch
        {
            TenantInitializationPhase.Completed => HealthCheckResult.Healthy("The tenant initialization pass completed."),
            TenantInitializationPhase.Failed => HealthCheckResult.Unhealthy(
                "The tenant initialization pass failed; the service is stopping."),
            _ => Running()
        });
    }

    private HealthCheckResult Running()
    {
        if (state.StartedAt is not { } startedAt)
        {
            return NotReady("The tenant initialization pass has not started yet.");
        }

        var elapsed = _time.GetUtcNow() - startedAt;
        if (_budget > TimeSpan.Zero && elapsed > _budget)
        {
            return HealthCheckResult.Unhealthy(
                $"The tenant initialization pass is running since {elapsed.TotalSeconds:F0}s, longer than its budget of {_budget.TotalSeconds:F0}s.");
        }

        return NotReady($"The tenant initialization pass is running since {elapsed.TotalSeconds:F0}s.");
    }

    private static HealthCheckResult NotReady(string description) =>
        HealthCheckResult.Degraded(description, data: new Dictionary<string, object> { [NotReadyDataKey] = true });
}
