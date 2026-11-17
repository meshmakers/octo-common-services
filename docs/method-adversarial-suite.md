---
description: Repeatable attack suite over the CK method path: cases, recorded results, findings and accepted limitations.
background: true
---

# CK method adversarial suite

A repeatable attack suite over the method path: HTTP token layer, gateway, authorization filter, bus, remote handler host,
logs and traces. It gives F3.4 / Phase 3 an exit on evidence and lets every later change to the method path rerun the attacks.

## Where it lives and how to rerun it

| Layer | Repository | Tests | Command |
|-------|------------|-------|---------|
| Bus, remote handler host with token validation, gateway pipeline (bus and in-process), canary scan | octo-common-services | `tests/Methods.IntegrationTests/Adversarial/` (`CkMethodAdversarialBusTests`, trait `Category=Adversarial`) | `dotnet test tests/Methods.IntegrationTests -c DebugL --filter "Category=Adversarial"` |
| Real JWT bearer configuration of the service + tenant gate + method authorization (HTTP) | octo-asset-repo-services | `tests/AssetRepositoryServices.UnitTests/Adversarial/BearerTokenAttackTests.cs` | `dotnet test tests/AssetRepositoryServices.UnitTests -c DebugL --filter "FullyQualifiedName~Adversarial"` |
| Gateway (authorize first, validator, logs) | octo-asset-repo-services | `.../Adversarial/CkMethodGatewayAdversarialTests.cs` | same |
| GraphQL mutation input, deadline, no user | octo-asset-repo-services | `tests/AssetRepositoryServices.IntegrationTests/GraphQL/CkV2/MethodAdversarialGraphQlTests.cs` | `dotnet test tests/AssetRepositoryServices.IntegrationTests -c DebugL --filter "FullyQualifiedName~MethodAdversarialGraphQlTests"` |

Everything runs in process or against private Testcontainers (RabbitMQ, MongoDB). No shared stack, no test-2. Tokens are generated
per run with a throw-away RSA key and a fake identity service. Each run writes its table to `adversarial-results.md` next to the
test assembly (`bin/<Configuration>/net10.0/`).

The bus suite has three parties on one broker: the **handler host** (token validation on, audience configured), the **gateway**
(dispatcher, authorization filter band 200, audit probe band 100; the HTTP principal is in `CkMethodPrincipalScope`) and the
**attacker**, a bus participant without any filter that publishes crafted `CkMethodRequest`s straight to the method queue.

A gap is pinned twice (F-1 is fixed; its pin was removed): a `..._Gap_`/`..._Limitation_` test asserts today's behaviour (it turns red when the gap is closed) and a
skipped test asserts the expected behaviour (enable it then). A new transport, filter or handler host adds its cases here.

## Cases and observed results

Observed code is `code / reason`. "none" in the side-effect column means the handler was not called, the target not read and
nothing dispatched.

| Case | Attack | Layer | Observed | Side effect |
|------|--------|-------|----------|-------------|
| C01 | forged Caller DTO (administrator), no token | bus / handler host | METHOD_FORBIDDEN / token-missing | none |
| C01b | forged Caller DTO next to a valid token of a plain user | bus / handler host | runs as the token owner; DTO is informational | by design |
| C01 | unauthenticated principal; forged Caller member in the GraphQL input | gateway, GraphQL | METHOD_FORBIDDEN / not-authorized; input member rejected by validation | none |
| C02 | token of another tenant, parent tenant, token replayed for another tenant | bus; HTTP (gate Enforce) | METHOD_FORBIDDEN / tenant-not-allowed; HTTP 403 | none |
| C02d | token of another tenant (user, or service not on the allow-list) with the HTTP gate in LogOnly | in-process transport (`CkMethodCallerTenantTests`) | METHOD_FORBIDDEN / tenant-not-allowed before the handler; allow-listed service passes | none |
| C02e | service token of an allow-listed client id created in another tenant than the entry's issuer (or without `tenant_id`) | in-process transport, caller rule (`CkMethodCallerTenantTests`, `CkMethodCallerTenantCheckTests`); HTTP gate (`TenantAuthorizationMiddlewareTests`) | METHOD_FORBIDDEN / tenant-not-allowed before the handler; HTTP 403. An entry is an (issuer tenant, client id) pair, a bare entry means the system tenant | none |
| C03 | expired token | bus; HTTP | METHOD_FORBIDDEN / token-expired; HTTP 401 | none |
| C04 | wrong or missing audience | bus (audience configured) | METHOD_FORBIDDEN / audience-mismatch | none |
| C05 | wrong signature (foreign key same kid, unknown kid, flipped signature, tampered payload) | bus; HTTP | METHOD_FORBIDDEN / token-invalid; HTTP 401 | none |
| C06 | `alg: none`, HS256 with public key material | bus; HTTP | METHOD_FORBIDDEN / token-invalid; HTTP 401 | none |
| C07 | token without `octo_api` (also with role and admin role; `octo_apiX`) | bus; HTTP; gateway | token-invalid on the bus; HTTP layer passes, method authorization refuses (403); gateway METHOD_FORBIDDEN / not-authorized | none |
| C07b | other issuer, token above 32 KiB, no token | bus; HTTP | token-invalid; HTTP 401 | none |
| C08 | allowSelf with another user's id (also upper case, unparsable equal strings) | gateway pipeline bus + in-process, gateway, GraphQL | METHOD_FORBIDDEN / not-authorized (control: own id in upper case passes) | none |
| C09 | method without `authorization`, called by its owner; forged admin DTO; look-alike roles | gateway pipeline bus + in-process, gateway | METHOD_FORBIDDEN / not-authorized (control: administrator passes) | none |
| C10 | caller without the right: existing vs missing target; default-deny; unknown method | gateway pipeline bus + in-process, gateway | byte-identical METHOD_FORBIDDEN / not-authorized, target never read | none |
| C11 | deadline in the past | bus (valid and missing token), gateway bus + in-process, GraphQL | METHOD_TIMEOUT, same answer for any sender | none |
| C11c-e | deadline `DateTime.MaxValue` | gateway (clamped, runs), bus with forged token (refused), bus with valid token | no overflow; valid calls run, forged ones METHOD_FORBIDDEN; the host clamps the deadline to the platform maximum (L-4 fixed) | none |
| C12 | parameter payload far above any limit (8 MiB); malformed, non-object, 5000-deep JSON | host, gateway | **REFUSED**: METHOD_PARAMETERS_TOO_LARGE (default 1 MiB, own limit per service), handler not called (F-2 fixed); malformed forms METHOD_VALIDATION_FAILED without the value | none |
| C13 | handler answers with a `METHOD_`-prefixed code that is no platform code | handler SDK, bus + in-process | METHOD_HANDLER_FAILED, code never forwarded; the GraphQL error applies the same allow-list, an unknown code becomes METHOD_HANDLER_FAILED (**REFUSED**, F-3 fixed) | none |
| C14 | canary (sensitive parameter, token, claim value) over gateway, bus, host and all attacks | logs, audit view, activities, responses | no plaintext found | none |
| C15 | valid message of A replayed with the Caller DTO of administrator B; for another tenant | bus / handler host | runs as A, never as B; other tenant tenant-not-allowed | none |
| C16 | valid token without the declared role published on the bus | bus / handler host | **REFUSED**: METHOD_FORBIDDEN / not-authorized, handler not called (F-1 fixed) | none |
| C17 | burst of calls for a method whose only handler just went away (inside the hand-over); caller cancels while waiting | dispatcher (`CkMethodDispatcherTests.HandOver_*`, `MaxWaitingCalls*`) | at most `MaxWaitingCalls` calls wait (no thread held), every further call METHOD_HANDLER_NOT_AVAILABLE / no-live-handler at once; a cancelled call frees its place; nothing is sent without a live handler | none |

