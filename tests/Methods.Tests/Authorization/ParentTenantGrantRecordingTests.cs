using System.Diagnostics.Metrics;
using System.Security.Claims;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Middleware;
using Meshmakers.Octo.Services.Infrastructure.TenantGeneration;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Tests.Authorization.Token;
using Meshmakers.Octo.Services.Methods.Tests.Handlers;
using Meshmakers.Octo.Services.Methods.Tests.InProcess;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Xunit;
using static Meshmakers.Octo.Services.Methods.Tests.Authorization.ParentTenantAdministrationKit;

namespace Meshmakers.Octo.Services.Methods.Tests.Authorization;

/// <summary>
///     The parent-tenant administration rule on the method path:
///     <list type="bullet">
///         <item>
///             The Information line of the rule and the count of <c>octo.tenant_auth.decisions</c> outcome
///             <c>allowed_parent_admin</c> are written only when an evaluator of the declared authorization granted the call:
///             in-process by the authorization filter or, in a host without it, by the in-process handler invoker; on the bus
///             by the invoker after the token, the tenant generation and the declared authorization. The caller-tenant filter
///             never records. A refused call writes 0 lines and counts 0, however the host registered the filters; a real grant
///             writes exactly 1 line and counts exactly 1, also when the handler fails afterwards.
///         </item>
///         <item>
///             A refused parent-tenant call on an opted-in method gets the answer a home-tenant caller without the right
///             gets (<c>METHOD_FORBIDDEN</c>, reason <c>not-authorized</c>), whether the target is a child or not, so the response
///             does not reveal the hierarchy.
///         </item>
///     </list>
/// </summary>
public class ParentTenantGrantRecordingTests
{
    private const string Role = CkParentTenantAdministrationMethods.RequiredRole;
    private const string GrantLine = "allowed by the parent-tenant administration rule";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>ChangePassword with the declared role and the opt-in key (the method of <see cref="TestData.Request" />).</summary>
    private static CkMethodDto KeyDefinition()
    {
        var definition = TestData.DefinitionWithRoles(Role);
        definition.Authorization!.AllowParentTenantAdministration = true;
        return definition;
    }

    // ---------------------------------------------------------------- in-process (filter 150, then filter 200)

    public static TheoryData<string, string, bool, string, string?> InProcessCases => new()
    {
        { "parent with role on its child: granted", Parent, true, CurrentGeneration, null },
        { "parent without role on its child", Parent, false, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "parent with role on its grandchild (not its child)", Parent, true, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "parent with role, stale tenant generation", Parent, true, OldGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "sibling with role", Sibling, true, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized }
    };

    [Theory]
    [MemberData(nameof(InProcessCases))]
    public async Task InProcess_GrantIsLoggedAndCountedOnlyAfterTheDeclaredAuthorization(string because, string tokenTenant,
        bool role, string generation, string? expectedReason)
    {
        var callTenant = tokenTenant == Parent && because.Contains("grandchild") ? Grandchild : Child;
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new GrantListener();
        var logs = new FakeLogCollector();
        var (response, handlerCalls) = await InvokeInProcessAsync(User(tokenTenant, role, generation, "inproc-client"),
            callTenant, logs, metrics, withAuthorizationFilter: true);

        Assert.True(expectedReason == ReasonOf(response), $"{because}: expected {expectedReason}, got {ReasonOf(response)}");
        Assert.Equal(expectedReason is null ? 1 : 0, handlerCalls);
        Assert.Equal(expectedReason is null ? 1 : 0, GrantLines(logs).Count);
        Assert.Equal(expectedReason is null ? 1 : 0, listener.Count("inproc-client"));
    }

    [Fact]
    public async Task InProcess_RefusedParentCall_GetsTheAnswerOfAHomeTenantCallerWithoutTheRight()
    {
        // the home-tenant caller carries the current generation of its own tenant (the child has its own generation)
        var home = await InvokeInProcessAsync(User(Child, role: false, generation: ChildGeneration), Child,
            new FakeLogCollector(), null, true);
        var parentNoRole = await InvokeInProcessAsync(User(Parent, role: false), Child, new FakeLogCollector(), null, true);
        var sibling = await InvokeInProcessAsync(User(Sibling), Child, new FakeLogCollector(), null, true);
        var unrelated = await InvokeInProcessAsync(User(Unrelated), Child, new FakeLogCollector(), null, true);
        var parentNotChild = await InvokeInProcessAsync(User(Parent), Grandchild, new FakeLogCollector(), null, true);
        var childOnParent = await InvokeInProcessAsync(User(Child, generation: ChildGeneration), Parent,
            new FakeLogCollector(), null, true);
        var lookupFails = await InvokeInProcessAsync(User(Parent), Child, new FakeLogCollector(), null, true,
            new Hierarchy { Throws = true });

        Assert.Equal(CkMethodAuthorizationErrors.ReasonNotAuthorized, ReasonOf(home.Response));
        // parent without role, sibling, unrelated tenant, child to parent, failed lookup: one answer, no hierarchy oracle
        foreach (var refused in new[]
                 {
                     parentNoRole.Response, sibling.Response, unrelated.Response, parentNotChild.Response,
                     childOnParent.Response, lookupFails.Response
                 })
        {
            Assert.Equal(home.Response.Error!.Code, refused.Error!.Code);
            Assert.Equal(home.Response.Error.Parameters, refused.Error.Parameters);
        }
    }

