using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.Tests.Services;

/// <summary>
///     Unit tests for the Phase-2 additions on
///     <see cref="DefaultConfigurationCreatorServiceStandardized" /> — the service-managed
///     blueprint apply loop. The pre-existing Enable/Setup/Start/Stop lifecycle is exercised
///     by integration tests in the host repos (Communication-Controller, Admin-Panel) and
///     is intentionally out of scope here.
/// </summary>
public class DefaultConfigurationCreatorServiceStandardizedTests
{
    private readonly ISystemContext _systemContext = A.Fake<ISystemContext>();
    private readonly ICommandClient<CreateIdentityDataCommandRequest> _commandClient =
        A.Fake<ICommandClient<CreateIdentityDataCommandRequest>>();
    private readonly IBlueprintService _blueprintService = A.Fake<IBlueprintService>();

    [Fact]
    public async Task RefreshHook_FiresWhen_DeferTenantStartFalse()
    {
        // Arrange — DeferTenantStart=false simulates the lifecycle-event path
        // (attach / restore / PosCreate / PosUpdate / manual Enable). The base's
        // SetupAsync must invoke the hook after SetupTenantAsync completes.
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null);
        sut.DeferTenantStart = false;

        // Act
        await sut.PublicSetupAsync("tenant-attach");

        // Assert
        Assert.Equal(1, sut.RefreshCalls);
        Assert.Single(sut.RefreshCallTenants);
        Assert.Equal("tenant-attach", sut.RefreshCallTenants[0]);
    }

    [Fact]
    public async Task RefreshHook_SkippedWhen_DeferTenantStartTrue()
    {
        // Arrange — DeferTenantStart=true simulates the cold-start initialization
        // loop. The refresh hook must NOT fire so a service that uses it for
        // force-re-apply work does not hammer every tenant on every pod restart.
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null);
        sut.DeferTenantStart = true;

        // Act
        await sut.PublicSetupAsync("tenant-cold");

        // Assert
        Assert.Equal(0, sut.RefreshCalls);
        Assert.Empty(sut.RefreshCallTenants);
    }

    [Fact]
    public async Task NoBlueprintService_IsNoOp()
    {
        // Arrange — service that opted into a prefix but did NOT supply the blueprint engine
        // dependencies. The apply loop must stay silent rather than NRE so subclasses that
        // forget the DI wiring still boot.
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null,
            embeddedSources: null,
            prefix: "System.Test.");

        // Act + Assert
        await sut.PublicApplyAsync("tenant-a", throwOnFailure: true);
        // No call to anything to verify — the assertion is "did not throw".
    }

    [Fact]
    public async Task NoMatchingBlueprints_DoesNotInvokeService()
    {
        // Arrange — sources contain blueprints from a different service that don't match
        // our prefix. The apply loop must not call ApplyBlueprintAsync at all.
        var sources = new[]
        {
            FakeSource("System.OtherService.A-1.0.0"),
            FakeSource("System.OtherService.B-1.0.0")
        };
        var sut = new TestCreator(_systemContext, _commandClient,
            _blueprintService, sources, prefix: "System.Test.");

        await sut.PublicApplyAsync("tenant-a", throwOnFailure: false);

        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                A<string>._, A<BlueprintId>._, A<bool>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task MultipleVersionsOfSameName_PicksLatest()
    {
        // Arrange — same blueprint name registered at versions 1.0.0 and 1.2.0; latest wins.
        var sources = new[]
        {
            FakeSource("System.Test.Foo-1.0.0"),
            FakeSource("System.Test.Foo-1.2.0"),
            FakeSource("System.Test.Foo-1.1.0")
        };
        var sut = new TestCreator(_systemContext, _commandClient,
            _blueprintService, sources, prefix: "System.Test.");

        StubApply(success: true);

        await sut.PublicApplyAsync("tenant-a", throwOnFailure: true);

        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                "tenant-a",
                A<BlueprintId>.That.Matches(b => b.FullName == "System.Test.Foo-1.2.0"),
                A<bool>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task OverrideIsServiceManagedBlueprint_AppliesExceptionBlueprint()
    {
        // Arrange — emulates Admin-Panel's pattern: prefix "System.UI." plus a hand-picked
        // additional blueprint outside the prefix ("System.TenantMode").
        var sources = new[]
        {
            FakeSource("System.UI.Cockpit-1.0.0"),
            FakeSource("System.TenantMode-1.0.0"),
            FakeSource("System.Communication.Release-1.0.0") // out — owned by another service
        };
        var sut = new ExtendedTestCreator(_systemContext, _commandClient,
            _blueprintService, sources);

        StubApply(success: true);

        await sut.PublicApplyAsync("tenant-a", throwOnFailure: true);

        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                "tenant-a",
                A<BlueprintId>.That.Matches(b => b.FullName == "System.UI.Cockpit-1.0.0"),
                A<bool>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                "tenant-a",
                A<BlueprintId>.That.Matches(b => b.FullName == "System.TenantMode-1.0.0"),
                A<bool>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                "tenant-a",
                A<BlueprintId>.That.Matches(b => b.FullName.StartsWith("System.Communication.")),
                A<bool>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task SkippedResult_IsTreatedAsSuccess()
    {
        // Arrange — single blueprint that returns Skipped (e.g. requires: didn't match).
        // Apply loop must not throw, must not call the failure hook.
        var sources = new[] { FakeSource("System.Test.Foo-1.0.0") };
        var sut = new TestCreator(_systemContext, _commandClient,
            _blueprintService, sources, prefix: "System.Test.");

        var blueprintId = new BlueprintId("System.Test.Foo-1.0.0");
        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                A<string>._, A<BlueprintId>._, A<bool>._, A<CancellationToken>._))
            .Returns(BlueprintApplicationResult.Skipped(
                "tenant-a", blueprintId, "test requires mismatch", new OperationResult()));

        await sut.PublicApplyAsync("tenant-a", throwOnFailure: true);

        Assert.Empty(sut.FailedHookCalls);
    }

    [Fact]
    public async Task ThrowOnFailureTrue_ThrowsOnFirstFailure()
    {
        var sources = new[]
        {
            FakeSource("System.Test.Foo-1.0.0"),
            FakeSource("System.Test.Bar-1.0.0")
        };
        var sut = new TestCreator(_systemContext, _commandClient,
            _blueprintService, sources, prefix: "System.Test.");

        StubApply(success: false);

        await Assert.ThrowsAsync<InitializationException>(() =>
            sut.PublicApplyAsync("tenant-a", throwOnFailure: true));
    }

    [Fact]
    public async Task ThrowOnFailureFalse_CallsHookAndContinues()
    {
        var sources = new[]
        {
            FakeSource("System.Test.Foo-1.0.0"),
            FakeSource("System.Test.Bar-1.0.0")
        };
        var sut = new TestCreator(_systemContext, _commandClient,
            _blueprintService, sources, prefix: "System.Test.");

        StubApply(success: false);

        await sut.PublicApplyAsync("tenant-a", throwOnFailure: false);

        // Both blueprints should be tried; the failure hook should fire for each.
        Assert.Equal(2, sut.FailedHookCalls.Count);
        Assert.Contains(sut.FailedHookCalls,
            c => c.blueprintId.FullName == "System.Test.Foo-1.0.0");
        Assert.Contains(sut.FailedHookCalls,
            c => c.blueprintId.FullName == "System.Test.Bar-1.0.0");
    }

    // ---------- AB#4208: FailedTenantHasNoIdentityCk must be retriable ----------

    [Fact]
    public async Task CheckSetupIdentity_ChildTenant_FailedTenantHasNoIdentityCk_Throws()
    {
        // Arrange — the Identity service has not yet imported the Identity CK into the
        // child tenant when the consumer is asked to create identity data, so it answers
        // with FailedTenantHasNoIdentityCk. The standardized creator must throw so the
        // outer SetupTenantAsync / RetryFailedTenantsAsync path buffers the tenant for
        // background retry instead of silently dropping it (see AB#4208).
        StubCreateIdentityDataResponse(CreateIdentityDataResult.FailedTenantHasNoIdentityCk);
        A.CallTo(() => _systemContext.TenantId).Returns("octosystem");

        var session = A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>();
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.TenantId).Returns("child-tenant");

        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null);

        // Act + Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PublicCheckSetupIdentityDataAsync(session, tenantContext));
    }

    [Fact]
    public async Task CheckSetupIdentity_ChildTenant_SeedPending_Throws_AndDoesNotMarkActive()
    {
        // Arrange — AB#4690. The Identity consumer created the service-owned identity data but reports that
        // the tenant itself has no roles yet: its identity default configuration (the
        // System.Identity.Bootstrap seed) has not run. Treating that as Success is exactly the bug — it
        // produced tenants recorded as Active with zero roles, where ProvisionCurrentUser can only ever
        // answer 503. The creator must throw so the tenant stays Creating and keeps being retried, and it
        // must not mark the tenant Active.
        StubCreateIdentityDataResponse(CreateIdentityDataResult.SuccessIdentityDataSeedPending);
        A.CallTo(() => _systemContext.TenantId).Returns("octosystem");

        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        var session = A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>();
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.TenantId).Returns("child-tenant");

        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore);

        // Act + Assert
        await Assert.ThrowsAsync<IdentityDataSeedPendingException>(() =>
            sut.PublicCheckSetupIdentityDataAsync(session, tenantContext));

        A.CallTo(() => lifecycleStore.MarkActiveAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => lifecycleStore.SetPhaseAsync("child-tenant", TenantLifecyclePhase.IdentityDataPending,
            A<string>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Reconciler_ClaimsOnlyTenantsOlderThanTheConfiguredMinimumAge()
    {
        // AB#8117: the claim carries the minimum age, so a brand-new tenant is left to the normal setup path.
        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore);

        await sut.RetryFailedTenantsAsync();

        A.CallTo(() => lifecycleStore.TryClaimForReconcileAsync(A<string>._, A<TimeSpan>._,
                TenantReconcilerOptions.Current.MinimumAge, A<CancellationToken>._))
            .MustHaveHappened();
        Assert.True(TenantReconcilerOptions.Current.MinimumAge >= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Reconciler_RecreatesTheMissingTenantUser_BeforeTheAttemptCounts()
    {
        // AB#8177: a user dropped under a running tenant used to burn the whole attempt budget on authentication errors.
        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        A.CallTo(() => lifecycleStore.TryClaimForReconcileAsync(A<string>._, A<TimeSpan>._, A<TimeSpan?>._,
                A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord
            {
                TenantId = "heal-tenant-1", State = TenantLifecycleState.Creating, AttemptCount = 3,
                CreatedUtc = DateTime.UtcNow.AddHours(-1)
            }).Once().Then.Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _systemContext.EnsureTenantDatabaseUserAsync("heal-tenant-1"))
            .Returns(TenantDatabaseUserEnsureResult.Created);
        A.CallTo(() => _systemContext.FindTenantContextAsync("heal-tenant-1"))
            .Throws(new InvalidOperationException("stop after the ensure"));
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore);

        await sut.RetryFailedTenantsAsync();

        A.CallTo(() => _systemContext.EnsureTenantDatabaseUserAsync("heal-tenant-1")).MustHaveHappenedOnceExactly();
        A.CallTo(() => _systemContext.FindTenantContextAsync("heal-tenant-1")).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(TenantDatabaseUserEnsureResult.AlreadyPresent, "evict-tenant-1")]
    [InlineData(TenantDatabaseUserEnsureResult.Created, "evict-tenant-2")]
    public async Task Reconciler_EvictsThePooledClientsOfAStalledTenant_OnceRateLimited(
        TenantDatabaseUserEnsureResult ensureResult, string tenantId)
    {
        // AB#8177: stale pooled connections of a stalled tenant keep failing with error 13 after the user is fixed.
        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        A.CallTo(() => lifecycleStore.TryClaimForReconcileAsync(A<string>._, A<TimeSpan>._, A<TimeSpan?>._,
                A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord
            {
                TenantId = tenantId, State = TenantLifecycleState.Creating, AttemptCount = 1,
                CreatedUtc = DateTime.UtcNow.AddHours(-1)
            }).Twice().Then.Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _systemContext.EnsureTenantDatabaseUserAsync(tenantId)).Returns(ensureResult);
        A.CallTo(() => _systemContext.FindTenantContextAsync(tenantId))
            .Throws(new InvalidOperationException("stop after the ensure"));
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore);

        // The same tenant is claimed twice within the heal interval: the second heal is rate limited.
        await sut.RetryFailedTenantsAsync();

        A.CallTo(() => _systemContext.EnsureTenantDatabaseUserAsync(tenantId)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _systemContext.InvalidateTenantRepositoryClientsAsync(tenantId, A<string?>._,
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Reconciler_DoesNotGiveUp_WhenTheBudgetWasSpentOnAMissingUser_ThatIsRecreatedNow()
    {
        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        A.CallTo(() => lifecycleStore.TryClaimForReconcileAsync(A<string>._, A<TimeSpan>._, A<TimeSpan?>._,
                A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord
            {
                TenantId = "heal-tenant-2", State = TenantLifecycleState.Creating, AttemptCount = 99,
                CreatedUtc = DateTime.UtcNow.AddHours(-1)
            }).Once().Then.Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _systemContext.EnsureTenantDatabaseUserAsync("heal-tenant-2"))
            .Returns(TenantDatabaseUserEnsureResult.Created);
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore);

        await sut.RetryFailedTenantsAsync();

        A.CallTo(() => lifecycleStore.RequeueForReconcileAsync("heal-tenant-2", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => lifecycleStore.MarkFailedAsync("heal-tenant-2", A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Theory]
    [InlineData(10, LogLevel.Information)] // young tenant: the normal setup race
    [InlineData(3600, LogLevel.Warning)] // a stall: worth a warning
    public async Task Reconciler_SeedPendingFailure_IsLoggedBelowWarning_OnlyForYoungTenants(
        int ageSeconds, LogLevel expected)
    {
        StubCreateIdentityDataResponse(CreateIdentityDataResult.SuccessIdentityDataSeedPending);
        A.CallTo(() => _systemContext.TenantId).Returns("octosystem");
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.TenantId).Returns("child-tenant");
        A.CallTo(() => tenantContext.GetAdminSessionAsync())
            .Returns(A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>());
        A.CallTo(() => _systemContext.FindTenantContextAsync("child-tenant")).Returns(tenantContext);

        var lifecycleStore = A.Fake<ITenantLifecycleStore>();
        A.CallTo(() => lifecycleStore.TryClaimForReconcileAsync(A<string>._, A<TimeSpan>._, A<TimeSpan?>._,
                A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord
            {
                TenantId = "child-tenant",
                State = TenantLifecycleState.Creating,
                AttemptCount = 1,
                CreatedUtc = DateTime.UtcNow.AddSeconds(-ageSeconds)
            }).Once().Then.Returns((TenantLifecycleRecord?)null);

        var logger = new CapturingLogger();
        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null, lifecycleStore: lifecycleStore,
            logger: logger);

        await sut.RetryFailedTenantsAsync();

        Assert.Contains(logger.Entries, e => e.Message.Contains("child-tenant") && e.Message.Contains("Reconcile attempt"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("Reconcile attempt") && e.Level != expected);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<DefaultConfigurationCreatorServiceStandardized>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task CheckSetupIdentity_ChildTenant_Success_DoesNotThrow()
    {
        // Positive control — the Success path must remain a normal return so a healthy
        // tenant is not put on the retry list.
        StubCreateIdentityDataResponse(CreateIdentityDataResult.Success);
        A.CallTo(() => _systemContext.TenantId).Returns("octosystem");

        var session = A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>();
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.TenantId).Returns("child-tenant");

        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null);

        // Act — must complete without throwing
        await sut.PublicCheckSetupIdentityDataAsync(session, tenantContext);
    }

    [Fact]
    public async Task CheckSetupIdentity_SystemTenant_FailedTenantHasNoIdentityCk_Throws()
    {
        // Same race can happen for the system tenant itself on a cold-start where the
        // Identity service has not yet finished its own bootstrap. Throwing keeps the
        // behaviour symmetrical so the system tenant also lands on the retry list.
        StubCreateIdentityDataResponse(CreateIdentityDataResult.FailedTenantHasNoIdentityCk);
        A.CallTo(() => _systemContext.TenantId).Returns("octosystem");

        // Configure system-tenant version lookup to return a "not yet provisioned" value so
        // CheckSetupIdentityDataAsync does NOT early-return before sending the command.
        A.CallTo(() => _systemContext.GetConfigurationAsync(
                A<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>._,
                A<string>._,
                A<DefaultConfigurationVersion>._))
            .Returns(Task.FromResult<DefaultConfigurationVersion?>(
                new DefaultConfigurationVersion { Version = -1 }));

        var session = A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession>();
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.TenantId).Returns("octosystem");

        var sut = new TestCreator(_systemContext, _commandClient,
            blueprintService: null, embeddedSources: null, prefix: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PublicCheckSetupIdentityDataAsync(session, tenantContext));
    }

    private void StubCreateIdentityDataResponse(CreateIdentityDataResult result)
    {
        A.CallTo(() => _commandClient.GetResponseWithRetry<EnumCommandResponse<CreateIdentityDataResult>>(
                A<CreateIdentityDataCommandRequest>._,
                A<int>._,
                A<TimeSpan?>._,
                A<CancellationToken>._,
                A<TimeSpan?>._))
            .Returns(Task.FromResult(new EnumCommandResponse<CreateIdentityDataResult> { Response = result }));
    }

    // ---------- helpers ----------

    private void StubApply(bool success)
    {
        A.CallTo(() => _blueprintService.ApplyBlueprintAsync(
                A<string>._, A<BlueprintId>._, A<bool>._, A<CancellationToken>._))
            .ReturnsLazily((string tid, BlueprintId bid, bool _, CancellationToken _) =>
                success
                    ? BlueprintApplicationResult.Success(
                        tid, bid,
                        new List<CkModelIdVersionRange>(),
                        new List<string>(),
                        entitiesCreated: 0,
                        new OperationResult())
                    : BlueprintApplicationResult.Failed(new OperationResult()));
    }

    private static IBlueprintEmbeddedSource FakeSource(string fullName)
    {
        var src = A.Fake<IBlueprintEmbeddedSource>();
        A.CallTo(() => src.BlueprintId).Returns(new BlueprintId(fullName));
        return src;
    }

    /// <summary>
    ///     Every deferred tenant start writes one line with tenant id, step, outcome and duration (the Dash0 query of the
    ///     startup initialization reads it), for a tenant that starts and for one that fails.
    /// </summary>
    [Fact]
    public async Task EveryDeferredTenantStart_LogsOneLineWithTenantIdOutcomeAndDuration()
    {
        var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<DefaultConfigurationCreatorServiceStandardized>();
        var sut = new StartTestCreator(_systemContext, _commandClient, logger, failingTenantId: "broken");
        sut.DeferStart("tenant-a", "broken");

        await sut.StartDeferredTenantsAsync();

        var lines = logger.Collector.GetSnapshot()
            .Where(r => r.Message.StartsWith("Tenant initialization step start for tenant", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, lines.Count);
        AssertLine("tenant-a", "succeeded", LogLevel.Information);
        AssertLine("broken", "failed", LogLevel.Error);

        void AssertLine(string tenantId, string outcome, LogLevel level)
        {
            var line = Assert.Single(lines, r => r.Message.Contains($"'{tenantId}'", StringComparison.Ordinal));
            Assert.Equal(level, line.Level);
            Assert.Matches($"^Tenant initialization step start for tenant '{tenantId}' {outcome} in \\d+ ms$", line.Message);
            var state = line.StructuredState!.ToDictionary(kv => kv.Key, kv => kv.Value);
            Assert.Equal(tenantId, state["TenantId"]);
            Assert.Equal("start", state["Step"]);
            Assert.Equal(outcome, state["Outcome"]);
            Assert.True(long.TryParse(state["DurationMs"], out _));
        }
    }

    /// <summary>A creator whose tenant start fails for one tenant; the deferred list is filled directly.</summary>
    private sealed class StartTestCreator(
        ISystemContext systemContext,
        ICommandClient<CreateIdentityDataCommandRequest> commandClient,
        ILogger<DefaultConfigurationCreatorServiceStandardized> logger,
        string failingTenantId)
        : DefaultConfigurationCreatorServiceStandardized(logger, systemContext, commandClient,
            identityDataVersionKey: "test-id-data-version", expectedIdentityDataVersion: 1,
            setupRetryTracker: new TenantSetupRetryTracker())
    {
        public void DeferStart(params string[] tenantIds)
        {
            // The deferred list is filled by the tenant setup (CK migrations, then "defer while the bus is down");
            // the test fills it directly.
            var field = typeof(DefaultConfigurationCreatorServiceStandardized).GetField("_deferredStartTenantIds",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            ((List<string>)field.GetValue(this)!).AddRange(tenantIds);
        }

        protected override Task StartTenantAsync(string tenantId) =>
            tenantId == failingTenantId
                ? Task.FromException(new InvalidOperationException("start failed"))
                : Task.CompletedTask;
    }

    /// <summary>
    ///     Minimal subclass that exposes the protected apply method publicly and records
    ///     failure-hook invocations for test assertions. Prefix is supplied per-instance.
    /// </summary>
    private sealed class TestCreator : DefaultConfigurationCreatorServiceStandardized
    {
        private readonly string? _prefix;

        public TestCreator(
            ISystemContext systemContext,
            ICommandClient<CreateIdentityDataCommandRequest> commandClient,
            IBlueprintService? blueprintService,
            IEnumerable<IBlueprintEmbeddedSource>? embeddedSources,
            string? prefix,
            ITenantLifecycleStore? lifecycleStore = null,
            Microsoft.Extensions.Logging.ILogger<DefaultConfigurationCreatorServiceStandardized>? logger = null)
            : base(
                logger ?? NullLogger<DefaultConfigurationCreatorServiceStandardized>.Instance,
                systemContext,
                commandClient,
                identityDataVersionKey: "test-id-data-version",
                expectedIdentityDataVersion: 1,
                blueprintService: blueprintService,
                embeddedBlueprintSources: embeddedSources,
                tenantLifecycleStore: lifecycleStore,
                setupRetryTracker: new TenantSetupRetryTracker())
        {
            _prefix = prefix;
        }

        public List<(string TenantId, BlueprintId blueprintId, OperationResult result)> FailedHookCalls { get; } = new();

        public int RefreshCalls { get; private set; }
        public List<string> RefreshCallTenants { get; } = new();

        protected override string? ServiceManagedBlueprintPrefix => _prefix;

        public Task PublicApplyAsync(string tenantId, bool throwOnFailure) =>
            ApplyServiceManagedBlueprintsAsync(tenantId, throwOnFailure);

        public Task PublicSetupAsync(string tenantId) => SetupAsync(tenantId);

        public Task PublicCheckSetupIdentityDataAsync(
            Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.IOctoAdminSession session,
            ITenantContext tenantContext) =>
            CheckSetupIdentityDataAsync(session, tenantContext);

        protected override Task SetupTenantAsync(string tenantId) => Task.CompletedTask;

        protected override Task RefreshTenantStateAsync(string tenantId)
        {
            RefreshCalls++;
            RefreshCallTenants.Add(tenantId);
            return Task.CompletedTask;
        }

        protected override Task OnServiceManagedBlueprintApplyFailedAsync(
            string tenantId, BlueprintId blueprintId, OperationResult operationResult, CancellationToken cancellationToken)
        {
            FailedHookCalls.Add((tenantId, blueprintId, operationResult));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     Variant that overrides <c>IsServiceManagedBlueprint</c> to match the Admin-Panel
    ///     pattern: prefix <c>System.UI.</c> plus an explicit allowlist for <c>System.TenantMode</c>.
    /// </summary>
    private sealed class ExtendedTestCreator : DefaultConfigurationCreatorServiceStandardized
    {
        public ExtendedTestCreator(
            ISystemContext systemContext,
            ICommandClient<CreateIdentityDataCommandRequest> commandClient,
            IBlueprintService blueprintService,
            IEnumerable<IBlueprintEmbeddedSource> embeddedSources)
            : base(
                NullLogger<DefaultConfigurationCreatorServiceStandardized>.Instance,
                systemContext,
                commandClient,
                identityDataVersionKey: "test-id-data-version",
                expectedIdentityDataVersion: 1,
                blueprintService: blueprintService,
                embeddedBlueprintSources: embeddedSources,
                setupRetryTracker: new TenantSetupRetryTracker())
        {
        }

        protected override string ServiceManagedBlueprintPrefix => "System.UI.";

        protected override bool IsServiceManagedBlueprint(BlueprintId blueprintId) =>
            base.IsServiceManagedBlueprint(blueprintId) || blueprintId.Name == "System.TenantMode";

        public Task PublicApplyAsync(string tenantId, bool throwOnFailure) =>
            ApplyServiceManagedBlueprintsAsync(tenantId, throwOnFailure);
    }
}
