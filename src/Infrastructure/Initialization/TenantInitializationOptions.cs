namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     How <see cref="HostedInitializer" /> runs the startup initialization pass.
/// </summary>
public sealed class TenantInitializationOptions
{
    /// <summary>Configuration section the options are bound from.</summary>
    public const string SectionName = "TenantInitialization";

    /// <summary>
    ///     <c>false</c> (default): the host awaits the whole pass before the next hosted service starts and before
    ///     Kestrel binds - the behaviour of every earlier release. <c>true</c>: the pass runs in the background,
    ///     Kestrel binds at once (<c>/healthz/live</c> answers), <c>/healthz/ready</c> stays 503 until the pass ended.
    ///     Set it only for a host whose hosted services registered after <see cref="HostedInitializer" /> await
    ///     <see cref="TenantInitializationState.WhenCompleted" /> (or need no initialized tenant); set it with
    ///     <c>RunTenantInitializationInBackground()</c>.
    /// </summary>
    public bool RunInBackground { get; set; }

    /// <summary>
    ///     Interval of the progress log line while a background pass runs (default 60 s), so a pass that hangs shows in
    ///     the logs.
    /// </summary>
    public TimeSpan ProgressLogInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     How long the pass may run before the readiness check <see cref="TenantInitializationHealthCheck" /> reports it
    ///     as an error (default 10 minutes). Within the budget a running pass is the normal start-up state: readiness
    ///     answers 503 and the check is logged at Warning. Beyond it, and after a failed pass, the check is Unhealthy and
    ///     logged at Error on every readiness probe. <see cref="TimeSpan.Zero" /> or less turns the budget off (a running
    ///     pass is never an error). Configuration: <c>TenantInitialization:RunningBudget</c> (environment variable
    ///     <c>OCTO_TenantInitialization__RunningBudget</c>, e.g. <c>00:20:00</c>).
    /// </summary>
    public TimeSpan RunningBudget { get; set; } = TimeSpan.FromMinutes(10);
}
