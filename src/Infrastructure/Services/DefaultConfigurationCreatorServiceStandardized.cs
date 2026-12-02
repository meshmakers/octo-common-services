using System.Collections.Concurrent;
using System.Diagnostics;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Infrastructure.Migrations;

namespace Meshmakers.Octo.Services.Infrastructure.Services;

/// <summary>
/// Standardized default configuration creator service
/// </summary>
/// <remarks>
/// This class is used to create the default configuration for a tenant for a service. It is used to create
/// Identity data for Identity Service using Distribution Event Hub, import CK model and create default data. There are methods
/// <see cref="StartTenantAsync"/> and <see cref="StopTenantAsync"/> which can be overridden to start and stop additional services
/// specific to the service.
///
/// There are two modes: A service is enabled for a tenant manually or automatically. If a service is enabled manually
/// during startup, only identity data is created. If a service is enabled automatically, the schema version and
/// default data get created.
/// </remarks>
public abstract class DefaultConfigurationCreatorServiceStandardized : DefaultConfigurationCreatorServiceBase,
    IConfigurationService
{
    private readonly ILogger<DefaultConfigurationCreatorServiceStandardized> _logger;
    private readonly ISystemContext _systemContext;
    private readonly ICommandClient<CreateIdentityDataCommandRequest> _createIdentityDataCommandClient;
    private readonly MigrationService? _migrationService;
    private readonly ICkModelUpgradeService? _ckModelUpgradeService;
    private readonly IRuntimeRepositoryProvider? _runtimeRepositoryProvider;
    private readonly string? _serviceEnabledKey;
    private readonly bool? _autoEnable;
    private readonly string _identityDataVersionKey;
    private readonly int _expectedIdentityDataVersion;
    private readonly FailedTenantRegistry? _failedTenantRegistry;

    // Per-instance owner id for the durable reconcile lease, so the Mongo lease is single-flight across
    // service instances / pods (AB#4348 Phase 2).
    private readonly string _reconcilerOwnerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
    private static readonly TimeSpan ReconcileLeaseDuration = TimeSpan.FromMinutes(2);
    private const int MaxReconcilePerTick = 50;

    private readonly List<string> _deferredStartTenantIds = new();
    private readonly List<string> _deferredIdentityDataTenantIds = new();
    private readonly HashSet<string> _pendingIdentityDataTenantIds = new();

    // Guards the three deferred/pending tenant collections above. SetupTenantAsync (which adds to
    // them) runs for many tenants in parallel via the foreground startup loop in
    // DefaultConfigurationInitializationService, and the deferred-start / background-retry lanes
    // mutate the same collections, so every access to them takes this lock. Never held across an
    // await: snapshot or mutate under the lock, then do the async work outside it.
    private readonly object _deferredCollectionsLock = new();

    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="logger">Logger</param>
    /// <param name="systemContext">System context of repository</param>
    /// <param name="createIdentityDataCommandClient">The command client to create identity data</param>
    /// <param name="identityDataVersionKey">The configuration key for the identity data version</param>
    /// <param name="expectedIdentityDataVersion">The expected value of the identity data version</param>
    /// <param name="migrationService">The migration service</param>
    /// <param name="ckModelUpgradeService">The CK model upgrade service for data migrations</param>
    /// <param name="runtimeRepositoryProvider">The runtime repository provider for getting schema versions</param>
    /// <param name="serviceEnabledKey">The configuration key if the service is enabled for a tenant</param>
    /// <param name="autoEnable">When true, all tenants are automatically enabled</param>
    /// <param name="setupRetryTracker">In-memory retry queue for failed setups (AB#7249); defaults to the process-wide instance</param>
    /// <param name="failedTenantRegistry">Optional registry for tracking tenants that failed during startup for background retry</param>
    /// <param name="blueprintService">
    ///     Optional <see cref="IBlueprintService"/> used by <see cref="ApplyServiceManagedBlueprintsAsync"/>.
    ///     Required only when the subclass sets <see cref="ServiceManagedBlueprintPrefix"/> (or overrides
    ///     <see cref="IsServiceManagedBlueprint"/>) to opt into the service-managed blueprint pattern. When
    ///     null, the apply loop is a no-op so services that do not own blueprints are not forced to register
    ///     the blueprint engine in DI.
    /// </param>
    /// <param name="embeddedBlueprintSources">
    ///     Optional embedded blueprint catalog injected via DI (`IEnumerable&lt;IBlueprintEmbeddedSource&gt;`).
    ///     Paired with <paramref name="blueprintService"/>; see its remark.
    /// </param>
    protected DefaultConfigurationCreatorServiceStandardized(
        ILogger<DefaultConfigurationCreatorServiceStandardized> logger,
        ISystemContext systemContext,
        ICommandClient<CreateIdentityDataCommandRequest> createIdentityDataCommandClient,
        string identityDataVersionKey,
        int expectedIdentityDataVersion,
        MigrationService? migrationService = null,
        ICkModelUpgradeService? ckModelUpgradeService = null,
        IRuntimeRepositoryProvider? runtimeRepositoryProvider = null,
        string? serviceEnabledKey = null,
        bool? autoEnable = false,
        FailedTenantRegistry? failedTenantRegistry = null,
        IBlueprintService? blueprintService = null,
        IEnumerable<IBlueprintEmbeddedSource>? embeddedBlueprintSources = null,
        ITenantLifecycleStore? tenantLifecycleStore = null,
        ITenantSetupRetryStore? tenantSetupRetryStore = null,
        TenantSetupRetryTracker? setupRetryTracker = null)
        : base(logger, blueprintService, embeddedBlueprintSources, tenantSetupRetryStore,
            tenantLifecycleStore, setupRetryTracker)
    {
        _logger = logger;
        _systemContext = systemContext;
        _createIdentityDataCommandClient = createIdentityDataCommandClient;
        _migrationService = migrationService;
        _ckModelUpgradeService = ckModelUpgradeService;
        _runtimeRepositoryProvider = runtimeRepositoryProvider;
        _serviceEnabledKey = serviceEnabledKey;
        _autoEnable = autoEnable;
        _identityDataVersionKey = identityDataVersionKey;
        _expectedIdentityDataVersion = expectedIdentityDataVersion;
        _failedTenantRegistry = failedTenantRegistry;
    }

    /// <summary>
    /// Best-effort update of the durable tenant-lifecycle record. A store failure (or the store not being
    /// wired for this service) must never break tenant setup — the lifecycle record is observability /
    /// resume metadata, not part of the setup transaction (AB#4348).
    /// </summary>
    private async Task TryUpdateLifecycleAsync(string tenantId, Func<ITenantLifecycleStore, Task> operation)
    {
        if (TenantLifecycleStore is null)
        {
            return;
        }

        try
        {
            await operation(TenantLifecycleStore).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tenant lifecycle store update failed for tenant '{TenantId}'; continuing.",
                tenantId);
        }
    }

    /// <summary>
    /// Durable single-flight reconcile (AB#4348 Phase 2). Repeatedly claims one stalled
    /// <c>Creating</c> tenant from the persistent lifecycle store (behind a Mongo lease) and drives its
    /// identity default-configuration setup to completion. On success <see cref="CheckSetupIdentityDataAsync"/>
    /// marks the tenant Active (Phase 1), which also clears the lease. On failure the lease is left to
    /// expire so the tenant is retried on a later tick rather than in a tight loop; once the attempt
    /// budget is exhausted the tenant is marked Failed for an operator. No-op when the store is not wired
    /// (only the owning service has it).
    /// </summary>
    private async Task ReconcileStalledTenantsAsync()
    {
        if (TenantLifecycleStore is null)
        {
            return;
        }

        for (var processed = 0; processed < MaxReconcilePerTick; processed++)
        {
            TenantLifecycleRecord? claimed;
            try
            {
                claimed = await TenantLifecycleStore
                    .TryClaimForReconcileAsync(_reconcilerOwnerId, ReconcileLeaseDuration,
                        TenantReconcilerOptions.Current.MinimumAge)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to claim a tenant for reconcile; will retry next tick.");
                return;
            }

            if (claimed is null)
            {
                // Nothing left with a free lease that needs reconciling.
                break;
            }

            var tenantId = claimed.TenantId;

            // AB#8177: a MongoDB user that vanished under a running tenant makes every attempt fail with an
            // authentication error and burns the budget until the tenant is marked Failed. Re-ensure the user before
            // this attempt counts (rate-limited per tenant, cheap when the user exists). Pooled clients are evicted too: a stalled
            // tenant may hold connections that lost their authentication.
            var healed = await TenantDatabaseUserHealer.Default.TryHealAsync(_systemContext, tenantId, _logger, evictClients: true)
                .ConfigureAwait(false);
            if (healed == TenantDatabaseUserEnsureResult.Created && claimed.AttemptCount > MaxRetries)
            {
                // The budget was spent on a cause that is fixed now: start over instead of giving up.
                await TryUpdateLifecycleAsync(tenantId, s => s.RequeueForReconcileAsync(tenantId))
                    .ConfigureAwait(false);
                continue;
            }

            if (claimed.AttemptCount > MaxRetries)
            {
                _logger.LogError(
                    "Giving up on stalled tenant '{TenantId}' after {Attempts} reconcile attempts. " +
                    "Manual intervention required.", tenantId, claimed.AttemptCount);
                await TryUpdateLifecycleAsync(tenantId,
                    s => s.MarkFailedAsync(tenantId,
                        $"Reconcile gave up after {claimed.AttemptCount} attempts.")).ConfigureAwait(false);
                continue;
            }

            try
            {
                _logger.LogInformation("Reconciling stalled tenant '{TenantId}' (attempt {Attempt}/{Max})",
                    tenantId, claimed.AttemptCount, MaxRetries);

                var tenantContext = await _systemContext.FindTenantContextAsync(tenantId).ConfigureAwait(false);
                using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
                session.StartTransaction();
                await CheckSetupIdentityDataAsync(session, tenantContext).ConfigureAwait(false);
                await session.CommitTransactionAsync().ConfigureAwait(false);

                // Success: the tenant is now Active (and its lease cleared) via the Phase 1 hook. Drop it
                // from the in-memory pending set too, so the legacy retry path stops chasing it.
                lock (_deferredCollectionsLock)
                {
                    _pendingIdentityDataTenantIds.Remove(tenantId);
                }

                _logger.LogInformation("Reconcile completed tenant '{TenantId}'", tenantId);
            }
            catch (Exception ex)
            {
                // Leave the lease to expire (ReconcileLeaseDuration) so the tenant is retried on a later
                // tick instead of being immediately re-claimed in this same loop.
                if (ex is IdentityDataSeedPendingException && IsYoung(claimed))
                {
                    // AB#8117: expected while Identity is still seeding a young tenant — not a warning.
                    _logger.LogInformation(
                        "Reconcile attempt for tenant '{TenantId}': identity data not seeded yet; it will be retried " +
                        "after the lease expires.", tenantId);
                    continue;
                }

                _logger.LogWarning(ex,
                    "Reconcile attempt for tenant '{TenantId}' failed; it will be retried after the lease expires.",
                    tenantId);
            }
        }
    }

    /// <summary>
    ///     A tenant counts as young for log classification while its creation cycle is younger than the
    ///     reconciler's minimum age plus one lease: a "not seeded yet" failure then is the normal setup race, not a
    ///     stall (AB#8117). A record without a creation time (legacy) is never young.
    /// </summary>
    private static bool IsYoung(TenantLifecycleRecord record) =>
        record.CreatedUtc != default &&
        DateTime.UtcNow - record.CreatedUtc < TenantReconcilerOptions.Current.MinimumAge + ReconcileLeaseDuration;

    /// <summary>
    ///     How long a completed delete's Deleting tombstone is held before the sweep finishes it. Must
    ///     outlive the in-flight horizon of the tenant-event storm: PosUpdateTenant echoes still queued
    ///     per service instance and setup passes that resolved their tenant context before the delete's
    ///     registry commit. During this window a re-create of the same tenant id answers a retryable
    ///     409 (the create endpoint's Deleting guard) — the price for guaranteeing the database name
    ///     comes back reusable instead of being permanently blocked by a resurrected shell (AB#4829).
    /// </summary>
    private static readonly TimeSpan DeleteSettlePeriod = TimeSpan.FromSeconds(90);

    /// <summary>
    ///     Delete settle sweep (AB#4829). A tenant delete cannot stop events and setups already in
    ///     flight across the platform, so it leaves its Deleting tombstone in place and this sweep
    ///     completes the delete once <see cref="DeleteSettlePeriod"/> has passed:
    ///     <list type="bullet">
    ///       <item>Tenant still fully registered — the delete died before its metadata commit. The
    ///       tombstone is rolled back so the tenant becomes usable again (its pending retries are
    ///       left untouched).</item>
    ///       <item>Registry entry gone — the delete is completed: a database a late CK import
    ///       resurrected as an empty shell is re-dropped (unless the name was legitimately re-claimed
    ///       by another tenant in the meantime), the tenant's re-seeded setup-retry rows are cleared
    ///       across all services, and only then is the tombstone removed, re-opening the tenant id.</item>
    ///     </list>
    ///     Every operation is idempotent, so concurrent sweeps from multiple instances are harmless.
    ///     No-op when the lifecycle store is not wired (only the delete owner, asset-repo, has it).
    /// </summary>
    private async Task ReconcileDeletingTenantsAsync()
    {
        if (TenantLifecycleStore is null)
        {
            return;
        }

        IReadOnlyList<TenantLifecycleRecord> records;
        try
        {
            records = await TenantLifecycleStore.ListAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list lifecycle records for the delete settle sweep; will retry next tick.");
            return;
        }

        foreach (var record in records)
        {
            if (record.State != TenantLifecycleState.Deleting
                || DateTime.UtcNow - record.LastTransitionUtc < DeleteSettlePeriod)
            {
                continue;
            }

            var tenantId = record.TenantId;
            try
            {
                if (await _systemContext.TryFindTenantContextAsync(tenantId).ConfigureAwait(false) is not null)
                {
                    _logger.LogWarning(
                        "Rolling back the Deleting tombstone of tenant '{TenantId}': the tenant is still " +
                        "registered, so its delete died before the metadata commit.", tenantId);
                    await TenantLifecycleStore.RemoveAsync(tenantId).ConfigureAwait(false);
                    continue;
                }

                if (!string.IsNullOrEmpty(record.DatabaseName)
                    && await _systemContext.IsDatabaseExistingAsync(record.DatabaseName).ConfigureAwait(false))
                {
                    var owner = await _systemContext.TryGetTenantIdByDatabaseNameAsync(record.DatabaseName)
                        .ConfigureAwait(false);
                    if (owner is null)
                    {
                        _logger.LogInformation(
                            "Re-dropping database '{DatabaseName}' of deleted tenant '{TenantId}': a late " +
                            "import resurrected it after the delete.", record.DatabaseName, tenantId);
                        // AB#8807: the foreign marker the delete's ownership override was granted for is kept in the
                        // tombstone; the drop honours the override only while exactly that marker is still on the
                        // database and refuses - leaving the database and this tombstone for the next tick -
                        // otherwise, e.g. when another instance re-created a database under the same name.
                        await _systemContext.DropTenantDatabaseAsync(
                                new TenantDeletionHandle(record.DatabaseName, record.CorrelationId)
                                {
                                    OverriddenForeignMarker = record.GetOverriddenForeignMarker()
                                }, tenantId)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        _logger.LogError(
                            "Database '{DatabaseName}' of deleted tenant '{TenantId}' now belongs to tenant " +
                            "'{Owner}'; leaving it alone. If the old tenant had writes in flight during the " +
                            "delete, the new tenant's CK models should be verified.",
                            record.DatabaseName, tenantId, owner);
                    }
                }

                if (TenantSetupRetryStore is not null)
                {
                    var cleared = await TenantSetupRetryStore.ClearAllForTenantAsync(tenantId)
                        .ConfigureAwait(false);
                    if (cleared > 0)
                    {
                        _logger.LogInformation(
                            "Removed {Count} re-seeded setup-retry entries of deleted tenant '{TenantId}'.",
                            cleared, tenantId);
                    }
                }

                await TenantLifecycleStore.RemoveAsync(tenantId).ConfigureAwait(false);
                _logger.LogInformation(
                    "Delete of tenant '{TenantId}' has settled; tenant id and database name are available again.",
                    tenantId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Delete settle sweep for tenant '{TenantId}' failed; it will be retried next tick.",
                    tenantId);
            }
        }
    }

    // Service-managed blueprint apply (ServiceManagedBlueprintPrefix,
    // IsServiceManagedBlueprint, ApplyServiceManagedBlueprintsAsync,
    // OnServiceManagedBlueprintApplyFailedAsync) lifted down to
    // DefaultConfigurationCreatorServiceBase in Phase 3 / PR #1 so services on Base
    // (Identity) can use the same pattern without first migrating to Standardized.
    // The contract is unchanged for every Standardized subclass.

    /// <inheritdoc />
    public async Task EnableAsync(string tenantId)
    {
        if (_serviceEnabledKey == null)
        {
            throw ConfigurationException.TenantCannotBeEnabledDisabled(tenantId);
        }

        if (_autoEnable.GetValueOrDefault())
        {
            throw ConfigurationException.TenantIsAutoEnabled(tenantId);
        }

        if (await IsEnabledAsync(tenantId).ConfigureAwait(false))
        {
            throw ConfigurationException.TenantAlreadyEnabled(tenantId);
        }

        var tenantContext = await _systemContext.FindTenantContextAsync(tenantId).ConfigureAwait(false);

        // Capture schema versions BEFORE importing new CK models
        IReadOnlyDictionary<string, string>? previousSchemaVersions = null;
        if (_runtimeRepositoryProvider != null && _ckModelUpgradeService != null)
        {
            previousSchemaVersions = await _runtimeRepositoryProvider
                .GetSchemaVersionsAsync(tenantId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
        session.StartTransaction();

        await tenantContext.SetConfigurationAsync(session, _serviceEnabledKey,
            new DefaultConfigurationEnabled { IsEnabled = true }).ConfigureAwait(false);

        await ImportCkModelAsync(session, tenantContext).ConfigureAwait(false);

        await session.CommitTransactionAsync().ConfigureAwait(false);

        // start the tenant
        await StartTenantAsyncInternal(tenantContext, previousSchemaVersions).ConfigureAwait(false);

        // Phase 2 of the platform-services initiative — Enable runs the same
        // tenant-online refresh hook that Base.SetupAsync invokes on attach / restore.
        // Concept §8.1: "fires on Enable too (at the tail of the Enable transaction)".
        // The cost of the second call (Setup → here) is negligible because the hook is
        // expected to be idempotent (force-re-apply of seed entities), and closing the
        // gap where Enable hangs between CK import and tenant start is worth more than
        // saving one no-op call on the Enable path.
        await RefreshTenantStateAsync(tenantId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DisableAsync(string tenantId)
    {
        if (_serviceEnabledKey == null)
        {
            throw ConfigurationException.TenantCannotBeEnabledDisabled(tenantId);
        }

        if (_autoEnable.GetValueOrDefault())
        {
            throw ConfigurationException.TenantIsAutoEnabled(tenantId);
        }

        var tenantContext = await _systemContext.FindTenantContextAsync(tenantId).ConfigureAwait(false);

        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
        session.StartTransaction();
        try
        {
            // If there is a configuration version, check if we need to update the configuration
            var configurationEnabled =
                await tenantContext.GetConfigurationAsync(session, _serviceEnabledKey,
                    new DefaultConfigurationEnabled { IsEnabled = false }).ConfigureAwait(false);
            if (configurationEnabled == null || !configurationEnabled.IsEnabled)
            {
                throw ConfigurationException.TenantAlreadyDisabled(tenantId);
            }

            // AB#4255: the owning service reports what still has to be torn down before the capability
            // may be switched off. Consulted only for an enabled tenant (so disabling twice stays the
            // idempotent "already disabled" answer) and before the flag is removed, so a refusal leaves
            // the tenant exactly as it was.
            var disableBlocker = await GetDisableBlockerAsync(tenantId).ConfigureAwait(false);
            if (disableBlocker != null)
            {
                _logger.LogWarning("Rejected disable for tenant '{TenantId}': {Reason}", tenantId,
                    disableBlocker);
                throw ConfigurationException.TenantDisableBlocked(disableBlocker);
            }

            await tenantContext.DeleteConfigurationAsync(session, _serviceEnabledKey).ConfigureAwait(false);

            await session.CommitTransactionAsync().ConfigureAwait(false);
        }
        catch
        {
            await session.AbortTransactionAsync().ConfigureAwait(false);
            throw;
        }

        await StopTenantAsync(tenantId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> IsEnabledAsync(string tenantId)
    {
        if (_serviceEnabledKey == null)
        {
            throw ConfigurationException.TenantCannotBeEnabledDisabled(tenantId);
        }

        if (_autoEnable.GetValueOrDefault())
        {
            throw ConfigurationException.TenantIsAutoEnabled(tenantId);
        }

        var tenantContext = await _systemContext.FindTenantContextAsync(tenantId).ConfigureAwait(false);

        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
        session.StartTransaction();

        // If there is a configuration version, check if we need to update the configuration
        var configurationVersion =
            await tenantContext.GetConfigurationAsync(session, _serviceEnabledKey,
                new DefaultConfigurationEnabled { IsEnabled = false }).ConfigureAwait(false);
        if (configurationVersion == null)
        {
            return false;
        }

        return configurationVersion.IsEnabled;
    }

    /// <inheritdoc />
    public bool CanBeEnabled()
    {
        return _serviceEnabledKey != null
               && !_autoEnable.GetValueOrDefault();
    }

    protected override async Task SetupTenantAsync(string tenantId)
    {
        // Do nothing if the system tenant is not existing.
        // Identity Service is creating the system tenant currently.
        // We wait for a PosTenantCreated event to create the default configuration.
        if (!await _systemContext.IsSystemTenantExistingAsync().ConfigureAwait(false))
        {
            _logger.LogInformation("System tenant does not exist. Skipping setup for tenant '{TenantId}'", tenantId);
            return;
        }

        _logger.LogInformation("Setting up default configuration for tenant '{TenantId}'", tenantId);

        var tenantContext = await _systemContext.FindTenantContextAsync(tenantId).ConfigureAwait(false);

        // Record that this tenant's setup is in progress. EnsureCreatingAsync inserts a Creating record
        // only when none exists (or resets a stale Failed one), never downgrades an already Active
        // tenant, and leaves a Deleting tombstone untouched (AB#4829), so re-running setup on startup
        // lazily backfills existing tenants as they reach MarkActiveAsync below (AB#4348).
        await TryUpdateLifecycleAsync(tenantContext.TenantId,
            s => s.EnsureCreatingAsync(tenantContext.TenantId, tenantContext.DatabaseName, Guid.Empty))
            .ConfigureAwait(false);

        // Ensure the CK cache is loaded for this tenant before any operations that require it.
        // After a tenant restore, the tenant database exists (with CK models from the backup),
        // but the CK cache hasn't been loaded yet. Operations like IsEnabledAsync need the cache
        // to query configuration entities (e.g., TenantConfiguration).
        await tenantContext.LoadCacheForTenantAsync().ConfigureAwait(false);

        // Capture schema versions BEFORE importing new CK models
        // This allows migrations to detect the previous version even without MigrationHistory
        IReadOnlyDictionary<string, string>? previousSchemaVersions = null;
        if (_runtimeRepositoryProvider != null && _ckModelUpgradeService != null)
        {
            previousSchemaVersions = await _runtimeRepositoryProvider
                .GetSchemaVersionsAsync(tenantId, CancellationToken.None)
                .ConfigureAwait(false);

            if (previousSchemaVersions.Count > 0)
            {
                _logger.LogDebug(
                    "Captured {Count} schema versions before import for tenant '{TenantId}'",
                    previousSchemaVersions.Count, tenantId);
            }
        }

        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
        session.StartTransaction();

        // Check if we need to create the identity data configuration for the services.
        // Identity data setup sends a command via the distribution event hub.
        // When DeferTenantStart is true the bus is not yet available, so we defer
        // the identity data check until StartDeferredTenantsAsync is called.
        // If the identity service is not yet available (e.g. still importing its own CK models),
        // we catch the timeout and continue with the CK model import. The identity data setup
        // will be retried via the FailedTenantRegistry background retry mechanism.
        if (DeferTenantStart)
        {
            _logger.LogInformation(
                "Deferring identity data setup for tenant '{TenantId}' until distribution event hub is available",
                tenantContext.TenantId);
            lock (_deferredCollectionsLock)
            {
                _deferredIdentityDataTenantIds.Add(tenantContext.TenantId);
            }
        }
        else
        {
            try
            {
                await CheckSetupIdentityDataAsync(session, tenantContext).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Identity data setup failed for tenant '{TenantId}'. " +
                    "Continuing with CK model import. Identity data will be retried in background",
                    tenantContext.TenantId);
                lock (_deferredCollectionsLock)
                {
                    _pendingIdentityDataTenantIds.Add(tenantContext.TenantId);
                }
            }
        }

        // Check if we need to import the CK model, we have two situations
        // 1. A service that can be enabled/disabled manually - in this case we check if the service is enabled for the tenant
        // 2. A service that is always enabled - in this case we always import the CK model
        if (CanBeEnabled())
        {
            if (await IsEnabledAsync(tenantId).ConfigureAwait(false))
            {
                await ImportCkModelAsync(session, tenantContext).ConfigureAwait(false);
            }
        }
        else
        {
            await ImportCkModelAsync(session, tenantContext).ConfigureAwait(false);
        }

        await session.CommitTransactionAsync().ConfigureAwait(false);

        if (CanBeEnabled() && await IsEnabledAsync(tenantId).ConfigureAwait(false)
            || !CanBeEnabled())
        {
            await StartTenantAsyncInternal(tenantContext, previousSchemaVersions).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts the tenant
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns></returns>
    protected virtual Task StartTenantAsync(string tenantId)
    {
        _logger.LogInformation("Loading tenant '{TenantId}'", tenantId);

        // Currently left intentionally empty
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the tenant
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns></returns>
    protected virtual Task StopTenantAsync(string tenantId)
    {
        _logger.LogInformation("Unloading tenant '{TenantId}'", tenantId);

        // Currently left intentionally empty
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reports why the service's capability cannot be disabled for the tenant right now, or <c>null</c> when
    /// nothing stands in the way (AB#4255).
    /// </summary>
    /// <remarks>
    /// Called by <see cref="DisableAsync"/> after the already-disabled check and before the enabled flag is
    /// removed. A non-null answer is surfaced verbatim to the operator as a conflict
    /// (<see cref="ConfigurationException.TenantDisableBlocked"/>, HTTP 409 at the controllers), leaves the
    /// flag untouched and skips <see cref="StopTenantAsync"/> — so the message must be complete and actionable:
    /// name the resources that are still deployed and how to remove them. Override this instead of tearing
    /// resources down inside <see cref="StopTenantAsync"/>: the decision belongs to the operator, and the
    /// verified end state is what allows a later tenant delete or detach. A failing read must throw, never
    /// answer <c>null</c> — an unreadable state is not a torn-down state.
    /// </remarks>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>The operator-facing refusal, or <c>null</c> to proceed with the disable</returns>
    protected virtual Task<string?> GetDisableBlockerAsync(string tenantId)
    {
        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// Creates the identity API scope
    /// </summary>
    /// <param name="createIdentityDataCommandRequest">Request to create identity data</param>
    protected virtual void CreateApiScopes(CreateIdentityDataCommandRequest createIdentityDataCommandRequest)
    {
        // Left intentionally empty for the derived classes to implement
    }

    /// <summary>
    /// Creates the identity API resources
    /// </summary>
    /// <param name="createIdentityDataCommandRequest">Request to create identity data</param>
    protected virtual void CreateApiResources(CreateIdentityDataCommandRequest createIdentityDataCommandRequest)
    {
        // Left intentionally empty for the derived classes to implement
    }

    /// <summary>
    /// Creates the identity API clients
    /// </summary>
    /// <param name="createIdentityDataCommandRequest">Request to create identity data</param>
    protected virtual void CreateClients(CreateIdentityDataCommandRequest createIdentityDataCommandRequest)
    {
        // Left intentionally empty for the derived classes to implement
    }

    /// <summary>
    /// Imports the CK model of the service if necessary
    /// </summary>
    /// <param name="session">Admin session</param>
    /// <param name="tenantContext">Tenant context</param>
    /// <returns></returns>
    protected virtual Task ImportCkModelAsync(IOctoAdminSession session, ITenantContext tenantContext)
    {
        // Left intentionally empty for the derived classes to implement
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the CK model IDs that this service uses.
    /// Override this method to provide the CK model IDs for CK model data migrations.
    /// </summary>
    /// <returns>Collection of CK model IDs with version ranges</returns>
    protected virtual IEnumerable<CkModelIdVersionRange> GetCkModelIds()
    {
        return Enumerable.Empty<CkModelIdVersionRange>();
    }

    /// <summary>
    ///     Sends the service-owned API scopes / resources / clients to the Identity service
    ///     via the distribution event hub for the given tenant. Throws when the Identity
    ///     service answers with <see cref="CreateIdentityDataResult.FailedTenantHasNoIdentityCk"/>
    ///     so the caller's retry path (<see cref="SetupTenantAsync"/>,
    ///     <see cref="StartDeferredTenantsAsync"/>, <see cref="RetryFailedTenantsAsync"/>)
    ///     picks the tenant up once the Identity CK has been imported.
    /// </summary>
    /// <remarks>
    ///     <c>protected</c> (non-virtual) so a test subclass can invoke it via a thin public
    ///     wrapper without our advertising an override seam. The orchestration semantics
    ///     (version-key gate, error mapping, response handling) are intentionally not
    ///     pluggable — a subclass that wants different behaviour should override
    ///     <see cref="CreateClients"/> / <see cref="CreateApiScopes"/> / <see cref="CreateApiResources"/>
    ///     instead.
    /// </remarks>
    protected async Task CheckSetupIdentityDataAsync(IOctoAdminSession session, ITenantContext tenantContext)
    {
        var isSystemTenant = tenantContext.TenantId == _systemContext.TenantId;

        // For the system tenant, use version tracking to avoid unnecessary updates.
        // For child tenants, always ensure identity data exists (the consumer is idempotent).
        if (isSystemTenant)
        {
            var serviceConfiguration =
                await _systemContext.GetConfigurationAsync(session, _identityDataVersionKey,
                    new DefaultConfigurationVersion { Version = -1 }).ConfigureAwait(false);
            if (serviceConfiguration != null &&
                serviceConfiguration.Version >= _expectedIdentityDataVersion)
            {
                // Identity data already at the expected version → the tenant is provisioned. Mark it
                // Active so an already-set-up tenant is durably recorded as ready (AB#4348).
                await TryUpdateLifecycleAsync(tenantContext.TenantId,
                    s => s.MarkActiveAsync(tenantContext.TenantId, tenantContext.DatabaseName))
                    .ConfigureAwait(false);
                return;
            }
        }

        _logger.LogInformation("Creating identity data for tenant '{TenantId}'", tenantContext.TenantId);

        CreateIdentityDataCommandRequest createIdentityDataCommandRequest = new(tenantContext.TenantId);
        CreateApiScopes(createIdentityDataCommandRequest);
        CreateApiResources(createIdentityDataCommandRequest);
        CreateClients(createIdentityDataCommandRequest);

        _logger.LogInformation("Sending identity data for tenant '{TenantId}'", tenantContext.TenantId);
        var r = await _createIdentityDataCommandClient
            .GetResponseWithRetry<EnumCommandResponse<CreateIdentityDataResult>>(
                createIdentityDataCommandRequest).ConfigureAwait(false);
        _logger.LogInformation("Create identity data response for tenant '{TenantId}': {Response}",
            tenantContext.TenantId, r.Response);

        if (r.Response == CreateIdentityDataResult.Success)
        {
            if (isSystemTenant)
            {
                await _systemContext.SetConfigurationAsync(session,
                    _identityDataVersionKey,
                    new DefaultConfigurationVersion { Version = _expectedIdentityDataVersion })
                    .ConfigureAwait(false);
            }

            // Identity default configuration (roles/groups/clients) is now seeded — the tenant is usable
            // (ProvisionCurrentUser will find roles and AllowedTenantsResolver can resolve it). Mark it
            // Active durably so a restart no longer strands a half-provisioned tenant (AB#4348).
            await TryUpdateLifecycleAsync(tenantContext.TenantId,
                s => s.MarkActiveAsync(tenantContext.TenantId, tenantContext.DatabaseName))
                .ConfigureAwait(false);
        }
        else if (r.Response == CreateIdentityDataResult.SuccessIdentityDataSeedPending)
        {
            // AB#4690 — the service-owned identity data was written, but the tenant itself still has no
            // roles: the Identity service's own tenant setup (which installs the roles/groups seed) has not
            // completed. Marking the tenant Active here is exactly the bug this branch exists to prevent —
            // it produced tenants sitting at Active with zero roles, where ProvisionCurrentUser can only
            // ever answer 503. Record the phase and throw, so the tenant stays Creating and every retry path
            // (SetupTenantAsync, StartDeferredTenantsAsync, RetryFailedTenantsAsync, the reconciler) keeps
            // driving it until Identity has seeded it.
            await TryUpdateLifecycleAsync(tenantContext.TenantId,
                s => s.SetPhaseAsync(tenantContext.TenantId, TenantLifecyclePhase.IdentityDataPending,
                    "Identity default configuration (roles) is not seeded yet.")).ConfigureAwait(false);

            throw new IdentityDataSeedPendingException(tenantContext.TenantId);
        }
        else if (r.Response == CreateIdentityDataResult.FailedTenantHasNoIdentityCk)
        {
            // AB#4208 — at tenant create / cold start the Identity service and every other
            // service receive PosCreateTenant in parallel. When this service's
            // CheckSetupIdentityDataAsync wins the race, Identity has not yet imported the
            // Identity CK into the new tenant's database and the consumer answers with
            // FailedTenantHasNoIdentityCk. Throwing routes the tenant through the existing
            // exception-handling path (SetupTenantAsync / StartDeferredTenantsAsync /
            // RetryFailedTenantsAsync) which buffers it in _pendingIdentityDataTenantIds and
            // retries periodically until the Identity CK becomes available. The callers
            // already LogWarning the catch — no second warning here to avoid duplicate
            // log entries on every retry tick.
            throw new InvalidOperationException(
                $"Identity CK not yet available for tenant '{tenantContext.TenantId}'; retry pending");
        }
        else
        {
            _logger.LogError("Failed to create identity data for tenant '{TenantId}': {Response}",
                tenantContext.TenantId, r.Response);
        }
    }

    private async Task RunMigrations(ITenantContext tenantContext)
    {
        // it is totally fine when the migration service is null. That means this service has no migrations
        if (_migrationService == null)
        {
            return;
        }

        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
        session.StartTransaction();
        try
        {
            await _migrationService.ExecuteMigrationsAsync(session, tenantContext).ConfigureAwait(false);
            await session.CommitTransactionAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while running migrations. Aborting transaction");
            await session.AbortTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunCkModelMigrationsAsync(
        ITenantContext tenantContext,
        IReadOnlyDictionary<string, string>? previousSchemaVersions = null)
    {
        if (_ckModelUpgradeService == null)
        {
            return;
        }

        var ckModelIds = GetCkModelIds().ToList();
        if (ckModelIds.Count == 0)
        {
            return;
        }

        _logger.LogInformation(
            "Running CK model data migrations for tenant '{TenantId}' with {ModelCount} models",
            tenantContext.TenantId, ckModelIds.Count);

        var result = await _ckModelUpgradeService.UpgradeModelsAsync(
            tenantContext.TenantId,
            ckModelIds,
            new CkMigrationOptions { ContinueOnError = false },
            previousSchemaVersions,
            CancellationToken.None).ConfigureAwait(false);

        if (!result.Success)
        {
            var errorMessage = $"CK model migration failed for tenant '{tenantContext.TenantId}': {string.Join("; ", result.Errors)}";
            _logger.LogError("{ErrorMessage}", errorMessage);
            throw new InvalidOperationException(errorMessage);
        }

        if (result.TotalEntitiesAffected > 0)
        {
            _logger.LogInformation(
                "CK model data migrations completed for tenant '{TenantId}': {EntitiesAffected} entities affected",
                tenantContext.TenantId, result.TotalEntitiesAffected);
        }
    }

    /// <summary>
    ///     Maximum number of tenants that are initialized in parallel during deferred startup.
    ///     Bounded to keep MongoDB connection-pool pressure and CK-model upgrade cost under control.
    /// </summary>
    private static readonly int DeferredTenantStartParallelism =
        Math.Min(Environment.ProcessorCount, 8);

    /// <inheritdoc />
    public override async Task StartDeferredTenantsAsync()
    {
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = DeferredTenantStartParallelism
        };

        // Process deferred identity data setup first.
        // This was skipped during SetupTenantAsync because the bus was not yet available.
        string[] deferredIdentityDataTenantIds;
        lock (_deferredCollectionsLock)
        {
            deferredIdentityDataTenantIds = _deferredIdentityDataTenantIds.ToArray();
        }

        if (deferredIdentityDataTenantIds.Length > 0)
        {
            _logger.LogInformation(
                "Processing deferred identity data setup for {Count} tenant(s) with {Parallelism} parallel worker(s)",
                deferredIdentityDataTenantIds.Length, DeferredTenantStartParallelism);

            await Parallel.ForEachAsync(
                deferredIdentityDataTenantIds,
                parallelOptions,
                async (deferredTenantId, _) =>
                {
                    _logger.LogInformation("Setting up deferred identity data for tenant '{TenantId}'",
                        deferredTenantId);
                    try
                    {
                        var tenantContext = await _systemContext.FindTenantContextAsync(deferredTenantId)
                            .ConfigureAwait(false);
                        using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
                        session.StartTransaction();
                        await CheckSetupIdentityDataAsync(session, tenantContext).ConfigureAwait(false);
                        await session.CommitTransactionAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Deferred identity data setup failed for tenant '{TenantId}'. " +
                            "Will retry in background",
                            deferredTenantId);
                        lock (_deferredCollectionsLock)
                        {
                            _pendingIdentityDataTenantIds.Add(deferredTenantId);
                        }
                    }
                }).ConfigureAwait(false);

            lock (_deferredCollectionsLock)
            {
                _deferredIdentityDataTenantIds.Clear();
            }
        }

        string[] deferredStartTenantIds;
        lock (_deferredCollectionsLock)
        {
            deferredStartTenantIds = _deferredStartTenantIds.ToArray();
        }

        _logger.LogInformation(
            "Starting {Count} deferred tenant(s) with {Parallelism} parallel worker(s)",
            deferredStartTenantIds.Length, DeferredTenantStartParallelism);

        var failedTenants = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(
            deferredStartTenantIds,
            parallelOptions,
            async (tenantId, _) =>
            {
                _logger.LogInformation("Starting deferred tenant '{TenantId}'", tenantId);
                var startedAt = Stopwatch.GetTimestamp();
                try
                {
                    await StartTenantAsync(tenantId).ConfigureAwait(false);
                    TenantInitializationLog.Succeeded(_logger, TenantInitializationLog.StartStep, tenantId,
                        Stopwatch.GetElapsedTime(startedAt));
                }
                catch (Exception ex)
                {
                    TenantInitializationLog.Failed(_logger, TenantInitializationLog.StartStep, tenantId,
                        Stopwatch.GetElapsedTime(startedAt));
                    _logger.LogError(ex, "Failed to start deferred tenant '{TenantId}'", tenantId);
                    failedTenants.Add(tenantId);
                    await OnTenantStartFailedAsync(tenantId, ex).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

        lock (_deferredCollectionsLock)
        {
            _deferredStartTenantIds.Clear();
        }
        DeferTenantStart = false;

        if (!failedTenants.IsEmpty)
        {
            var failedTenantList = failedTenants.ToList();
            if (_failedTenantRegistry != null)
            {
                foreach (var tenantId in failedTenantList)
                {
                    _failedTenantRegistry.Add(tenantId);
                }

                _logger.LogWarning(
                    "Failed to start {Count} deferred tenant(s): {Tenants}. Will retry in background",
                    failedTenantList.Count, string.Join(", ", failedTenantList));
            }
            else
            {
                _logger.LogWarning(
                    "Failed to start {Count} deferred tenant(s): {Tenants}. No retry registry available",
                    failedTenantList.Count, string.Join(", ", failedTenantList));
            }
        }
    }

    private const int MaxRetries = 10;

    /// <inheritdoc />
    public override async Task RetryFailedTenantsAsync()
    {
        // Retry pending identity data setups that failed during SetupTenantAsync
        // (e.g. because the identity service was not yet available at startup).
        List<string> tenantIds;
        lock (_deferredCollectionsLock)
        {
            tenantIds = _pendingIdentityDataTenantIds.ToList();
        }

        if (tenantIds.Count > 0)
        {
            _logger.LogInformation("Retrying identity data setup for {Count} tenant(s)", tenantIds.Count);
            foreach (var tenantId in tenantIds)
            {
                try
                {
                    var tenantContext = await _systemContext.FindTenantContextAsync(tenantId)
                        .ConfigureAwait(false);
                    using var session = await tenantContext.GetAdminSessionAsync().ConfigureAwait(false);
                    session.StartTransaction();
                    await CheckSetupIdentityDataAsync(session, tenantContext).ConfigureAwait(false);
                    await session.CommitTransactionAsync().ConfigureAwait(false);
                    lock (_deferredCollectionsLock)
                    {
                        _pendingIdentityDataTenantIds.Remove(tenantId);
                    }
                    _logger.LogInformation(
                        "Identity data setup retry succeeded for tenant '{TenantId}'", tenantId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Identity data setup retry failed for tenant '{TenantId}'. Will retry again",
                        tenantId);
                }
            }
        }

        // Durable reconcile (AB#4348 Phase 2): drive tenants that the persistent lifecycle store still
        // records as Creating to completion — including ones stranded by a pod restart, which the
        // in-memory sets above can no longer see. A Mongo lease keeps this single-flight across instances.
        // Only the owning service (asset-repo) wires the store, so this is a no-op elsewhere.
        await ReconcileStalledTenantsAsync().ConfigureAwait(false);

        // Delete settle sweep (AB#4829): complete deletes whose settle period has passed — re-drop a
        // resurrected shell database, clear re-seeded setup retries, then remove the tombstone. Runs
        // before the durable setup retry below so a deleted tenant's re-seeded rows are gone before
        // that lane could claim them. No-op without the lifecycle store (only asset-repo wires it).
        await ReconcileDeletingTenantsAsync().ConfigureAwait(false);

        // Durable per-service setup retry (AB#4690). Complements the reconcile above: that one only drives
        // CheckSetupIdentityDataAsync for tenants the lifecycle store still records as Creating, while this
        // re-runs the whole SetupTenantAsync for a setup that threw. Both are idempotent and no-ops when the
        // respective store is not wired.
        await RetryPendingTenantSetupsAsync().ConfigureAwait(false);

        if (_failedTenantRegistry == null || !_failedTenantRegistry.HasFailedTenants)
        {
            return;
        }

        var tenantsToRetry = _failedTenantRegistry.GetDue();
        if (tenantsToRetry.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Retrying startup for {Count} failed tenant(s)", tenantsToRetry.Count);

        foreach (var (tenantId, retryCount) in tenantsToRetry)
        {
            // AB#7249: the retry no longer stops after MaxRetries. Reaching the budget is reported ONCE (log,
            // hook) so an operator hears about it, but the tenant keeps being retried at the
            // capped backoff: a hard stop left it "not enabled" for good whenever the outage — e.g. an AKS
            // node-pool upgrade with a MongoDB primary election — outlasted the ~5 minutes the budget covered.
            if (retryCount >= MaxRetries && _failedTenantRegistry.TryMarkExhaustionReported(tenantId))
            {
                _logger.LogError(
                    "Tenant '{TenantId}' still fails to start after {RetryCount} retries. Retrying continues at the " +
                    "capped interval; check the tenant if this persists",
                    tenantId, retryCount);
                await OnTenantRetriesExhaustedAsync(tenantId, retryCount).ConfigureAwait(false);

            }

            try
            {
                _logger.LogInformation("Retrying startup for tenant '{TenantId}' (attempt {Attempt})",
                    tenantId, retryCount + 1);
                await StartTenantAsync(tenantId).ConfigureAwait(false);
                _failedTenantRegistry.Remove(tenantId);
                _logger.LogInformation("Retry succeeded for tenant '{TenantId}'", tenantId);
                await OnTenantRetrySucceededAsync(tenantId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var newCount = _failedTenantRegistry.IncrementRetryCount(tenantId);
                _logger.LogWarning(ex,
                    "Retry failed for tenant '{TenantId}' (attempt {Attempt}); next retry follows with backoff",
                    tenantId, newCount);
                await OnTenantStartFailedAsync(tenantId, ex).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Called when a tenant fails to start (during initial startup or retry).
    ///     Override in derived classes to log events to tenant-specific event stores.
    /// </summary>
    protected virtual Task OnTenantStartFailedAsync(string tenantId, Exception exception) => Task.CompletedTask;

    /// <summary>
    ///     Called when a tenant retry succeeds after a previous failure.
    ///     Override in derived classes to log events to tenant-specific event stores.
    /// </summary>
    protected virtual Task OnTenantRetrySucceededAsync(string tenantId) => Task.CompletedTask;

    /// <summary>
    ///     Called when all retries for a tenant are exhausted and it is permanently marked as failed.
    ///     Override in derived classes to log events to tenant-specific event stores.
    /// </summary>
    protected virtual Task OnTenantRetriesExhaustedAsync(string tenantId, int retryCount) => Task.CompletedTask;

    private async Task StartTenantAsyncInternal(
        ITenantContext context,
        IReadOnlyDictionary<string, string>? previousSchemaVersions = null)
    {
        // 1. CK model data migrations (transforms existing runtime entities)
        await RunCkModelMigrationsAsync(context, previousSchemaVersions).ConfigureAwait(false);

        // 2. Infrastructure migrations (creates indexes, etc.)
        await RunMigrations(context).ConfigureAwait(false);

        // 3. Start tenant - defer if the bus is not yet available
        if (DeferTenantStart)
        {
            _logger.LogInformation(
                "Deferring start for tenant '{TenantId}' until distribution event hub is available",
                context.TenantId);
            lock (_deferredCollectionsLock)
            {
                _deferredStartTenantIds.Add(context.TenantId);
            }
        }
        else
        {
            await StartTenantAsync(context.TenantId).ConfigureAwait(false);
        }
    }
}