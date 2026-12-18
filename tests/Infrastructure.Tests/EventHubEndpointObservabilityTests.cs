using System.Reflection;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
///     What octo-distributedEventHub reports about a receive endpoint that gave up reaches the exporters and the
///     health report of a service. Runs the library's own metrics class, because an unregistered meter drops every
///     measurement without a symptom: a renamed meter or instrument fails here.
/// </summary>
public class EventHubEndpointObservabilityTests
{
    private const string Endpoint = "probe-endpoint";

    [Fact]
    public void FaultAndRecovery_AreExported_UnderTheNamesOfTheLibrary()
    {
        var exported = new List<Metric>();
        var builder = Host.CreateApplicationBuilder();
        builder.AddObservability();
        builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddInMemoryExporter(exported));
        using var host = builder.Build();
        var provider = host.Services.GetRequiredService<MeterProvider>();

        // Internal in the library, so it is reached by reflection.
        var type = typeof(IEventHubControl).Assembly.GetType(
            "Meshmakers.Octo.Common.DistributionEventHub.Services.EndpointRecoveryMetrics", true)!;
        using var metrics = (IDisposable)Activator.CreateInstance(type)!;

        Call(metrics, "Faulted");
        Assert.Equal((1L, 1L, null), Read(provider, exported));

        Call(metrics, "Recovered");
        Assert.Equal((0L, 1L, 1L), Read(provider, exported));
    }

    [Fact]
    public async Task BusHealthChecks_AreRegisteredByTheInfrastructure_AndNotPartOfTheReadiness()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOctoServiceInfrastructure("probe-endpoint");
        await using var provider = services.BuildServiceProvider();

        var registrations = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        Assert.DoesNotContain("ready", Assert.Single(registrations, r => r.Name == "EventHubEndpoints").Tags);
        // Has the tag unless the infrastructure starts the bus itself (AutomaticallyStartBusDuringStartup = false).
        Assert.DoesNotContain("ready", Assert.Single(registrations, r => r.Name == "masstransit-bus").Tags);
    }

    private static void Call(object metrics, string method) =>
        metrics.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public)!.Invoke(metrics, [Endpoint]);

    private static (long? Faulted, long? Faults, long? Recoveries) Read(MeterProvider provider, List<Metric> exported)
    {
        exported.Clear();
        provider.ForceFlush();
        return (Value(exported, "octo.eventhub.endpoint.faulted"), Value(exported, "octo.eventhub.endpoint.faults"),
            Value(exported, "octo.eventhub.endpoint.recoveries"));
    }

    private static long? Value(List<Metric> exported, string name)
    {
        foreach (var metric in exported.Where(m => m.Name == name))
        {
            foreach (ref readonly var point in metric.GetMetricPoints())
            {
                foreach (var tag in point.Tags)
                {
                    if (tag.Key == "endpoint" && Equals(tag.Value, Endpoint))
                    {
                        return metric.MetricType == MetricType.LongGauge
                            ? point.GetGaugeLastValueLong()
                            : point.GetSumLong();
                    }
                }
            }
        }

        return null;
    }
}
