---
description: "HTTP surface every host shares: /metrics and /health, message endpoint signals, tenant middleware, tenantId route constraint, CORS and the token cookie."
applies_to: ["src/Observability/**", "src/Infrastructure/Routing/**", "src/Infrastructure/Cors/**", "src/**/TenantMiddleware.cs", "src/Infrastructure/Middleware/Cookie*.cs"]
---

# HTTP pipeline

## `/metrics` is internal-only

`MapObservability()` serves the Prometheus scrape endpoint `/metrics` only to connections that arrive on
the port named by `Observability:PrometheusPort` (env `Observability__PrometheusPort`). Unset or `0` (the
default) means the endpoint does not exist (404) — metrics reach Dash0 through the OTLP exporter, nothing
scrapes `/metrics` today. The guard is the socket's local port, never the `Host` header (caller-controlled).

The port must be a Kestrel listener that the Service and the Ingress never route to (chart: container port
only, e.g. `ASPNETCORE_URLS=http://+:80;http://+:9464`). The endpoint used to sit on the main port and was
reachable unauthenticated through every public ingress, with tenant ids, pipeline names and pool ids in
the output. Do not map `/metrics` (or `MapPrometheusScrapingEndpoint`) on the main listener again;
`PrometheusEndpointTests` fails if you do.

## `/health` needs a Bearer token

`/health` writes the full health report (check names, status, descriptions, CPU/memory figures), so
`MapObservability()` lets only callers through that authenticate with the `Bearer` (JWT) scheme; anonymous
callers get `401` with `WWW-Authenticate: Bearer` and no body. Any valid token is enough, no role. The
check runs inside the endpoint (`WebApplicationExtensions.IsAuthenticatedAsync`), not through
`RequireAuthorization()`: it must not depend on `UseAuthorization()` (the mesh adapter never calls it) and
it fails closed (401) on hosts that register no `Bearer` scheme (EDA and FinAPI adapters). The browser
consumers (Studio / MeshBoard `HealthService`) send the user's token. `/healthz/live` and
`/healthz/ready` stay anonymous endpoints that return a plain-text status body for the kubelet probes. `HealthEndpointTests` fails
if `/health` becomes anonymous again. Its Kestrel listeners bind port 0 (the operating system picks a free port at bind time);
`PrometheusEndpointTests` needs the metrics port in the configuration before the host is built, so it probes two distinct free
ports and repeats the start with fresh ports when another process took one of them in between ("address already in use").

## Message endpoints: meter and health check

A receive endpoint that gave up after the broker refused its login gets no messages until the library in
octo-distributedEventHub has restarted it (its `docs/DEVELOPER.md`, "Recovery after a broker outage"). A service that calls
`AddOctoServiceInfrastructure(<address>)`, `AddObservability()` and `MapObservability()` shows this without code of its own:

| Signal | Where | Value |
|---|---|---|
| Meter `Meshmakers.Octo.DistributionEventHub` | OTLP export, registered in `ObservabilityBuilder` | gauge `octo.eventhub.endpoint.faulted` (number of faulted endpoints per label; 0 after the recovery or when the event hub retries the endpoint itself again; no series before the first fault), counters `octo.eventhub.endpoint.faults` and `octo.eventhub.endpoint.recoveries`; label `endpoint` |
| Health check `CkMethodAnnouncements` (hosts of CK methods) | `/health` (Bearer token) | `Degraded` while the service cannot announce its CK methods, `Healthy` after the recovery |
| Health check `EventHubEndpoints` | `/health` (Bearer token) | `Degraded` with the names of the faulted endpoints, `Healthy` after the recovery |

The label `endpoint` is the queue name with `*` for its random part, and `bus` for the reply endpoint of the command
clients. Several endpoints can share a label, so alert on `> 0`, not on `== 1`. `/health` shows the full queue names. A gauge
of 0 does not prove a recovery: an endpoint that the event hub retries, for example because another replica holds its exclusive
queue, is at 0 and still receives nothing. `octo.eventhub.endpoint.recoveries` counts only real recoveries.

