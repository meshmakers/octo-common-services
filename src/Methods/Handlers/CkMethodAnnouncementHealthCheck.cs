using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Meshmakers.Octo.Services.Methods.Handlers;

/// <summary>
///     Shows that this service cannot announce its CK methods. Registered as Degraded and without the <c>ready</c> tag: a
///     broker outage must neither take a service out of the load balancer nor restart it.
/// </summary>
internal sealed class CkMethodAnnouncementHealthCheck(CkMethodAnnouncementPublisher publisher) : IHealthCheck
{
    public const string Name = "CkMethodAnnouncements";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(publisher.FailingSince is { } since
            ? new HealthCheckResult(context.Registration.FailureStatus,
                $"CK method announcements fail since {since.UtcDateTime:O}; callers cannot reach the methods of this service")
            : HealthCheckResult.Healthy("CK method announcements are sent"));
    }
}
