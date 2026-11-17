using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Services.Infrastructure.Configuration;

/// <summary>
///     Fills <see cref="TenantAuthorizationOptions.SystemTenantId" /> from <see cref="OctoSystemConfiguration.SystemTenantId" />
///     when the configuration does not set it, so a <see cref="TenantAuthorizationOptions.CrossTenantServiceClientIds" />
///     entry without an issuer tenant is bound to the system tenant of this installation.
/// </summary>
public sealed class TenantAuthorizationSystemTenantConfigurator(IOptions<OctoSystemConfiguration> systemConfiguration)
    : IPostConfigureOptions<TenantAuthorizationOptions>
{
    /// <inheritdoc />
    public void PostConfigure(string? name, TenantAuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.SystemTenantId))
        {
            options.SystemTenantId = systemConfiguration.Value.SystemTenantId;
        }
    }
}