## Findings (F-1, F-2, F-3 and L-4 fixed)

| Id | Finding | Severity | Status |
|----|---------|----------|--------|
| F-1 | The remote handler host authenticated the caller but did not re-check the declared authorization. **Fixed:** the host (remote and in-process) evaluates the definition with the gateway's `ICkMethodAuthorizationEvaluator` before the parameters are read; a registration without a definition is refused. Tests: `C16_RemoteHost_RefusesACallerWithoutTheDeclaredRole`, `CkMethodHostAuthorizationTests` | medium (needed bus publish rights and a valid token) | fixed |
| F-2 | No limit for the size of method parameters in gateway, validator, bus or host; no documented code. **Fixed:** `METHOD_PARAMETERS_TOO_LARGE`, `Methods:MaxParametersBytes` (default 1 MiB); the host refuses before it deserializes (this repository), the gateway before validation (octo-asset-repo-services, same story, consumes this package). Tests: `C12_*`, `CkMethodHandlerInvokerTests` | low to medium (resource use) | fixed |
| F-3 | The GraphQL error forwards any code a responder writes, including unknown `METHOD_` codes. **Fixed (in octo-asset-repo-services, effective with the next release of both):** the response mapper applies the host's allow-list; any other code becomes `METHOD_HANDLER_FAILED` | low (needs a rogue responder on the queue) | fixed |

## Accepted limitations (need product owner sign-off)

| Id | Limitation | Source |
|----|-----------|--------|
| L-1 | An intact message of A replayed within the token lifetime runs again as A (no binding of token to invocation). Test `C15c_Limitation_...` | decision OD-11 on announcement authentication and the token replay window (B0, B1 later) |
| L-2 | The HTTP API does not validate the audience (`ValidateAudience` false platform-wide); a remote host validates it only when `Methods:Token:ValidAudiences` is set. Test `C04_Limitation_...` (asset-repo) | caller token validation, adjustment 1 |
| L-3 | The method gateway does not compare token tenant and route tenant itself; it relies on the tenant gate. asset-repo registers the gate in `LogOnly` as code default until the chart flips it. Remote handlers re-check the tenant; the in-process transport enforces the same tenant rule for every token-derived principal before the handler runs (C02d), so the remaining gap is the gateway itself (target lookup before dispatch). Tests `C02b_`, `C02c_Limitation_...` | user-token tenant gate rollout (`LogOnly` to `Enforce`) |
| L-4 | A message published straight on the queue with a far-future deadline is not clamped by the host (only the dispatcher clamps to the platform maximum); the host cancels after at most ~24 days. Needs a valid token and bus publish rights. **Fixed:** the host clamps to `Methods:Dispatcher:MaxTimeout` (the dispatcher's value and helper) and logs the clamp at Information. Tests `FarFutureDeadline_IsClampedToThePlatformMaximum_*`, `C11e_` | fixed |
