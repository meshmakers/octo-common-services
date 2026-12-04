using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Meshmakers.Octo.Services.Observability;

/// <summary>
///     "Not ready yet, and that is no error" for a check tagged <c>ready</c> (AB#10535).
/// </summary>
/// <remarks>
///     <para>
///         <c>DefaultHealthCheckService</c> logs every <see cref="HealthStatus.Unhealthy" /> result at Error and every
///         <see cref="HealthStatus.Degraded" /> result at Warning, on each kubelet readiness probe. A check that is
///         expected to be red for a while after the start (the startup task, the tenant initialization pass) therefore
///         returns <see cref="NotReady" />: <see cref="HealthStatus.Degraded" /> with the data entry
///         <see cref="NotReadyDataKey" />. The endpoints of <see cref="WebApplicationExtensions.MapObservability" /> answer
///         503 for such a report, so readiness stays false while nothing is logged at Error.
///     </para>
///     <para>
///         Only the marker turns a Degraded report into 503. Any other Degraded check (for example the MassTransit bus
///         check, also tagged <c>ready</c>) keeps the default status code 200. A check that has really failed returns
///         <see cref="HealthStatus.Unhealthy" /> as before (503, logged at Error).
///     </para>
/// </remarks>
public static class ReadinessHealthCheck
{
    /// <summary>
    ///     Data key of a Degraded result that must hold readiness (value <c>true</c>). Assemblies that cannot reference
    ///     this one use the same literal (<c>TenantInitializationHealthCheck.NotReadyDataKey</c>).
    /// </summary>
    public const string NotReadyDataKey = "octo.readiness.notReady";

    /// <summary>A result that keeps <c>/healthz/ready</c> at 503 and is logged at Warning, not at Error.</summary>
    public static HealthCheckResult NotReady(string description) =>
        HealthCheckResult.Degraded(description, data: new Dictionary<string, object> { [NotReadyDataKey] = true });

    /// <summary>
    ///     <c>true</c> when the report is not Unhealthy but a Degraded entry carries <see cref="NotReadyDataKey" />.
    /// </summary>
    public static bool IsHeldNotReady(HealthReport report) =>
        report.Status != HealthStatus.Unhealthy && report.Entries.Values.Any(entry =>
            entry.Status == HealthStatus.Degraded
            && entry.Data.TryGetValue(NotReadyDataKey, out var value)
            && value is true);

    /// <summary>Sets 503 when <see cref="IsHeldNotReady" />; called by the response writers before they write.</summary>
    internal static void ApplyStatusCode(HttpContext context, HealthReport report)
    {
        if (IsHeldNotReady(report))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    /// <summary>
    ///     The plain-text writer of the kubelet probes (same body as the framework's default writer: the status) with
    ///     the status code of <see cref="ApplyStatusCode" />. A service that maps its own readiness endpoint instead of
    ///     <see cref="WebApplicationExtensions.MapObservability" /> sets it as <c>HealthCheckOptions.ResponseWriter</c>.
    /// </summary>
    public static Task WritePlainText(HttpContext context, HealthReport report)
    {
        ApplyStatusCode(context, report);
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync(report.Status.ToString());
    }
}
