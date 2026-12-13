---
background: true
description: Parent-tenant administration beyond REST endpoints: the CK method opt-in key (and the transitional closed list), anyTenantCaller, the per-request predicate of the tenant gate, logs, metrics and tests.
---

# Parent-tenant administration of CK methods and shared endpoints

The REST rule (`[AllowParentTenantAdministration]`, `docs/tenant-authorization.md`) lets a **user** token of a parent tenant
administer a registered child tenant on marked endpoints. The same administration operations exist as CK methods, called
through an endpoint that also serves tenant content (the asset repository's GraphQL endpoint). This doc describes how the
rule reaches them without widening anything.

## The method opt-in and the caller-tenant rule

The rule (`src/Methods/Authorization/CkParentTenantAdministrationMethods.cs`,
`CkMethodCallerTenantRule.EvaluateAsync`, `CkMethodCallerTenantCheck.CheckAsync`, `CkMethodAuthorizationEvaluator`, tests
`tests/Methods.Tests/Authorization/CkParentTenantAdministrationTests.cs`, `CkMethodAuthorizationKeysTests.cs` (one test per
abuse case of the opt-in keys) and the REST-vs-method parity matrix `ParentTenantAdministrationParityTests.cs`): the method
counterpart of the REST rule of `[AllowParentTenantAdministration]` (`tenant-authorization.md`).

**Opt-in.** A method opts in through its CK v2 declaration `authorization.allowParentTenantAdministration: true`
(engine meta model, message 104: only together with a non-empty `roles` list and without `anyTenantCaller`), read from the CK
cache of the **call** tenant (`ICkMethodAuthorizationDefinitionSource`); an unknown definition does not opt in.
**Transitional:** the closed list `CkParentTenantAdministrationMethods` (`System.Bot/TenantRepository.Dump-1`, `.Restore-1`,
`.ExportArchiveData-1`, `.ImportArchiveData-1`; ordinal match) is still honoured (`IsOptedIn` = key OR list) until System.Bot
declares the key; then the list is deleted. Never add an id. A list entry grants nothing the key would refuse (tested).

A **user** token (`sub`) issued for tenant P may call an opted-in method on tenant C when
`ITenantHierarchyReader.IsChildTenantAsync(P, C)` is true: one level for an ordinary parent, the whole estate for the system tenant,
cached and fail-closed (no reader registered, or a reader that throws = refused). The opt-in lives at the method, never on an
endpoint; every other method keeps the exact match. Service tokens never use it (exact match plus `CrossTenantServiceClientIds`
as before). Only a **declared role** grants on this path: the evaluator, given the call context
(`Evaluate(..., CkMethodCallContext(tenantId, methodId))`), refuses a user token of another tenant on its own unless the method
opts in and the caller holds one of its roles (`CkMethodDenial.ParentTenantAdministrationNotAllowed`); `allowSelf`,
`anyTenantCaller` and the administrator default never grant there, so a host that skipped the tenant rule still refuses. The
default interface implementation of the context overload refuses every user token of another tenant. The tenant generation
step checks `tenant_gen` against the **token tenant P**, so a P token from before P was recreated is refused on this path as on
the own-tenant path. Always enforcing, no switch: the `LogOnly`/`Disabled` modes of the HTTP side never apply here. Where it
runs: the asset-repo gateway (`CheckAsync` with the definition, transport label `gateway`), the in-process filter
(`CkMethodCallerTenantFilter`, optional `ITenantHierarchyReader` and `ICkMethodAuthorizationDefinitionSource`, the definition read
only for a caller of another tenant), the authorization filter and the bus handler host (evaluator with the call context), and the
bus host's token validation (`ICkMethodCallerTokenValidator.ValidateForRequestAsync` with the CK type, called through the
`ValidateAsync(CkMethodRequest)` extension; the default interface implementations fall back to `ValidateForMethodAsync` and then
to the exact match). The synchronous `CkMethodCallerTenantCheck.IsRefused` and `ValidateAsync(token, tenant)` without a method
keep the exact match. Operation records of these
methods are readable by the parent through the asset repository's `runtime.operations` (records of the closed list only);
`CkMethodOperationQuery.MethodIds` restricts a store query to a method set (an empty set matches nothing).
**Still the closed list:** the asset repository's `runtime.operations` read for a parent and its GraphQL request predicate
(`GraphQlParentTenantAdministrationRequest`) classify by `CkParentTenantAdministrationMethods` alone, not by the declared key.
The list stays their source until a follow-up switches both to the declared key; the operation-handle read of a method that
opts in only through the key follows with that switch.

**Grant line and metric only for an actual grant.** The tenant rule (`CkMethodCallerTenantRule.EvaluateAsync`) only
decides; it neither logs nor counts. A grant of the rule is handed on as a `CkMethodParentTenantGrant` and recorded only after
every later check allowed the call:

