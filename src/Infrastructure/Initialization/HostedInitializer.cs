using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     Runs every <see cref="IAsyncInitializationService" /> in <see cref="IAsyncInitializationService.Order" /> (the
///     startup initialization pass) and records its outcome in <see cref="TenantInitializationState" />.
/// </summary>
/// <remarks>
///     <para>
///         Default: <see cref="StartAsync" /> awaits the pass. Hosted services start one after the other and Kestrel
///         binds only after all of them, so the port stays closed for the whole pass.
///     </para>
///     <para>
///         With <see cref="TenantInitializationOptions.RunInBackground" />: <see cref="StartAsync" /> starts the
///         pass and returns at once, so Kestrel binds and the startup/liveness probes pass while per-tenant CK model
///         upgrades run (on a test cluster ~10 min of upgrades: the pod was killed by its startup probe and the
///         release failed). <see cref="TenantInitializationHealthCheck" /> keeps readiness false until the pass ended. A
///         failure of the pass as a whole (it used to fail the host start) logs Critical, sets exit code 1 and stops the
///         host. While the pass runs a progress line is logged every
///         <see cref="TenantInitializationOptions.ProgressLogInterval" />.
///     </para>
/// </remarks>
internal class HostedInitializer : IHostedService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly TenantInitializationState _state;
    private readonly TenantInitializationOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stopping = new();
    private FailedTenantRetryLoop? _retryLoop;
    private Task? _backgroundPass;
    private CancellationTokenRegistration _applicationStopping;
    private IHostApplicationLifetime? _lifetime;

    public HostedInitializer(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        // Optional, so hosts and tests that build the initializer without AddInitializationService keep working.
        _state = serviceProvider.GetService<TenantInitializationState>() ?? new TenantInitializationState();
        _options = serviceProvider.GetService<IOptions<TenantInitializationOptions>>()?.Value ??
                   new TenantInitializationOptions();
        _logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<HostedInitializer>() ??
                  NullLogger<HostedInitializer>.Instance;
        _timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    /// <summary>The background pass, <c>null</c> when the pass runs in <see cref="StartAsync" /> (tests).</summary>
    internal Task? BackgroundPass => _backgroundPass;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // AB#7271: the retry of failed tenant setups must run while the startup pass below is still busy with
        // other tenants. Hosted services start sequentially, so a separate BackgroundService would only start
        // after this method returned. Only present when the service uses AddOctoServiceInfrastructure.
        _retryLoop = _serviceProvider.GetService<FailedTenantRetryLoop>();
        _retryLoop?.Start();

        _state.MarkStarted(_timeProvider.GetUtcNow());

        if (!_options.RunInBackground)
        {
            try
            {
                await RunPassAsync().ConfigureAwait(false);
                _state.MarkCompleted();
            }
            catch (Exception ex)
            {
                _state.MarkFailed(ex);
                // A failed start (e.g. the system tenant, fail-fast by design) gets no StopAsync call from the host.
                await StopRetryLoopAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }

            return;
        }

        _logger.LogInformation(
            "Tenant initialization runs in the background; the service is live now and becomes ready when it completed");
        // The host fires ApplicationStopping before it stops the hosted services in reverse order, so this initializer's
        // StopAsync comes last. A pass that ends because of that shutdown (services it depends on stop first, waits end
        // on ApplicationStopping) is a shutdown, not a pass failure: no Critical line, no exit code 1, and readiness
        // never turns healthy on the stopping host.
        _lifetime = _serviceProvider.GetService<IHostApplicationLifetime>();
        if (_lifetime is not null)
        {
            _applicationStopping = _lifetime.ApplicationStopping.Register(MarkStopping);
        }

        _backgroundPass = Task.Run(RunInBackgroundAsync, CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _applicationStopping.DisposeAsync().ConfigureAwait(false);
        var pass = _backgroundPass;
        if (pass is not null)
        {
            // Cancel the outcome before the stop signal: a pass that ends in between stays Running (first outcome wins).
            _state.MarkCanceled();
        }

        await _stopping.CancelAsync().ConfigureAwait(false);

        if (pass is { IsCompleted: false })
        {
            // Shutdown during the pass: wait for it only up to the host's shutdown deadline. The initialization
            // services take no token, so a tenant upgrade in flight is not interrupted here; it ends with the process.
            _logger.LogWarning("The service stops while the tenant initialization pass is still running");
            try
            {
                await pass.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // host deadline reached
            }
        }

        await StopRetryLoopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     The host stops. Read directly, not only through <see cref="MarkStopping" />: the token runs its callbacks
    ///     last-registered-first, so a wait inside the pass that ends on ApplicationStopping can continue inline into
    ///     the catch before <see cref="MarkStopping" /> ran.
    /// </summary>
    private bool IsStopping =>
        _stopping.IsCancellationRequested || _lifetime?.ApplicationStopping.IsCancellationRequested == true;

    private void MarkStopping()
    {
        // Outcome first, then the signal (same order as StopAsync). A pass that already completed or failed keeps
        // its outcome.
        _state.MarkCanceled();
        _stopping.Cancel();
    }

    private async Task RunInBackgroundAsync()
    {
        var startedAt = _timeProvider.GetTimestamp();
        ITimer? progress = null;
        try
        {
            // Inside the try: a timer that cannot be created must fail the pass visibly, not leave it Running forever.
            progress = StartProgressLog(startedAt);
            await RunPassAsync().ConfigureAwait(false);
            if (IsStopping)
            {
                _state.MarkCanceled();
            }

            if (!_state.MarkCompleted())
            {
                // The shutdown canceled the pass first: readiness stays false on the stopping host.
                _logger.LogInformation("Tenant initialization pass completed in {DurationMs} ms during shutdown",
                    (long)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds);
                return;
            }

            _logger.LogInformation("Tenant initialization pass completed in {DurationMs} ms; the service is ready",
                (long)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            // Read the shutdown state BEFORE publishing the failure: a consumer awaiting WhenCompleted may stop the
            // host as soon as it faults, and that shutdown must not swallow the Critical line and exit code 1.
            var stoppingAtFailure = IsStopping;
            if (!_state.MarkFailed(ex) || stoppingAtFailure)
            {
                _logger.LogWarning(ex, "Tenant initialization pass ended with an error during shutdown");
                return;
            }

            // Same outcome as a failed host start before this change: the process ends with a non-zero exit code, so
            // Kubernetes restarts it and the failure is visible - never a pod that is live but silently never ready.
            _logger.LogCritical(ex,
                "Tenant initialization pass failed after {DurationMs} ms; stopping the service with exit code 1",
                (long)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds);
            // StopApplication first and without waiting for the retry loop: a running retry tick (serial tenant
            // setups without a token) could hold the restart for minutes, or forever when a retry hangs. The host
            // calls StopAsync, which stops the loop within the host's shutdown deadline.
            Environment.ExitCode = 1;
            _serviceProvider.GetService<IHostApplicationLifetime>()?.StopApplication();
        }
        finally
        {
            progress?.Dispose();
        }
    }

    private ITimer? StartProgressLog(long startedAt)
    {
        var interval = _options.ProgressLogInterval;
        if (interval <= TimeSpan.Zero)
        {
            return null;
        }

        return _timeProvider.CreateTimer(_ =>
        {
            if (_state.Phase == TenantInitializationPhase.Running && !_stopping.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Tenant initialization pass still running after {ElapsedSeconds:F0} s; the service is not ready yet",
                    _timeProvider.GetElapsedTime(startedAt).TotalSeconds);
            }
        }, null, interval, interval);
    }

    private async Task RunPassAsync()
    {
        var errors = new List<Exception>();

        //a scope is required to be able to request scoped services.
        using var scope = _serviceProvider.CreateScope();
        var services = scope.ServiceProvider.GetServices<IAsyncInitializationService>();

        foreach (var asyncInitializationService in services.OrderBy(s => s.Order))
        {
            try
            {
                await asyncInitializationService.InitializeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        if (errors.Any())
        {
            throw new AggregateException(errors);
        }
    }

    private async Task StopRetryLoopAsync(CancellationToken cancellationToken)
    {
        var loop = Interlocked.Exchange(ref _retryLoop, null);
        if (loop is not null)
        {
            await loop.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
