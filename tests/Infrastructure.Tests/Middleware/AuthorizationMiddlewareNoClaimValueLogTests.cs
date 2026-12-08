using System.Security.Claims;
using Meshmakers.Octo.Services.Infrastructure.Middleware;
using Xunit;

namespace Infrastructure.Tests.Middleware;

/// <summary>
///     A failed policy check of <c>AuthorizationMiddleware</c> logs the policy and the OAuth client of the token, never a
///     claim value: before, every claim (<c>sub</c>, name, e-mail) was written to the service log.
/// </summary>
public class AuthorizationMiddlewareNoClaimValueLogTests
{
    private const string Subject = "5f1c2a7e-sub-of-a-user";

    [Fact]
    public void UserToken_LineNamesPolicyAndClient_NeverSubjectNameOrEmail()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", Subject), new Claim(ClaimTypes.NameIdentifier, Subject),
            new Claim("name", "Jane Doe"), new Claim("email", "jane@example.com"),
            new Claim("client_id", "octo-studio")
        ], "Bearer"));

        var line = AuthorizationMiddleware.DescribeFailure(user, "HangfireDashboard");

        Assert.Contains("HangfireDashboard", line);
        Assert.Contains("client 'octo-studio'", line);
        Assert.Contains("authenticated=True", line);
        Assert.DoesNotContain(Subject, line);
        Assert.DoesNotContain("Jane", line);
        Assert.DoesNotContain("jane@example.com", line);
    }

    [Fact]
    public void UserTokenWithoutClientId_SaysNone_NeverTheSubject()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Subject)], "Bearer"));

        var line = AuthorizationMiddleware.DescribeFailure(user, "p");

        Assert.Contains("client 'none'", line);
        Assert.DoesNotContain(Subject, line);
    }

    [Fact]
    public void Anonymous_SaysNotAuthenticated()
    {
        var line = AuthorizationMiddleware.DescribeFailure(new ClaimsPrincipal(new ClaimsIdentity()), "p");

        Assert.Contains("authenticated=False", line);
        Assert.Contains("client 'none'", line);
    }
}
