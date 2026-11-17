using Meshmakers.Octo.Services.Infrastructure.TenantGeneration;

namespace Meshmakers.Octo.Services.Infrastructure.Configuration;

/// <summary>
///     How the tenant check of <c>TenantAuthorizationMiddleware</c> treats <b>service tokens</b>
///     (client-credentials tokens, i.e. tokens without a <c>sub</c> claim).
/// </summary>
/// <remarks>
///     Before AB#5032 a service token skipped the tenant check entirely. Together with
///     <c>ValidateAudience = false</c> in the JWT options that meant every client-credentials client of
///     the authority passed the transport check for <b>every</b> tenant. Narrowing that is a breaking
///     change for whoever relies on it, so it was rolled out in two steps: first observe
///     (<see cref="LogOnly" /> — behaviour identical to before, but every foreign-tenant access is
///     logged), then enforce once the log had been evaluated.
///     <para>
///         <b>The default is <see cref="Enforce" /> as of AB#5077.</b> The staged rollout has served
///         its purpose: identity stamps <c>tenant_id</c> on every client-credentials token
///         (AB#5032), the no-<c>acr_values</c> fall-back that made the claim guessable is refused for
///         mirrored clients (AB#5058), and the caller inventory found every production caller passing
///         <c>acr_values</c> — only an SDK sample and a documentation <c>curl</c> recipe omit it,
///         both on ordinary unmirrored clients. An observing default now only postpones the
///         protection.
///     </para>
///     <para>
///         🔴 What still breaks at <b>run time</b> and nowhere else: a client-credentials login that
///         omits <c>acr_values</c> gets <c>tenant_id</c> = the system tenant, and the parent-tenant
///         administration rule deliberately never widens a service token — so such a caller is
///         refused on every child-tenant route. Set <c>…__SERVICETOKENENFORCEMENT=LogOnly</c> on an
///         environment that still needs the inventory; the option exists precisely so this does not
///         require a release.
///     </para>
/// </remarks>
public enum ServiceTokenTenantEnforcementMode
{
    /// <summary>
    ///     Pre-AB#5032 behaviour with no logging at all: a service token is never checked against the
    ///     route tenant. Only useful to silence the audit log in an environment that is known to be
    ///     mixed and cannot be cleaned up yet.
    /// </summary>
    Disabled = 0,

    /// <summary>
    ///     Behaviourally identical to <see cref="Disabled" /> — every request is let
    ///     through — but a service token that addresses a tenant it was not issued for is logged as a
    ///     warning naming the client id, the route tenant and the token tenant. This is the consumer
    ///     inventory an operator needs before switching to <see cref="Enforce" />.
    /// </summary>
    LogOnly = 1,

    /// <summary>
    ///     A service token may only address the tenant it was issued for (<c>tenant_id</c> claim), or a
    ///     tenant it is explicitly allowed to cross into via
    ///     <see cref="TenantAuthorizationOptions.CrossTenantServiceClientIds" />. Everything else is
    ///     refused with <c>403 Forbidden</c> — including a service token that carries no
    ///     <c>tenant_id</c> claim at all, because such a token cannot be attributed to a tenant
    ///     (fail closed).
    /// </summary>
    Enforce = 2
}

/// <summary>
///     How the tenant check of <c>TenantAuthorizationMiddleware</c> treats <b>user tokens</b>
///     (tokens carrying a <c>sub</c> claim).
/// </summary>
/// <remarks>
///     <para>
///         The user path had no staging at all until AB#5054, because it was believed to have been
///         live everywhere since AB#5032. It was not: the middleware only looks at a principal whose
///         <c>Identity.AuthenticationType</c> reads <c>"Bearer"</c>, and that label comes from
///         <c>TokenValidationParameters.AuthenticationType</c>, which the JWT handler leaves at the
///         framework default <c>"AuthenticationTypes.Federation"</c> unless a host sets it. Only
///         octo-mcp-service ever did. So in identity, communication-controller, asset-repo, bot and
///         ai-services the check has never run on a single request, and switching the label on flips
///         the user path from "never checked" to "always refused" in one step — for the most-used
///         API on the platform.
///     </para>
///     <para>
///         Hence the same two-step rollout the service path already has: first observe
///         (<see cref="LogOnly" />), then enforce. The default is <see cref="Enforce" /> so that a
///         host where the check is genuinely live today (octo-mcp-service) is not weakened by this
///         option existing, and so that a host that never opts down is closed rather than open. The
///         zero value is the enforcing one on purpose: a default-constructed options object must
///         never be the permissive one.
///     </para>
/// </remarks>
public enum UserTokenTenantEnforcementMode
{
    /// <summary>
    ///     <b>Default.</b> A user token may only address the tenant it was issued for
    ///     (<c>tenant_id</c> claim). Everything else is refused with <c>403 Forbidden</c> —
    ///     including a user token that carries no <c>tenant_id</c> claim at all, which cannot be
    ///     attributed to a tenant (fail closed). <c>allowed_tenants</c> is deliberately not
    ///     consulted: it is a tenant-<i>selection</i> hint, not an API authorization.
    /// </summary>
    Enforce = 0,

