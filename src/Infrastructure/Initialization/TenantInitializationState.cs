namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     Phase of the startup initialization pass that <see cref="HostedInitializer" /> runs (AB#10297).
/// </summary>
public enum TenantInitializationPhase
{
    /// <summary>The pass has not ended yet (or has not started).</summary>
    Running,

    /// <summary>The pass ended. Child tenants that failed are in the background retry, not here.</summary>
    Completed,

    /// <summary>
    ///     The pass failed as a whole (system tenant, distribution event hub, a service initializer that fails the
    ///     start). The host is being stopped.
    /// </summary>
    Failed
}

/// <summary>
///     AB#10297: state of the startup initialization pass (all <see cref="IAsyncInitializationService" />s: tenant
///     setup with CK model import and data migrations, distribution event hub start, deferred tenant start, service
///     initializers). Read by the readiness check (<see cref="TenantInitializationHealthCheck" />) and awaited by hosted
///     services that must not act on tenants or the bus before the pass ended (<see cref="WhenCompleted" />).
/// </summary>
/// <remarks>
///     One instance per host (singleton). Set only by <see cref="HostedInitializer" />.
/// </remarks>
public sealed class TenantInitializationState
{
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _phase = (int)TenantInitializationPhase.Running;

    /// <summary>Current phase of the pass.</summary>
    public TenantInitializationPhase Phase => (TenantInitializationPhase)_phase;

    /// <summary>When the pass started (UTC); <c>null</c> before it started.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>
    ///     Completes when the pass completed. Faults when it failed, is canceled when the host stopped before the end.
    ///     A hosted service that needs initialized tenants or a running bus awaits it before its first work.
    /// </summary>
    public Task WhenCompleted => _completed.Task;

    internal void MarkStarted(DateTimeOffset startedAt) => StartedAt = startedAt;

    internal void MarkCompleted()
    {
        _phase = (int)TenantInitializationPhase.Completed;
        _completed.TrySetResult();
    }

    internal void MarkFailed(Exception exception)
    {
        _phase = (int)TenantInitializationPhase.Failed;
        _completed.TrySetException(exception);
    }

    internal void MarkCanceled()
    {
        // Canceled leaves the phase Running: readiness stays false while the host shuts down.
        _completed.TrySetCanceled();
    }
}