`/healthz/ready` and `/healthz/live` keep answering 200 when the fault comes after a successful start, because a broker outage
must not take every service out of the load balancer. Two things ensure this: `EventHubEndpoints` has the tag `eventhub`, not
`ready`, and `AddOctoServiceInfrastructure` sets `AutomaticallyStartBusDuringStartup = false`, which removes the tag `ready`
from the event hub's check `masstransit-bus` (name kept from the MassTransit release). A host that sets it back to `true` gets a readiness that follows the bus. A login
refused during the start is different: the bus start is part of the initialization pass, so that pass fails and the host stops.

**`EventHubEndpoints` alone is not enough for the readiness of an adapter.** When the bus is stopped and started while the
broker is unreachable and the broker then refuses the login, the second start returns without an error although nothing is
received yet. In that state `EventHubEndpoints` is `Healthy` and the gauge shows no fault. Only the warning
`Broker login still fails` and the event hub's check `masstransit-bus` (`Unhealthy`) show it. An adapter can take this path,
because it retries a failed startup with a shutdown and a start. Its readiness must therefore also look at the state of the
bus, and an alert must also match that warning.

Test: `tests/Infrastructure.Tests/EventHubEndpointObservabilityTests.cs` (the library's own instruments and health check
registration against `AddObservability()`).

## Outgoing HTTP client logs carry no header values

`AddObservability()` calls `AddOctoHttpClientHeaderRedaction()` (`HttpClientHeaderRedaction.cs`). Invariant: for every
client created through `IHttpClientFactory` in the host, no request or response header value and no query string reaches a
log at any level, neither in the formatted message nor in the structured properties; header names stay.

The framework's logging handlers (`System.Net.Http.HttpClient.<name>.LogicalHandler` / `.ClientHandler`) write the headers
at Trace and redact only the formatted message: the structured state of the same event carries every raw value, and the
JSON layout of the reference `nlog.config` (`includeEventProperties="true"`) ships them, bearer tokens included.
`ShouldRedactHeaderValue` / `RedactLoggedHeaders` do not change the structured state. So an `IHttpMessageHandlerBuilderFilter`,
registered first in the service collection so it wraps every other filter, swaps those two framework handlers for a
redacting handler with the same categories, event ids (100-104), levels and messages:

- every header value (request, response and content headers) is written as `*`, in the message and in the properties;
- the URI is logged without user info and with a query string as `?*`;
- a `PostConfigureAll` sets `ShouldRedactHeaderValue` to redact every header, so a host cannot narrow it.

| Client configuration | Result |
|---|---|
| default, `RedactLoggedHeaders(...)`, `ConfigureHttpClientDefaults(...)` | redacting handler |
| `RemoveAllLoggers()` | no HTTP client log at all (allowed, e.g. a client that carries a secret in the body) |
| `RemoveAllLoggers().AddDefaultLogger()` | redacting handler (the framework handlers come back and are swapped) |
| own `IHttpClientLogger` (`AddLogger`, `AddExtendedHttpClientLogging`) | **not covered**: that logger writes what it decides and must redact on its own |
| `new HttpClient(...)` outside the factory | no logging handler at all |

Hosts that do not call `AddObservability()` do not get the redaction. `HttpClientHeaderRedactionTests` pins all rows of the
table, including a control that shows the raw values without the redaction.

## Multi-Tenancy Middleware

`UseOctoTenants()` (`src/Infrastructure/Configuration/ApplicationBuilderExtensions.cs`) registers
`TenantMiddleware` (`src/**/TenantMiddleware.cs`). For every tenant-scoped
route it resolves the tenant repository (404 if the tenant does not exist) and stores it in
`context.Items`. When the hosting feature `CanBeEnabled()` and is NOT enabled for the tenant, the
middleware short-circuits with **403 Forbidden**.

### Enabled-gate exemptions

The 403 enabled-gate is skipped for:

