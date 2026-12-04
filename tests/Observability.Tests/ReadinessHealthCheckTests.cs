using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Meshmakers.Octo.Services.Observability;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

using Xunit;

namespace Observability.Tests;

/// <summary>
///     AB#10535: a ready check that is only "not ready yet" reports Degraded with the not-ready marker; the probe and
///     report writers answer 503 for it and for nothing else that is Degraded.
/// </summary>
public class ReadinessHealthCheckTests
{
    private static HealthReport Report(params (string Name, HealthCheckResult Result)[] checks)
    {
        var entries = new Dictionary<string, HealthReportEntry>();
        foreach (var (name, result) in checks)
        {
            entries[name] = new HealthReportEntry(result.Status, result.Description, TimeSpan.Zero, result.Exception,
                result.Data);
        }

        return new HealthReport(entries, TimeSpan.Zero);
    }

    [Fact]
    public async Task StartupCheck_WhileTheStartupTaskRuns_IsNotReady_NotUnhealthy()
    {
        var check = new StartupHealthCheck();

        var running = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        Assert.Equal(HealthStatus.Degraded, running.Status);
        Assert.Equal(true, running.Data[ReadinessHealthCheck.NotReadyDataKey]);

        check.StartupCompleted = true;
        var done = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        Assert.Equal(HealthStatus.Healthy, done.Status);
    }

    [Fact]
    public void IsHeldNotReady_OnlyForTheMarker()
    {
        Assert.True(ReadinessHealthCheck.IsHeldNotReady(Report(("Startup", ReadinessHealthCheck.NotReady("starting")))));
        Assert.True(ReadinessHealthCheck.IsHeldNotReady(Report(
            ("Startup", ReadinessHealthCheck.NotReady("starting")), ("Bus", HealthCheckResult.Healthy()))));

        Assert.False(ReadinessHealthCheck.IsHeldNotReady(Report(("Bus", HealthCheckResult.Degraded("degraded")))));
        Assert.False(ReadinessHealthCheck.IsHeldNotReady(Report(("Bus", HealthCheckResult.Healthy()))));
        Assert.False(ReadinessHealthCheck.IsHeldNotReady(Report(("Bus", HealthCheckResult.Degraded("degraded",
            data: new Dictionary<string, object> { [ReadinessHealthCheck.NotReadyDataKey] = false })))));
        // Unhealthy already answers 503 by itself.
        Assert.False(ReadinessHealthCheck.IsHeldNotReady(Report(
            ("Startup", ReadinessHealthCheck.NotReady("starting")), ("Bus", HealthCheckResult.Unhealthy("down")))));
    }

    [Theory]
    [InlineData(true, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(false, StatusCodes.Status200OK)]
    public async Task TheWriters_Set503_ForAHeldReport_AndKeepTheStatusCodeOtherwise(bool held, int expected)
    {
        var report = held
            ? Report(("Startup", ReadinessHealthCheck.NotReady("starting")))
            : Report(("Bus", HealthCheckResult.Degraded("degraded")));

        foreach (var writer in new Func<HttpContext, HealthReport, Task>[]
                     { ReadinessHealthCheck.WritePlainText, ResponseWriter.WriteResponse })
        {
            var context = new DefaultHttpContext { Response = { StatusCode = StatusCodes.Status200OK } };
            context.Response.Body = new System.IO.MemoryStream();
            await writer(context, report);
            Assert.Equal(expected, context.Response.StatusCode);
        }
    }
}
