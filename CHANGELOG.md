# Changelog

All notable changes to the `Meshmakers.Octo.Services.*` packages. Versions come from the pipeline (AB#6291), so
entries are grouped by work item until a release assigns the version.

## Unreleased

### Fixed

- **AB#11786** — A CK method handler that reconnects to the broker after the dispatcher's first discovery request is found again
  without waiting for its next heartbeat. Before, only the first send the broker returned (and the waits of the hand-over) asked
  the handlers to announce themselves; a handler still reconnecting then stayed unknown and every call failed with
  `METHOD_HANDLER_NOT_AVAILABLE` until its heartbeat (up to the heartbeat interval). Now a call refused before the send asks
  again while the method's last entry ended with a returned send: from 5 s to 5 min after that end, at most once per 5 s per
  method and once per second overall, so a hot loop of refused calls cannot flood the broker. A handler that answers but whose
  queue stays unbound is sent one call per 5 s instead of none until its heartbeat. Withdrawn, expired and never announced
  methods ask nothing. Docs: `docs/method-handler-sdk-delivery.md`.

- **AB#11350** — A service announces its CK methods again after a broker outage without a restart. An announcement has a time
  limit of 10 s and is repeated 2 s after a failure; before, one publish that never returned ended the heartbeat for good. New
  public `CkMethodAnnouncementPublisher` and `AddCkMethodAnnouncements()` (included in `AddCkMethodHandlers`), one warning per
  outage and one information for its end, health check `CkMethodAnnouncements` (`Degraded`, no `ready` tag). Discovery answers,
  the discovery request at start, the withdrawal (5 s) and removing the endpoints at shutdown (10 s) are limited too. Behaviour
  change: a first announcement that cannot be sent no longer fails the start, the heartbeat repeats it. Docs:
  `docs/method-handler-sdk.md`.

### Changed

- **AB#11755** — The trace of a call over the bus now carries the event hub's own span source. The event hub (no longer on
  MassTransit) writes the W3C trace context into the request envelope as `MT-Activity-Id`, the header MassTransit 8.5.12 used,
  and starts the send and process spans of a command on the `ActivitySource` `Meshmakers.Octo.DistributionEventHub`;
  `AddObservability()` subscribes to it and keeps `AddSource("MassTransit")` for replicas still on MassTransit during a
  rolling update (one trace in both directions). **Behaviour change for operators:** the hub-side send/process spans of a
  CK method call are no longer in the source `MassTransit`; a deployment that lists the span sources in
  `OTEL_DOTNET_AUTO_TRACES_ADDITIONAL_SOURCES` adds `Meshmakers.Octo.DistributionEventHub` (and keeps `MassTransit` until no
  replica runs on it). Docs: `docs/method-metrics.md`.

### Added

- **AB#11311** — `AddObservability()` exports the meter `Meshmakers.Octo.DistributionEventHub`: the gauge
  `octo.eventhub.endpoint.faulted` and the counters `octo.eventhub.endpoint.faults` / `.recoveries` show a message endpoint
  that stopped receiving after the broker refused its login. The health check `EventHubEndpoints` on `/health` comes with
  the library. Additive, no change in the consuming service.

