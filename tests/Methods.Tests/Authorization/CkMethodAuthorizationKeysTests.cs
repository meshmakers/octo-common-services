using System.Diagnostics.Metrics;
using System.Security.Claims;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Middleware;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Infrastructure.TenantGeneration;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Tests.Authorization.Token;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Meshmakers.Octo.Services.Methods.Tests.Authorization.ParentTenantAdministrationKit;

namespace Meshmakers.Octo.Services.Methods.Tests.Authorization;

/// <summary>
///     The CK v2 method authorization keys <c>allowParentTenantAdministration</c> and <c>anyTenantCaller</c>.
///     Every abuse case of the invariant (a parent-tenant or foreign caller never gains a right the declaration does not give) runs through the method path in the gateway order
///     (caller-tenant check with the CK definition, then the evaluator with the call context) and must be refused; abuse case
///     12 (compile time) is covered by the engine (<c>CkV2MethodResolverTests</c>, messages 90 and 104). The evaluator also
///     refuses on its own (defence in depth), and an entry of the transitional list (<c>CkParentTenantAdministrationMethods</c>) grants nothing the key would not.
/// </summary>
public class CkMethodAuthorizationKeysTests
{
    private const string KeyMethod = "Test.Admin/Estate.Administer-1";
    private const string AnyCallerMethod = "Test.Admin/Estate.ReadOwn-1";
    private const string Role = CkParentTenantAdministrationMethods.RequiredRole;
    private const string ReadOnlyScope = "octo_api.read_only";

    private static readonly CkMethodAuthorizationEvaluator Evaluator =
        new(Options.Create(new CkMethodAuthorizationOptions()));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------------------------------------------------------------- definitions

    private static CkMethodDto KeyDefinition(params string[] roles) => Static(new CkMethodAuthorizationDto
    {
        Roles = roles.Length == 0 ? [Role] : roles.ToList(),
        AllowParentTenantAdministration = true
    });

    private static CkMethodDto RolesOnlyDefinition() => Static(new CkMethodAuthorizationDto { Roles = [Role] });

    private static CkMethodDto AnyCallerDefinition() => Static(new CkMethodAuthorizationDto { AnyTenantCaller = true });

    private static CkMethodDto Static(CkMethodAuthorizationDto? authorization) => new()
    {
        MethodId = "Administer-1",
        Kind = CkMethodKindDto.Static,
        Authorization = authorization
    };

    // ---------------------------------------------------------------- principals