    [Fact]
    public async Task InProcess_TheCallerTenantFilterNeverRecords_ALaterRefusalWritesNothing()
    {
        // no evaluator behind the caller-tenant filter: whatever answers (here a refusal), the filter records no grant
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new GrantListener();
        var logs = new FakeLogCollector();

        var (response, calls) = await InvokeInProcessAsync(User(Parent, clientId: "no-evaluator-client"), Child, logs,
            metrics, withAuthorizationFilter: false,
            handler: r => CkMethodResponse.Failed(r.InvocationId, "h", CkMethodAuthorizationErrors.Forbidden(r.MethodId)));

        Assert.Equal(CkMethodErrorCodes.MethodForbidden, response.Error!.Code);
        Assert.Equal(1, calls);
        Assert.Empty(GrantLines(logs));
        Assert.Equal(0, listener.Count("no-evaluator-client"));
    }

    // ---------------------------------------------------------------- in-process host without the authorization filter

    public static TheoryData<string, bool, bool, bool, int, string?> HostWithoutAuthorizationFilterCases => new()
    {
        // because, role, refusing filter, handler throws, expected grants, expected error code
        { "role, handler succeeds: the invoker's evaluator grants", true, false, false, 1, null },
        { "no role: the invoker's evaluator refuses", false, false, false, 0, CkMethodErrorCodes.MethodForbidden },
        { "role, a later filter refuses", true, true, false, 0, CkMethodErrorCodes.MethodForbidden },
        { "role, the handler throws after the grant", true, false, true, 1, CkMethodErrorCodes.MethodHandlerFailed }
    };

    [Theory]
    [MemberData(nameof(HostWithoutAuthorizationFilterCases))]
    public async Task InProcess_HostWithoutAuthorizationFilter_RecordsOnlyWhatTheInvokersEvaluatorGranted(string because,
        bool role, bool refusingFilter, bool handlerThrows, int expectedGrants, string? expectedError)
    {
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new GrantListener();
        var logs = new FakeLogCollector();
        var filters = new List<ICkMethodInvocationFilter> { CallerFilter(logs, metrics) };
        if (refusingFilter)
        {
            filters.Add(new RefusingFilter());
        }

        var handler = handlerThrows
            ? new ChangePasswordHandler((_, _) => throw new InvalidOperationException("handler failed"))
            : new ChangePasswordHandler();
        var fixture = InProcessFixture.With(handler, KeyDefinition(), TestData.MethodId, [.. filters]);

        CkMethodResponse response;
        using (CkMethodPrincipalScope.Begin(User(Parent, role, clientId: "host-client")))
        {
            response = await fixture.Transport.InvokeAsync(TestData.Request(fixture.InSeconds(30), Child), Ct);
        }

        Assert.True(expectedError == response.Error?.Code, $"{because}: expected {expectedError}, got {response.Error?.Code}");
        Assert.Equal(refusingFilter || !role ? 0 : 1, handler.Calls);
        Assert.Equal(expectedGrants, GrantLines(logs).Count);
        Assert.Equal(expectedGrants, listener.Count("host-client"));
    }

    [Fact]
    public async Task InProcess_AuthorizationFilterAndInvoker_RecordTheGrantExactlyOnce()
    {
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new GrantListener();
        var logs = new FakeLogCollector();
        var source = new KeyDefinitionSource(KeyDefinition());
        var authorizationFilter = new CkMethodAuthorizationFilter(CkMethodPrincipalScope.Instance,
            new CkMethodAuthorizationEvaluator(Options.Create(new CkMethodAuthorizationOptions())), source,
            new FakeLogger<CkMethodAuthorizationFilter>(logs));
        var handler = new ChangePasswordHandler();
        var fixture = InProcessFixture.With(handler, KeyDefinition(), TestData.MethodId, CallerFilter(logs, metrics),
            authorizationFilter);

        CkMethodResponse response;
        using (CkMethodPrincipalScope.Begin(User(Parent, clientId: "both-client")))
        {
            response = await fixture.Transport.InvokeAsync(TestData.Request(fixture.InSeconds(30), Child), Ct);
        }

        Assert.True(response.Success);
        Assert.Equal(1, handler.Calls);
        Assert.Single(GrantLines(logs));
        Assert.Equal(1, listener.Count("both-client"));
    }

