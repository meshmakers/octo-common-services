# AGENTS.md

Instructions for coding agents in this repository. Detail lives in `docs/`; read the matching file before
changing the code it covers.

## What this repo is

Shared .NET infrastructure libraries used across all OctoMesh backend services. See `README.md`
for the published package list. Targets .NET 10, DebugL for local development.

## Read before you change

<!-- >>> generated: routing -->
| When you change | Read first |
|---|---|
| `src/ArtifactStorage/**`, `tests/ArtifactStorage.Tests/**`, `src/Infrastructure/DistributionEventHub/**` | `docs/artifact-storage.md` |
| `src/Infrastructure/Blueprints/**`, `tests/Infrastructure.Tests/Blueprints/**`, `src/Contracts/DistributionEventHub/Messages/BlueprintApplied.cs`, `src/Contracts/DistributionEventHub/Messages/BlueprintUpdated.cs` | `docs/blueprint-capabilities.md` |
| `src/Infrastructure/DataProtection/**`, `tests/Infrastructure.Tests/DataProtection/**` | `docs/data-protection.md` |
| `src/Observability/**`, `src/Infrastructure/Routing/**`, `src/Infrastructure/Cors/**`, `src/**/TenantMiddleware.cs`, `src/Infrastructure/Middleware/Cookie*.cs` | `docs/http-pipeline.md` |
| `src/Methods/Audit/**` | `docs/method-audit.md` |
| `src/Methods/Dispatching/**` | `docs/method-dispatcher.md` |
| `src/Methods/Handlers/**`, `src/Methods/Typed/**`, `src/Methods/Configuration/**`, `src/Methods/Operations/**`, `src/Methods/Facades/**`, `src/Methods.MongoDb/**` | `docs/method-host.md` |
| `src/Methods/Metrics/**`, `src/Observability/ObservabilityBuilder.cs` | `docs/method-metrics.md` |
| `src/Methods/InProcess/**`, `src/Methods/Authorization/**`, `src/Methods/Redaction/**` | `docs/method-pipeline.md` |
| `src/Contracts/DistributionEventHub/Methods/**`, `tests/Contracts.Tests/Methods/**`, `src/Methods/Idempotency/**` | `docs/method-wire-contract.md` |
| `src/Notifications/**`, `tests/Notifications.Tests/**`, `tests/Notifications.IntegrationTests/**`, `azure-pipelines.yml` | `docs/notification-ck-model.md` |
| `src/RestDeprecation/**`, `src/Swagger/Transformers/**`, `tests/RestDeprecation.Tests/**` | `docs/rest-deprecation.md` |
| `src/Infrastructure/**/TenantAuthorization*.cs`, `src/Infrastructure/Authorization/**`, `src/Infrastructure/Services/*TenantHierarchyReader.cs` | `docs/tenant-authorization.md` |
| `src/Infrastructure/TenantGeneration/**`, `tests/Infrastructure.Tests/TenantGeneration/**`, `src/Methods/Authorization/CkMethodCallerTenantCheck.cs` | `docs/tenant-generation-check.md` |
| `src/Infrastructure/Services/DefaultConfigurationCreatorServiceStandardized.cs`, `src/Infrastructure/Services/TenantReconcilerOptions.cs` | `docs/tenant-reconciler.md` |
| `src/Infrastructure/Services/**`, `src/Infrastructure/Consumers/**`, `src/Infrastructure/Initialization/**`, `src/Contracts/DistributionEventHub/Commands/**` | `docs/tenant-setup.md` |
<!-- <<< end generated: routing -->

