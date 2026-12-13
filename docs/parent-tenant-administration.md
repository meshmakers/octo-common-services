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
abuse case of AB#10955) and the REST-vs-method parity matrix `ParentTenantAdministrationParityTests.cs`): the method
counterpart of the REST rule of `[AllowParentTenantAdministration]` (`tenant-authorization.md`).

**Opt-in (AB#10955).** A method opts in through its CK v2 declaration `authorization.allowParentTenantAdministration: true`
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
keep the exact match. Every grant is logged at Information with client (never the `sub`), token tenant, call tenant, method id and
the place of the check; never the token or the parameters. The places that execute the call (in-process filter, bus host) also
count it in `octo.tenant_auth.decisions` with outcome `allowed_parent_admin` and label `transport=method` (the middleware's
decisions carry `transport=http`); the gateway's pre-check does not count, so a call counts once. Operation records of these
methods are readable by the parent through the asset repository's `runtime.operations` (records of the closed list only);
`CkMethodOperationQuery.MethodIds` restricts a store query to a method set (an empty set matches nothing).

## Any caller of the tenant (`anyTenantCaller`)

`authorization.anyTenantCaller: true` (CK v2, AB#10955; message 104: not together with `roles` or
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
