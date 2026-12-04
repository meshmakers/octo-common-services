using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Meshmakers.Octo.Services.Observability;

public class StartupHealthCheck: IHealthCheck
{
    private volatile bool _isReady;

    public bool StartupCompleted
    {
        get => _isReady;
        set => _isReady = value;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (StartupCompleted)
        {
            return Task.FromResult(HealthCheckResult.Healthy("The startup task has completed."));
        }

        // Still starting is no error (AB#10535): Degraded with the not-ready marker, so /healthz/ready answers 503
        // and DefaultHealthCheckService logs Warning instead of Error on every probe.
        return Task.FromResult(ReadinessHealthCheck.NotReady("That startup task is still running."));
    }
}