- **AB#10950** — `CkImportPreCheckRequest` / `CkImportPreCheckResponse` (request/response on
  `QueueNames.CkImportPreCheckCommand` = `octo::asset-repo::ck-import-pre-check`, enum `CkImportPreCheckKind`): the bot
  service's CK import methods ask the asset repository to run its REST import pre-checks and to cache exactly the judged
  models; the job is queued only with the keys of an accepted answer. `CkMethodPrincipal.IsDelegated` (init-only,
  default `false`): set by `FromClaimsPrincipal` for a token with `act` or `amr` `delegation`/`impersonation`, so a
  method handler can pass the caller's principal kind on as the REST import does. Additive: a new message type and
  queue, a new property. Merge order: this package first, then the asset repository (consumer) and the bot (client).
  `CkImportPreCheckResponse.UpdateSet` / `Blockers` (`CkImportUpgradeBlocker`, the members of the REST refusal's
  `blockers`) and `RefuseUpgradeBlocked`: a `CK_UPGRADE_BLOCKED` answer carries the blockers in structured form, so the
  method callers print the same list as after a REST refusal. Additive; an older answer reads as empty lists.
  `CkImportPreCheckResponse.FileName` / `CompileErrors` / `CompileWarnings` (`CkImportCompileFinding`, the members of
  the REST refusal's `errors`/`warnings`) and `RefuseCompileFailed`: a `CK_MODEL_COMPILE_FAILED` answer carries every
  compile finding in structured form. Additive; an older answer reads as empty lists.

- **AB#10955** — CK method authorization keys `allowParentTenantAdministration` and `anyTenantCaller` (engine meta model,
  CK v2). `ICkMethodAuthorizationEvaluator.Evaluate(..., CkMethodCallContext)` (default interface implementation refuses every
  user token of another tenant): a parent's user token passes only an opted-in method with a declared role (new denial
  `ParentTenantAdministrationNotAllowed`); `anyTenantCaller` passes a user of the call tenant with `octo_api` and the declared
  scopes. The authorization filter and the bus handler host pass the context. `CkParentTenantAdministrationMethods.IsOptedIn`
  (key OR the transitional closed list); `CkMethodCallerTenantCheck.CheckAsync` overload with the definition and metrics;
  `CkMethodCallerTenantFilter` and `CkMethodCallerTokenValidator` read the definition through the optional
  `ICkMethodAuthorizationDefinitionSource`; `ICkMethodCallerTokenValidator.ValidateForRequestAsync` (with the CK type, default
  falls back to `ValidateForMethodAsync`). `octo.tenant_auth.decisions` gets the label `transport` (`http` for the middleware,
  `method` for a parent-tenant grant of a CK method call, `TenantAuthorizationMetrics.RecordMethodParentTenantAdministration`).
  Behaviour change: a host that accepted a user principal of another tenant for a method without the opt-in now refuses it at
  the evaluator too. The grant line and the `transport=method` count are written only for an actual grant: in-process by the
  handler invoker right before the handler runs, after every filter (authorization, idempotency) and its own evaluator (no filter
  records, so a call any later step refuses or replays writes nothing, whatever filters the host registered), on the bus by the handler host after the tenant generation and the
  declared authorization (`CkMethodParentTenantGrant`, `CkMethodInvocationFacts.ParentTenantGrant`,
  `CkMethodTokenValidationResult.ParentTenantGrant`); `CkMethodCallerTenantRule.EvaluateAsync` no longer logs or counts. A
  refused user token of another tenant on an opted-in method answers `not-authorized` (the answer of a missing right), not
  `tenant-not-allowed`, so the response does not reveal whether the target is a child. Docs:
  `docs/parent-tenant-administration.md`, `docs/tenant-authorization.md`, `docs/tenant-generation-check.md`.

- **AB#10592** — `ImportRtCommandRequest.InitiatedByClientId` (optional, `string?`): the `client_id` of the caller's token,
  as the export requests already carry it. The bot passes it to the engine (`RtImportCallerContext.ClientId`), so the
  RT import's write-guard log lines name the client, never the subject. Additive on the wire: a message of an older
  producer carries none (the lines name the client `none`), an older consumer ignores the field. Merge order: engine
  first, then this package, then the bot and asset repository.

- **AB#10393** — `DeprecatedCallClientId` (public, `Meshmakers.Octo.Services.RestDeprecation`): the `client_id` label
  rules of `octo.rest.deprecated.calls` (validated token claim, `anonymous`, `octo-pipeline-sa-*` → `octo-pipeline-sa`,
  longer than 200 characters or after 1000 distinct ids → `other`) as one public method `Label(ClaimsPrincipal?)`, so the asset
  repository's `octo.graphql.deprecated.calls` uses the same code instead of a copy. The REST counter's labels are
  unchanged; both counters share the process-wide set of known client ids. Docs: `docs/rest-deprecation.md`.

- **AB#10054** (security) — `CkMethodAuditRecord.TokenKind` (optional, `string?`) with the values of
  `CkMethodAuditTokenKinds` (`user`, `service`) and the metadata key `CkMethodAuditEvent.Keys.TokenKind` (`tokenKind`).
  The key is written only when the producer sets the member, so records and events of producers that do not set it are
  unchanged (same keys, same message, same level); old serialized records deserialize with `TokenKind = null`. The
  communication controller sets it on its REST fallback event, so the role-missing calls of service tokens can be
  counted before that fallback closes for them.

- **AB#10297** — opt-in background startup initialization: `AddOctoServiceInfrastructure(...).RunTenantInitializationInBackground()`
  lets `HostedInitializer` run the startup pass (tenant setup with CK model upgrades, bus start, tenant start, service
  initializers) in the background, so Kestrel binds and `/healthz/live` answers at once; the new readiness check
  `TenantInitialization` (tag `ready`) keeps `/healthz/ready` at 503 until the pass ended. A failure of the pass as a
  whole logs Critical and stops the host with exit code 1; a running pass logs its progress every 60 s.
  `TenantInitializationState.WhenCompleted` lets hosted services wait for the pass. Default off: hosts that do not opt in
  behave as before (the check reports healthy once the host started). New log line per tenant and step:
  `Tenant initialization step {Step} for tenant '{TenantId}' {Outcome} in {DurationMs} ms` (all hosts).
  Docs: `docs/tenant-setup.md`, "Startup initialization and readiness".

- **AB#10108** (security) — `ImportRtCommandRequest.InitiatedByRoleNames`: the role names of the caller that started
  an RT import through the API (from its token). The consumer passes them to the engine (`RtImportCallerContext.Roles`),
  which applies the caller's data-permission write rules to the import. Optional and additive on the wire; a message
  without roles (older producer) is judged by the engine as a caller without roles (fail closed for types with an
  enforced write policy).

