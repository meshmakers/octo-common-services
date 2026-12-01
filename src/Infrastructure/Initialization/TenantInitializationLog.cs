using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Services.Infrastructure.Initialization;

/// <summary>
///     AB#10297: the one log line per tenant and step of the startup initialization pass, with its duration. The
///     template is fixed so a log query can find every line (Dash0: body contains
///     <c>Tenant initialization step</c>; attributes <c>Step</c>, <c>TenantId</c>, <c>Outcome</c>, <c>DurationMs</c>).
/// </summary>
internal static class TenantInitializationLog
{
    /// <summary>Setup: CK model import, CK model data migrations, infrastructure migrations, identity data.</summary>
    public const string SetupStep = "setup";

    /// <summary>Tenant start (deferred start after the bus is available), incl. service-managed blueprint roll-forward.</summary>
    public const string StartStep = "start";

    private const string Template =
        "Tenant initialization step {Step} for tenant '{TenantId}' {Outcome} in {DurationMs} ms";

    public static void Succeeded(ILogger logger, string step, string tenantId, TimeSpan duration)
    {
        logger.LogInformation(Template, step, tenantId, "succeeded", (long)duration.TotalMilliseconds);
    }

    /// <remarks>Without the exception: the caller logs it in its own line next to this one.</remarks>
    public static void Failed(ILogger logger, string step, string tenantId, TimeSpan duration)
    {
        logger.LogError(Template, step, tenantId, "failed", (long)duration.TotalMilliseconds);
    }
}