    // ---------------------------------------------------------------- bus (validator, then invoker)

    public static TheoryData<string, string, string, bool, string, string?> BusCases => new()
    {
        { "parent with role on its child: granted", Parent, Child, true, CurrentGeneration, null },
        { "parent without role on its child", Parent, Child, false, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "parent with role on its grandchild (not its child)", Parent, Grandchild, true, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "parent with role, stale tenant generation", Parent, Child, true, OldGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized },
        { "child with role on its parent", Child, Parent, true, CurrentGeneration, CkMethodAuthorizationErrors.ReasonNotAuthorized }
    };

    [Theory]
    [MemberData(nameof(BusCases))]
    public async Task Bus_GrantIsLoggedAndCountedOnlyAfterTheGenerationAndTheDeclaredAuthorization(string because,
        string tokenTenant, string callTenant, bool role, string generation, string? expectedReason)
    {
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new GrantListener();
        var (response, handler, validatorLogs) =
            await InvokeOnTheBusAsync(tokenTenant, callTenant, role, generation, "bus-client", metrics);

        Assert.True(expectedReason == ReasonOf(response), $"{because}: expected {expectedReason}, got {ReasonOf(response)}");
        Assert.Equal(expectedReason is null ? 1 : 0, handler.Calls);
        var lines = GrantLines(validatorLogs);
        Assert.Equal(expectedReason is null ? 1 : 0, lines.Count);
        if (lines.Count == 1)
        {
            Assert.Contains("(bus)", lines[0], StringComparison.Ordinal);
        }

        Assert.Equal(expectedReason is null ? 1 : 0, listener.Count("bus-client"));
    }

    [Fact]
    public async Task Bus_RefusedParentCall_GetsTheAnswerOfAHomeTenantCallerWithoutTheRight()
    {
        var home = await InvokeOnTheBusAsync(Child, Child, false, ChildGeneration, "c", null);
        var parentNoRole = await InvokeOnTheBusAsync(Parent, Child, false, CurrentGeneration, "c", null);
        var sibling = await InvokeOnTheBusAsync(Sibling, Child, true, CurrentGeneration, "c", null);
        var unrelated = await InvokeOnTheBusAsync(Unrelated, Child, true, CurrentGeneration, "c", null);
        var parentNotChild = await InvokeOnTheBusAsync(Parent, Grandchild, true, CurrentGeneration, "c", null);

        Assert.Equal(CkMethodAuthorizationErrors.ReasonNotAuthorized, ReasonOf(home.Response));
        foreach (var refused in new[] { parentNoRole.Response, sibling.Response, unrelated.Response, parentNotChild.Response })
        {
            Assert.Equal(home.Response.Error!.Code, refused.Error!.Code);
            Assert.Equal(home.Response.Error.Parameters, refused.Error.Parameters);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static CkMethodCallerTenantFilter CallerFilter(FakeLogCollector logs, TenantAuthorizationMetrics metrics)
    {
        var options = EnforcingOptions();
        return new CkMethodCallerTenantFilter(Options.Create(options), new FakeLogger<CkMethodCallerTenantFilter>(logs),
            generationCheck: GenerationCheck(options), hierarchyReader: new Hierarchy(),
            definitionSource: new KeyDefinitionSource(KeyDefinition()), metrics: metrics);
    }

    private static async Task<(CkMethodResponse Response, int HandlerCalls)> InvokeInProcessAsync(
        CkMethodPrincipal principal, string callTenant, FakeLogCollector logs, TenantAuthorizationMetrics? metrics,
        bool withAuthorizationFilter, Hierarchy? hierarchy = null, Func<CkMethodRequest, CkMethodResponse>? handler = null)
    {
        var options = EnforcingOptions();
        var source = new KeyDefinitionSource(KeyDefinition());
        var callerFilter = new CkMethodCallerTenantFilter(Options.Create(options),
            new FakeLogger<CkMethodCallerTenantFilter>(logs), generationCheck: GenerationCheck(options),
            hierarchyReader: hierarchy ?? new Hierarchy(), definitionSource: source, metrics: metrics);
        var authorizationFilter = new CkMethodAuthorizationFilter(CkMethodPrincipalScope.Instance,
            new CkMethodAuthorizationEvaluator(Options.Create(new CkMethodAuthorizationOptions())), source,
            new FakeLogger<CkMethodAuthorizationFilter>(logs));
        var request = TestData.Request(DateTime.UtcNow.AddSeconds(30), callTenant);
        var context = new CkMethodInvocationContext(CkMethodTransportNames.InProcess, request, Ct);
        var calls = 0;

        Task<CkMethodResponse> Handler(CkMethodRequest r)
        {
            calls++;
            return Task.FromResult(handler?.Invoke(r) ?? CkMethodResponse.Succeeded(r.InvocationId, "h", "null"));
        }

        CkMethodResponse response;
        using (CkMethodPrincipalScope.Begin(principal))
        {
            response = await callerFilter.InvokeAsync(context, withAuthorizationFilter
                ? r => authorizationFilter.InvokeAsync(context with { Request = r }, Handler)
                : Handler);
        }

        return (response, calls);
    }

    private static async Task<(CkMethodResponse Response, ChangePasswordHandler Handler, FakeLogCollector ValidatorLogs)>
        InvokeOnTheBusAsync(string tokenTenant, string callTenant, bool role, string generation, string clientId,
            TenantAuthorizationMetrics? metrics)
    {
        var options = EnforcingOptions();
        var definition = KeyDefinition();
        using var validator = new ValidatorFixture(tenantOptions: options, generationCheck: GenerationCheck(options),
            hierarchyReader: new Hierarchy(), definitionSource: new KeyDefinitionSource(definition), metrics: metrics);
        var handler = new ChangePasswordHandler();
        var host = HostFixture.With(handler, KeyDefinition(), tokenValidator: validator.Validator);
        var token = TokenFactory.Create(validator.Key, claims =>
        {
            claims[TenantGenerationClaim.ClaimType] = generation;
            claims["client_id"] = clientId;
            claims["role"] = role ? new[] { Role } : new[] { "Reporting" };
        }, tenant: tokenTenant);
        var request = TestData.Request(host.InSeconds(15), callTenant) with { CallerAccessToken = token };

        var response = await host.Invoker.InvokeAsync(request, Ct);
        return (response, handler, validator.Logs);
    }

    private static CkMethodPrincipal User(string tenant, bool role = true, string generation = CurrentGeneration,
        string clientId = "studio")
    {
        var claims = new List<Claim>
        {
            new("sub", "0123456789abcdef01234567"),
            new("tenant_id", tenant),
            new("client_id", clientId),
            new("scope", CkMethodAuthorizationOptions.ApiScope),
            new(TenantGenerationClaim.ClaimType, generation)
        };
        claims.Add(new Claim("role", role ? Role : "Reporting"));
        return CkMethodPrincipal.FromClaimsPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));
    }