- **AB#6054** (security) — agent tokens are accepted only by the MCP agent endpoint. `UseOctoTenantAuthorization()` now
  starts with `AgentTokenRefusalMiddleware`: a token whose `scope` contains `octo_agent` gets `403` with the error code
  `AgentTokenNotAccepted` (`{"statusCode":403,"statusDescription":"Forbidden","code":"AgentTokenNotAccepted","message":...}`)
  on every endpoint without `IAllowAgentTokens`, before every early exit of the tenant gate (anonymous endpoints, cookie
  principals, routes without a tenant); with bearer credentials present (header or `?access_token=`) it authenticates the
  `Bearer` scheme itself; an endpoint policy that refuses the token first answers with the same body through
  `ForbiddenReasonAuthorizationResultHandler` (hosts with `AddOctoTenantRoleAuthorization()`). New: `AgentTokens` (`AgentScope`, `NotAcceptedErrorCode`, `IsAgentToken`, `WriteRefusalAsync`),
  `IAllowAgentTokens` / `[AllowAgentTokens]` / `.AllowAgentTokens()`, `UseOctoAgentTokenRefusal()` for hosts without the
  tenant gate; the CK method caller token check on the bus refuses agent tokens with reason `agent-token-not-accepted`
  (`CkMethodTokenReasons.AgentTokenNotAccepted`). **Compatibility:** tokens without `octo_agent` are not affected; the
  MCP service must mark its `MapMcp` routes `.AllowAgentTokens()` when it takes this version. Docs:
  `docs/tenant-authorization.md`.

- **AB#9578** (security) — capabilities a blueprint needs are switched on by the platform. `BlueprintApplied` and
  `BlueprintUpdated` get the optional, init-only `CkModelDependencies` (names of the CK models the blueprint depends on, as
  the blueprint engine computed them; `null` from older publishers). New `IBlueprintCapabilityReconciler`
  (`Meshmakers.Octo.Services.Infrastructure.Blueprints`, `AddBlueprintCapabilityReconciler(configuration)`, options section
  `BlueprintCapabilities`): enables the hosting service's capability for the tenant of the event only when the tenant
  resolves (not the system tenant), the named blueprint is installed there in exactly that version and the dependencies
  contain `System.Communication` (Communication) or `System.Ai` (AI and Communication); no dependencies = nothing; AI waits
  for Communication and never enables it; never disables, never throws, idempotent; an automatic enable is logged at
  Information (tenant, blueprint, capability, trigger), only a failure to enable as warning/error; the tenant lookup is retried because a
  tenant created with a blueprint publishes the event before the registry commits. **Compatibility:** additive - the
  record constructors and `Deconstruct` are unchanged, older consumers ignore the property, a message of an older
  publisher reads as `null` and enables nothing. Consumers: octo-communication-controller-services, octo-ai-services.
  Known limitation: CK-to-CK dependencies are not followed; the blueprint declares `System.Ai` / `System.Communication`
  directly. Docs: `docs/blueprint-capabilities.md`.

- **AB#9399** (security) — outgoing HTTP client logs carry no header values. `AddObservability()` now replaces the
  framework's `IHttpClientFactory` logging handlers (categories `System.Net.Http.HttpClient.<name>.LogicalHandler` /
  `.ClientHandler`, same event ids, levels and messages) with a redacting handler: every request, response and content
  header value is written as `*` in the formatted message **and** in the structured properties (the framework redacts only
  the message, so JSON layouts with event properties shipped bearer tokens, cookies and transfer keys at Trace), and the
  query string as `?*`. A `PostConfigureAll` keeps `ShouldRedactHeaderValue` at "redact every header". `RemoveAllLoggers()`
  stays silent, `AddDefaultLogger()` gets the redacting handler; a client with its own `IHttpClientLogger` is not covered.
  New public: `HttpClientHeaderRedaction.AddOctoHttpClientHeaderRedaction(IServiceCollection)`. Hosts take effect with the
  package bump. Docs: `docs/http-pipeline.md`.

- **AB#9159** — CK method callers are no longer refused while a handler restarts or the broker reconnects. New dispatcher
  options `Methods:Dispatcher:HandlerHandOver` (default 3 s, at most 30 s, zero = off) and `Methods:Dispatcher:MaxWaitingCalls`
  (default 1000): after a withdrawal, an expiry or a returned send a call waits, counted from the moment the last entry of the method
  ended and capped by its deadline, for a new announcement before it is refused with `METHOD_HANDLER_NOT_AVAILABLE` /
  `no-live-handler` (unchanged envelope, log line and `ck.method.no_handler` meaning). After the broker returns a send the registry still
  listed, the dispatcher publishes a discovery request (internal `CkMethodHandlerDiscoveryRequester`: at most one in flight and one per
  second, repeated while calls wait in that hand-over, publish abandoned after 10 s), so live handlers re-announce at once instead of
  with their next heartbeat; a second return of the same instance within 30 s gets neither wait nor request. The hand-over wait holds no
  thread, follows the caller's cancellation and is bounded by `MaxWaitingCalls`; the warm-up wait is unchanged. A returned send makes a
  restored snapshot row first-hand, and a late withdrawal of an ended entry keeps its end. No public type or interface member
  changes. Docs: `docs/method-dispatcher.md`, `docs/method-handler-sdk-delivery.md`.