Background, not path-triggered: `docs/parent-tenant-administration.md` (parent-tenant rule of CK methods and of shared
endpoints such as GraphQL, the CK keys `allowParentTenantAdministration` and `anyTenantCaller` (AB#10955); read it before changing `CkParentTenantAdministrationMethods`, the evaluator's call-context overload or the request predicate),
`docs/method-handler-sdk.md` (developer guide with a working sample),
`docs/method-performance.md` (replica sharing, dispatch overhead and redelivery measurements, with the
repeat commands), `docs/method-adversarial-suite.md` (attack cases, results, findings) and
`docs/concepts/tenant-provisioning-lifecycle.md` (concept of durable tenant provisioning).

## Build & test

```bash
dotnet build Octo.Common.Services.sln -c DebugL
dotnet test  Octo.Common.Services.sln -c DebugL --filter "FullyQualifiedName!~SystemTests"
```

Versions come only from the pipeline: `Directory.Build.props` has no release fallback, so a
Debug/Release build without `-p:OctoVersion=X.Y.Z` (or `-p:OctoNugetPrivateServer=<feed>` for the main
line `0.1.*`) fails fast with MSBuild error `OCTO0001`. Use `-c DebugL` locally. Every project in
`Octo.Common.Services.sln` must map the solution configuration `DebugL` to the project configuration
`DebugL`: `TestAssemblyCorrectMigrations` was mapped to `Debug` and so restored `3.4.*` packages from
nuget.org inside a DebugL build, which only surfaced once the fallback was gone.

This repository restores the upstream `999.0.0` packages from `../nuget`, so on a fresh workspace build the
dependency chain first (`Invoke-BuildAll -configuration DebugL`, octo-tools). Its exit code and return value do not show
a failed upstream build: continue only when the summary reports `Percentage of successful builds: 100%`.

Propagate the produced `Meshmakers.Octo.Services.*.999.0.0.nupkg` files from `bin/DebugL/` into
`../nuget` so downstream services (Asset-Repo, Reporting, Identity, ...) pick up local changes. A copy alone
leaves a service that already restored `999.0.0` on its cached version: use `Invoke-BuildRange`, which copies
the packages and purges their cached versions.

### Tests

`tests/Infrastructure.Tests` — xUnit + FakeItEasy. `Infrastructure.csproj` exposes internals to this
assembly via `<InternalsVisibleTo Include="Infrastructure.Tests" />` so internal middleware such as
`TenantMiddleware` can be unit-tested directly (see `Middleware/TenantMiddlewareTests.cs`).
`tests/RestDeprecation.Tests` — TestServer tests of the REST deprecation headers, counter, startup validation and
OpenAPI transformer.

## Before you commit

1. `dotnet build Octo.Common.Services.sln -c DebugL` succeeds with zero warnings
   (`TreatWarningsAsErrors=true` in `Directory.Build.props`).
2. The test command above reports 0 failed. `tests/Methods.IntegrationTests` starts a private RabbitMQ
   container and needs Docker.
3. Changed a method wire contract type: refresh the golden files and review the diff
   (see `docs/method-wire-contract.md`).
4. Changed a method path (filter, transport, handler host): add its cases to the adversarial suite
   (`docs/method-adversarial-suite.md`) before it ships.
5. Update the doc in `docs/` that covers the code you changed, in the same commit.
6. If you touched `AGENTS.md` or any file in `docs/`: `Test-OctoAgentDocs -Fix` reports 0 errors.
   It rewrites the generated routing table, so run it before you stage, not after.

## Rules

- **This repository is public.** No work item ids, internal hostnames, customer or tenant names, or secrets
  in code comments, docs or test names.
- **Do not map `/metrics` on the main listener** and do not make `/health` anonymous
  (`docs/http-pipeline.md`).
- **One `TenantIdRouteConstraint`.** Do not add a local copy to a host (`docs/http-pipeline.md`).
- **Tenant authorization is cross-repo.** Every host calls both `UseOctoTenantAuthorization()` and
  `AddOctoTenantAuthorization(builder.Configuration)`; one configurator owns the JWT bearer scheme and
  `AddJwtBearer()` is called without an argument (`docs/tenant-authorization.md`).
- **Never log a `DistClientDto`, a `CkMethodRequest` payload, a caller token, a method result or a staging
  location's `RevealUri()`.** Keep the redacting `ToString()` overrides when you add members.
- **Every CK attribute declares `ownership`** (`OCTO-CK001`, `docs/notification-ck-model.md`).
- **A merge to `main` publishes System.Notification** to the private CK catalog by default; a pipeline run can
  switch it off (`docs/notification-ck-model.md`).