    /// <summary>
    ///     Migration mode. Request outcomes are identical to a host whose gate never ran, but every
    ///     access an enforcing run would refuse is logged as a warning naming the subject, the
    ///     client id, the token tenant and the route tenant. That log is the consumer inventory an
    ///     operator needs before switching an environment to <see cref="Enforce" />.
    /// </summary>
    /// <remarks>
    ///     There is deliberately no third "off" value. <see cref="LogOnly" /> already changes no
    ///     request outcome, so a silent mode would only buy the ability to hide the inventory.
    /// </remarks>
    LogOnly = 1
}

/// <summary>
///     Configuration of <c>TenantAuthorizationMiddleware</c> (AB#5032, AB#5054).
/// </summary>
/// <remarks>
///     Bind with <c>services.AddOctoTenantAuthorization(configuration)</c>. Without any registration the
///     defaults apply, and since AB#5077 those enforce on <b>both</b> paths — a host that never wires
///     the options is closed, not open, but its environment can then no longer opt down either,
///     because the environment variable is inert without the binding.
/// </remarks>
public class TenantAuthorizationOptions
{
    /// <summary>
    ///     Configuration section this class binds to (<c>OCTO_TENANTAUTHORIZATION__…</c>).
    /// </summary>
    public const string SectionName = "TenantAuthorization";

    /// <summary>
    ///     How service tokens (no <c>sub</c> claim) are treated. Defaults to
    ///     <see cref="ServiceTokenTenantEnforcementMode.Enforce" /> since AB#5077 — a service token may
    ///     address only the tenant it was issued for. Opt an environment down to
    ///     <see cref="ServiceTokenTenantEnforcementMode.LogOnly" /> while its consumer inventory is
    ///     still being collected.
    /// </summary>
    /// <remarks>
    ///     🔴 Note the asymmetry with the enum's zero value, which is
    ///     <see cref="ServiceTokenTenantEnforcementMode.Disabled" />: anything that reaches the
    ///     middleware with a default-constructed enum rather than through this options object gets the
    ///     most permissive mode, not this default. Bind the options; never hand the middleware a bare
    ///     <c>default</c>.
    /// </remarks>
    public ServiceTokenTenantEnforcementMode ServiceTokenEnforcement { get; set; } =
        ServiceTokenTenantEnforcementMode.Enforce;

    /// <summary>
    ///     How user tokens (with a <c>sub</c> claim) are treated (AB#5054). Defaults to
    ///     <see cref="UserTokenTenantEnforcementMode.Enforce" />, i.e. the behaviour of every host
    ///     where the check actually runs today — this option can only ever be used to <i>loosen</i>
    ///     a specific host during its migration, never to silently leave one unprotected.
    /// </summary>
    public UserTokenTenantEnforcementMode UserTokenEnforcement { get; set; } =
        UserTokenTenantEnforcementMode.Enforce;

