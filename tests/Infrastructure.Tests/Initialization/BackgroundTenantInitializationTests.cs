using System.Net;
using FakeItEasy;
using Meshmakers.Octo.Services.Infrastructure.Configuration.DependencyInjection;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Infrastructure.Tests.Initialization;

/// <summary>
///     Invariant: with <see cref="TenantInitializationOptions.RunInBackground" /> the host serves
///     <c>/healthz/live</c> while the startup initialization pass (per-tenant CK model upgrades) runs, and
///     <c>/healthz/ready</c> stays 503 until the pass ended. One test per abuse case of the Bug (A–F).
/// </summary>
public class BackgroundTenantInitializationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>An initialization pass that blocks until released, like a tenant CK model upgrade.</summary>
    private sealed class BlockingPass(TaskCompletionSource entered, Task release, Exception? failWith = null)
        : IAsyncInitializationService
    {
        public int Order => 10;

        public async Task InitializeAsync()
        {
            entered.TrySetResult();
            await release.ConfigureAwait(false);
            if (failWith is not null)
            {
                throw failWith;
            }
        }
    }

    /// <summary>A hosted service registered after the initializer that needs initialized tenants (abuse case F).</summary>
    private sealed class GatedTenantWorker(TenantInitializationState state) : BackgroundService
    {
        public TaskCompletionSource WorkStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await state.WhenCompleted.WaitAsync(stoppingToken).ConfigureAwait(false);
            WorkStarted.TrySetResult();
        }
    }

    private static async Task<WebApplication> StartWebHostAsync(IAsyncInitializationService pass, bool background,
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddTransient(_ => pass);
        builder.Services.AddInitializationService<NoOpInitialization>();
        if (background)
        {
            new TestInfrastructureBuilder(builder.Services).RunTenantInitializationInBackground();
        }

        configure?.Invoke(builder.Services);

        var app = builder.Build();
        // The production endpoints (AB#10535: the readiness writer maps the not-ready marker to 503).
        app.MapObservability();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private sealed class NoOpInitialization : IAsyncInitializationService
    {
        public int Order => 0;
        public Task InitializeAsync() => Task.CompletedTask;
    }

    private sealed class TestInfrastructureBuilder(IServiceCollection services) : IOctoInfrastructureBuilder
    {
        public IServiceCollection Services { get; } = services;
        public IOctoInfrastructureBuilder AddMigrations(System.Reflection.Assembly assembly) => this;
    }

    private static Task<HttpResponseMessage> GetAsync(WebApplication app, string path) =>
        app.GetTestClient().GetAsync(path, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_TrafficDuringUpgrade_LiveAnswersAtOnce_ReadyStays503UntilThePassEnded()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The host start (and with it the server) completes although the pass is still blocked.
        await using var app = await StartWebHostAsync(new BlockingPass(entered, release.Task), background: true)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(app, "/healthz/ready")).StatusCode);

        release.SetResult();
        var state = app.Services.GetRequiredService<TenantInitializationState>();
        await state.WhenCompleted.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(TenantInitializationPhase.Completed, state.Phase);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/ready")).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutOptIn_TheHostStartAwaitsThePass_AsBefore()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var start = StartWebHostAsync(new BlockingPass(entered, release.Task), background: false);
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(start.IsCompleted, "without the opt-in the host start must wait for the pass");

        release.SetResult();
        await using var app = await start.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(TenantInitializationPhase.Completed, app.Services.GetRequiredService<TenantInitializationState>().Phase);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/ready")).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task B_AChildTenantFailureInsideThePass_DoesNotKeepTheServiceUnready()
    {
        // The real tenant setup pass with one child tenant whose setup (CK model upgrade) throws: it is logged and
        // handed to the durable setup retry, the other tenants are set up and the pass completes. Readiness follows the
        // pass, so the other tenants are served.
        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TenantId).Returns("octosystem");
        A.CallTo(() => systemContext.IsSystemTenantExistingAsync()).Returns(true);
        A.CallTo(() => systemContext.GetAdminSessionAsync()).Returns(A.Fake<IOctoAdminSession>());
        var tenants = A.Fake<IResultSet<OctoTenant>>();
        A.CallTo(() => tenants.Items).Returns(new List<OctoTenant>
            { new("tenant-a", "tenant-a"), new("broken", "broken"), new("tenant-b", "tenant-b") });
        A.CallTo(() => systemContext.GetAllTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .Returns(tenants);
        var creator = A.Fake<IDefaultConfigurationCreatorService>();
        A.CallTo(() => creator.SetupAsync("broken")).ThrowsAsync(new InvalidOperationException("upgrade failed"));
        var pass = new DefaultConfigurationInitializationService(
            NullLogger<DefaultConfigurationInitializationService>.Instance, systemContext, creator);

        await using var app = await StartWebHostAsync(pass, background: true);
        var state = app.Services.GetRequiredService<TenantInitializationState>();
        await state.WhenCompleted.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(TenantInitializationPhase.Completed, state.Phase);
        A.CallTo(() => creator.SetupAsync("broken")).MustHaveHappenedOnceExactly();
        A.CallTo(() => creator.SetupAsync("tenant-b")).MustHaveHappenedOnceExactly();
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/ready")).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task C_APassLevelFailure_IsLoggedCritical_KeepsReadinessFalse_AndStopsTheHostWithExitCode1()
    {
        var previousExitCode = Environment.ExitCode;
        try
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new FakeLogCollector();
            await using var app = await StartWebHostAsync(
                new BlockingPass(entered, Task.CompletedTask, new InvalidOperationException("octosystem unreachable")),
                background: true,
                services => services.AddLogging(l => l.AddProvider(new FakeLoggerProvider(collector))));
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            var state = app.Services.GetRequiredService<TenantInitializationState>();

            await Assert.ThrowsAsync<AggregateException>(() => state.WhenCompleted.WaitAsync(Wait,
                TestContext.Current.CancellationToken));
            await WaitUntilAsync(() => lifetime.ApplicationStopping.IsCancellationRequested);

            Assert.Equal(TenantInitializationPhase.Failed, state.Phase);
            Assert.Equal(1, Environment.ExitCode);
            Assert.Contains(collector.GetSnapshot(), r => r.Level == LogLevel.Critical &&
                                                          r.Message.Contains("Tenant initialization pass failed"));
            var health = await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(
                c => c.Tags.Contains("ready"), TestContext.Current.CancellationToken);
            Assert.Equal(HealthStatus.Unhealthy, health.Status);
            // AB#10535 AC2: a failed pass is still logged at Error by the health check service.
            Assert.Contains(collector.GetSnapshot(), IsErrorLineOfTheCheck);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }
    }

    /// <summary>A pass that waits for the upgrade and gives up when the host stops, like the system tenant retry wait.</summary>
    private sealed class PassEndedByShutdown(TaskCompletionSource entered, IHostApplicationLifetime lifetime)
        : IAsyncInitializationService
    {
        public int Order => 10;

        public async Task InitializeAsync()
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, lifetime.ApplicationStopping).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task C2_AnOrdinaryShutdownDuringThePass_IsNoPassFailure_NoCriticalLine_NoExitCode()
    {
        // A SIGTERM (rolling update, node drain) fires ApplicationStopping before the host stops this initializer
        // (reverse order). The pass then fails because of the shutdown; that must not be logged Critical or end the
        // process with exit code 1.
        var previousExitCode = Environment.ExitCode;
        Environment.ExitCode = 0;
        try
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new FakeLogCollector();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddLogging(l => l.AddProvider(new FakeLoggerProvider(collector)));
            builder.Services.AddTransient<IAsyncInitializationService>(sp =>
                new PassEndedByShutdown(entered, sp.GetRequiredService<IHostApplicationLifetime>()));
            builder.Services.AddInitializationService<NoOpInitialization>();
            new TestInfrastructureBuilder(builder.Services).RunTenantInitializationInBackground();
            await using var app = builder.Build();
            await app.StartAsync(TestContext.Current.CancellationToken);
            await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
            var state = app.Services.GetRequiredService<TenantInitializationState>();
            var initializer = app.Services.GetServices<IHostedService>().OfType<HostedInitializer>().Single();
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();

            // Like the console lifetime's signal handler: StopApplication on another thread, before the host stops the
            // hosted services. (Whether the pass's canceled wait continues inline before the initializer's stopping
            // callback is up to the scheduler; the initializer reads ApplicationStopping directly for that case.)
            await Task.Run(lifetime.StopApplication, TestContext.Current.CancellationToken);
            await initializer.BackgroundPass!.WaitAsync(Wait, TestContext.Current.CancellationToken);
            await app.StopAsync(TestContext.Current.CancellationToken).WaitAsync(Wait,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, Environment.ExitCode);
            Assert.DoesNotContain(collector.GetSnapshot(), r => r.Level == LogLevel.Critical);
            Assert.Equal(TenantInitializationPhase.Running, state.Phase);
            Assert.True(state.WhenCompleted.IsCanceled);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }
    }

    [Fact]
    public async Task D_AHangingUpgrade_KeepsReadinessFalse_AndLogsProgressAtTheInterval()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 36, 45, TimeSpan.Zero));
        var collector = new FakeLogCollector();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, never.Task), background: true,
            services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddLogging(l => l.AddProvider(new FakeLoggerProvider(collector)));
            });
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromSeconds(61));
        await WaitUntilAsync(() => collector.GetSnapshot().Any(r => r.Message.Contains("still running after")));

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(app, "/healthz/ready")).StatusCode);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await app.StopAsync(deadline.Token).WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task E_ShutdownDuringTheUpgrade_ReturnsAtTheHostDeadline_AndCancelsWhenCompleted()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, release.Task), background: true);
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var state = app.Services.GetRequiredService<TenantInitializationState>();

        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await app.StopAsync(deadline.Token).WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(state.WhenCompleted.IsCanceled);
        Assert.NotEqual(TenantInitializationPhase.Completed, state.Phase);

        // The pass ends after the shutdown: nothing may blow up, and readiness must not turn healthy on the stopping
        // host (CodeRabbit on #151: MarkCompleted after MarkCanceled set the phase to Completed).
        var initializer = app.Services.GetServices<IHostedService>().OfType<HostedInitializer>().Single();
        release.SetResult();
        await initializer.BackgroundPass!.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(state.WhenCompleted.IsCanceled);
        Assert.Equal(TenantInitializationPhase.Running, state.Phase);
        var ready = await new TenantInitializationHealthCheck(state)
            .CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        // Not ready (Degraded with the not-ready marker: 503 on /healthz/ready), never Healthy.
        Assert.Equal(HealthStatus.Degraded, ready.Status);
        Assert.Equal(true, ready.Data[TenantInitializationHealthCheck.NotReadyDataKey]);
    }

    [Fact]
    public void TheStateKeepsTheFirstOutcome_ACanceledPassNeverBecomesCompletedOrFailed()
    {
        var canceled = new TenantInitializationState();
        canceled.MarkCanceled();
        Assert.False(canceled.MarkCompleted());
        Assert.False(canceled.MarkFailed(new InvalidOperationException("late")));
        Assert.Equal(TenantInitializationPhase.Running, canceled.Phase);
        Assert.True(canceled.WhenCompleted.IsCanceled);

        var completed = new TenantInitializationState();
        Assert.True(completed.MarkCompleted());
        Assert.False(completed.MarkFailed(new InvalidOperationException("late")));
        Assert.Equal(TenantInitializationPhase.Completed, completed.Phase);

        var failed = new TenantInitializationState();
        Assert.True(failed.MarkFailed(new InvalidOperationException("system tenant")));
        Assert.False(failed.MarkCompleted());
        Assert.Equal(TenantInitializationPhase.Failed, failed.Phase);
    }

    [Fact]
    public async Task AContinuationOfWhenCompleted_AlwaysSeesTheFinalPhase()
    {
        // The phase is written before the task completes, so a hosted service that awaited WhenCompleted (or a test)
        // never reads Running after the pass ended.
        var completed = new TenantInitializationState();
        var seenCompleted = completed.WhenCompleted.ContinueWith(_ => completed.Phase, TaskScheduler.Default);
        var failed = new TenantInitializationState();
        var seenFailed = failed.WhenCompleted.ContinueWith(_ => failed.Phase, TaskScheduler.Default);

        completed.MarkCompleted();
        failed.MarkFailed(new InvalidOperationException("system tenant"));

        Assert.Equal(TenantInitializationPhase.Completed,
            await seenCompleted.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Equal(TenantInitializationPhase.Failed,
            await seenFailed.WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task F_AHostedServiceThatAwaitsWhenCompleted_StartsItsWorkOnlyAfterThePass()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, release.Task), background: true,
            services =>
            {
                services.AddSingleton<GatedTenantWorker>();
                services.AddHostedService(sp => sp.GetRequiredService<GatedTenantWorker>());
            });
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var worker = app.Services.GetRequiredService<GatedTenantWorker>();

        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(worker.WorkStarted.Task.IsCompleted, "the worker must wait for the pass");

        release.SetResult();
        await worker.WorkStarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void TheReadinessCheck_IsRegisteredOnce_WithTheReadyTag_HoweverOftenAnInitializerIsAdded()
    {
        var services = new ServiceCollection();
        services.AddInitializationService<NoOpInitialization>();
        services.AddInitializationService<NoOpInitialization>();
        new TestInfrastructureBuilder(services).RunTenantInitializationInBackground();

        using var sp = services.BuildServiceProvider();
        var registrations = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .Where(r => r.Name == TenantInitializationHealthCheck.Name).ToList();

        var registration = Assert.Single(registrations);
        Assert.Contains("ready", registration.Tags);
        Assert.True(sp.GetRequiredService<IOptions<TenantInitializationOptions>>().Value.RunInBackground);
    }

    // ---- AB#10535: a running pass is not an error; ERROR only when it failed or exceeded its budget ----

    private const string HealthCheckLogCategory = "Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService";

    private static bool IsLineOfTheCheck(FakeLogRecord r) =>
        r.Category == HealthCheckLogCategory && r.Message.Contains(TenantInitializationHealthCheck.Name);

    private static bool IsErrorLineOfTheCheck(FakeLogRecord r) => IsLineOfTheCheck(r) && r.Level >= LogLevel.Error;

    [Fact]
    public async Task AB10535_ARunningPass_Answers503OnReady_AndLogsNoErrorOnTheProbes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 7, 0, 46, TimeSpan.Zero));
        var collector = new FakeLogCollector();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, release.Task), background: true,
            services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddLogging(l => l.AddProvider(new FakeLoggerProvider(collector)));
            });
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        // Like the kubelet probing every 3 s for three minutes (the staging-1 rollout of CD 161416: 64 ERROR lines).
        for (var probe = 0; probe < 60; probe++)
        {
            time.Advance(TimeSpan.FromSeconds(3));
            var response = await GetAsync(app, "/healthz/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        var lines = collector.GetSnapshot().Where(IsLineOfTheCheck).ToList();
        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, r => r.Level >= LogLevel.Error);
        Assert.All(lines, r => Assert.Equal(LogLevel.Warning, r.Level));

        release.SetResult();
        await app.Services.GetRequiredService<TenantInitializationState>().WhenCompleted
            .WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/healthz/ready")).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AB10535_APassBeyondItsBudget_IsUnhealthy_Answers503_AndLogsError()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 7, 0, 46, TimeSpan.Zero));
        var collector = new FakeLogCollector();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, never.Task), background: true,
            services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddLogging(l => l.AddProvider(new FakeLoggerProvider(collector)));
                services.Configure<TenantInitializationOptions>(o => o.RunningBudget = TimeSpan.FromMinutes(5));
            });
        await entered.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(app, "/healthz/ready")).StatusCode);
        Assert.DoesNotContain(collector.GetSnapshot(), IsErrorLineOfTheCheck);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(app, "/healthz/ready")).StatusCode);
        var error = Assert.Single(collector.GetSnapshot(), IsErrorLineOfTheCheck);
        Assert.Contains("longer than its budget of 300s", error.Message);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await app.StopAsync(deadline.Token).WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AB10535_ABudgetOfZero_NeverTurnsARunningPassIntoAnError()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 7, 0, 46, TimeSpan.Zero));
        var state = new TenantInitializationState();
        state.MarkStarted(time.GetUtcNow());
        var check = new TenantInitializationHealthCheck(state, time,
            Options.Create(new TenantInitializationOptions { RunningBudget = TimeSpan.Zero }));

        time.Advance(TimeSpan.FromHours(5));
        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(true, result.Data[TenantInitializationHealthCheck.NotReadyDataKey]);
    }

    [Fact]
    public void AB10535_TheBudget_DefaultsToTenMinutes_AndIsBoundFromConfiguration()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), new TenantInitializationOptions().RunningBudget);

        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TenantInitialization:RunningBudget"] = "00:20:00" });
        builder.Services.AddInitializationService<NoOpInitialization>();
        new TestInfrastructureBuilder(builder.Services).RunTenantInitializationInBackground();
        using var sp = builder.Services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<TenantInitializationOptions>>().Value;
        Assert.Equal(TimeSpan.FromMinutes(20), options.RunningBudget);
        Assert.True(options.RunInBackground);
    }

    [Fact]
    public void AB10535_RunInBackground_IsNeverTakenFromConfiguration()
    {
        // Background mode is safe only for a host whose hosted services await the pass (review app on #155).
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TenantInitialization:RunInBackground"] = "true",
            ["TenantInitialization:ProgressLogInterval"] = "00:00:30"
        });
        builder.Services.AddInitializationService<NoOpInitialization>();
        using var sp = builder.Services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<TenantInitializationOptions>>().Value;
        Assert.False(options.RunInBackground);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ProgressLogInterval);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AB10535_ACodeSetValue_WinsOverTheSection_InEitherRegistrationOrder(bool codeFirst)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TenantInitialization:RunInBackground"] = "false",
            ["TenantInitialization:RunningBudget"] = "00:20:00"
        });
        void CodeSet(IServiceCollection s) => s.Configure<TenantInitializationOptions>(o =>
        {
            o.RunInBackground = true;
            o.RunningBudget = TimeSpan.FromMinutes(3);
        });
        if (codeFirst)
        {
            CodeSet(builder.Services);
        }

        builder.Services.AddInitializationService<NoOpInitialization>();
        if (!codeFirst)
        {
            CodeSet(builder.Services);
        }

        using var sp = builder.Services.BuildServiceProvider();
        var options = sp.GetRequiredService<IOptions<TenantInitializationOptions>>().Value;

        Assert.True(options.RunInBackground);
        Assert.Equal(TimeSpan.FromMinutes(3), options.RunningBudget);
    }

    [Fact]
    public async Task AB10535_ThePositionalTimeProviderParameter_StaysTheSecond()
    {
        // Source compatibility of the packaged public type: new TenantInitializationHealthCheck(state, timeProvider).
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 7, 0, 0, TimeSpan.Zero));
        var state = new TenantInitializationState();
        state.MarkStarted(time.GetUtcNow());
        var check = new TenantInitializationHealthCheck(state, time);

        time.Advance(TimeSpan.FromMinutes(11));
        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public void AB10535_TheNotReadyMarker_IsTheOneTheReadinessEndpointMapsTo503()
    {
        Assert.Equal(ReadinessHealthCheck.NotReadyDataKey, TenantInitializationHealthCheck.NotReadyDataKey);
    }

    /// <summary>A ready-tagged check with a fixed result, like the MassTransit bus check or an adapter check.</summary>
    private sealed class FixedCheck(HealthCheckResult result) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }

    public static TheoryData<string, HttpStatusCode> ReadyStatusCases => new()
    {
        // Regression guard: a Degraded ready check WITHOUT the marker (MassTransit bus, adapter) keeps 200.
        { "degraded", HttpStatusCode.OK },
        { "not-ready", HttpStatusCode.ServiceUnavailable },
        { "unhealthy", HttpStatusCode.ServiceUnavailable },
        { "healthy", HttpStatusCode.OK }
    };

    [Theory]
    [MemberData(nameof(ReadyStatusCases))]
    public async Task AB10535_OnlyTheNotReadyMarker_TurnsADegradedReadyCheckInto503(string kind,
        HttpStatusCode expected)
    {
        var result = kind switch
        {
            "degraded" => HealthCheckResult.Degraded("bus endpoint degraded"),
            "not-ready" => ReadinessHealthCheck.NotReady("still starting"),
            "unhealthy" => HealthCheckResult.Unhealthy("down"),
            _ => HealthCheckResult.Healthy()
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWebHostAsync(new BlockingPass(entered, Task.CompletedTask), background: true,
            services => services.AddHealthChecks().AddCheck("Other", new FixedCheck(result), tags: ["ready"]));
        await app.Services.GetRequiredService<TenantInitializationState>().WhenCompleted
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(expected, (await GetAsync(app, "/healthz/ready")).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
