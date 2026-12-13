using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Middleware;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Services.Methods.Authorization;

/// <summary>
///     The caller-tenant check of a CK method call as one public step (AB#8776): the rule of <c>CkMethodCallerTenantRule</c>
///     (AB#8711) and the refusal the in-process transport answers. A host that does work before the invocation pipeline (the
///     method gateway of the asset repository: role check, target load, parameter validation) runs it <b>first</b>, so a token
///     of another tenant gets <c>METHOD_FORBIDDEN</c> with <c>reason = tenant-not-allowed</c> and never an answer that tells
///     whether a target exists or which check failed.
/// </summary>
public static class CkMethodCallerTenantCheck
{
    /// <summary>
    ///     The check with the parent-tenant administration rule (<see cref="CkParentTenantAdministrationMethods" />): like
    ///     <see cref="IsRefused" />, but a user token issued for a parent tenant may call a method of the closed list on a
    ///     registered child tenant (<see cref="ITenantHierarchyReader.IsChildTenantAsync" />, fail-closed). Hosts that know the
    ///     method id of the call use this one; without <paramref name="hierarchyReader" /> it decides exactly like
    ///     <see cref="IsRefused" />.
    /// </summary>
    /// <param name="principal">The caller.</param>
    /// <param name="callTenantId">The tenant of the call (route tenant).</param>
    /// <param name="methodId">The method id, named in the refusal and matched against the closed list.</param>
    /// <param name="tenantOptions">The cross-tenant allow-list of service clients.</param>
    /// <param name="hierarchyReader">The cached tenant hierarchy; <c>null</c> = no parent-tenant rule.</param>
    /// <param name="logger">Logs a parent-tenant grant at Information; <c>null</c> = not logged.</param>
    /// <param name="transport">Names the place of the check in the grant log.</param>
    public static ValueTask<CkMethodCallerTenantCheckResult> CheckAsync(CkMethodPrincipal? principal,
        string callTenantId, string methodId, TenantAuthorizationOptions tenantOptions,
        ITenantHierarchyReader? hierarchyReader, ILogger? logger, string transport) =>
        CheckAsync(principal, callTenantId, methodId, null, tenantOptions, hierarchyReader, logger, transport, null);

    /// <summary>
    ///     The check with the parent-tenant administration rule for a host that knows the CK definition of the called method:
    ///     the method opts in when <paramref name="definition" /> declares <c>authorization.allowParentTenantAdministration</c>
    ///     (or, during the transition, when it is on <see cref="CkParentTenantAdministrationMethods" />). Otherwise as
    ///     <see cref="CheckAsync(CkMethodPrincipal?, string, string, TenantAuthorizationOptions, ITenantHierarchyReader?, ILogger?, string)" />.
    /// </summary>
    /// <param name="principal">The caller.</param>
    /// <param name="callTenantId">The tenant of the call (route tenant).</param>
    /// <param name="methodId">The method id, named in the refusal.</param>
    /// <param name="definition">The definition of the called method from the call tenant's CK cache; <c>null</c> = unknown.</param>
    /// <param name="tenantOptions">The cross-tenant allow-list of service clients.</param>
    /// <param name="hierarchyReader">The cached tenant hierarchy; <c>null</c> = no parent-tenant rule.</param>
    /// <param name="logger">
    ///     Writes the grant line when the caller records <see cref="CkMethodCallerTenantCheckResult.ParentTenantGrant" />;
    ///     <c>null</c> = not logged.
    /// </param>
    /// <param name="transport">Names the place of the check in the grant log.</param>
    /// <param name="metrics">
    ///     Counts the grant when the caller records it; pass it only where the call is executed, so a call counts once.
    /// </param>
    public static async ValueTask<CkMethodCallerTenantCheckResult> CheckAsync(CkMethodPrincipal? principal,
        string callTenantId, string methodId, CkMethodDto? definition, TenantAuthorizationOptions tenantOptions,
        ITenantHierarchyReader? hierarchyReader, ILogger? logger, string transport, TenantAuthorizationMetrics? metrics)
    {
        ArgumentNullException.ThrowIfNull(tenantOptions);
        if (principal is not { IsFromAccessToken: true })
        {
            return CkMethodCallerTenantCheckResult.Allow(nameof(CkMethodCallerTenantVerdict.Allowed), null);
        }

        // the client of a user token sits in TokenClientId (ClientId stays null for users); the grant names it for users
        var clientId = principal.TokenClientId ?? principal.ClientId;
        var optsIn = CkParentTenantAdministrationMethods.IsOptedIn(methodId, definition);
        var result = await CkMethodCallerTenantRule.EvaluateAsync(principal.SubjectId, clientId, principal.TokenTenantId,
                callTenantId, methodId, optsIn, tenantOptions, hierarchyReader, logger)
            .ConfigureAwait(false);
        if (!result.IsAllowed())
        {
            return CkMethodCallerTenantCheckResult.Refuse(Refusal(result, methodId, optsIn), result.ToString());
        }

        // AB#10955: the grant is recorded by the caller only once every later check allowed the call
        var grant = result == CkMethodCallerTenantVerdict.AllowedAsParentTenantAdministrator
            ? new CkMethodParentTenantGrant(logger, metrics, clientId, principal.TokenTenantId, methodId, callTenantId,
                transport)
            : null;
        return CkMethodCallerTenantCheckResult.Allow(result.ToString(), grant);
    }

