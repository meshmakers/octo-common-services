using FakeItEasy;
using MassTransit;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Services.Methods.Tests.Handlers;

/// <summary>
///     The announcements of a handler host while the bus does not work: a publish that never returns, that throws or that
///     returns late costs one announcement, never the ones after it, and never the shutdown.
/// </summary>
public class CkMethodAnnouncementOutageTests
{
    private static readonly TimeSpan Interval = new CkMethodHandlerOptions().HeartbeatInterval;

    [Fact]
    public async Task PublishThatNeverReturns_IsAbandoned_AndTheNextOneIsSentSoon()
    {
        await using var rig = new Rig(Hangs, Succeeds);
        await rig.StartAsync();
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 1);
        var hangsSince = rig.Host.Time.GetUtcNow();

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 2);

        Assert.True(rig.Tokens[0].IsCancellationRequested, "the abandoned publish is cancelled, so it does not arrive late");
        Assert.InRange(rig.Host.Time.GetUtcNow() - hangsSince, TimeSpan.Zero,
            CkMethodAnnouncementPublisher.AnnounceTimeLimit + CkMethodAnnouncementPublisher.RetryDelay +
            TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PublishThatThrows_IsRepeatedBeforeTheNextRegularHeartbeat()
    {
        await using var rig = new Rig(Throws, Succeeds);
        await rig.StartAsync();
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 1);
        var failedAt = rig.Host.Time.GetUtcNow();

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 2);

        Assert.True(rig.Host.Time.GetUtcNow() - failedAt < Interval);
    }

    [Fact]
    public async Task PublishCancelledByTheTransport_DoesNotEndTheLoop()
    {
        await using var rig = new Rig(() => throw new OperationCanceledException(), Succeeds);
        await rig.StartAsync();

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 2);
    }

    [Fact]
    public async Task PublishThatReturnsAfterItWasAbandoned_DoesNotEndTheOutage()
    {
        var late = new TaskCompletionSource();
        await using var rig = new Rig(() => late.Task, Hangs);
        await rig.StartAsync();
        await rig.AdvanceUntilAsync(() => rig.Publisher.FailingSince != null);

        late.SetResult();
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 3);

        Assert.NotNull(rig.Publisher.FailingSince);
    }

    [Fact]
    public async Task LongOutage_HasAtMostOnePublishThatIsNotCancelled()
    {
        await using var rig = new Rig(Hangs);
        await rig.StartAsync();

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 10);

        Assert.True(rig.Tokens.Count(t => !t.IsCancellationRequested) <= 1);
    }

    [Fact]
    public async Task Outage_IsLoggedOnce_AndItsEndOnce_AndHealthIsDegradedInBetween()
    {
        var works = false;
        await using var rig = new Rig(() => Volatile.Read(ref works) ? Succeeds() : Throws());
        await rig.StartAsync();
        Assert.Equal(HealthStatus.Healthy, await rig.HealthAsync());

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 4);

        Assert.Equal(HealthStatus.Degraded, await rig.HealthAsync());
        Assert.Equal("CK method announcements fail; callers get METHOD_HANDLER_NOT_AVAILABLE until they are sent again",
            Assert.Single(rig.Logs, r => r.Level >= LogLevel.Warning).Message);

        Volatile.Write(ref works, true);
        var before = rig.Tokens.Count;
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= before + 3);

        Assert.Equal(HealthStatus.Healthy, await rig.HealthAsync());
        Assert.Single(rig.Logs, r => r.Level >= LogLevel.Warning);
        Assert.Single(rig.Logs,
            r => r.Message.StartsWith("CK method announcements recovered after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkingBus_IsAnnouncedOncePerInterval_WithoutALogLine()
    {
        await using var rig = new Rig(Succeeds);
        await rig.StartAsync();
        var start = rig.Host.Time.GetUtcNow();

        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 4);

        Assert.True(rig.Host.Time.GetUtcNow() - start >= Interval * 4);
        Assert.DoesNotContain(rig.Logs, r => r.Level >= LogLevel.Information);
    }

    [Fact]
    public async Task Stop_WhileEveryPublishAndTheEndpointHang_EndsWithinItsTimeLimits()
    {
        await using var rig = new Rig(Hangs);
        var endpoint = A.Fake<HostReceiveEndpointHandle>();
        A.CallTo(() => endpoint.StopAsync(A<CancellationToken>._)).ReturnsLazily(Hangs);
        rig.Host.Instance.AddEndpointHandle(new EndpointHandle(endpoint));
        await rig.StartAsync();
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 1);
        var start = rig.Host.Time.GetUtcNow();

        var stopping = rig.Heartbeat.StopAsync(CancellationToken.None);
        await rig.AdvanceUntilAsync(() => stopping.IsCompleted);

        await stopping;
        Assert.InRange(rig.Host.Time.GetUtcNow() - start, TimeSpan.Zero,
            CkMethodAnnouncementPublisher.WithdrawTimeLimit + CkMethodHandlerHeartbeatService.RemoveEndpointsTimeLimit +
            TimeSpan.FromSeconds(3));
        var announcements = rig.Tokens.Count;
        rig.Host.Time.Advance(Interval * 2);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(announcements, rig.Tokens.Count);
    }

    [Fact]
    public async Task DiscoveryAnswer_WhilePublishesHang_ReleasesTheMessage()
    {
        await using var rig = new Rig(Hangs);
        rig.Host.Instance.Started.SetResult();
        var context = A.Fake<IDistributedContext<CkMethodHandlerDiscoveryRequested>>();
        A.CallTo(() => context.Message).Returns(
            new CkMethodHandlerDiscoveryRequested(Guid.NewGuid(), DateTime.UtcNow) { RequestingInstanceId = "dispatcher" });
        var consumer = new CkMethodHandlerDiscoveryConsumer(rig.Host.Instance, rig.Publisher,
            new FakeLogger<CkMethodHandlerDiscoveryConsumer>(rig.Host.Logs));

        var answering = consumer.ConsumeAsync(context);
        await rig.AdvanceUntilAsync(() => answering.IsCompleted);

        await answering;
        Assert.Single(rig.Tokens);
    }

    [Fact]
    public async Task ServiceStart_WhenTheFirstAnnouncementHangs_GoesOn_AndTheHeartbeatRepeatsItSoon()
    {
        await using var rig = new Rig(Hangs, Succeeds);
        var endpoint = A.Fake<HostReceiveEndpointHandle>();
        A.CallTo(() => endpoint.Ready).Returns(Task.FromResult<ReceiveEndpointReady>(null!));
        var control = A.Fake<IEventHubControl>();
        A.CallTo(() => control.RegisterCommandConsumer(A<string>._,
                A<ExecuteDeliveredCommandHandler<CkMethodRequest>>._, A<CommandConsumerOptions>._))
            .Returns(new EndpointHandle(endpoint));
        var startup = new CkMethodHandlerStartupService(control, rig.Publisher, rig.Host.Instance, rig.Host.BusConsumer,
            Options.Create(new CkMethodHandlerOptions()), new FakeLogger<CkMethodHandlerStartupService>(rig.Host.Logs));
        await rig.Heartbeat.StartAsync(TestContext.Current.CancellationToken);

        var starting = startup.InitializeAsync();
        await rig.AdvanceUntilAsync(() => starting.IsCompleted);
        await starting;
        var startedAt = rig.Host.Time.GetUtcNow();
        await rig.AdvanceUntilAsync(() => rig.Tokens.Count >= 2);

        Assert.True(rig.Host.Time.GetUtcNow() - startedAt < Interval);
    }

    [Fact]
    public void Registration_AddsOneHealthCheck_Degraded_WithoutTheReadyTag()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCkMethodHandlers("service", m => m.Handle<ChangePasswordHandler>(TestData.MethodId));
        services.AddCkMethodAnnouncements();
        using var provider = services.BuildServiceProvider();

        var registration = Assert.Single(
            provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            r => r.Name == "CkMethodAnnouncements");
        Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);
        Assert.DoesNotContain("ready", registration.Tags);
    }

    private static Task Hangs() => new TaskCompletionSource().Task;

    private static Task Succeeds() => Task.CompletedTask;

    private static Task Throws() => throw new InvalidOperationException("no connection");

    /// <summary>
    ///     A heartbeat on a bus whose announcements follow a script; the last step repeats. Withdrawals never return.
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly Lock _lock = new();
        private readonly List<CancellationToken> _tokens = [];

        public Rig(params Func<Task>[] script)
        {
            Host = HostFixture.With(new ChangePasswordHandler(), TestData.Definition());
            var eventHub = A.Fake<IDistributionEventHubService>();
            A.CallTo(() => eventHub.PublishAsync(A<CkMethodHandlerAnnounced>._, A<CancellationToken?>._))
                .ReturnsLazily((CkMethodHandlerAnnounced _, CancellationToken? token) =>
                {
                    int index;
                    lock (_lock)
                    {
                        index = _tokens.Count;
                        _tokens.Add(token ?? CancellationToken.None);
                    }

                    return script[Math.Min(index, script.Length - 1)]();
                });
            A.CallTo(() => eventHub.PublishAsync(A<CkMethodHandlerWithdrawn>._, A<CancellationToken?>._))
                .ReturnsLazily(Hangs);
            Publisher = Host.Publisher(eventHub);
            Heartbeat = new CkMethodHandlerHeartbeatService(Host.Instance, Publisher,
                Options.Create(new CkMethodHandlerOptions()), Host.Time,
                new FakeLogger<CkMethodHandlerHeartbeatService>(Host.Logs));
        }

        public HostFixture Host { get; }

        public CkMethodAnnouncementPublisher Publisher { get; }

        public CkMethodHandlerHeartbeatService Heartbeat { get; }

        public IReadOnlyList<FakeLogRecord> Logs => Host.Logs.GetSnapshot();

        /// <summary>The token of every announcement, in the order they were started.</summary>
        public IReadOnlyList<CancellationToken> Tokens
        {
            get
            {
                lock (_lock)
                {
                    return _tokens.ToList();
                }
            }
        }

        public Task StartAsync()
        {
            Host.Instance.Started.SetResult();
            return Heartbeat.StartAsync(TestContext.Current.CancellationToken);
        }

        public async Task<HealthStatus> HealthAsync()
        {
            var check = new CkMethodAnnouncementHealthCheck(Publisher);
            var result = await check.CheckHealthAsync(new HealthCheckContext
            {
                Registration = new HealthCheckRegistration(CkMethodAnnouncementHealthCheck.Name, check,
                    HealthStatus.Degraded, [])
            }, TestContext.Current.CancellationToken);
            return result.Status;
        }

        /// <summary>Moves the clock in small steps, with real time in between for the continuations.</summary>
        public async Task AdvanceUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"not reached; {Tokens.Count} announcement(s) started");
                Host.Time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }
        }

        public ValueTask DisposeAsync() => Heartbeat.DisposeAsync();
    }
}