- **AB#8986** (security) — parent-tenant administration of CK methods, the method counterpart of the REST rule of
  `[AllowParentTenantAdministration]`. A **user** token issued for tenant P may call a method of the closed list
  `CkParentTenantAdministrationMethods` (`System.Bot/TenantRepository.Dump-1`, `Restore-1`, `ExportArchiveData-1`,
  `ImportArchiveData-1`) on tenant C when `ITenantHierarchyReader.IsChildTenantAsync(P, C)` is true (one level; the system tenant
  reaches the estate; fail-closed); every other method and every service token keeps the exact match. Always enforcing; the tenant
  generation is checked against P; every grant is logged at Information. New: `CkMethodCallerTenantCheck.CheckAsync` (async check
  with the rule; the synchronous `IsRefused` is unchanged), `ICkMethodCallerTokenValidator.ValidateForMethodAsync` (additive
  default interface member without the rule; the `ValidateAsync(CkMethodRequest)` extension now calls it), optional
  `ITenantHierarchyReader` in `CkMethodCallerTenantFilter` and `CkMethodCallerTokenValidator`,
  `CkMethodOperationQuery.MethodIds` (restricts a store query to a method set; empty set matches nothing; in-memory and MongoDB
  stores), and the endpoint metadata `IAllowParentTenantAdministrationRequest` (per-request predicate for an endpoint that also
  serves tenant content), which `TenantAuthorizationMiddleware` asks for a user token of another tenant and grants only with
  a registered child (counted as `allowed_parent_admin`). No member of an interface implemented in another repository changes
  without a default. Docs: `docs/parent-tenant-administration.md`.

- **AB#9033** (security) — `TenantAuthorizationMiddleware` counts every decision of its tenant check in the new counter
  `octo.tenant_auth.decisions` (meter `Meshmakers.Octo.TenantAuthorization`), labels `outcome` (`match`, `allowed_parent_admin`,
  `allowed_cross_tenant_client`, `not_checked`, `would_deny`, `would_deny_missing_tenant_id`, `denied`, `denied_missing_tenant_id`),
  `token_kind` (`user`, `service`), `mode`, `client_id` and `route` (route template, on refusals only); never tenant, user, `sub` or
  token values. At most 1500 label combinations per process, then `client_id`/`route` collapse to `other` (outcome kept).
  Registered by `AddOctoServiceInfrastructure()` and `AddOctoTenantAuthorization(...)`; request outcomes and log lines are unchanged.
  The operator plan uses it for gate (b) of the identity switch; observation window 1 day, chart values of the S2 switch filled in.
  Docs: `docs/tenant-authorization.md`, `docs/tenant-generation-enforce-plan.md`.