- The exact `SystemEndpoints` paths: `/system`, `/signin-oidc`, `/healthz`.
- **Feature lifecycle endpoints** — any path ending in `/enable` or `/disable`
  (case-insensitive). These endpoints manage the enabled-state itself, so gating them would make a
  disabled feature impossible to re-enable via its own API (a past regression: tenant-scoped
  `POST {tenantId}/v1/reporting/enable` returned 403 once reporting was disabled). Tenant resolution
  (404-if-missing + `context.Items`) still runs for these paths — only the enabled-check is skipped.

This relaxation is safe for all consumers: the gate only fires when `CanBeEnabled()` is `true`, and
services with no toggleable feature (e.g. Identity Services) never define `/enable` `/disable`
tenant routes, so their behaviour is unchanged.

## The `{tenantId:tenantId}` route constraint

`TenantIdRouteConstraint` (`src/Infrastructure/Routing/`) decides whether a path segment **can be** a
tenant id. Register it with `builder.Services.AddOctoTenantIdRouteConstraint()` — every host that
serves a tenant-addressed route must, or ASP.NET throws at startup on the unknown constraint key.

🔴 **It is a routing constraint, not an authorization check.** Whether the caller may address that
tenant is `TenantAuthorizationMiddleware`'s job; whether the tenant exists is the resolving service's.
Nothing that needs a lookup belongs here — the constraint runs during route matching, before
authentication, on every request.

It accepts exactly what tenant **creation** accepts (`TenantContext.ValidateTenantIdFormat`: at most
64 ASCII letters, digits, `-` or `_`), so it cannot reject a tenant that could exist. Keeping the two
in step is the point: a laxer constraint lets a segment that can never name a tenant travel on into
services that use it as a Mongo database name, a cache key or a directory name; a stricter one 404s a
real tenant. The length bound is duplicated rather than referenced — this assembly deliberately does
not depend on the runtime engine — and `TenantIdRouteConstraintTests` pins the shared value.

⚠️ **Consolidated from seven copies.** Every tenant-serving host used to carry its own `internal`
class plus its own `ConstraintMap.Add` line, and they had drifted: five accepted any non-null value
(whitespace and dot segments included), two carried an empty `if (isMatch) { }` block, asset-repo
wrote an untyped `HttpContext.Items["d"]` that nothing read, and only platform-services rejected an
empty string. Nothing made the divergence visible, which is the reason it is one implementation now.
Do not add a local copy back.

## CORS policy and the access-token cookie

- `CorsPolicyProvider` (registered by `AddOctoServiceInfrastructure()`, used by `app.UseCors()` without a policy name) allows
  exactly the registered client origins of the tenant in the first path segment (unknown tenant: system tenant), any header
  and method, **never credentials**. `OctoCorsOptions` (`services.Configure<OctoCorsOptions>(…)`) may add exposed headers
  and a preflight max-age; it cannot widen the origin list. bot-services uses it for the tus headers.
- `UseOctoCookieBasedAuthentication(path)` turns `?jwt_token=` into the Authorization header and the `OctoIdentityAccessToken`
  cookie **only below `path`** (default `/ui`, the Hangfire dashboard of bot-services; the root is refused). The cookie is
  HttpOnly, Secure, `SameSite=Strict`, `Path = PathBase + path`. Outside the path neither the query token nor the cookie is
  used, so API routes stay bearer-header only (`TenantAuthorizationMiddleware` no longer sees cookie-injected headers there).
  Consumers: bot-services (`/ui`); identity-services calls the parameterless overload but serves nothing below `/ui`.
- Tests: `tests/Infrastructure.Tests/Cors/KnownOriginsCorsPolicyTests.cs` (TestServer: unknown origin → no ACAO/ACAC on
  200/401/404/500 and preflight, known origin → ACAO + exposed headers, tenant-specific origins, no ACAC on bearer routes) and
  `tests/Infrastructure.Tests/Middleware/CookieBasedAuthenticationMiddlewareTests.cs` (Set-Cookie attributes, path scope).
