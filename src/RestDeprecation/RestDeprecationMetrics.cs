using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meshmakers.Octo.Services.RestDeprecation;

/// <summary>
///     The meter of the REST deprecation mechanism (AB#8421): <c>octo.rest.deprecated.calls</c>, the remaining calls of
///     deprecated REST operations per endpoint and client. It gates the removal of an operation (F6.2).
/// </summary>
/// <remarks>
///     <b>Labels, and what they never contain.</b> <c>endpoint</c> is the HTTP method plus the route <b>template</b>
///     (<c>GET {tenantId}/v1/users/{id}</c>), never the concrete path: the path carries tenant ids and user names.
///     <c>client_id</c> is the <c>client_id</c> claim of the authenticated caller, <c>anonymous</c> without an
///     authenticated principal; the pipeline service accounts <c>octo-pipeline-sa-{adapterRtId}</c> (adapter-bound) and
///     <c>octo-pipeline-sa-{configurationRtId}</c> (standalone, <c>PipelineServiceAccountProvisioningService.BuildClientId</c>)
///     carry an entity id in their client id and are all reported as <c>octo-pipeline-sa</c>; a standalone account with a
///     custom client id outside the prefix is reported as itself. <c>status_class</c> is <c>1xx</c> … <c>5xx</c>. No tenant, user name, <c>sub</c>,
///     parameter or token — the same rule as <c>Meshmakers.Octo.Methods</c>. The values are bounded: the endpoint set is
///     fixed in code, and after <see cref="DeprecatedCallClientId.MaxClientIds" /> distinct client ids further ones are counted as
///     <c>other</c>. The client id rules are <see cref="DeprecatedCallClientId" /> (shared with
///     <c>octo.graphql.deprecated.calls</c>).
/// </remarks>
public static class RestDeprecationMetrics
{
    /// <summary>Name of the meter; registered by <c>AddObservability()</c> in every service.</summary>
    public const string MeterName = "Meshmakers.Octo.RestDeprecation";

    /// <summary>Name of the counter.</summary>
    public const string CallsName = "octo.rest.deprecated.calls";

    internal const string EndpointTag = "endpoint";
    internal const string ClientIdTag = "client_id";
    internal const string StatusClassTag = "status_class";

    internal const string Other = DeprecatedCallClientId.Other;
    internal const string AnyMethod = "ANY";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Calls = Meter.CreateCounter<long>(CallsName,
        description: "Calls of deprecated REST operations by endpoint (method + route template), client id and status class");

    /// <summary>Counts one call of a deprecated operation.</summary>
    internal static void RecordCall(HttpContext context, Endpoint endpoint)
    {
        Calls.Add(1, new TagList
        {
            { EndpointTag, EndpointLabel(context.Request.Method, endpoint) },
            { ClientIdTag, ClientIdLabel(context.User) },
            { StatusClassTag, StatusClassLabel(context.Response.StatusCode) }
        });
    }

    /// <summary>HTTP method plus route template; the concrete path is never used.</summary>
    internal static string EndpointLabel(string requestMethod, Endpoint endpoint)
    {
        var template = (endpoint as RouteEndpoint)?.RoutePattern.RawText;
        if (string.IsNullOrEmpty(template))
        {
            // No route template to report; the display name is code, not request data.
            template = endpoint.DisplayName ?? Other;
        }
        else if (template[0] != '/')
        {
            template = "/" + template;
        }

        // An endpoint restricted to HTTP methods only matches those, so the request method is bounded. An endpoint
        // without the restriction matches any method string a caller sends, which must not become a label value.
        var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is { HttpMethods.Count: > 0 }
            ? requestMethod.ToUpperInvariant()
            : AnyMethod;

        return method + " " + template;
    }

    /// <summary>
    ///     The <c>client_id</c> claim of the authenticated caller, <c>anonymous</c> otherwise; the rules live in
    ///     <see cref="DeprecatedCallClientId" />, shared with the GraphQL deprecation counter.
    /// </summary>
    internal static string ClientIdLabel(ClaimsPrincipal? user) => DeprecatedCallClientId.Label(user);

    /// <summary><c>1xx</c> … <c>5xx</c>; anything outside 100–599 is <c>other</c>.</summary>
    internal static string StatusClassLabel(int statusCode)
    {
        return statusCode switch
        {
            >= 100 and < 200 => "1xx",
            >= 200 and < 300 => "2xx",
            >= 300 and < 400 => "3xx",
            >= 400 and < 500 => "4xx",
            >= 500 and < 600 => "5xx",
            _ => Other
        };
    }
}