- **AB#8999** (security, AB#8970) — services check the access-token claim `tenant_gen` (issued by identity since AB#8997), so a
  token of a deleted tenant is not accepted by a new tenant with the same id. `TenantAuthorizationMiddleware`, the CK method bus host
  (`CkMethodCallerTokenValidator`) and the in-process transport (`CkMethodCallerTenantFilter`, via
  `CkMethodCallerTenantRule.CheckGenerationAsync`) compare it with the current generation of the token's `tenant_id` (also on the
  parent-tenant path; the system tenant and tenants without lifecycle record are never refused; allow-listed cross-tenant service
  clients on another tenant are not checked). New option `TenantAuthorization:TenantGenerationEnforcement` = `Disabled` | `LogOnly` |
  `Enforce`, **default `LogOnly`**: outcomes unchanged, `missing`/`mismatch` logged and counted. `Enforce` answers 403 /
  `METHOD_FORBIDDEN` (`tenant-not-allowed`), a failed lookup 503 / `METHOD_HANDLER_FAILED`. The generation is cached per instance
  (`TenantAuthorization:TenantGenerationCacheDuration`, default 30 s, below the delete tombstone time) and dropped by the tenant
  events. Metric `octo.tenant_auth.generation_checks` (meter `Meshmakers.Octo.TenantAuthorization`, registered in
  `ObservabilityBuilder`). Public for identity (AB#9017): `ITenantGenerationCheck`, `ITenantGenerationReader`,
  `TenantGenerationClaim`, `TenantGenerationFormat`, `TenantGenerationMetrics`, `AddOctoTenantGenerationCheck()`. No interface
  implemented in another repository changes; `CkMethodPrincipal` gets the init-only `TokenTenantGeneration`. Rollout: identity with the
  claim first; the switch to `Enforce` per environment follows AB#9000. Docs: `docs/tenant-generation-check.md`.

### Changed

- **AB#10535** — A running tenant initialization pass is no longer logged at Error on every readiness probe.
  `TenantInitializationHealthCheck` reports **Degraded** with the data entry `octo.readiness.notReady = true` while the
  pass runs (logged at Warning by `DefaultHealthCheckService`), and **Unhealthy** (Error) only when the pass failed or
  runs longer than the new option `TenantInitializationOptions.RunningBudget` (default 10 minutes, configuration
  `TenantInitialization:RunningBudget`, `0` turns it off; `RunningBudget` and `ProgressLogInterval` are now read from
  the section `TenantInitialization`, `OCTO_TenantInitialization__<Option>`, `RunInBackground` stays code-only;
  code-set values win in any registration order). The new constructor parameter of `TenantInitializationHealthCheck` comes after `timeProvider`,
  so existing positional calls still compile. `StartupHealthCheck` reports the same while the startup task runs. New
  `ReadinessHealthCheck` (Observability): `/healthz/ready` and `/health` of `MapObservability` answer 503 for a report
  that holds such a marked Degraded entry (`ReadinessHealthCheck.WritePlainText` is public for hosts that map their own
  readiness endpoint), so readiness is unchanged (503 until the pass ended, AB#10297); every other
  Degraded check keeps 200. Services that use `MapObservability` inherit it without own code. Docs:
  `docs/tenant-setup.md`, "Startup initialization and readiness".

- **AB#9595** — NuGet dependencies raised to the newest versions of the .NET 10 line (Microsoft.* stays on 10.0.15; 11.x
  moves with AB#9580): OpenTelemetry 1.21.0 (Prometheus exporter 1.21.0-beta.1), NLog 6.2.2, NLog.Web 6.3.0,
  Microsoft.IdentityModel 8.23.0, Microsoft.OpenApi 2.13.1, Swashbuckle.AspNetCore.SwaggerUI 11.0.1 (generated OpenAPI
  documents unchanged), Snappier 1.3.2, AWSSDK.S3 4.1.2, Azure.Storage.Blobs 12.30.2, Markdig 1.6.0, the Microsoft.Extensions
  Diagnostics/TimeProvider testing packages 10.11.1 and the test tooling. No API change.

### Fixed

- AB#10636 Fix (security): no log line of `TenantAuthorizationMiddleware` and `CkMethodCallerTenantRule` names the
  caller's subject (`sub`) any more. The user-token lines (inventory, denial, parent-tenant administration grant), the
  service-token lines and the unknown-tenant line name the caller by its client id through the engine's
  `RtLoggableCaller` (exactly the `client_id` claim, sanitized, `none` when missing). The decisions and the metrics are
  unchanged. Tests: `TenantAuthorizationMiddlewareTests` (`NoSubjectLogged_*`, user and client-credentials tokens,
  allow-listed client), `TenantAuthorizationMiddlewareTenantNotFoundTests` and `CkParentTenantAdministrationTests`.
- AB#10636 Fix (security): `AuthorizationMiddleware` (`UseAuthorization(policyName)`) no longer writes every claim of a
  refused token (`sub`, name, e-mail) to the log; the one warning names the policy, whether the caller is authenticated
  and its client id. The CK method audit event carries a log form (`AuditEvent.LogMessage`) that names the client
  (`CkMethodAuditRecord.CallerClientId`, additive) instead of the caller's subject, so a host that keeps the engine's
  `LoggingAuditEventSink` never logs the `sub`; the stored event keeps the subject. The audit filter and the dispatcher
  take that client id from the trusted principal (`TokenClientId ?? ClientId`, new optional `callerClientId` of
  `CkMethodAuditRecord.For`) and fall back to `request.Caller.ClientId`. Tests:
  `AuthorizationMiddlewareNoClaimValueLogTests`, `CkMethodAuditRecordLogMessageTests`.

- **AB#10478** — `CkMethodHandlerHeartbeatService.StopAsync` no longer throws `ObjectDisposedException` when the host
  disposed the service first (a test host torn down from two sides, more often under load): `DisposeAsync` now only
  cancels the heartbeat's token source instead of disposing it, so a later `StopAsync` still stops the loop and
  withdraws the handler.

- **AB#9100** (tests) — integration tests that failed now and then on loaded CI agents: the method bus tests
  (`CkMethodAuthorizationBusTests`, `CkMethodReplicaSharingBusTests`) send their first call only once the gateway's handler registry
  lists every handler instance they started (`HandlerReadiness`), and a failed call names its error code, parameters and the
  registry state; `CkMethodTraceAndMetricsBusTests` waits until the exported span chain from the handler span to the call span is
  complete (MassTransit ends its consume span after the handler answered); `HealthEndpointTests` binds port 0 instead of probing
  free ports; `PrometheusEndpointTests` probes two distinct ports and repeats a start whose port was taken in between. No assertion is
  weakened and no production code changes. The dispatcher's immediate refusal after a broker return or a withdrawal is product
  behaviour and is followed up in AB#9159.

- **AB#9117** (security) — a request to a route tenant that does not exist (deleted, or never created) no longer ends in an
  unhandled `TenantException` (HTTP 500; on the local stack, behind `UseDeveloperExceptionPage()`, `text/plain` with the stack
  trace). The gate passes such a request in `LogOnly`, for an own-tenant token and for a child deleted within the hierarchy cache
  TTL; the endpoint then failed resolving the tenant (asset repository GraphQL: `TenantUserContextBuilder`).
  `TenantAuthorizationMiddleware` now catches `TenantException.IsTenantNotFound` from the rest of the pipeline when the route
  tenant is not registered (`ISystemContext.IsTenantRegisteredAsync`) and answers JSON `{"message": ...}`: `404` for a caller of
  that tenant (or an allow-listed cross-tenant service client, or a request without a bearer principal), `403` with the denial
  message of the token's path for any other caller (no new existence oracle: under `Enforce` the same answer as for a refused
  existing tenant). A missing tenant other than the route tenant, a host without `ISystemContext`, a registry probe that throws and
  an aborted request keep the old behaviour. `LogOnly` therefore changes this one outcome (500 → 403). Every host that calls `UseOctoTenantAuthorization()` gets it with the package; no host change.
  Docs: `docs/tenant-authorization.md` ("A route tenant that does not exist").

- **AB#8969** — services with CK method handlers start reliably with several replicas. The startup validation of the method
  registrations (bus and in-process, order 15) used to skip a validation tenant whose CK cache was not loaded and then failed with
  "no such method" when a CK model import had unloaded the cache just before. It now loads the cache of every validation tenant itself
  (through the service's tenant context), retries a failed load (e.g. another replica's import still running) and repeats the check when
  the cache is unloaded again, all within the new option `Methods:CacheLoadTimeout` (default 2 min, `OCTO_Methods__CacheLoadTimeout`).
  A method that really does not exist still fails with the existing error; a cache that does not load in time fails with a distinct
  message naming the tenant and the cache load. No wire or CK model change.
- **AB#8881** (security) — a tenant created again with the id of a deleted tenant no longer reads the deleted tenant's method
  operation records. The store registrations (`AddCkMethodMongoOperationStore`, `AddCkMethodInMemoryOperationStore`) wrap the store in
  `CkMethodTenantGenerationOperationStore`: `GetAsync` / `ListAsync` ignore every record accepted before the current tenant's creation
  time (`ICkMethodOperationTenantGeneration`, from the tenant lifecycle record; unknown = no filter, unreadable = fail closed). This
  covers a purge on delete that failed and a record a call admitted just before the delete wrote after the purge. New
  `ICkMethodOperationTenantPurge.DeleteTenantAcceptedBeforeAsync` (default interface member, removes nothing) lets the tenant setup remove
  those records. `ICkMethodOperationStore` is unchanged; resolving it now gives the wrapper (the concrete store is `Inner`). A host that
  registers its own store must wrap it itself (`docs/method-handler-sdk.md`).
- **AB#8876** — `AuditEventAggregationFlushService` resolves the engine `AggregatingAuditEventSink` once in `StartAsync`
  instead of in `StopAsync`. A host that stops after its service provider was disposed (`WebApplicationFactory.Dispose`
  in integration tests, shutdown races) threw `ObjectDisposedException` out of `Host.StopAsync`. `StopAsync` resolves the
  aggregator only when `StartAsync` never ran (an earlier hosted service failed to start) and treats a disposed provider
  as nothing to flush; an `ObjectDisposedException` during the flush is logged at debug level. The shutdown-token bound
  is unchanged.

### Added

- **AB#8707** — `CkMethodJson.Options` binds generated runtime records (`Rt{Record}Record`) with their CK attributes only: a
  record array, string array or int array attribute (`IAttributeValueList<T>`) is read as a list into the record instead of
  failing with `NotSupportedException` (`METHOD_HANDLER_FAILED`), and the attribute bag members `attributes` / `ckRecordId` are
  no longer written to or read from method JSON. The generated `{Type}{Method}Parameters` of a model now work as handler
  parameter types also when a Record parameter holds a record array. Wire change for a Record *result*: only the CK attributes
  are written (before, the bag was written as well). No change to the generated model code.
- **AB#8776** (security) — public `CkMethodCallerTenantCheck.IsRefused(principal, callTenantId, methodId, tenantOptions, out error,
  out verdict)`: the caller-tenant rule of AB#8711 (`CkMethodCallerTenantRule`) and its refusal (`METHOD_FORBIDDEN`, `methodId`,
  `reason = tenant-not-allowed` / `token-invalid`) as one step for hosts that check before the invocation pipeline. The asset
  repository's method gateway runs it first, before role check, target load and parameter validation, so a foreign-tenant token the rule refuses
  learns nothing about the target. `CkMethodCallerTenantFilter` uses the same step (behaviour unchanged).
- **AB#8447** — `ICkMethodOperationTenantPurge.DeleteTenantAsync(tenantId)` removes every operation record of a deleted tenant
  (any state) from the operation store, so a new tenant with the same id never reads an operation of the old one. Implemented by
  `CkMethodInMemoryOperationStore` and `CkMethodMongoOperationStore`, registered by `AddCkMethodInMemoryOperationStore()` /
  `AddCkMethodMongoOperationStore()` (`AddCkMethodOperationTenantPurge()`; a no-op for a custom store). Additive:
  `ICkMethodOperationStore` is unchanged.
- **AB#7279** — `AddObservability()` registers the engine meter `Meshmakers.Octo.DataPermissions`
  (`octo.datapermissions.audit.violations`, tags `tenant`, `subject`, `type`, `action`): every AuditOnly data-permission
  violation is counted, while the audit log and the event store now only carry the first occurrence and one summary per
  window per key (engine `AggregatingAuditEventSink`, option `AuditEventAggregation:Window`, default 15 min).
  `AddOctoNotification()` adds `AuditEventAggregationFlushService`, which publishes the pending summaries when the host
  stops, while `EventRepositoryAuditEventSink` can still write to the event store. `Notifications` now references
  `Meshmakers.Octo.Runtime.Engine`.
- **AB#8711** — Every in-process CK method call checks the caller tenant once, centrally: `CkMethodCallerTenantFilter` (band
  `CkMethodInvocationFilterOrder.CallerTenant` = 150, registered with the local transport, always on) answers a call whose caller
  token was issued for another tenant `METHOD_FORBIDDEN` with `reason = tenant-not-allowed` before authorization, idempotency and
  the handler, independent of the HTTP tenant gate's `LogOnly` mode. Same rule as the bus host (`CkMethodCallerTenantRule`, now
  shared with `CkMethodCallerTokenValidator`; clients on `TenantAuthorization:CrossTenantServiceClientIds` pass). New init-only
  properties `CkMethodPrincipal.TokenTenantId` and `IsFromAccessToken`, set by `FromClaimsPrincipal`. Bus path unchanged.
  Consumers: a test principal for an in-process call needs a `tenant_id` claim of the route tenant.
- **AB#8705** — `ImportRtCommandRequest.InitiatedByPrincipalKind` (`RtPrincipalKind`, default `Unknown`): the producer (asset
  repository) sends whether the caller of an RT import is a signed-in person (`Interactive`) or a service client (`Client`), and
  the consumer (bot services) passes it to the engine's `RtImportCallerContext`, where CK types with a `writeAccess` block
  (AB#8574) admit or refuse the import by it. Optional and additive on the wire: a message of an older producer reads as
  `Unknown` (refused only by restricted types, fail closed), an older consumer ignores the field.

- **AB#8443** — asynchronous CK methods keep a durable operation record (F3.6, OD-5). A handler returns
  `CkMethodOutcome.Accepted(work)` / `CkMethodOutcome<TResult>.Accepted(work)` with an `ICkMethodOperationProgress` reporter;
  the host writes the record before the accepted envelope (`operationId`, `acceptedAtUtc`, `retryAfterSeconds`), runs the work
  once, stores progress, heartbeats and the final state, and a sweep ends operations of a lost handler as `METHOD_OUTCOME_UNKNOWN`
  (`reason` `handler-lost`). Store contract `ICkMethodOperationStore` (read by tenant and operation id, paged list by tenant with
  owner, method, state and since filters), `CkMethodInMemoryOperationStore`, and the new package
  `Meshmakers.Octo.Services.Methods.MongoDb` with `CkMethodMongoOperationStore` (collection `MethodOperations` in the system
  database, unique `tenantId + operationId`, TTL on `expiresAt`). Registration `AddCkMethodOperations()`,
  `AddCkMethodOperationSweep()`, `AddCkMethodMongoOperationStore()`, `AddCkMethodInMemoryOperationStore()`; settings
  `Methods:Operations` (`Retention` 7 d, 1 h to 30 d, validated at start). Counter `ck.method.operations` (`method_id`, `state`).
  Additive: no member was added to an interface another repository implements; synchronous handlers are unchanged.

- **AB#8529** — tenant role policies can carry a stable error code:
  `options.AddTenantRolePolicy(policyName, roleName, errorCode)` (new overload; the two-argument form is unchanged). A refusal of
  such a policy is a `403` with `{"message": "...", "code": "<errorCode>"}` instead of `{"message": "..."}`, for the missing scope
  and the missing role alike, so clients (SDK `ServiceProblem`, MCP tool results, Studio) can react to the code. New
  `TenantRoleRequirement.ErrorCode` and `TenantRoleAuthorizationFailureReason` (carries the code). First user: the asset
  repository's `DataModelManagementPolicy` (code `DataModelManagementRequired`). Additive and binary compatible.

- **AB#8415** — `[OctoRestDeprecated(Wave = "<name>", Link = …)]`: the dates of a deprecation wave come from the
  configuration section `RestDeprecation:Waves:<name>` (`Since`, `Sunset`, both optional; in the cluster
  `OCTO_RestDeprecation__Waves__<name>__Since|Sunset` from Helm values) instead of the code, because they are only known
  at rollout. A date that is not configured leaves its header out (`Deprecation` without `Since`, `Sunset` without
  `Sunset`); `Link`, OpenAPI `deprecated: true` (notice `Deprecated, use <link>.` without a sunset date) and the counter
  apply from the first deployment on. An invalid wave name, `Since`/`Sunset` on a wave attribute, or a malformed or
  out-of-order configured date fails the service at startup. Attributes without `Wave` behave as before.

- **AB#8421** — new package `Meshmakers.Octo.Services.RestDeprecation`: `[OctoRestDeprecated(Since, Sunset, Link)]`
  marks a REST action (or controller) deprecated. Every response of a marked endpoint, 4xx/5xx included, carries
  `Deprecation: @<unix seconds>` (RFC 9745), `Sunset: <IMF-fixdate>` (RFC 8594) and
  `Link: <url>; rel="deprecation"; type="text/html"` (plus `Link: <url>; rel="successor-version"`, RFC 5829, with the
  optional `Successor`); the OpenAPI operation is `deprecated: true` with the sunset date
  and link in its description; the counter `octo.rest.deprecated.calls` (meter `Meshmakers.Octo.RestDeprecation`,
  labels `endpoint`, `client_id`, `status_class`; pipeline service accounts `octo-pipeline-sa-*` reported as
  `octo-pipeline-sa`, never with the entity id) counts the remaining calls. Invalid attribute values fail the service
  at startup, naming the action. `AddObservability()` registers the mechanism and exports the meter;
  `AddOctoApiVersioningAndDocumentation()` adds the OpenAPI transformer. Unmarked endpoints are unchanged. See
  `docs/rest-deprecation.md`.

### Fixed

- **AB#8677** — a service no longer stops on start because another service upgrades a CK model in place at the same moment. The
  system tenant setup (`DefaultConfigurationInitializationService`) retries a failure the CK engine marked as "a CK model is being
  imported right now" (`Exception.Data` key `Meshmakers.Octo.CkModelImportInProgress`, set by `octo-construction-kit-engine-mongodb`),
  every 5 s within a total deadline of 5 minutes (one attempt can itself wait up to about 2 minutes in the engine, so the bound is
  time, not an attempt count), also when the mark sits inside an `AggregateException`. A timeout while waiting for the engine's CK
  model import lock (another service imports the model longer than the engine waits, about 90 s) is retried the same way; it is
  recognised exactly — a `TimeoutException` from `Meshmakers.Octo.Runtime.Engine.MongoDb` for a lock `ck_model_import_<model>` — and
  every other `TimeoutException` still fails the host start. After the deadline the original error fails
  the host start, and a stopping host ends the wait at once. Every other failure still fails the host start at once. Seen 2026-11-09 on the local stack:
  System.Bot 3.5.0 → 3.6.0 by BotServices while CommunicationController (embedded import of System.Communication) and PlatformServices
  (CK cache load) started; both hosts stopped. Child tenants were already non-fatal (AB#4690).

- **AB#8634** — security: a CK method call without a live handler is refused **before anything is sent to the broker**. The
  dispatcher (`AddCkMethodDispatcher`) now treats the handler registry as the gate of the bus send: no live entry for the method =
  `METHOD_HANDLER_NOT_AVAILABLE` / `no-live-handler` (same envelope, WARN line and `ck.method.calls` / `ck.method.no_handler`
  counting as before) and no call on the event hub. Before, one mandatory, non-persistent send carried the request, with its
  parameters (identity passwords) and the caller's token, to RabbitMQ, which returned it unroutable, and MassTransit logged
  `ERROR S-FAULT ... CkMethodRequest`. Generic for every method. New options `Methods:Dispatcher:RegistryWarmUp` (default 20 s: a
  freshly started dispatcher waits for announcements of methods it has not heard of yet) and
  `Methods:Dispatcher:RefuseWithoutLiveHandler` (default `true`; `false` = old advisory behaviour, emergency switch only). The send
  stays mandatory for a handler that crashed inside its TTL. No interface or contract change.

- **AB#8415** — `docs/rest-deprecation.md`, the XML docs and the tests describe the pipeline service account client
  ids correctly: `octo-pipeline-sa-{adapterRtId}` for an adapter's account, `octo-pipeline-sa-{configurationRtId}` for a
  standalone account (or a custom client id outside the prefix, reported as itself), not `octo-pipeline-sa-<tenant>`.
