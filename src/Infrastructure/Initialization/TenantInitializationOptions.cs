namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     AB#10297: how <see cref="HostedInitializer" /> runs the startup initialization pass.
/// </summary>
public sealed class TenantInitializationOptions
{
    /// <summary>
    ///     <c>false</c> (default): the host awaits the whole pass before the next hosted service starts and before
    ///     Kestrel binds - the behaviour of every release before AB#10297. <c>true</c>: the pass runs in the background,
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
}