    private static CkMethodPrincipal User(string tenant, bool role = true, string scope = CkMethodAuthorizationOptions.ApiScope,
        string? extraRole = null)
    {
        var claims = new List<Claim>
        {
            new("sub", "0123456789abcdef01234567"),
            new("tenant_id", tenant),
            new("client_id", "studio"),
            new("scope", scope),
            new(TenantGenerationClaim.ClaimType, CurrentGeneration)
        };
        if (role)
        {
            claims.Add(new Claim("role", Role));
        }

        if (extraRole is not null)
        {
            claims.Add(new Claim("role", extraRole));
        }

        return CkMethodPrincipal.FromClaimsPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));
    }

    private static CkMethodPrincipal Service(string tenant, string clientId = "parent-client", bool role = false)
    {
        var claims = new List<Claim>
        {
            new("tenant_id", tenant),
            new("client_id", clientId),
            new("scope", CkMethodAuthorizationOptions.ApiScope)
        };
        if (role)
        {
            claims.Add(new Claim("role", Role));
        }

        return CkMethodPrincipal.FromClaimsPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));
    }

    // ---------------------------------------------------------------- the method path (gateway order)

    private static async Task<bool> MethodPathAllowsAsync(CkMethodPrincipal principal, string callTenant, string methodId,
        CkMethodDto definition, ITenantHierarchyReader? reader)
    {
        var check = await CkMethodCallerTenantCheck.CheckAsync(principal, callTenant, methodId, definition,
            EnforcingOptions(), reader, NullLogger.Instance, "test", null);
        if (check.IsRefused)
        {
            return false;
        }

        return Evaluator.Evaluate(definition.Authorization, definition.Kind, null, principal,
            new CkMethodCallContext(callTenant, methodId)).Allowed;
    }

    [Fact]
    public async Task Key_ParentUserWithRole_OnRegisteredChild_IsAllowed()
    {
        Assert.True(await MethodPathAllowsAsync(User(Parent), Child, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Key_SystemTenant_OnGrandchild_IsAllowed_AsOnRest()
    {
        Assert.True(await MethodPathAllowsAsync(User(SystemTenant), Grandchild, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse01_ChildOnParent_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Child), Parent, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse02_Sibling_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Child), Sibling, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse03_UnrelatedTenant_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Unrelated), Child, KeyMethod, KeyDefinition(), new Hierarchy()));
        Assert.False(await MethodPathAllowsAsync(User(Parent), Unrelated, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse04_ClientCredentialsOfParent_NotAllowListed_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(Service(Parent, role: true), Child, KeyMethod, KeyDefinition(),
            new Hierarchy()));
    }

    [Fact]
    public async Task Abuse05_ParentUserWithoutTheDeclaredRole_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Parent, role: false, extraRole: "AdminPanelManagement"), Child,
            KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse06_MethodWithoutOptIn_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Parent), Child, KeyMethod, RolesOnlyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse06_UnknownDefinition_IsRefused()
    {
        var check = await CkMethodCallerTenantCheck.CheckAsync(User(Parent), Child, KeyMethod, null, EnforcingOptions(),
            new Hierarchy(), null, "test", null);

        Assert.True(check.IsRefused);
    }

    [Fact]
    public async Task Abuse07_HierarchyLookupFails_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Parent), Child, KeyMethod, KeyDefinition(), new Hierarchy { Throws = true }));
        Assert.False(await MethodPathAllowsAsync(User(Parent), Child, KeyMethod, KeyDefinition(), null));
        Assert.False(await MethodPathAllowsAsync(User(Parent), "gone1", KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse08_AnyTenantCaller_WithoutOctoApi_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Child, role: false, scope: ReadOnlyScope), Child, AnyCallerMethod,
            AnyCallerDefinition(), new Hierarchy()));
    }

    [Fact]
    public async Task Abuse08_AnyTenantCaller_DeclaredScopeStillRequired()
    {
        var definition = AnyCallerDefinition();
        definition.Authorization!.Scopes = ["octo_api.extra"];

        Assert.False(await MethodPathAllowsAsync(User(Child, role: false), Child, AnyCallerMethod, definition,
            new Hierarchy()));
    }

    [Fact]
    public async Task AnyTenantCaller_UserOfTheCallTenantWithoutRole_IsAllowed()
    {
        Assert.True(await MethodPathAllowsAsync(User(Child, role: false), Child, AnyCallerMethod, AnyCallerDefinition(),
            new Hierarchy()));
    }

    [Fact]
    public async Task Abuse09_AnyTenantCaller_ServiceTokenWithoutRole_IsRefused()
    {
        var decision = Evaluator.Evaluate(AnyCallerDefinition().Authorization, CkMethodKindDto.Static, null,
            Service(Child, "child-client"), new CkMethodCallContext(Child, AnyCallerMethod));

        Assert.False(decision.Allowed);
        Assert.Equal(CkMethodDenial.AdministratorsOnly, decision.Denial);
        Assert.False(await MethodPathAllowsAsync(Service(Child, "child-client"), Child, AnyCallerMethod,
            AnyCallerDefinition(), new Hierarchy()));
    }

    [Fact]
    public void AnyTenantCaller_PrincipalNotFromAToken_KeepsTheDefaultDeny()
    {
        var jobPrincipal = new CkMethodPrincipal("0123456789abcdef01234567", [], [CkMethodAuthorizationOptions.ApiScope]);

        var decision = Evaluator.Evaluate(AnyCallerDefinition().Authorization, CkMethodKindDto.Static, null, jobPrincipal,
            new CkMethodCallContext(Child, AnyCallerMethod));

        Assert.Equal(CkMethodDenial.AdministratorsOnly, decision.Denial);
    }

    [Fact]
    public async Task Abuse10_AnyTenantCaller_OnTheParentPath_IsRefused()
    {
        // the compiler refuses both keys together (message 104); a definition that has them anyway grants nothing to a
        // parent's user without a declared role
        var both = Static(new CkMethodAuthorizationDto { AnyTenantCaller = true, AllowParentTenantAdministration = true });

        Assert.False(await MethodPathAllowsAsync(User(Parent, role: false), Child, AnyCallerMethod, both, new Hierarchy()));
        Assert.False(await MethodPathAllowsAsync(User(Parent, role: false), Child, AnyCallerMethod, AnyCallerDefinition(),
            new Hierarchy()));
    }

    [Fact]
    public async Task Abuse11_OrdinaryParentOnGrandchild_IsRefused()
    {
        Assert.False(await MethodPathAllowsAsync(User(Parent), Grandchild, KeyMethod, KeyDefinition(), new Hierarchy()));
    }

    // ---------------------------------------------------------------- the evaluator on its own (defence in depth)

    [Theory]
    [InlineData("method without the key")]
    [InlineData("caller without the role")]
    [InlineData("allowSelf only")]
    [InlineData("administrator default only")]
    public void Evaluator_ForeignUser_RefusesWithoutTheTenantRule(string because)
    {
        var (declaration, principal) = because switch
        {
            "method without the key" => (RolesOnlyDefinition().Authorization, User(Parent)),
            "caller without the role" => (KeyDefinition().Authorization, User(Parent, role: false)),
            "allowSelf only" => (new CkMethodAuthorizationDto { AllowSelf = true, AllowParentTenantAdministration = true },
                User(Parent)),
            _ => ((CkMethodAuthorizationDto?)null, User(Parent, role: false, extraRole: "AdminPanelManagement"))
        };

        var decision = Evaluator.Evaluate(declaration, CkMethodKindDto.Instance, "0123456789abcdef01234567", principal,
            new CkMethodCallContext(Child, KeyMethod));

        Assert.False(decision.Allowed, because);
        Assert.Equal(CkMethodDenial.ParentTenantAdministrationNotAllowed, decision.Denial);
    }

    [Fact]
    public void Evaluator_WithoutContext_DecidesExactlyAsBefore()
    {
        var any = Evaluator.Evaluate(AnyCallerDefinition().Authorization, CkMethodKindDto.Static, null, User(Child, role: false));

        // anyTenantCaller is only honoured with the call context; without it the default-deny stays
        Assert.Equal(CkMethodDenial.AdministratorsOnly, any.Denial);
    }

    [Fact]
    public void Evaluator_DefaultInterfaceImplementation_RefusesEveryForeignUser()
    {
        ICkMethodAuthorizationEvaluator legacy = new LegacyEvaluator();

        var foreign = legacy.Evaluate(KeyDefinition().Authorization, CkMethodKindDto.Static, null, User(Parent),
            new CkMethodCallContext(Child, KeyMethod));
        var own = legacy.Evaluate(KeyDefinition().Authorization, CkMethodKindDto.Static, null, User(Child),
            new CkMethodCallContext(Child, KeyMethod));

        Assert.Equal(CkMethodDenial.ParentTenantAdministrationNotAllowed, foreign.Denial);
        Assert.True(own.Allowed);
    }

    // ---------------------------------------------------------------- the transitional list grants nothing the key would refuse

    public static TheoryData<string> ListCases() => new()
    {
        "parent user with role on child", "service token of parent", "unregistered child", "user without role",
        "administrator without declared role", "failing hierarchy", "grandchild", "sibling"
    };

    [Theory]
    [MemberData(nameof(ListCases))]
    public async Task ListEntry_GrantsNothingTheKeyRuleWouldRefuse(string name)
    {
        var (principal, callTenant, reader) = name switch
        {
            "parent user with role on child" => (User(Parent), Child, (ITenantHierarchyReader?)new Hierarchy()),
            "service token of parent" => (Service(Parent, role: true), Child, new Hierarchy()),
            "unregistered child" => (User(Parent), "gone1", new Hierarchy()),
            "user without role" => (User(Parent, role: false), Child, new Hierarchy()),
            "administrator without declared role" => (User(Parent, role: false, extraRole: "AdminPanelManagement"), Child,
                new Hierarchy()),
            "failing hierarchy" => (User(Parent), Child, new Hierarchy { Throws = true }),
            "grandchild" => (User(Parent), Grandchild, new Hierarchy()),
            _ => (User(Child), Sibling, new Hierarchy())
        };

        // the list entry with the declaration bot methods carry today (roles, no key)
        var listAllows = await MethodPathAllowsAsync(principal, callTenant, CkParentTenantAdministrationMethods.TenantRepositoryDump,
            RolesOnlyDefinition(), reader);
        var keyAllows = await MethodPathAllowsAsync(principal, callTenant, KeyMethod, KeyDefinition(), reader);

        Assert.False(listAllows && !keyAllows, $"{name}: the list allowed what the key rule refuses");
        Assert.Equal(name == "parent user with role on child", listAllows);
    }

    [Fact]
    public async Task ListEntry_WithoutDeclaredRoles_GrantsNothingToAParent()
    {
        // the compiler refuses the key without roles; a list entry without roles falls back to nothing on the parent path,
        // never to the administrator default
        var noRoles = Static(null);

        Assert.False(await MethodPathAllowsAsync(User(Parent, extraRole: "AdminPanelManagement"), Child,
            CkParentTenantAdministrationMethods.TenantRepositoryDump, noRoles, new Hierarchy()));
    }

    // ---------------------------------------------------------------- hosts read the definition

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, CkMethodErrorCodes.MethodForbidden)]
    public async Task InProcess_OptInComesFromTheDefinitionSource(bool key, string? expectedError)
    {
        var options = EnforcingOptions();
        var source = new FixedDefinitionSource(key ? KeyDefinition() : RolesOnlyDefinition());
        var filter = new CkMethodCallerTenantFilter(Options.Create(options),
            NullLogger<CkMethodCallerTenantFilter>.Instance, generationCheck: GenerationCheck(options),
            hierarchyReader: new Hierarchy(), definitionSource: source);
        var request = TestData.Request(DateTime.UtcNow.AddSeconds(30), Child) with { MethodId = KeyMethod };

        CkMethodResponse response;
        using (CkMethodPrincipalScope.Begin(User(Parent)))
        {
            response = await filter.InvokeAsync(new CkMethodInvocationContext(CkMethodTransportNames.InProcess, request, Ct),
                r => Task.FromResult(CkMethodResponse.Succeeded(r.InvocationId, "h", "null")));
        }

        Assert.Equal(expectedError, response.Error?.Code);
        Assert.Equal(1, source.Reads);
    }

    [Fact]
    public async Task InProcess_OwnTenant_NeverReadsTheDefinition()
    {
        var options = EnforcingOptions();
        var source = new FixedDefinitionSource(KeyDefinition());
        var filter = new CkMethodCallerTenantFilter(Options.Create(options),
            NullLogger<CkMethodCallerTenantFilter>.Instance, generationCheck: GenerationCheck(options),
            hierarchyReader: new Hierarchy(), definitionSource: source);
        var request = TestData.Request(DateTime.UtcNow.AddSeconds(30), Child) with { MethodId = KeyMethod };

        using (CkMethodPrincipalScope.Begin(User(Child)))
        {
            await filter.InvokeAsync(new CkMethodInvocationContext(CkMethodTransportNames.InProcess, request, Ct),
                r => Task.FromResult(CkMethodResponse.Succeeded(r.InvocationId, "h", "null")));
        }

        Assert.Equal(0, source.Reads);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task BusHost_OptInComesFromTheDefinitionSource_AndTheGrantIsCountedOnlyWhenRecorded(bool key, bool valid)
    {
        var options = EnforcingOptions();
        using var metrics = new TenantAuthorizationMetrics();
        using var listener = new DecisionListener();
        using var f = new ValidatorFixture(tenantOptions: options, generationCheck: GenerationCheck(options),
            hierarchyReader: new Hierarchy(), definitionSource: new FixedDefinitionSource(key ? KeyDefinition() : RolesOnlyDefinition()),
            metrics: metrics);
        var request = TestData.Request(DateTime.UtcNow.AddSeconds(30), Child) with
        {
            MethodId = KeyMethod,
            CkTypeId = "Test.Admin/Estate",
            CallerAccessToken = TokenFactory.Create(f.Key, claims =>
            {
                claims[TenantGenerationClaim.ClaimType] = CurrentGeneration;
                claims["client_id"] = "keys-test-client";
            }, tenant: Parent)
        };

        var result = await f.Validator.ValidateAsync(request, Ct);

        // The validator only hands the grant over; the invoker records it after the declared authorization
        Assert.Equal(valid, result.IsValid);
        Assert.Empty(listener.Grants("keys-test-client"));
        Assert.Equal(valid, result.ParentTenantGrant is not null);
        result.ParentTenantGrant?.Record();
        var grants = listener.Grants("keys-test-client");
        Assert.Equal(valid ? 1 : 0, grants.Count);
        if (valid)
        {
            Assert.Equal(TenantAuthorizationMetrics.MethodTransport, grants[0]);
        }
    }

    private sealed class FixedDefinitionSource(CkMethodDto definition) : ICkMethodAuthorizationDefinitionSource
    {
        private int _reads;

        public int Reads => _reads;

        public CkMethodDto? Find(string tenantId, string ckTypeId, string qualifiedMethodId)
        {
            Interlocked.Increment(ref _reads);
            return definition;
        }
    }

    private sealed class LegacyEvaluator : ICkMethodAuthorizationEvaluator
    {
        public CkMethodAuthorizationDecision Evaluate(CkMethodAuthorizationDto? declaration, CkMethodKindDto kind,
            string? targetRtId, CkMethodPrincipal? principal) => CkMethodAuthorizationDecision.Allow;
    }

    /// <summary>Collects the <c>transport</c> label of <c>allowed_parent_admin</c> decisions per client id.</summary>
    private sealed class DecisionListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Client, string Transport)> _grants = [];
        private readonly Lock _gate = new();

        public DecisionListener()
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

                if (outcome == "allowed_parent_admin" && client is not null && transport is not null)
                {
                    lock (_gate)
                    {
                        _grants.Add((client, transport));
                    }
                }
            });
            _listener.Start();
        }

        public List<string> Grants(string client)
        {
            lock (_gate)
            {
                return _grants.Where(g => g.Client == client).Select(g => g.Transport).ToList();
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
