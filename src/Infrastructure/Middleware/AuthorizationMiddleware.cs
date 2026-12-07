using System.Security.Claims;
using Meshmakers.Octo.Runtime.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using NLog;

namespace Meshmakers.Octo.Services.Infrastructure.Middleware;

/// <summary>
///     Middleware for authorization in case not MVC is used (for hangfire and GraphQL web tools)
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal class AuthorizationMiddleware
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly RequestDelegate _next;
    private readonly string _policyName;

    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="next">Next delegate</param>
    /// <param name="policyName">Policy name that is applied</param>
    public AuthorizationMiddleware(RequestDelegate next, string policyName)
    {
        _next = next;
        _policyName = policyName;
    }

    /// <summary>
    ///     Invokes the middleware
    /// </summary>
    /// <param name="httpContext"></param>
    /// <param name="authorizationService"></param>
    /// <returns></returns>
    public async Task Invoke(HttpContext httpContext, IAuthorizationService authorizationService)
    {
        var authorizationResult =
            await authorizationService.AuthorizeAsync(httpContext.User, null, _policyName);

        if (!authorizationResult.Succeeded)
        {
            Logger.Warn(DescribeFailure(httpContext.User, _policyName));

            if (httpContext.User.Identity != null && httpContext.User.Identity.IsAuthenticated)
            {
                Logger.Warn("Authenticated, forbid access...");
                await httpContext.ForbidAsync();
            }
            else
            {
                Logger.Warn("Not authenticated, challenging...");
                await httpContext.ChallengeAsync();
            }

            return;
        }

        await _next(httpContext);
    }

    /// <summary>
    ///     The warning of a failed policy check: the policy, whether the caller is authenticated and the OAuth client of
    ///     its token (<see cref="RtLoggableCaller" />). Never a claim value: the token's <c>sub</c>, name or e-mail would
    ///     reach the service log.
    /// </summary>
    internal static string DescribeFailure(ClaimsPrincipal user, string policyName)
    {
        var authenticated = user.Identity?.IsAuthenticated == true;
        var client = RtLoggableCaller.ClientName(RtLoggableCaller.ClientIdFrom(user));
        return $"Authorization failed for policy '{RtLoggableCaller.Name(policyName)}': " +
               $"authenticated={authenticated}, client '{client}'.";
    }
}