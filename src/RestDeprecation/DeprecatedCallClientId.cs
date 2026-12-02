using System.Collections.Concurrent;
using System.Security.Claims;

namespace Meshmakers.Octo.Services.RestDeprecation;

/// <summary>
///     The <c>client_id</c> label of the deprecated-call counters: <c>octo.rest.deprecated.calls</c> and the
///     asset repository's <c>octo.graphql.deprecated.calls</c>. One implementation, so the two counters
///     cannot drift apart.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item>The <c>client_id</c> claim of the authenticated caller (validated token); <see cref="Anonymous" />
///             without an authenticated principal or without the claim.</item>
///         <item>Every client id starting with <see cref="PipelineServiceAccountPrefix" /> (case-insensitive) is
///             <see cref="PipelineServiceAccountLabel" />: the pipeline service accounts carry a runtime id, which is
///             entity data and unbounded. Checked before the length check and the cap, so they take no cap slot.</item>
///         <item>Longer than <see cref="MaxClientIdLength" /> characters, or a new id after
///             <see cref="MaxClientIds" /> distinct ids per process: <see cref="Other" />. The set of known ids is
///             shared by every counter that uses this label.</item>
///     </list>
///     Never a tenant, user name, <c>sub</c> or token.
/// </remarks>
public static class DeprecatedCallClientId
{
    /// <summary>Label value without an authenticated caller or without a <c>client_id</c> claim.</summary>
    public const string Anonymous = "anonymous";

    /// <summary>Label value for ids beyond the cap or the length limit.</summary>
    public const string Other = "other";

    /// <summary>The claim read from the validated token.</summary>
    public const string ClientIdClaim = "client_id";

    /// <summary>
    ///     Prefix of the pipeline service accounts (<c>octo-pipeline-sa-{adapterRtId}</c> or, standalone,
    ///     <c>octo-pipeline-sa-{configurationRtId}</c>). Custom client ids outside the prefix are not matched.
    /// </summary>
    public const string PipelineServiceAccountPrefix = "octo-pipeline-sa-";

    /// <summary>Label value of every pipeline service account.</summary>
    public const string PipelineServiceAccountLabel = "octo-pipeline-sa";

    /// <summary>Upper bound of distinct client id label values per process.</summary>
    public const int MaxClientIds = 1000;

    /// <summary>Longest client id reported as itself; longer values are reported as <see cref="Other" />.</summary>
    public const int MaxClientIdLength = 200;

    private static readonly KnownClientIds Shared = new();

    /// <summary>The bounded <c>client_id</c> label of the caller.</summary>
    /// <param name="user">The authenticated principal of the request (validated token), or <c>null</c>.</param>
    public static string Label(ClaimsPrincipal? user) => Label(user, Shared);

    /// <summary>The label with an own set of known ids (tests of the cap, without touching the process-wide set).</summary>
    internal static string Label(ClaimsPrincipal? user, KnownClientIds knownClientIds)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return Anonymous;
        }

        var clientId = user.FindFirst(ClientIdClaim)?.Value;
        if (string.IsNullOrEmpty(clientId))
        {
            return Anonymous;
        }

        // Before the length check and the cap: the entity id must never reach the label, and the accounts use no cap slot.
        if (clientId.StartsWith(PipelineServiceAccountPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return PipelineServiceAccountLabel;
        }

        if (clientId.Length > MaxClientIdLength)
        {
            return Other;
        }

        return knownClientIds.Admit(clientId) ? clientId : Other;
    }

    /// <summary>The distinct client ids reported as themselves, bounded by <see cref="MaxClientIds" />.</summary>
    internal sealed class KnownClientIds
    {
        private readonly ConcurrentDictionary<string, byte> _ids = new(StringComparer.Ordinal);

        /// <summary><c>true</c> when the id is known or one more fits under the cap (and is now known).</summary>
        public bool Admit(string clientId)
        {
            if (_ids.ContainsKey(clientId))
            {
                return true;
            }

            // not atomic against a burst; the bound holds up to the number of racing threads, which is fine for a
            // safety valve
            if (_ids.Count >= MaxClientIds)
            {
                return false;
            }

            _ids.TryAdd(clientId, 0);
            return true;
        }
    }
}