    /// <summary>
    ///     How long a resolved parent/child answer is reused before the hierarchy is read again
    ///     (AB#5060). Defaults to 60 seconds; <see cref="TimeSpan.Zero" /> disables caching.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Used by the parent-tenant rule: on an endpoint marked
    ///         <c>[AllowParentTenantAdministration]</c> a <b>user</b> token may also address a tenant
    ///         below its own. That check sits in the request path, so one hierarchy read per request
    ///         is not acceptable. 60 s is the same order as the data-permission resolver's TTL and
    ///         bounds the two windows that matter: a newly created child tenant is unreachable by its
    ///         parent for at most one TTL, and a tenant that was moved or deleted keeps being
    ///         reachable for at most one TTL. Negative answers are cached as well — the denial path is
    ///         the attacker-controllable one, so an uncached "no" would turn every 403 into a database
    ///         round trip.
    ///     </para>
    ///     <para>
    ///         There is deliberately <b>no</b> option that switches the parent-tenant rule on or off
    ///         globally. Its scope is the set of endpoints that carry the marker attribute, decided in
    ///         code where the operation is; a global flag could only either break exactly those
    ///         endpoints or — the dangerous direction — be turned into the blanket rule this was
    ///         designed not to be.
    ///     </para>
    /// </remarks>
    public TimeSpan TenantHierarchyCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     How the tenant generation check treats an access token whose <c>tenant_gen</c> claim is missing or names an
    ///     earlier tenant with the same id (AB#8999, security item AB#8970). Defaults to
    ///     <see cref="TenantGenerationEnforcementMode.LogOnly" /> in this release: outcomes unchanged, <c>missing</c> and
    ///     <c>mismatch</c> logged and counted (<c>octo.tenant_auth.generation_checks</c>). The switch to
    ///     <see cref="TenantGenerationEnforcementMode.Enforce" /> per environment follows the plan of AB#9000.
    /// </summary>
    /// <remarks>
    ///     Applies to <c>TenantAuthorizationMiddleware</c>, the CK method caller checks (bus host and in-process
    ///     transport) and identity's grants (AB#9017), so one value per environment switches them together. Env
    ///     <c>OCTO_TenantAuthorization__TenantGenerationEnforcement</c>.
    /// </remarks>
    public TenantGenerationEnforcementMode TenantGenerationEnforcement { get; set; } =
        TenantGenerationEnforcementMode.LogOnly;

    /// <summary>
    ///     How long the current generation of a tenant (also "no generation") is reused before the lifecycle record is
    ///     read again (AB#8999). Default 30 s; <see cref="TimeSpan.Zero" /> disables caching.
    /// </summary>
    /// <remarks>
    ///     🔴 Must stay below the delete tombstone time (about 90 s): a deleted tenant id can only be created again after
    ///     the settle sweep removed the tombstone, so a TTL below that guarantees that no cached generation of the deleted
    ///     tenant survives into the recreated one on an instance that missed the tenant events.
    /// </remarks>
    public TimeSpan TenantGenerationCacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Service clients that genuinely fan out across tenants with a single token and are therefore exempt
    ///     from the tenant match. Every entry is an <b>(issuer tenant, client id)</b> pair: it matches a token
    ///     only when the token's <c>client_id</c> and its <c>tenant_id</c> (the tenant the token was issued
    ///     for) both match.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Entry forms:
    ///         <list type="bullet">
    ///             <item><c>client-id</c> - issued for the system tenant (<see cref="SystemTenantId" />).</item>
    ///             <item><c>issuer-tenant/client-id</c> - issued for <c>issuer-tenant</c>.</item>
    ///             <item><c>issuer-tenant/client-prefix*</c> - a client id prefix, for client families whose ids
    ///             carry a generated suffix. Only with an explicit issuer tenant.</item>
    ///         </list>
    ///         The client id is compared case-insensitively, the issuer tenant case-insensitively like every
    ///         tenant id. An entry the rules do not allow never matches: <c>*</c> as the issuer tenant, a pattern
    ///         without an explicit issuer tenant (<c>octo-worker-*</c>, a lone <c>*</c>), more than one <c>/</c>, an empty part. A token
    ///         without <c>tenant_id</c> matches no entry, because its issuer cannot be proven.
    ///     </para>
    ///     <para>
    ///         Why the issuer: client ids are unique only within one tenant. Matched by <c>client_id</c> alone, a
    ///         tenant administrator could create a client with a listed id in their own tenant and its token
    ///         would pass every other tenant's gate.
    ///     </para>
    ///     <para>
    ///         <b>Expected to stay empty.</b> The two consumers this exemption was believed to exist
    ///         for both mint <i>tenant-bound</i> tokens (<c>acr_values=tenant:{tenantId}</c>) and cache
    ///         them per tenant: the AI adapter worker (<c>octo-ai-services</c> <c>McpTokenIssuer</c>,
    ///         one token per session tenant, used against <c>/{tenantId}/mcp</c>) and the mesh adapter
    ///         (<c>ServiceAccountTokenService</c>, tenant from its own
    ///         <c>ServiceAccountConfiguration</c>). Once identity stamps <c>tenant_id</c> they pass the
    ///         match on their own. The <c>tenant_id</c> match is the mechanism; this list is only the
    ///         escape hatch.
    ///     </para>
    ///     <para>
    ///         Deliberately configuration, not a hard-coded list: the set differs per environment, and
    ///         a hard-coded list would have to be released to be changed.
    ///     </para>
    ///     <para>
    ///         🔴 Never list the per-tenant pipeline service accounts here — they are provisioned one
    ///         per adapter <i>inside</i> one tenant and must stay bound to it. And never use this list
    ///         as a migration aid: an entry is a permanent hole, whereas
    ///         <see cref="ServiceTokenTenantEnforcementMode.LogOnly" /> is the migration mode.
    ///     </para>
    /// </remarks>
    public IList<string> CrossTenantServiceClientIds { get; set; } = new List<string>();