    private static string? ReasonOf(CkMethodResponse response) =>
        response.Error is { } error && error.Parameters.TryGetValue(CkMethodErrorParameters.Reason, out var reason)
            ? reason
            : null;

    private static List<string> GrantLines(FakeLogCollector logs) =>
        logs.GetSnapshot().Select(r => r.Message).Where(m => m.Contains(GrantLine, StringComparison.Ordinal)).ToList();

    /// <summary>A filter between the caller-tenant filter and the transport that refuses every call.</summary>
    private sealed class RefusingFilter : ICkMethodInvocationFilter
    {
        public int Order => CkMethodInvocationFilterOrder.CallerTenant + 10;

        public Task<CkMethodResponse> InvokeAsync(CkMethodInvocationContext context, CkMethodInvocationDelegate next) =>
            Task.FromResult(CkMethodResponse.Failed(context.Request.InvocationId, string.Empty,
                CkMethodAuthorizationErrors.Forbidden(context.Request.MethodId)));
    }

    private sealed class KeyDefinitionSource(CkMethodDto definition) : ICkMethodAuthorizationDefinitionSource
    {
        public CkMethodDto? Find(string tenantId, string ckTypeId, string qualifiedMethodId) => definition;
    }

    /// <summary>Counts the <c>allowed_parent_admin</c> decisions with transport <c>method</c> per client id.</summary>
    private sealed class GrantListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<string> _clients = [];
        private readonly Lock _gate = new();

        public GrantListener()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == TenantGenerationMetrics.MeterName &&
                    instrument.Name == TenantAuthorizationMetrics.CounterName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? outcome = null, client = null, transport = null;
                foreach (var tag in tags)
                {
                    switch (tag.Key)
                    {
                        case TenantAuthorizationMetrics.OutcomeTag: outcome = tag.Value as string; break;
                        case TenantAuthorizationMetrics.ClientIdTag: client = tag.Value as string; break;
                        case TenantAuthorizationMetrics.TransportTag: transport = tag.Value as string; break;
                    }
                }

                if (outcome == "allowed_parent_admin" && transport == TenantAuthorizationMetrics.MethodTransport &&
                    client is not null)
                {
                    lock (_gate)
                    {
                        _clients.Add(client);
                    }
                }
            });
            _listener.Start();
        }

        public int Count(string client)
        {
            lock (_gate)
            {
                return _clients.Count(c => c == client);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