| Transport | Where the grant is recorded | Checks that run before it |
|---|---|---|
| in-process | `CkMethodHandlerInvoker`, right before the handler runs (the grant is handed over by `CkMethodParentTenantGrantScope`; `CkMethodInvocationFacts.ParentTenantGrant` is informational). No filter records, with or without `CkMethodAuthorizationFilter` | tenant rule, tenant generation (band 150), every later filter (authorization, idempotency: a replay or an in-progress answer is not a grant), the invoker's declared authorization, parameter validation, entry guard |
| bus | `CkMethodHandlerInvoker`, right before the handler runs (`CkMethodTokenValidationResult.ParentTenantGrant`) | token validation, tenant rule, tenant generation, declared authorization, parameter validation, entry guard |
| gateway (asset repository) | its own line after step 1 (scopes, roles); it never counts | tenant rule, declared authorization |

Recording writes the Information line of the parent-tenant administration rule (client, never the `sub`; token tenant, call tenant, method id, the place
of the check; never the token or the parameters) and counts `octo.tenant_auth.decisions` with outcome `allowed_parent_admin` and
label `transport=method`, once per call. A refused call (no role, missing scope, stale tenant generation, a refusal or replay by any
later filter, invalid parameters) writes only its refusal: 0 grant lines, 0 counts, however the host registered the filters. A handler that fails or
throws **after** the grant was recorded (right before it ran) does not undo it: the call was allowed and the handler ran with the
parent's right, so the audit line and the count stay. **Difference to REST:** the middleware's outcome `allowed_parent_admin` (`transport=http`) is still the
tenant-level decision of `TenantAuthorizationMiddleware`, counted before the endpoint's own authorization runs; a REST request
the endpoint then refuses for a missing role is still counted there. Read `transport=http` as "passed the tenant gate",
`transport=method` as "allowed and executed".

**One answer for a refused call.** A user token of another tenant that calls an opted-in method gets the answer of a
home-tenant caller without the right, `METHOD_FORBIDDEN` with reason `not-authorized` (`CkMethodCallerTenantRule.RefusalReason`),
in every case: the call tenant is not a child (sibling, unrelated, child to parent, a grandchild of an ordinary parent), the
hierarchy lookup failed or no reader is registered, the tenant generation of P is stale, or the role is missing. The response
therefore does not reveal whether the target is a child of the caller's tenant; the server log keeps the verdict
(`UserTenantMismatch`, `TenantGeneration`, the evaluator's denial). A method **without** the opt-in and a service token keep the
answer `tenant-not-allowed` (the parent rule never applies to them, so it tells nothing about the hierarchy).

## Any caller of the tenant (`anyTenantCaller`)

`authorization.anyTenantCaller: true` (CK v2; message 104: not together with `roles` or
`allowParentTenantAdministration`) replaces only the role check, and only for a **user** token (`sub`) mapped from an access
token whose `tenant_id` is the call tenant: `octo_api` and every declared scope are still required, the caller-tenant rule is
unchanged, data permissions still filter in the handler. A service token, a principal a service built for its own job and a token
of another tenant (also a parent's) keep the rules of the declaration (default-deny: administrators only). The evaluator honours
the key only in the context overload; without the call context the default-deny stays.

## The per-request predicate of the tenant gate

A GraphQL endpoint serves the child's data **and**, through CK methods, the same administration operations as the REST
jobs routes (backup, restore, archive data export/import). It must never carry the endpoint marker, so it carries the
endpoint metadata `IAllowParentTenantAdministrationRequest` instead (`src/Infrastructure/Authorization/`): a predicate
that classifies **one request**. The middleware applies the parent-tenant rule to a user token of another tenant only
when the endpoint has no marker, the predicate answers `true` **and** `ITenantHierarchyReader` confirms the child — the
same hierarchy lookup, cache, reach and grant log as above, counted as `allowed_parent_admin`. A request the predicate
does not classify keeps the exact match (and gets the ordinary denial message); a classified request on a tenant that is
not a child gets the combined "not an existing child" message. The predicate is asked only after the equality check and
only for user tokens with a `tenant_id`; service tokens never reach it. A predicate that throws (also a cancellation
the client did not cause) counts as `false`. The middleware buffers the body before it asks the predicate and rewinds it
afterwards, so the endpoint always gets the whole body. The grant log names the basis (`endpoint marker` or
`request predicate`). The predicate is asked before the hierarchy lookup on purpose: an administration request on a tenant
that is not a child gets the combined "not an existing child" message, like the REST rule.

The predicate must fail closed: `true` only when **every** operation of the request is an administration operation,
`false` for anything it cannot classify (batches, fragments, unknown fields, unreadable bodies). The operations behind it
check the caller again: the CK method rule (`CkParentTenantAdministrationMethods`, `docs/method-pipeline.md`) and, in the
asset repository, the operation reader. The implementation of the asset repository (`GraphQlParentTenantAdministrationRequest`)
accepts one `application/json` POST made exclusively of the closed method calls or `runtime.operations` reads. Tests:
`tests/Infrastructure.Tests/Middleware/TenantAuthorizationMiddlewareRequestPredicateTests.cs`.