    /// <summary>
    ///     The system tenant: the issuer of a <see cref="CrossTenantServiceClientIds" /> entry that names no issuer
    ///     tenant. Filled from <c>OctoSystemConfiguration.SystemTenantId</c> by
    ///     <see cref="TenantAuthorizationSystemTenantConfigurator" /> when <c>TenantAuthorization:SystemTenantId</c> is not set;
    ///     a configured value wins. Empty means
    ///     entries without an issuer tenant match nothing.
    /// </summary>
    public string? SystemTenantId { get; set; }

    /// <summary>
    ///     Returns <c>true</c> when a service token of <paramref name="clientId" /> issued for
    ///     <paramref name="issuerTenantId" /> (its <c>tenant_id</c> claim) matches an entry of
    ///     <see cref="CrossTenantServiceClientIds" />. <c>false</c> without a client id or without an issuer tenant.
    /// </summary>
    /// <param name="clientId">The token's <c>client_id</c> claim.</param>
    /// <param name="issuerTenantId">The token's <c>tenant_id</c> claim.</param>
    public bool IsCrossTenantServiceClient(string? clientId, string? issuerTenantId)
    {
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrWhiteSpace(issuerTenantId))
        {
            return false;
        }

        foreach (var entry in CrossTenantServiceClientIds)
        {
            if (!TryParseEntry(entry, out var entryIssuer, out var clientPattern, out var isPrefix))
            {
                continue;
            }

            if (!string.Equals(entryIssuer, issuerTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (isPrefix
                    ? clientId.StartsWith(clientPattern, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(clientPattern, clientId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     <b>Legacy, issuer-blind:</b> returns <c>true</c> when <paramref name="clientId" /> equals an entry of
    ///     <see cref="CrossTenantServiceClientIds" /> or matches its trailing <c>*</c> prefix pattern, compared
    ///     case-insensitively, <b>without</b> looking at the tenant that issued the token. Entries with an issuer tenant
    ///     (<c>issuer-tenant/client-id</c>) never match here.
    /// </summary>
    /// <remarks>
    ///     Kept unchanged only so that hosts built against the earlier package keep compiling and keep their tests
    ///     green; it carries no <see cref="ObsoleteAttribute" /> because those hosts build with warnings as errors. New code
    ///     and every path of this package call <see cref="IsCrossTenantServiceClient(string?, string?)" />. The remaining
    ///     callers move to the two-argument overload in follow-up changes, after which this overload fails closed or is
    ///     removed. It reopens the issuer-blind match only on those callers' paths, and only for entries that are
    ///     configured, which are expected to stay empty.
    /// </remarks>
    /// <param name="clientId">The token's <c>client_id</c> claim.</param>
    public bool IsCrossTenantServiceClient(string? clientId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        foreach (var entry in CrossTenantServiceClientIds)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var pattern = entry.Trim();
            if (pattern.EndsWith('*'))
            {
                var prefix = pattern[..^1];
                if (prefix.Length == 0 ||
                    clientId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (string.Equals(pattern, clientId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Splits one <see cref="CrossTenantServiceClientIds" /> entry into issuer tenant and client pattern. Returns
    ///     <c>false</c> for an entry that must never match (see the remarks there).
    /// </summary>
    private bool TryParseEntry(string? entry, out string issuer, out string clientPattern, out bool isPrefix)
    {
        issuer = clientPattern = string.Empty;
        isPrefix = false;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var text = entry.Trim();
        var separator = text.IndexOf('/');
        var explicitIssuer = separator >= 0;
        issuer = explicitIssuer ? text[..separator].Trim() : SystemTenantId?.Trim() ?? string.Empty;
        clientPattern = explicitIssuer ? text[(separator + 1)..].Trim() : text;

        if (clientPattern.EndsWith('*'))
        {
            isPrefix = true;
            clientPattern = clientPattern[..^1];
            if (!explicitIssuer)
            {
                return false;
            }
        }

        return issuer.Length > 0 && !issuer.Contains('*') && clientPattern.Length > 0 && !clientPattern.Contains('*') &&
               !clientPattern.Contains('/');
    }
}