    /// <summary>
    ///     <c>true</c> when the caller token may not act in <paramref name="callTenantId" />; <paramref name="error" /> is then the
    ///     refusal (<c>METHOD_FORBIDDEN</c>, parameters <c>methodId</c> and <c>reason</c> = <c>tenant-not-allowed</c>, or
    ///     <c>token-invalid</c> for a token with neither <c>sub</c> nor <c>client_id</c>). A principal that was not mapped from an
    ///     access token (<see cref="CkMethodPrincipal.IsFromAccessToken" /> false) or no principal is not judged here (the
    ///     authorization refuses a missing principal).
    /// </summary>
    /// <param name="principal">The caller.</param>
    /// <param name="callTenantId">The tenant of the call (route tenant).</param>
    /// <param name="methodId">The method id, named in the refusal.</param>
    /// <param name="tenantOptions">The cross-tenant allow-list of service clients.</param>
    /// <param name="error">The refusal.</param>
    /// <param name="verdict">The rule that refused (for the log; never a claim value).</param>
    public static bool IsRefused(CkMethodPrincipal? principal, string callTenantId, string methodId,
        TenantAuthorizationOptions tenantOptions, [NotNullWhen(true)] out CkMethodError? error, out string verdict)
    {
        ArgumentNullException.ThrowIfNull(tenantOptions);
        error = null;
        verdict = nameof(CkMethodCallerTenantVerdict.Allowed);
        if (principal is not { IsFromAccessToken: true })
        {
            return false;
        }

        var result = CkMethodCallerTenantRule.Evaluate(principal.SubjectId, principal.ClientId, principal.TokenTenantId,
            callTenantId, tenantOptions);
        verdict = result.ToString();
        if (result == CkMethodCallerTenantVerdict.Allowed)
        {
            return false;
        }

        error = Refusal(result, methodId, false);
        return true;
    }

    private static CkMethodError Refusal(CkMethodCallerTenantVerdict verdict, string methodId, bool methodOptsIn) =>
        CkMethodError.Create(CkMethodErrorCodes.MethodForbidden,
            (CkMethodErrorParameters.MethodId, methodId),
            (CkMethodErrorParameters.Reason, CkMethodCallerTenantRule.RefusalReason(verdict, methodOptsIn)));
}

/// <summary>The outcome of <c>CkMethodCallerTenantCheck.CheckAsync</c>.</summary>
public sealed class CkMethodCallerTenantCheckResult
{
    private CkMethodCallerTenantCheckResult(CkMethodError? error, string verdict, CkMethodParentTenantGrant? grant)
    {
        Error = error;
        Verdict = verdict;
        ParentTenantGrant = grant;
    }

    /// <summary><c>true</c> when the caller may not act in the tenant of the call; <see cref="Error" /> is then set.</summary>
    [MemberNotNullWhen(true, nameof(Error))]
    public bool IsRefused => Error is not null;

    /// <summary>The refusal (<c>METHOD_FORBIDDEN</c> with <c>methodId</c> and <c>reason</c>), or <c>null</c>.</summary>
    public CkMethodError? Error { get; }

    /// <summary>The rule that decided, for the log; never a claim value.</summary>
    public string Verdict { get; }

    /// <summary><c>true</c> when the call is allowed by the parent-tenant administration rule.</summary>
    public bool IsParentTenantAdministration => ParentTenantGrant is not null;

    /// <summary>
    ///     The not yet recorded grant of the parent-tenant administration rule, or <c>null</c> (AB#10955). The host that
    ///     executes the call records it only after the declared authorization allowed the call.
    /// </summary>
    public CkMethodParentTenantGrant? ParentTenantGrant { get; }

    internal static CkMethodCallerTenantCheckResult Allow(string verdict, CkMethodParentTenantGrant? grant) =>
        new(null, verdict, grant);

    internal static CkMethodCallerTenantCheckResult Refuse(CkMethodError error, string verdict) =>
        new(error, verdict, null);
}
