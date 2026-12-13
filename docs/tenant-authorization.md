---
description: Tenant authorization middleware: agent-token refusal, service- and user-token enforcement, parent-tenant rule, denial bodies, decision metric, tenant role policies.
applies_to: src/Infrastructure/**/TenantAuthorization*.cs, src/Infrastructure/**/AgentTokenRefusal*.cs, src/Infrastructure/Authorization/**, src/Infrastructure/Services/*TenantHierarchyReader.cs
---

# Tenant authorization

## Agent tokens are refused everywhere but the MCP agent endpoint

An access token whose `scope` contains `octo_agent` belongs to an agent (AB#6054). An agent acts only through its MCP
mandate, so `UseOctoTenantAuthorization()` first registers `AgentTokenRefusalMiddleware`
(`src/Infrastructure/Middleware/AgentTokenRefusalMiddleware.cs`): on every endpoint that does not carry
`IAllowAgentTokens` it answers an agent token with

```json
HTTP 403
{"statusCode": 403, "statusDescription": "Forbidden", "code": "AgentTokenNotAccepted",
 "message": "Agent tokens (scope octo_agent) are accepted only by the MCP agent endpoint. An agent acts only through its MCP mandate."}
```

- **Deny by default, not "octo_api everywhere".** Some read paths require no scope (the GraphQL queries of the asset
  repository check `octo_api` only for mutations), so an agent token used to read tenant data there directly. The rule
  refuses the agent scope instead of making `octo_api` mandatory, which would break existing clients. A token that
  carries `octo_agent` beside other scopes is refused too; user and client tokens alike.
- **Before every early exit of the tenant gate**: anonymous endpoints, cookie principals and routes without a tenant
  segment (system routes, `operatorHub`, `adapterPoolHub`) are covered.
- **The bearer principal is found also when it is not `HttpContext.User`**: when bearer credentials are present (the
  `Authorization` header or SignalR's `?access_token=`) and the host has the `Bearer` scheme, the middleware
  authenticates that scheme itself (cached per request). Hosts whose default scheme is the cookie (identity, bot) are
  covered that way.
- **The only opt-out** is `.AllowAgentTokens()` (or `[AllowAgentTokens]`) on the two `MapMcp` routes of the MCP service.
  Never put it on another endpoint.
- A host without the tenant gate calls `UseOctoAgentTokenRefusal()` on its own (platform services).
- **Endpoints whose policy refuses the token first**: `UseAuthorization()` runs before the tenant gate, so a REST action
  whose scope policy needs `octo_api` refuses an agent token before this middleware sees it. Hosts that register
  `AddOctoTenantRoleAuthorization()` (its `ForbiddenReasonAuthorizationResultHandler`) answer that refusal with the same
  `403 AgentTokenNotAccepted` body; other hosts call `UseOctoAgentTokenRefusal()` between `UseAuthentication()` and
  `UseAuthorization()`.
- **Hosts that validate the audience** `octoAPI` reject an agent token (audience: the MCP resource only) at
  authentication with `401`; the code above appears where the token authenticates.
- CK methods on the bus: in hosts that validate caller tokens, the caller token check refuses an agent token with
  `METHOD_FORBIDDEN`, reason `agent-token-not-accepted`; the in-process path is covered by the HTTP refusal before it.
- Each refusal is logged as a Warning with method, path, error code and `client_id` (never the token).

## Tenant Authorization — the service-token exemption

`UseOctoTenantAuthorization()` registers `TenantAuthorizationMiddleware`
(`src/Infrastructure/Middleware/TenantAuthorizationMiddleware.cs`), which validates the route tenant
against the caller's `tenant_id` claim. It used to **skip that check entirely for any token without a
`sub` claim** — i.e. for every client-credentials token — because such a token carried nothing to
check against. Combined with `ValidateAudience = false` in asset-repo / platform-services / MCP, that
meant **any** client-credentials client of the authority passed the transport gate and could then
address **any** tenant, not just the two components that need it (the AI adapter worker and — via
`/{tenantId}/mcp` — the mesh adapter's `AnthropicAiQueryNode`). Client mirroring
(`AutoProvisionInChildTenants`) makes it worse: one clientId/secret pair is valid instance-wide.

Two halves close it, and they must ship in this order:

1. **Identity stamps the tenant.** `ClientCredentialsRoleTokenValidator` (octo-identity-services) now
   adds an unprefixed `tenant_id` claim to every `client_credentials` token, taken from the tenant the
   token request resolved to (`acr_values=tenant:X`, falling back to the system tenant, which is the
   directory the client store actually resolved the client from).
2. **This middleware narrows the exemption**, staged behind
   `TenantAuthorizationOptions.ServiceTokenEnforcement`
   (`src/Infrastructure/Configuration/TenantAuthorizationOptions.cs`):

| Mode | Behaviour |
|---|---|
| `Disabled` | Behaviour before the narrowing: service tokens are never checked, nothing is logged. |
| `LogOnly` | Request outcomes identical to before (except a route tenant that does not exist, see [below](#a-route-tenant-that-does-not-exist)), but every access an enforcing run would refuse is logged as a warning naming the **client id, the token tenant and the route tenant**. This log is the consumer inventory. Was the default before `Enforce`. |
| `Enforce` (**default**) | A service token may address only its own `tenant_id`, or a tenant it is allow-listed for. Everything else → **403**, including a token with no `tenant_id` at all (fail closed). |

Bind it with `services.AddOctoTenantAuthorization(configuration)` (section `TenantAuthorization`, i.e.
`OCTO_TENANTAUTHORIZATION__SERVICETOKENENFORCEMENT` / `…__CROSSTENANTSERVICECLIENTIDS__0`). The call is
optional in the compiler's sense only — without it the defaults apply, so a consumer that never wires
it keeps today's behaviour, but its enforcement mode is then **not settable at all**: the environment
variable is inert. Since the default is `Enforce`, that cuts the other way: an unwired host arrives **closed** (both
paths enforce), but its environment can no longer opt down either, because the variable only takes
effect through the binding.

🔴 **The service-token default is `Enforce`.** The staging had done its job: identity
stamps the claim, the guessable no-`acr_values` fall-back is refused for mirrored clients,
and the caller inventory found every production caller passing `acr_values`. What can still
break does so **only at run time**: a client-credentials login that omits `acr_values` gets
`tenant_id` = the system tenant, and the ancestor rule never widens a service token, so it is refused
on every child-tenant route. An environment that still needs its inventory sets
`OCTO_TENANTAUTHORIZATION__SERVICETOKENENFORCEMENT=LogOnly`.

**Every host of the middleware must call both halves.** All six hosts do; the
`Use…`/`Add…` pairs are:

| Service | `UseOctoTenantAuthorization()` | `AddOctoTenantAuthorization(builder.Configuration)` |
|---|---|---|
| octo-identity-services | `Program.cs` | `Program.cs` |
| octo-communication-controller-services | `Program.cs` | `Program.cs` |
| octo-asset-repo-services | `Configuration/OctoApplicationBuilderExtensions.cs` | `Program.cs` |
| octo-bot-services | `Program.cs` | `Program.cs` |
| octo-mcp-service | `Program.cs` | `Program.cs` |
| octo-ai-services | `Program.cs` | `Program.cs` |

They all pass `builder.Configuration` into the same helper, so the section name (a `const` here) and
the `OCTO_` env prefix every service registers cannot drift apart — a per-service section name would
be exactly the silent outlier this inventory exists to prevent. When adding a seventh host, add both
calls and a row here; `grep -rn "UseOctoTenantAuthorization" --include='*.cs'` across the checkout is
the audit.

**octo-platform-services deliberately has no gate.** It is the only service whose
`{tenantId}` route value is not the addressed tenant: `system/v1/tenants/{tenantId}/blueprints|ck-models`
are cross-tenant *operator* routes where the tenant id is the subject being inspected, and its only
other tenant route (`{tenantId}/_configuration`) is `[AllowAnonymous]`. Wiring the gate there would
403 the operator use case, because the **user**-token path below is unconditional. Instead the
service switched from `ValidateAudience = false` to requiring `aud=octoAPI`, which is its
transport-level narrowing. Details in `octo-platform-services/CLAUDE.md`.

🔴 **The `AuthenticationType` blind spot — check this before trusting the gate in any host.** The
middleware skips every principal whose `Identity.AuthenticationType` is not `Bearer` (a guard against
false 403s on cookie principals). The JWT bearer handler labels its identity from
`TokenValidationParameters.AuthenticationType`, whose default is **`AuthenticationTypes.Federation`**,
not `Bearer` — verified against `Microsoft.IdentityModel.Tokens` 8.x. A host that does not set

```csharp
options.TokenValidationParameters.AuthenticationType = JwtBearerDefaults.AuthenticationScheme;
```

therefore runs the gate as a **silent no-op on every bearer request** — the user check *and* the
service-token audit log above, which is why several services' "inventory" was empty rather than clean.

🔴 **Setting the line is not enough — it has to survive the composition.** The options
factory runs every `IConfigureOptions<JwtBearerOptions>` in **registration order**. A host that
registers `ConfigureOptions<ConfigureJwtBearerOptions>()` and *then* calls
`AddJwtBearer(jwt => { jwt.TokenValidationParameters = new TokenValidationParameters { … }; })`
replaces the whole instance afterwards, discarding the label and the explicit `ValidIssuer`. Nothing
about that is visible: it compiles, and a unit test of the configurator class in isolation stays
green because it never sees the composed state. octo-ai-services shipped a full release in exactly
that condition. **The rule is: one configurator owns the scheme, and
`AddJwtBearer()` is called without an argument.** Audit with
`grep -rn "AddJwtBearer(" --include='*.cs'` — every hit with an argument is a candidate.

Verified inventory, which is the thing to re-check rather than trust:

| Host | sets `AuthenticationType` | second configurator replacing `TokenValidationParameters` | user path effective |
|---|---|---|---|
| octo-mcp-service | ✅ | no | ✅ |
| octo-ai-services | ✅ | had one → removed | ✅ |
| octo-asset-repo-services | ✅ | no (delegate folded into the configurator) | ✅ staged |
| octo-bot-services | ✅ | had one → removed | n/a — no `{tenantId}` route exists |
| octo-communication-controller-services | ✅ | had one → removed | ✅ staged |
| **octo-identity-services** | ❌ **still missing** | no (its delegate only sets `Audience`) | ❌ **still a no-op** |

**octo-identity-services is the remaining gap.** It calls both halves and its API controllers use
`[Authorize(AuthenticationSchemes = "Bearer")]`, so the principal the middleware inspects really is
the JWT one — but nothing in `src/` ever sets `TokenValidationParameters.AuthenticationType`, so the
gate has never run there either. It was left out deliberately (that change scoped the
three services it names); arming it is the same two-step exercise and needs its own consumer
inventory, because identity is the one service every tenant-switch flow talks to.

`tests/Infrastructure.Tests/Configuration/TenantAuthorizationOptionsBindingTests.cs` pins the
properties a fleet-wide switch depends on: the unregistered default is `Enforce` with an empty
allow-list for service tokens and **`Enforce` for user tokens**, and the section binds from both the
config section and `OCTO_TENANTAUTHORIZATION__SERVICETOKENENFORCEMENT` /
`…__USERTOKENENFORCEMENT`.

## The user-token path is staged too

Fixing the label flips the **user** path from "never checked" to "always refused" in one step, and
unlike the service path it had no staging at all. `TenantAuthorizationOptions.UserTokenEnforcement`
adds it, with the **opposite default**:

| Mode | Behaviour |
|---|---|
| `Enforce` (**default**, and the enum's zero value) | A user token may address only its own `tenant_id`. Everything else → **403**, including a user token with no `tenant_id` at all (fail closed). |
| `LogOnly` | Request outcomes identical to a host whose gate never ran (except a route tenant that does not exist, see [below](#a-route-tenant-that-does-not-exist)), but every access an enforcing run would refuse is logged as a warning naming the **client id and both tenants** (never the `sub`). |

The default is deliberately the strict one: `Enforce` means the option cannot weaken a host where the
check is genuinely live (mcp, ai-services), and a host that forgets to opt down arrives closed. There
is **no third "off" value** — `LogOnly` already changes no outcome, so a silent mode would only buy
the ability to hide the inventory. `allowed_tenants` is still never consulted on this path.

A service opts down in code, and **order matters**:

```csharp
builder.Services.AddOctoTenantAuthorization(o =>
    o.UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly);   // code default FIRST
builder.Services.AddOctoTenantAuthorization(builder.Configuration);      // configuration wins
```

Registered the other way round the code value would win and
`OCTO_TENANTAUTHORIZATION__USERTOKENENFORCEMENT=Enforce` would be inert — the same class of silent
outlier that had to be fixed once already.

**Who is on `LogOnly` today, and why:** asset-repo and communication-controller. For
asset-repo the reason is concrete rather than precautionary — **meshmakers-app queries this service's
GraphQL endpoint cross-tenant with the user's own token**: `available-tenants.service.ts` walks the
root tenant and its children to discover the topology, and `tenant-provisioning.service.ts` probes
candidate tenants for the landing guard. The app's own code anticipates a 403 and degrades, but the
degradation is user-visible (a bare `/` visit lands on `/no-tenant?reason=unresolved` for every user
whose token tenant is not the root tenant), and that app runs in production. For the communication
controller no cross-tenant user caller was found — Studio re-mints per tenant and guards the route
client-side, octo-cli derives URL tenant and `acr_values` from one context value, and octo-mcp-service
RFC 8693-exchanges before calling — but that is an argument, not the log, so it takes one release in
`LogOnly` too. bot-services stays on `Enforce`: it has **no `{tenantId}` route segment at all** (job
tenants travel as query arguments / TUS metadata), so the middleware returns early and there is
nothing to stage.

Tests: `tests/Infrastructure.Tests/Middleware/TenantAuthorizationMiddlewareTests.cs` (foreign tenant
and missing claim denied by default, both logged-and-allowed when staging, matching tenant never
logged, and the two staged paths independent — a `LogOnly` user path must not re-open the
service-token exemption).

**The `tenant_id` match is the mechanism; the allow-list is expected to stay empty.** Both consumers
the exemption was believed to exist for already mint **tenant-bound** tokens, verified in code:

| Consumer | Where | Evidence |
|---|---|---|
| AI adapter worker | `octo-ai-services` `Services/Mcp/McpTokenIssuer.AcquireAccessTokenAsync` | `request.Parameters.Add("acr_values", $"tenant:{tenantId}")`, and the token is **cached per tenant** (`_cache[tenantId]`). `AgentWorkspaceMaterializer` mints it with the session's tenant and writes it into that session's `.mcp.json`, which then talks to `/{tenantId}/mcp`. |
| Mesh adapter | `octo-mesh-adapter` `Services/ServiceAccountTokenService` (3 call sites: service token, delegated token, service-account identity) | `acr_values=tenant:{configuration.TenantId}` from the adapter's own `ServiceAccountConfiguration`. `AnthropicAiQueryNode` calls `{mcpServerUrl}/{etlContext.TenantId}/mcp` with that token — its own tenant. |

So once identity stamps `tenant_id`, both pass the match on their own and need no entry.
`CrossTenantServiceClientIds` remains only as an escape hatch for a service that genuinely fans out
across tenants with one token — none is known today. It is **configuration, not a hard-coded list**
(client ids differ per environment and a hard-coded list would need a release to change); entries
match case-insensitively and a trailing `*` matches a prefix.
🔴 Never list the per-tenant pipeline service accounts (`octo-pipeline-sa-*`) there — they belong to
exactly one tenant. An allow-list entry is a permanent hole, not a migration aid: use `LogOnly` for
the migration.
- The service path accepts **only** `tenant_id` and the allow-list, never `allowed_tenants` — same
  stance as the user path: `allowed_tenants` is a tenant-*selection* hint, not an API authorization.
  (It is user-only anyway; `AllowedTenantsResolver` has no client overload.)
- Before flipping an environment to `Enforce`, read the log. A CLI/CI client that logs in without
  `acr_values` gets `tenant_id = <system tenant>` and will be refused on child-tenant routes — the fix
  is to pass the tenant at login, which `octo-cli LogInClientCredentials` already does per context.

Tests: `tests/Infrastructure.Tests/Middleware/TenantAuthorizationMiddlewareTests.cs` (match allowed in
every mode, foreign tenant denied only when enforcing, missing claim fails closed when enforcing,
allow-list keeps the workers through, user tokens untouched including the mapped-`sub` case).

## The parent-tenant administration rule — opt-in per endpoint

A parent administrator administers their child tenants: backup, restore, archive export, fixups.
Those operations move onto tenant routes, where the exact `tenant_id` match would 403 a parent's
token against a child's route. The gate therefore knows a second way for a **user** token to pass:
the route tenant is a **child** of the token tenant.

🔴 **It is opt-in per endpoint, and that is the whole design.** The right to *administer* a child
tenant is not the right to *read its data*. A blanket relaxation would hand the parent every data
route of the child — GraphQL, entities, queries, everything — which is precisely what Gerald ruled
out. So the rule fires only where the operation itself says it is tenant administration:

```csharp
[AllowParentTenantAdministration]           // src/Infrastructure/Authorization/
[HttpPost("{tenantId}/v1/tenants/backup")]  // ← marks THIS operation, nothing else
```

The middleware reads it off the endpoint metadata (`GetMetadata<IAllowParentTenantAdministration>()`),
exactly like it already honours `[AllowAnonymous]` — so it works for controllers (attribute on action
or controller) and for minimal APIs (`.WithMetadata(new AllowParentTenantAdministrationAttribute())`),
and the decision is visible where the operation is instead of in a path list that drifts. **An
unmarked endpoint behaves exactly as before**, which is why shipping this widens nothing: so far
**no endpoint in the estate carries the marker**.

| Should carry it later | Must never carry it |
|---|---|
| Tenant backup / restore / clone (asset-repo `TenantController`, when those move from `system/…` to `{tenantId}/…`) | Any GraphQL endpoint (`/{tenantId}/graphql`) as a whole — use the per-request predicate below |
| Archive data export / import | Entity / query / stream-data read and write routes |
| Operator fixup and reconcile routes that act *on* a tenant | `…/enable` / `…/disable` and other capability toggles — they change what the child *is*, and the child's own admin owns that |
| Tenant delete / detach — only if the product ever wants a parent to do it | Identity routes of the child (users, roles, clients): membership is the child's own directory |

Mechanics, and why each was chosen:

- **Service tokens are excluded — this is the reason the rule is safe at all.** A client-credentials
  token's `tenant_id` proves nothing: mirrored clients (`AutoProvisionInChildTenants`) share the
  parent's secret, so whoever holds a child's credentials holds the parent's, and a token minted
  without `acr_values` falls back to the **system tenant** — which is the
  **root** of the hierarchy. An ancestor rule on that path would therefore give every service client
  of the authority every tenant route in the estate: a large amplification of a known weakness. A
  *user* token's `tenant_id`, by contrast, means a real authentication against that tenant's user
  directory. Service clients that genuinely fan out keep using `CrossTenantServiceClientIds`.
- **Reach: the parent's own registry, one level.** The hierarchy is navigable **downwards only** —
  each tenant's database holds one `RtTenant` record per *direct* child, and there is no published
  API returning a tenant's parent. A subtree walk is therefore a descending BFS whose *width* is
  unbounded and whose every intermediate node must be materialised as a tenant context (CK
  auto-imports, connection pool); capping the depth does not cap that, and capping the width would
  make an authorization answer depend on registry enumeration order. The deep case that actually
  occurs is covered exactly anyway: for the **system** tenant the registry consulted *is* the
  platform-wide one, so a platform operator authenticated in the system tenant reaches every tenant —
  correct, the system tenant being the root. If a *mid-level* parent ever needs its grandchildren,
  the honest fix is an upward walk over the system registry's `ParentTenantId` (O(depth), no
  fan-out), which needs an engine API that does not exist today — not a fan-out dressed up as a
  depth cap.
- **Equality costs nothing.** The exact match is answered before the metadata lookup and before any
  resolution, and the hierarchy is only consulted on a marked endpoint with a *different* tenant.
  Pinned by a call counter in the tests, not by reading the code.
- **One resolution per tenant pair per minute.** `ITenantHierarchyReader` /
  `TenantHierarchyReader` (`src/Infrastructure/Services/`, singleton, registered by
  `AddOctoServiceInfrastructure`) reads through `ISystemContext` — already a per-request dependency of
  `TenantMiddleware`, so no new dependency — using `IsChildTenantExistingAsync`, deliberately **not**
  `TryGetChildTenantContextAsync`, whose resolve runs the CK auto-imports (same reasoning as
  `IsTenantRegisteredAsync` in `docs/tenant-setup.md`). Answers are cached for
  `TenantAuthorizationOptions.TenantHierarchyCacheDuration` (default **60 s**, `TimeSpan.Zero`
  disables): a new child is unreachable for at most one TTL, a deleted one reachable for at most one
  TTL. **Negative answers are cached too** — the denial path is the attacker-controllable one. The
  cache is capped at 1024 pairs because the route tenant comes from the URL.
- **Fail closed everywhere.** An unreadable hierarchy, an unknown parent, or a host that marked an
  endpoint without registering the reader all answer "not related" (the last one with a warning), so
  the request falls back to the exact match.
- **No global on/off switch, on purpose.** Its scope is the set of marked endpoints, decided in code.
  A flag could only either break exactly those endpoints or — the dangerous direction — be widened
  into the blanket rule this deliberately is not.
- **Every grant is logged at `Information`**, naming the client id (never the `sub`), both tenants and the
  endpoint. The rule widens access and denies nothing new, so a `LogOnly` stage would observe
  nothing; the grant log is the equivalent record of who actually uses it. It is evaluated **before**
  the `UserTokenEnforcement` branch so that a granted access never appears in the user-token `LogOnly`
  inventory as "would be denied" — it would not be.

Tests: `tests/Infrastructure.Tests/Middleware/TenantAuthorizationMiddlewareTests.cs` (granted on a
marked test endpoint, denied on the identical unmarked one *without* asking the hierarchy, unrelated
tenant denied, service token never allowed by the rule, equality never resolves, missing reader fails
closed) and `tests/Infrastructure.Tests/Services/TenantHierarchyReaderTests.cs` (registry probe not
context materialisation, positive and negative caching, TTL of zero, self is not a child, unreadable
hierarchy fails closed).

### Per-request opt-in on a shared endpoint

A GraphQL endpoint never carries the marker; it carries the per-request predicate `IAllowParentTenantAdministrationRequest`,
and the CK methods behind it apply the same rule for a closed method list. Both are described in
`docs/parent-tenant-administration.md`.

## Denials name their reason

Every 403 this middleware produces — user path and service path — now carries a JSON body
`{"message": "..."}` naming the reason and the remedy, and the user-path `Enforce` denial is logged
as a **Warning** (it used to set the bare status code silently, so an operator saw a generic
"access denied" toast and found nothing in the logs). The body shape matches what
`MmHttpErrorInterceptor` (octo-frontend-libraries, shared-services) renders for a 403 with a
message, so the reason reaches the operator's toast.

The motivating incident: the Studio's "Restore Tenant" flow uploaded a backup and called the
tenant-routed `restore-from-upload` on bot-services for a tenant that had just been **deleted**.
The parent-tenant rule above only grants access to an *existing* child, so the request failed on
this exact branch with nothing actionable anywhere. The marked-endpoint denial message therefore
covers both causes in one sentence ("not an existing child tenant of it — if the tenant was
deleted, re-create it first") without telling an unrelated caller which of the two applies, and
mentions that a tenant created moments ago may take up to one TTL of the hierarchy cache (60 s) to
be recognized. The body is written best-effort (`Response.HasStarted` guard).

## A route tenant that does not exist

The gate does not read the tenant registry, so it lets requests to a tenant that does not exist through in several cases:
an own-tenant token of a tenant that was deleted, the `LogOnly` modes (the asset repository runs the user path in `LogOnly`),
and a child that was deleted within one TTL of the hierarchy cache. The endpoint then fails resolving the tenant with
`TenantException` (`IsTenantNotFound`, e.g. `ISystemContext.FindTenantContextAsync` in the asset repository's GraphQL user
context builder). Unhandled, that was an HTTP 500 — in production with an empty body, on the local stack behind
`UseDeveloperExceptionPage()` as `text/plain` with the exception and its stack trace.

The middleware therefore catches that exception from the rest of the pipeline and, when the **route** tenant is really not
registered (`ISystemContext.IsTenantRegisteredAsync`), answers with the gate's error contract (`{"message": ...}`, JSON):

| Caller | Status | Message |
|--------|--------|---------|
| token of the route tenant, allow-listed cross-tenant service client, request without a bearer principal (cookie or anonymous; accepted: `TenantMiddleware` answers every caller of an unknown tenant with 404 too) | `404` | `Tenant '<id>' does not exist.` |
| user token of another tenant | `403` | the denial message of the `Enforce` path: the combined "not an existing child" message for a parent-administration endpoint or request, otherwise "Sign in to tenant ..." |
| service token of another tenant (not allow-listed) | `403` | the service-token denial message ("Request the token with acr_values=tenant:...") |

The mapping adds no new existence oracle. Under `Enforce` a foreign caller gets exactly the answer it gets for a refused
existing tenant. Under `LogOnly` (or `Disabled`) a foreign token reaches an existing tenant's endpoint, so a missing tenant
was already distinguishable (it was a 500) and stays so (now a 403); hosts that run `TenantMiddleware` (`UseOctoTenants()`)
answer an unknown tenant with 404 to every caller anyway.

The exception keeps its way (old behaviour) when the missing tenant is not the route tenant (the route tenant is registered),
when the host has no `ISystemContext`, when the registry probe throws, or when the request was aborted; a response that has
already started (e.g. a WebSocket after the upgrade) is not touched. A tenant re-created between the endpoint's failure and
the probe also keeps the exception — a race of milliseconds, accepted. Each mapping is logged at `Information` with the
route tenant, the status and the client id.

Tests: `tests/Infrastructure.Tests/Middleware/TenantAuthorizationMiddlewareTenantNotFoundTests.cs` (every caller kind,
the cases that keep the exception) and `TenantNotFoundPipelineTests.cs` (TestServer pipeline in `Development` behind
`UseDeveloperExceptionPage()` and in `Production`; asserts that no body carries the exception type or a stack frame).

## Metric of the decisions

Every decision of the tenant check is counted next to its log line in `octo.tenant_auth.decisions` (meter
`Meshmakers.Octo.TenantAuthorization`, `TenantAuthorizationMetrics`), labels `outcome`, `token_kind`, `mode`, `client_id`,
`route` (route template) and `transport` (`http` here; `method` for a parent-tenant grant of a CK method call, AB#10955),
never tenant, user, `sub` or token values. Label values, scope and queries:
[tenant-generation-check.md](tenant-generation-check.md#decisions-of-the-tenant-check).

## Tenant role policies: scope plus role in one place

`services.AddOctoTenantRoleAuthorization()` and `options.AddTenantRolePolicy(policyName, roleName)`
(`src/Infrastructure/Authorization/TenantRoleAuthorizationExtensions.cs`) define "scope `octo_api` full access
**plus** a role of the tenant in the token". Lifted from the asset repository's `TenantAdministrationPolicy`;
use it for every operation that administers the tenant itself (capability enable/disable, tenant
administration) instead of a local `RequireAssertion`. The role is probed as raw `role` claim and as the
inbound-mapped `ClaimTypes.Role` (`TenantRoleAuthorizationHandler.HasTenantRole`).

- Scope and role are ONE requirement (`TenantRoleRequirement`), checked scope first. A refusal is a `403` with the JSON body
  `{"message": "..."}` (the shape of the denial bodies above) naming whichever is missing (the scope `octo_api`, else the role):
  `ForbiddenReasonAuthorizationResultHandler` replaces `IAuthorizationMiddlewareResultHandler` and writes the reason
  of a failed `TenantRoleRequirement`; every other outcome stays with the framework default. A host that already
  registers its own result handler must chain it.
- Fail closed: a host that adds the policy but not `AddOctoTenantRoleAuthorization()` has no handler for the
  requirement and refuses every request.
- Error code: `AddTenantRolePolicy(policyName, roleName, errorCode)` puts the code into the refusal
  (`TenantRoleAuthorizationFailureReason.Code`), and the 403 body becomes `{"message": "...", "code": "<errorCode>"}` for a
  missing scope and a missing role. Without a code the body stays `{"message": "..."}`. Used by the asset repository's
  `DataModelManagementPolicy` (`DataModelManagementRequired`).
- Tests: `tests/Infrastructure.Tests/Authorization/TenantRoleAuthorizationTests.cs`.
