using Meshmakers.Octo.Runtime.Contracts.MongoDb.UpgradeGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.UpgradeGuard;
using System.Collections.Concurrent;
using System.Diagnostics;

using Meshmakers.Common.Metrics.Context;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelRepositories;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.CkModelMigrations;
using Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.StreamData;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb;

[DebuggerDisplay("TenantId = {TenantId}")]
public class TenantContext : ITenantContext
{
    /// <summary>A tenant id travels in URL route segments, so keep it to an unambiguous ASCII subset.</summary>
    private const int MaxTenantIdLength = 64;

    /// <summary>Databases MongoDB owns. They must never be adopted as a tenant database.</summary>
    private static readonly HashSet<string> ReservedDatabaseNames =
        new(StringComparer.OrdinalIgnoreCase) { "admin", "local", "config" };

    private readonly ILogger<TenantContext> _logger;
    private readonly IBulkRtMutation _bulkRtMutation;

    // Every repository except the maintenance one writes through this funnel (SyncOriginWriteRules).
    private readonly IBulkRtMutation _syncOriginGuardedBulkRtMutation;
    private readonly ICkCacheService _cacheService;

    private readonly ILoggerFactory _loggerFactory;

    private readonly IMetricsContext _metricsContext;
    private readonly IModelLoaderService _modelLoaderService;
    private readonly IServiceProvider _serviceProvider;

    protected readonly IDatabaseCkModelRepository _ckModelRepositoryService;
    protected readonly ICatalogService _catalogService;
    protected readonly IAdminRepositoryClient _adminRepositoryClient;
    protected readonly IOptions<OctoSystemConfiguration> _systemConfiguration;
    protected readonly ITenantNotifications _tenantNotifications;

    protected TenantContext(ILoggerFactory loggerFactory, IOptions<OctoSystemConfiguration> systemConfiguration,
        IServiceProvider serviceProvider, string tenantId, string databaseName)
    {
        TenantId = tenantId;
        _metricsContext = serviceProvider.GetRequiredService<IMetricsContext>();
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<TenantContext>();
        _systemConfiguration = systemConfiguration;
        _serviceProvider = serviceProvider;
        DatabaseName = databaseName;
        // AB#9138: one value per process, like the other query settings of the system configuration.
        SortIndexHint.MinSkip = systemConfiguration.Value.PagingIndexHintMinSkip;
        SortIndexHint.MinMatches = systemConfiguration.Value.PagingIndexHintMinMatches;
        _catalogService = serviceProvider.GetRequiredService<ICatalogService>();
        _tenantNotifications = serviceProvider.GetRequiredService<ITenantNotifications>();
        _ckModelRepositoryService = serviceProvider.GetRequiredService<IDatabaseCkModelRepository>();
        _cacheService = serviceProvider.GetRequiredService<ICkCacheService>();
        _modelLoaderService = serviceProvider.GetRequiredService<IModelLoaderService>();
        _bulkRtMutation = serviceProvider.GetRequiredService<IBulkRtMutation>();
        _syncOriginGuardedBulkRtMutation = new SyncOriginGuardedBulkRtMutation(_bulkRtMutation);
        var adminRepositoryAccess = serviceProvider.GetRequiredService<IAdminRepositoryAccess>();
        _adminRepositoryClient = adminRepositoryAccess.GetRepositoryClient(databaseName);
    }

    /// <summary>
    /// Gets the unique identifier for the tenant.
    /// </summary>
    public string TenantId { get; }

    /// <summary>
    /// Gets the name of the database associated with the tenant.
    /// </summary>
    public string DatabaseName { get; }

    /// <summary>
    ///     Identity of the registry record this context was resolved from (the id of the tenant's registry entry), empty
    ///     for the system tenant and for detached contexts. Part of the key of the per-process service-managed import
    ///     memo, so a tenant that is attached again (a restore creates a new registry entry) is checked again on its next
    ///     resolve, even when no tenant lifecycle notification reached this process.
    /// </summary>
    internal string RegistrationKey { get; private init; } = string.Empty;

    #region Tenant restore support

    /// <summary>An admin data source on <paramref name="databaseName" />, also for a database no tenant is attached to.</summary>
    internal IMongoDbRepositoryDataSource CreateAdminDataSourceForRestore(string databaseName, string tenantId) =>
        CreateRepositoryDataSourceAsAdmin(NormalizeDatabaseName(databaseName), tenantId);

    /// <summary>A tenant context on the restored, still unattached <paramref name="databaseName" />.</summary>
    internal ITenantContext CreateRestoreTenantContext(string tenantId, string databaseName) =>
        CreateDetachedTenantContext(tenantId, databaseName);

    /// <summary>Ensures the tenant database user of <paramref name="databaseName" />; true when it had to be created.</summary>
    internal Task<bool> EnsureTenantDatabaseUserForRestoreAsync(string databaseName)
    {
        var normalized = NormalizeDatabaseName(databaseName);
        return _adminRepositoryClient.EnsureUserAsync(_systemConfiguration.Value.AuthenticationDatabaseName, normalized,
            string.Format(_systemConfiguration.Value.DatabaseUser, normalized),
            _systemConfiguration.Value.DatabaseUserPassword);
    }

    /// <summary>Drops the tenant database user of <paramref name="databaseName" /> (best effort, logged).</summary>
    internal async Task DropTenantDatabaseUserForRestoreAsync(string databaseName)
    {
        var normalized = NormalizeDatabaseName(databaseName);
        try
        {
            await _adminRepositoryClient.DropUser(_systemConfiguration.Value.AuthenticationDatabaseName,
                string.Format(_systemConfiguration.Value.DatabaseUser, normalized));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not drop the database user of database '{DatabaseName}' after a restore check",
                normalized);
        }
    }

    /// <summary>Drops the scratch database <paramref name="databaseName" /> of a restore pre-check (best effort, logged).</summary>
    internal async Task DropRestoreCheckDatabaseAsync(string databaseName)
    {
        try
        {
            // This context's admin client: a client per scratch name would stay in the client cache for the process.
            await _adminRepositoryClient.DropRepositoryAsync(databaseName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not drop the restore check database '{DatabaseName}'; drop it by hand",
                databaseName);
        }
    }

    /// <summary>
    ///     True when <paramref name="databaseName" /> holds a collection other than the ownership and system-database
    ///     markers. Listed through this context's admin client, so no repository client per staging name is cached.
    /// </summary>
    internal async Task<bool> HoldsRestoredDataForRestoreAsync(string databaseName)
    {
        var names = await _adminRepositoryClient.ListCollectionNamesAsync(NormalizeDatabaseName(databaseName));
        return names.Any(name => name != TenantOwnershipStore.CollectionName &&
                                 name != SystemDatabaseMarkerStore.CollectionName);
    }

    /// <summary>Drops this process's CK cache of <paramref name="tenantId" /> when it is loaded.</summary>
    internal void UnloadCkCacheForRestore(string tenantId)
    {
        var normalized = tenantId.NormalizeString();
        if (_cacheService.IsTenantLoaded(normalized))
        {
            _cacheService.Unload(normalized);
        }
    }

    /// <summary>
    ///     The parent a restore over the existing tenant <paramref name="tenantId" /> must keep (AB#9630), read from the
    ///     platform registry only - never from the archive or the caller. ParentTenantId is null for a tenant whose
    ///     platform row names no parent or the system tenant (it stays top-level), and for a tenant without a platform
    ///     row. Refusal is set, and nothing may be dropped, when the row names a parent that is not registered: the
    ///     restore could not put the tenant back where it was.
    /// </summary>
    internal async Task<(string? ParentTenantId, string? Refusal)> GetParentToKeepForRestoreAsync(string tenantId)
    {
        using var session = await GetAdminSessionAsync();
        var row = await GetRtSystemTenantAsync(session, tenantId);
        var parentId = row?.ParentTenantId;
        if (string.IsNullOrWhiteSpace(parentId) ||
            parentId.NormalizeString() == _systemConfiguration.Value.SystemTenantId.NormalizeString())
        {
            return (null, null);
        }

        var normalizedParentId = parentId.NormalizeString();
        if (normalizedParentId == tenantId.NormalizeString() ||
            await GetRtSystemTenantAsync(session, normalizedParentId) == null)
        {
            return (null,
                $"The platform registry names '{normalizedParentId}' as the parent of tenant " +
                $"'{tenantId.NormalizeString()}', but '{normalizedParentId}' is not a registered tenant, so the " +
                "restored tenant could not be put back under its parent. Nothing was dropped or changed; repair the " +
                "tenant's parent first.");
        }

        return (normalizedParentId, null);
    }

    /// <summary>
    ///     Attaches the restored <paramref name="databaseName" /> as <paramref name="tenantId" /> under
    ///     <paramref name="parentTenantId" />, the parent <see cref="GetParentToKeepForRestoreAsync" /> read before the
    ///     restore dropped the tenant (AB#9630). Only the system tenant runs it (like every attach, AB#10583); the
    ///     parent is looked up again in the caller's transaction, and when it is gone the attach throws with the parent
    ///     named and writes nothing (the caller does not commit its transaction).
    /// </summary>
    internal async Task AttachRestoredChildTenantAsync(IOctoAdminSession adminSession, string databaseName,
        string tenantId, string parentTenantId)
    {
        ArgumentValidation.ValidateString(nameof(parentTenantId), parentTenantId);
        if (!IsSystemTenant)
        {
            throw new InvalidOperationException(
                $"Only the system tenant re-attaches a restored tenant; tenant '{TenantId}' cannot (AB#9630).");
        }

        var normalizedParentId = parentTenantId.NormalizeString();
        var parentRow = normalizedParentId == tenantId.NormalizeString()
            ? null
            : await GetRtSystemTenantAsync(adminSession, normalizedParentId);
        if (parentRow == null)
        {
            throw new InvalidOperationException(
                $"Tenant '{tenantId.NormalizeString()}' could not be attached under its parent '{normalizedParentId}': " +
                $"'{normalizedParentId}' is not a registered tenant any more. No registry row was written.");
        }

        await AttachChildTenantCoreAsync(adminSession, databaseName, tenantId, parentRow);
    }

    #endregion Tenant restore support

    #region Transaction handling

    public async Task<IOctoAdminSession> GetAdminSessionAsync()
    {
        var adminSession = await _adminRepositoryClient.GetAdminSessionAsync();
        return adminSession;
    }

    #endregion Transaction handling

    #region Tenant management

    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once MemberCanBePrivate.Global
    public async Task LoadCacheForTenantAsync()
    {
        if (!_cacheService.IsTenantLoaded(TenantId))
        {
            var tenantRepository = GetTenantRepository();
            await tenantRepository.LoadCacheForTenantAsync(_cacheService);
        }
    }

    public async Task CreateRtAssociationIndexesAsync()
    {
        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        await repositoryDataSource.CreateRtAssociationIndexesAsync();
    }

    public async Task UpdateIndexesAsync(IOctoAdminSession adminSession)
    {
        _logger.LogInformation("Updating indexes for tenant {TenantId} in database {DatabaseName}", TenantId,
            DatabaseName);

        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        await repositoryDataSource.UpdateIndexAsync(adminSession, false);

        _logger.LogInformation("Indexes updated for tenant {TenantId} in database {DatabaseName}", TenantId,
            DatabaseName);
    }

    /// <inheritdoc />
    public async Task UpgradeTiebreakIndexesAsync(IOctoAdminSession adminSession,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Upgrading indexes to the paging tiebreak shape for tenant {TenantId} in database " +
                               "{DatabaseName}", TenantId, DatabaseName);

        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        await repositoryDataSource.UpgradeTiebreakIndexesAsync(adminSession, cancellationToken);

        _logger.LogInformation("Indexes upgraded to the paging tiebreak shape for tenant {TenantId} in database " +
                               "{DatabaseName}", TenantId, DatabaseName);
    }

    public async Task<RtAssociationDeduplicationResult> DeduplicateRtAssociationsAsync(
        IOctoAdminSession adminSession, bool dryRun, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Deduplicating associations of tenant {TenantId} in database {DatabaseName}{DryRun}",
            TenantId, DatabaseName, dryRun ? " (dry run)" : "");

        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        return await repositoryDataSource.DeduplicateRtAssociationsAsync(dryRun, cancellationToken);
    }

    public async Task CreateChildTenantAsync(IOctoAdminSession adminSession, string databaseName, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(databaseName), databaseName);
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var normalizedDatabaseName = NormalizeDatabaseName(databaseName);
        var normalizedTenantId = tenantId.NormalizeString();

        Guid correlationId = Guid.NewGuid();

        // Validate both namespaces BEFORE anything with a side effect runs - including the pre-create
        // notification. Everything below this point is inside the try whose catch rolls the tenant
        // back by dropping the database and its user, so a precondition failure raised down there
        // destroys a database that belongs to somebody else (AB#4762).
        await EnsureTenantNamespaceAvailableAsync(adminSession, normalizedTenantId, normalizedDatabaseName,
            TenantNamespaceMode.CreateNewDatabase, correlationId);

        // AB#6759: the gate above proved the id is not registered, so any parent-local row still naming it is a
        // leftover of a deleted tenant. Remove those rows before the new tenant takes the name, or the old parent
        // would list (and resolve) the new tenant as its own child. Own short sessions, see the method.
        await PurgeStaleChildRowsAsync(normalizedTenantId, normalizedDatabaseName, correlationId);

        // Guards the destructive rollback below: it stays false until we have provably created the
        // database ourselves. Nothing that runs before it is set may ever reach the drop.
        var databaseCreated = false;

        try
        {
            // Distribute updates (pre) to inform other services.
            await _tenantNotifications.NotifyPreTenantCreateAsync(tenantId, correlationId);

            // Create the database. Throws when the name was taken between the check above and here,
            // while databaseCreated is still false - so the racer's database is never dropped.
            await CreateTenantInternalAsync(normalizedDatabaseName);
            databaseCreated = true;

            // AB#4945: stamp the ownership marker right after the physical create, so the database
            // is owned by this instance from birth. A stamp failure fails the create; the rollback
            // below drops the database we provably created.
            await GetTenantOwnershipStore().StampAsync(normalizedDatabaseName, normalizedTenantId,
                OwnerInstanceIdentity);

            // Restore the tenant system model on the newly created repository
            await UpdateSystemCkModelAsync(normalizedDatabaseName, normalizedTenantId, true);

            // Add the new tenant as child tenant of the current one
            if (TenantId != _systemConfiguration.Value.SystemTenantId.NormalizeString())
            {
                var rtTenant = new RtTenant { TenantId = normalizedTenantId, DatabaseName = normalizedDatabaseName };

                var tenantRepository = GetTenantRepositoryAsAdmin();
                await tenantRepository.InsertOneRtEntityAsync(adminSession, rtTenant);
            }

            // Add the new tenant in system tenant to be found in future operations
            var rtSystemTenant = new RtTenant
            {
                TenantId = normalizedTenantId, ParentTenantId = TenantId, DatabaseName = normalizedDatabaseName
            };
            var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();
            await systemTenantRepository.InsertOneRtEntityAsync(adminSession, rtSystemTenant);

            // Distribute updates (post) only on success. Signalling "tenant created" while we are
            // about to roll the tenant back leaves other services provisioning orphaned resources
            // for a tenant that never came to exist (AB#1958). Inside a transaction only after its commit:
            // the services set the tenant up on this event and must find it registered.
            await NotifyPosTenantCreateAfterCommitAsync(adminSession, tenantId, correlationId);
        }
        catch (Exception ex)
        {
            // Roll back the database + database user, but ONLY when this operation created them.
            // Dropping a database we merely found would destroy another tenant's data, and dropping
            // its user would revoke that tenant's access (AB#4762). The octosystem tenant entries are
            // part of the caller's transaction and are rolled back when it is aborted (AB#1958).
            await CleanupFailedTenantCreationAsync(normalizedDatabaseName, tenantId, correlationId, ex,
                dropDatabaseAndUser: databaseCreated);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<BlueprintApplicationResult?> CreateChildTenantAsync(IOctoAdminSession adminSession,
        string databaseName, string tenantId, BlueprintId? blueprintId)
    {
        // First, create the tenant using the standard method
        await CreateChildTenantAsync(adminSession, databaseName, tenantId);

        // If no blueprint specified, return null
        if (blueprintId == null)
        {
            return null;
        }

        // Apply the blueprint to the newly created tenant
        _logger.LogInformation("Applying blueprint {BlueprintId} to new tenant {TenantId}",
            blueprintId, tenantId);

        try
        {
            var blueprintService = _serviceProvider.GetService<IBlueprintService>();
            if (blueprintService == null)
            {
                _logger.LogWarning(
                    "IBlueprintService is not registered. Blueprint {BlueprintId} will not be applied to tenant {TenantId}",
                    blueprintId, tenantId);

                var operationResult = new OperationResult();
                operationResult.AddMessage(new ConstructionKit.Contracts.Messages.OperationMessage(
                    ConstructionKit.Contracts.Messages.MessageLevel.Error, null, 1,
                    "IBlueprintService is not registered. Use AddBlueprintSupport() to register blueprint services."));

                return BlueprintApplicationResult.Failed(operationResult);
            }

            BlueprintApplicationResult result;
            // A blueprint install reads and writes whole types: no runtime query time limit (batch path).
            // The new tenant's registry entry is still in the caller's uncommitted transaction: the scope lets the
            // blueprint resolve exactly this tenant to its new database in this flow (AB#10060).
            using (RuntimeQueryTimeLimit.Disable())
            using (CreatingTenantScope.Begin(tenantId, databaseName))
            {
                result = await blueprintService.ApplyBlueprintAsync(tenantId, blueprintId);
            }

            if (!result.IsSuccess)
            {
                _logger.LogError("Failed to apply blueprint {BlueprintId} to tenant {TenantId}. Rolling back tenant creation",
                    blueprintId, tenantId);

                // Rollback: Drop the tenant
                await DropChildTenantAsync(adminSession, tenantId);

                throw new InvalidOperationException(
                    $"Failed to apply blueprint '{blueprintId}' to tenant '{tenantId}'. Tenant creation has been rolled back. " +
                    $"Errors: {string.Join(", ", result.OperationResult.Messages.Select(m => m.MessageText))}");
            }

            _logger.LogInformation(
                "Blueprint {BlueprintId} applied successfully to tenant {TenantId}: {EntitiesCreated} entities created",
                blueprintId, tenantId, result.EntitiesCreated);

            return result;
        }
        catch (InvalidOperationException)
        {
            throw; // Re-throw our custom exception
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying blueprint {BlueprintId} to tenant {TenantId}. Rolling back tenant creation",
                blueprintId, tenantId);

            // Rollback: Drop the tenant
            await DropChildTenantAsync(adminSession, tenantId);

            throw new InvalidOperationException(
                $"Failed to apply blueprint '{blueprintId}' to tenant '{tenantId}'. Tenant creation has been rolled back.",
                ex);
        }
    }

    /// <returns>True when the System model was imported (the tenant's model set changed).</returns>
    protected async Task<bool> UpdateSystemCkModelAsync(string normalizedDatabaseName, string tenantId, bool isRepositoryInCreation = false)
    {
        var databaseContext = CreateRepositoryDataSourceAsAdmin(normalizedDatabaseName, tenantId);
        // GuardAgainstDowngrade: ExecuteImport repeats the by-name decision under the import lock (G-H1).
        var databaseSourceIdentifier = new TenantDatabaseSourceIdentifier(null, databaseContext, tenantId,
            GuardAgainstDowngrade: true);
        OperationResult operationResult = new();

        // CK v2 F1.0-S1 (AB#5900): compare by NAME, not by exact id. The embedded System is imported only when
        // the tenant has none or an older one; a newer installed version (another service already upgraded the
        // tenant) is never replaced — the import deletes every row of the model name before it inserts.
        var (decision, installed) = await EmbeddedCkModelImportGuard.EvaluateAsync(databaseContext,
            SystemCkIds.CkModelId, tenantId, _logger);
        if (decision != EmbeddedImportDecision.Import)
        {
            UnloadCkCacheIfItLacks(tenantId, installed);
            return false;
        }

        // If either the database not exist or the model already exist, we do nothing.
        if (!isRepositoryInCreation && (!await IsDatabaseExistingAsync(normalizedDatabaseName)))
        {
            return false;
        }

        // Never seed the System CK model into an infrastructure-only shell of the SYSTEM database
        // (AB#4854): the shell has no datasource user, and a model seeded here (as admin) makes
        // IsSystemTenantExistingAsync treat the shell as a real system database — the bootstrap, the
        // only legitimate creator of the datasource user, would then be skipped forever. Checked
        // here, at the seed decision itself, so a shell that materializes after a caller's earlier
        // probe (EnsureSystemCkModelAsync saw no database at all) cannot slip through a
        // check-then-act window.
        if (!isRepositoryInCreation
            && normalizedDatabaseName == NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName)
            && await IsDatabaseMaterializedOnlyByInfrastructureAsync(normalizedDatabaseName))
        {
            return false;
        }

        // Capture schema versions BEFORE updating (for migration detection)
        // Note: We read directly from the database to avoid recursion through IRuntimeRepositoryProvider
        // which would call TryFindTenantContextAsync and trigger UpdateSystemCkModelAsync again
        // The capture time lets the upgrade service tell a concurrent upgrade by another service from a manual downgrade (AB#8265).
        var schemaSnapshotCapturedAtUtc = DateTime.UtcNow;
        IReadOnlyDictionary<string, string>? previousSchemaVersions = null;
        if (!isRepositoryInCreation)
        {
            previousSchemaVersions = await GetSchemaVersionsDirectAsync(databaseSourceIdentifier);
        }

        // The notifications and log lines name the tenant that is updated (tenantId), not this context's own tenant:
        // for a child tenant resolved through the system context they used to go to the system tenant.
        var correlationId = Guid.NewGuid();
        try
        {
            _logger.LogInformation("Restoring system CK Model into tenant '{TenantId}'", tenantId);

            // Loaded before the Pre notification (G-L1): a failure here must not leave an unpaired Pre.
            var ckCompiledModelRoot =
                await _catalogService.GetAsync(SystemCkIds.CkModelId, operationResult);
            if (ckCompiledModelRoot == null)
            {
                throw TenantException.SystemModelNotFoundInCatalog(SystemCkIds.CkModelId);
            }

            if (operationResult.HasErrors || operationResult.HasFatalErrors)
            {
                throw TenantException.ErrorDuringSystemModelLoad(operationResult);
            }

            if (!isRepositoryInCreation)
            {
                await _tenantNotifications.NotifyPreTenantUpdateAsync(tenantId, correlationId);
            }

            try
            {
                await _ckModelRepositoryService.UpdateModelAsync(
                    ckCompiledModelRoot, databaseSourceIdentifier);
            }
            catch (ModelValidationException ex)
            {
                // Gracefully handle missing dependencies - this can happen when services start
                // in parallel and a dependent CK model is still being imported by another service.
                // A RabbitMQ tenant update notification will be sent when the dependency is ready,
                // allowing this update to succeed on the next attempt.
                _logger.LogWarning(
                    "Skipping System CK model update for tenant '{TenantId}' due to missing dependencies: {Message}. " +
                    "This update will be retried when the dependent CK model becomes available.",
                    tenantId, ex.Message);
                return false;
            }

            if (databaseSourceIdentifier.ImportOutcome.SkippedUnderLock)
            {
                // Another service installed this or a newer System while we waited for the lock (G-H1): nothing
                // was imported. Pair the Pre notification; no migration. The other service's import may still be
                // missing from a cache loaded before it (AB#8667).
                UnloadCkCacheIfItLacks(tenantId, databaseSourceIdentifier.ImportOutcome.InstalledModelId);
                if (!isRepositoryInCreation)
                {
                    await _tenantNotifications.NotifyPosTenantUpdateAsync(tenantId, correlationId);
                }

                return false;
            }

            // Run migrations after updating the System CK model
            await RunSystemCkModelMigrationsAsync(tenantId, previousSchemaVersions, schemaSnapshotCapturedAtUtc);

            // Invalidate cache so the next access triggers a fresh load with all currently-available models.
            // Use tenantId parameter (not TenantId property) because this method is called for child tenants too.
            if (_cacheService.IsTenantLoaded(tenantId))
            {
                _cacheService.Unload(tenantId);
            }

            // Only send the notification after a successful update.
            // Sending this in a finally block would trigger other services to re-process
            // even on failures, causing an import loop.
            if (!isRepositoryInCreation)
            {
                await _tenantNotifications.NotifyPosTenantUpdateAsync(tenantId, correlationId);
            }

            _logger.LogInformation("System CK Model restored into tenant '{TenantId}'", tenantId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore system CK Model into tenant '{TenantId}'", tenantId);
            throw;
        }
    }

    /// <summary>
    /// Runs CK model migrations for the System model after it has been updated.
    /// </summary>
    private Task RunSystemCkModelMigrationsAsync(
        string tenantId,
        IReadOnlyDictionary<string, string>? previousSchemaVersions,
        DateTime schemaSnapshotCapturedAtUtc)
    {
        return RunCkModelMigrationsForImportAsync(tenantId, SystemCkIds.CkModelId, previousSchemaVersions,
            schemaSnapshotCapturedAtUtc);
    }

    /// <summary>
    /// Runs CK model migrations for a specific model after it has been imported or updated.
    /// </summary>
    private async Task RunCkModelMigrationsForImportAsync(
        string tenantId,
        CkModelId importedModelId,
        IReadOnlyDictionary<string, string>? previousSchemaVersions,
        DateTime schemaSnapshotCapturedAtUtc)
    {
        var ckModelUpgradeService = _serviceProvider.GetService<ICkModelUpgradeService>();
        if (ckModelUpgradeService == null)
        {
            _logger.LogDebug("CK model upgrade service not available, skipping migrations for {CkModelId}",
                importedModelId);
            return;
        }

        if (previousSchemaVersions == null || previousSchemaVersions.Count == 0)
        {
            _logger.LogDebug("No previous schema versions captured, skipping migrations for {CkModelId}",
                importedModelId);
            return;
        }

        var modelRange = importedModelId.ToVersionRange();

        _logger.LogInformation(
            "Running CK model migrations for '{CkModelId}' in tenant '{TenantId}'",
            importedModelId, tenantId);

        // A CK migration reads and rewrites whole types: no runtime query time limit (batch path).
        using var noTimeLimit = RuntimeQueryTimeLimit.Disable();
        var result = await ckModelUpgradeService.UpgradeModelsAsync(
            tenantId,
            new[] { modelRange },
            new CkMigrationOptions
            {
                ContinueOnError = false,
                SchemaSnapshotCapturedAtUtc = schemaSnapshotCapturedAtUtc
            },
            previousSchemaVersions,
            CancellationToken.None);

        if (!result.Success)
        {
            _logger.LogError(
                "CK model migration failed for '{CkModelId}' in tenant '{TenantId}': {Errors}",
                importedModelId, tenantId, string.Join("; ", result.Errors));

            // The raise of a tenant restore must not attach a model whose migration did not run. Every other
            // import keeps logging only (an embedded import retries the pending migration on the next resolve).
            if (RestoringTenantScope.TryGetDatabaseName(tenantId, out _))
            {
                throw new RestoreCkMigrationFailedException(importedModelId, result.Errors.Count);
            }
        }
        else if (result.TotalEntitiesAffected > 0)
        {
            _logger.LogInformation(
                "CK model migration completed for '{CkModelId}' in tenant '{TenantId}': {EntitiesAffected} entities affected",
                importedModelId, tenantId, result.TotalEntitiesAffected);
        }
    }

    /// <summary>
    /// Checks for and retries any pending CK model migrations for an already-imported model.
    /// This handles the case where a previous migration attempt failed (e.g., due to a transaction
    /// error), leaving the MigrationHistory at an older version while the CkModel schema is already
    /// at the target version. Without this check, the model would pass the IsExistingAsync gate
    /// on subsequent startups and the failed migration would never be retried.
    /// </summary>
    private async Task RetryPendingMigrationsAsync(CkModelId ckModelId)
    {
        var ckModelUpgradeService = _serviceProvider.GetService<ICkModelUpgradeService>();
        if (ckModelUpgradeService == null)
        {
            return;
        }

        var modelRange = ckModelId.ToVersionRange();

        // Pass null for previousSchemaVersions so the upgrade service uses MigrationHistory
        // as the source of truth. If we passed the current schema version, it would override
        // the MigrationHistory version and skip the migration.
        // A CK migration reads and rewrites whole types: no runtime query time limit (batch path).
        using var noTimeLimit = RuntimeQueryTimeLimit.Disable();
        var result = await ckModelUpgradeService.UpgradeModelsAsync(
            TenantId,
            new[] { modelRange },
            new CkMigrationOptions { ContinueOnError = false },
            previouslyInstalledVersions: null,
            CancellationToken.None);

        if (!result.Success)
        {
            _logger.LogError(
                "Retry of pending CK model migration failed for '{CkModelId}' in tenant '{TenantId}': {Errors}",
                ckModelId, TenantId, string.Join("; ", result.Errors));
        }
        else if (result.TotalEntitiesAffected > 0)
        {
            _logger.LogInformation(
                "Pending CK model migration completed for '{CkModelId}' in tenant '{TenantId}': {EntitiesAffected} entities affected",
                ckModelId, TenantId, result.TotalEntitiesAffected);
        }
    }

    /// <summary>
    /// Gets schema versions directly from the database without going through IRuntimeRepositoryProvider.
    /// This avoids recursion when called during UpdateSystemCkModelAsync.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> GetSchemaVersionsDirectAsync(
        TenantDatabaseSourceIdentifier databaseSourceIdentifier)
    {
        var versions = new Dictionary<string, string>();

        try
        {
            var session = await databaseSourceIdentifier.MongoDbRepositoryDataSource.CreateSessionAsync();
            try
            {
                // Query the CK models that can be a migration origin directly from the database: Available ones and
                // ResolveFailed ones (AB#6720). A ResolveFailed model still holds the data of its version; it only
                // lost its dependency pins (e.g. a 3.x System.Communication whose exact System.Bot pin was replaced).
                var ckModels = await databaseSourceIdentifier.MongoDbRepositoryDataSource.CkModels
                    .FindManyAsync(session, model =>
                        model.ModelState == ModelState.Available || model.ModelState == ModelState.ResolveFailed);

                foreach (var (modelName, version) in MigrationOriginVersions.Select(
                             ckModels.Select(model => (model.ModelId, model.Id.Version, model.ModelState))))
                {
                    versions[modelName] = version.ToString();
                    _logger.LogDebug(
                        "Found schema version {Version} for CK model {ModelName} (direct read)",
                        version, modelName);
                }
            }
            finally
            {
                session.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting schema versions directly from database");
        }

        return versions;
    }

    /// <summary>
    /// Reads the declared display rules of all available CK types directly from the database
    /// (AB#4812). Mirrors <see cref="GetSchemaVersionsDirectAsync" />: called before and after a
    /// model import to detect rule changes, because the import hard-deletes the previous version's
    /// CkType documents (there is no old-model snapshot afterwards).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DisplayRules.DeclaredDisplayRules>>
        GetDeclaredDisplayRulesDirectAsync(TenantDatabaseSourceIdentifier databaseSourceIdentifier)
    {
        var rules = new Dictionary<string, DisplayRules.DeclaredDisplayRules>();

        try
        {
            var session = await databaseSourceIdentifier.MongoDbRepositoryDataSource.CreateSessionAsync();
            try
            {
                var ckTypes = await databaseSourceIdentifier.MongoDbRepositoryDataSource.CkTypes
                    .FindManyAsync(session, type => type.ModelState == ModelState.Available);

                foreach (var ckType in ckTypes)
                {
                    rules[ckType.CkTypeId.FullName] =
                        new DisplayRules.DeclaredDisplayRules(ckType.DisplayNameRule, ckType.DisplayDescriptionRule);
                }
            }
            finally
            {
                session.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting declared display rules directly from database");
        }

        return rules;
    }

    /// <summary>
    /// Diffs the declared display rules before/after a model import and enqueues a backfill sweep
    /// task per changed type (AB#4812). Failures are logged but never fail the import — the sweep
    /// is a repair mechanism, not part of the import contract.
    /// </summary>
    private async Task EnqueueDisplayRuleSweepsAsync(
        IReadOnlyDictionary<string, DisplayRules.DeclaredDisplayRules> rulesBeforeImport,
        TenantDatabaseSourceIdentifier databaseSourceIdentifier)
    {
        try
        {
            var sweepStore = _serviceProvider.GetService<Contracts.MongoDb.DisplayRules.IDisplayRuleSweepStore>();
            if (sweepStore == null)
            {
                return;
            }

            var rulesAfterImport = await GetDeclaredDisplayRulesDirectAsync(databaseSourceIdentifier);
            var changedTypeIds =
                DisplayRules.DisplayRuleChangeDetector.GetChangedTypeIds(rulesBeforeImport, rulesAfterImport);
            foreach (var changedTypeId in changedTypeIds)
            {
                await sweepStore.EnqueueAsync(TenantId, changedTypeId);
                _logger.LogInformation(
                    "Display rules of type '{CkTypeId}' changed on import; backfill sweep enqueued for tenant '{TenantId}'",
                    changedTypeId, TenantId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to enqueue display rule backfill sweeps for tenant '{TenantId}' — existing entities keep stale display names until their next save",
                TenantId);
        }
    }

    /// <summary>
    ///     Creates the tenant database and its database user.
    /// </summary>
    /// <param name="normalizedDatabaseName">Database name, already normalized by the caller.</param>
    /// <param name="allowInfrastructureMaterializedDatabase">
    ///     When true, a database that was materialized only by the engine's own infrastructure
    ///     collections does not count as taken. Only the system-tenant bootstrap passes true: on a
    ///     virgin server the engine's plumbing (lifecycle probe index, a setup-retry record from an
    ///     earlier failed attempt) can create the system database as an empty shell before the
    ///     bootstrap runs, and refusing to bootstrap over that shell wedged every fresh install
    ///     (AB#4854). Child creates keep the strict guard — for them any existing database, shell or
    ///     not, is another tenant's namespace.
    /// </param>
    /// <remarks>
    ///     Callers must have validated availability up front via
    ///     <see cref="EnsureTenantNamespaceAvailableAsync" />. The existence check kept here is only a
    ///     defence-in-depth net against a concurrent create materializing the database in between:
    ///     without it, two racing creates would both proceed and silently share one database. It
    ///     deliberately throws before the caller marks the database as created, so the rollback can
    ///     never drop a database this operation did not create (AB#4762).
    /// </remarks>
    protected async Task CreateTenantInternalAsync(string normalizedDatabaseName,
        bool allowInfrastructureMaterializedDatabase = false)
    {
        ArgumentValidation.ValidateString(nameof(normalizedDatabaseName), normalizedDatabaseName);

        if (await IsDatabaseExistingAsync(normalizedDatabaseName)
            && !(allowInfrastructureMaterializedDatabase
                 && await IsDatabaseMaterializedOnlyByInfrastructureAsync(normalizedDatabaseName)))
        {
            throw TenantException.DatabaseNameNotAvailable(normalizedDatabaseName);
        }

        await _adminRepositoryClient.CreateRepositoryAsync(normalizedDatabaseName);
        await _adminRepositoryClient.CreateUser(_systemConfiguration.Value.AuthenticationDatabaseName,
            normalizedDatabaseName, string.Format(_systemConfiguration.Value.DatabaseUser, normalizedDatabaseName),
            _systemConfiguration.Value.DatabaseUserPassword);
    }

    /// <summary>
    ///     Whether the given database contains nothing but the engine's own infrastructure
    ///     collections (see <see cref="InfrastructureCollections" />) — an "infrastructure-only
    ///     shell", typically materialized by an index creation or a setup-retry record on a virgin
    ///     server before the system tenant was bootstrapped (AB#4854). A non-existing database
    ///     counts as a shell too (no collections at all).
    /// </summary>
    protected async Task<bool> IsDatabaseMaterializedOnlyByInfrastructureAsync(string databaseName)
    {
        var collectionNames = await _adminRepositoryClient.ListCollectionNamesAsync(databaseName);
        return collectionNames.All(InfrastructureCollections.IsInfrastructure);
    }

    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once MemberCanBePrivate.Global
    public Task AttachChildTenantAsync(IOctoAdminSession adminSession, string databaseName, string tenantId) =>
        AttachChildTenantCoreAsync(adminSession, databaseName, tenantId, registeredParentRow: null);

    /// <summary>
    ///     The attach of <see cref="AttachChildTenantAsync" />. <paramref name="registeredParentRow" /> is null for the
    ///     public attach (the system tenant becomes the parent); for a restore over an existing tenant it is the
    ///     platform registry row of the parent that tenant had before the restore (AB#9630): the platform row then names
    ///     that parent and the parent's own registry gets its child row again, both in the caller's transaction.
    /// </summary>
    private async Task AttachChildTenantCoreAsync(IOctoAdminSession adminSession, string databaseName, string tenantId,
        RtTenant? registeredParentRow)
    {
        ArgumentValidation.ValidateString(nameof(databaseName), databaseName);
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        var normalizedDatabaseName = NormalizeDatabaseName(databaseName);
        var normalizedTenantId = tenantId.NormalizeString();

        Guid correlationId = Guid.NewGuid();

        // AB#10583: an attach turns an existing database into a registered child of this tenant, which may then
        // resolve, clear and delete it. Nothing proves that a tenant other than the system tenant was that database's
        // last parent (the detach removes the ownership marker and both registry rows), so a tenant administrator
        // could otherwise adopt any database no tenant claims - a detached tenant or one that lost its platform row -
        // and drop it. Attaching an existing database is therefore an operator action of the system tenant. Checked
        // before the namespace gate and answered with the same generic conflict, so it reveals nothing about the
        // database.
        if (!IsSystemTenant)
        {
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                $"only the system tenant attaches an existing database; tenant '{TenantId}' cannot prove it was the " +
                "database's last parent (AB#10583)");
        }

        // Attach shares both namespaces with create, so it goes through the same gate: it must not be
        // able to claim the system tenant id, the system database, or a database that another tenant
        // is already registered against (AB#4763). The gate also rejects a database owned by another
        // instance (AB#4945), so any marker still present after it belongs to this instance.
        await EnsureTenantNamespaceAvailableAsync(adminSession, normalizedTenantId, normalizedDatabaseName,
            TenantNamespaceMode.AttachExistingDatabase, correlationId);

        // AB#6759: same as create — stale parent-local rows of a deleted tenant with this id go first.
        await PurgeStaleChildRowsAsync(normalizedTenantId, normalizedDatabaseName, correlationId);

        // AB#8796: the claim below is part of the caller's transaction when one is active (every caller starts one):
        // it then commits together with the registry rows and an abort takes it back, so a failed attach never
        // releases - or leaves behind - a claim, and a concurrent attach of the same database (this or another
        // instance) collides with it. Without a transaction the claim is compensated in the catch, and only while
        // it is still exactly this call's claim (owner, tenant, claim time) and no marker of this instance was
        // there before (an earlier failed attach or a crashed detach of this instance - ours, it self-heals).
        var transactionSession = (adminSession as IOctoSessionInternal) is { IsTransactionActive: true } internalSession
            ? internalSession.SessionHandle
            : null;
        var hadOwnMarkerBefore = transactionSession == null &&
                                 await GetTenantOwnershipStore().GetAsync(normalizedDatabaseName) != null;
        var claimTime = TenantOwnershipStore.NewClaimTime();
        var claimedByThisCall = false;

        try
        {
            // Distribute updates (pre) to inform other services.
            await _tenantNotifications.NotifyPreTenantCreateAsync(tenantId, correlationId);

            // AB#4945: claim the database for this instance before anything else in the try - the
            // marker is the cross-instance lock. AB#8796: never an overwrite of another instance's marker -
            // another instance attaching the same unmarked database may have claimed it between the
            // gate's read and this write; then the first writer keeps it and this attach is refused
            // with the same uniform conflict as the gate. Inside a transaction a claim that is still
            // uncommitted elsewhere surfaces as a write conflict and is refused the same way.
            TenantOwnershipRecord claim;
            try
            {
                claim = await GetTenantOwnershipStore().ClaimAsync(normalizedDatabaseName, normalizedTenantId,
                    OwnerInstanceIdentity, claimTime, transactionSession);
            }
            catch (MongoDB.Driver.MongoException ex) when (IsWriteConflict(ex))
            {
                throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                    "another attach or restore claimed the database concurrently (write conflict on its ownership " +
                    "marker, the claim of this attach is in its transaction), after the namespace check of this attach");
            }

            if (!string.Equals(claim.OwnerSystemDatabaseName, OwnerInstanceIdentity, StringComparison.Ordinal))
            {
                throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                    $"another OctoMesh instance (owner system database '{claim.OwnerSystemDatabaseName}') claimed " +
                    "the database concurrently, after the namespace check of this attach");
            }

            claimedByThisCall = transactionSession == null && !hadOwnMarkerBefore;

            // Only the system tenant attaches (AB#10583, above), and its own registry IS the platform registry, so
            // the one row below is both - unless a restore re-attaches a tenant under the parent it had before
            // (AB#9630): then that parent's registry gets its own child row as well (below).
            await _adminRepositoryClient.CreateUser(_systemConfiguration.Value.AuthenticationDatabaseName,
                normalizedDatabaseName, string.Format(_systemConfiguration.Value.DatabaseUser, normalizedDatabaseName),
                _systemConfiguration.Value.DatabaseUserPassword);

            // Add the new tenant in system tenant to be found in future operations
            var rtSystemTenant = new RtTenant
            {
                TenantId = normalizedTenantId,
                ParentTenantId = registeredParentRow?.TenantId.NormalizeString() ?? TenantId,
                DatabaseName = normalizedDatabaseName
            };
            var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();
            await systemTenantRepository.InsertOneRtEntityAsync(adminSession, rtSystemTenant);

            if (registeredParentRow != null)
            {
                // The parent-local row, written exactly like CreateChildTenantAsync writes it in the parent's context
                // (no ParentTenantId), in the parent's own database and in the same transaction as the platform row.
                var parentRepository = GetTenantRepositoryAsAdmin(registeredParentRow.TenantId.NormalizeString(),
                    NormalizeDatabaseName(registeredParentRow.DatabaseName));
                await parentRepository.InsertOneRtEntityAsync(adminSession,
                    new RtTenant { TenantId = normalizedTenantId, DatabaseName = normalizedDatabaseName });
            }

            // Distribute updates (post) only on success - see CreateChildTenantAsync (AB#1958); inside a
            // transaction only after its commit.
            await NotifyPosTenantCreateAfterCommitAsync(adminSession, tenantId, correlationId);
        }
        catch (Exception ex)
        {
            // AB#4945: without a transaction, release the claim THIS call made - otherwise a failed attach
            // leaves the database locked for every other instance without any registry row backing the
            // claim. Only while it is still exactly this call's claim; a claim another operation made since
            // stays. In a transaction the abort of the caller takes the claim back (AB#8796).
            if (claimedByThisCall)
            {
                await GetTenantOwnershipStore().TryRemoveClaimAsync(normalizedDatabaseName, OwnerInstanceIdentity,
                    normalizedTenantId, claimTime);
            }

            // Attach reuses an already existing database, so it is never dropped here; only the
            // database user we may have created is rolled back, plus an event-log entry. The
            // octosystem tenant entries roll back with the caller's transaction (AB#1958).
            await CleanupFailedTenantCreationAsync(normalizedDatabaseName, tenantId, correlationId, ex,
                dropDatabaseAndUser: false);
            throw;
        }
    }

    /// <summary>
    ///     Rolls back the side effects of a failed tenant creation and records the failure in the
    ///     platform event log (AB#1958).
    /// </summary>
    /// <param name="normalizedDatabaseName">The (normalized) tenant database name.</param>
    /// <param name="tenantId">The tenant that failed to be created.</param>
    /// <param name="correlationId">Correlation id of the create operation.</param>
    /// <param name="cause">The exception that aborted the creation.</param>
    /// <param name="dropDatabaseAndUser">
    ///     <c>true</c> for create (the database/user were created by us and must be removed);
    ///     <c>false</c> for attach (the database pre-existed and must be kept).
    /// </param>
    protected async Task CleanupFailedTenantCreationAsync(string normalizedDatabaseName, string tenantId,
        Guid correlationId, Exception cause, bool dropDatabaseAndUser)
    {
        _logger.LogError(cause,
            "Tenant creation failed for tenant {TenantId} (database {DatabaseName}); performing cleanup",
            tenantId, normalizedDatabaseName);

        if (dropDatabaseAndUser)
        {
            try
            {
                await _adminRepositoryClient.DropRepositoryAsync(normalizedDatabaseName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to drop database {DatabaseName} during tenant creation rollback",
                    normalizedDatabaseName);
            }

            try
            {
                await _adminRepositoryClient.DropUser(_systemConfiguration.Value.AuthenticationDatabaseName,
                    string.Format(_systemConfiguration.Value.DatabaseUser, normalizedDatabaseName));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to drop database user during tenant creation rollback for database {DatabaseName}",
                    normalizedDatabaseName);
            }
        }

        // Surface the failure in the platform event log. Routed through IAuditEventSink so the host
        // (asset-repo) persists it via EventRepositoryAuditEventSink; engine-only hosts just log it.
        try
        {
            var auditSink = _serviceProvider.GetService<IAuditEventSink>();
            if (auditSink != null)
            {
                await auditSink.PublishAsync(new AuditEvent(
                    null,
                    AuditEventLevel.Error,
                    "Tenant.CreateFailed",
                    $"Creation of tenant '{tenantId}' failed and was rolled back. Reason: {cause.Message}")
                {
                    Metadata = new Dictionary<string, object?>
                    {
                        ["tenantId"] = tenantId,
                        ["databaseName"] = normalizedDatabaseName,
                        ["correlationId"] = correlationId
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write tenant-create-failure event for tenant {TenantId}", tenantId);
        }
    }

    public async Task DetachChildTenantAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        var octoTenant = await GetRtTenantAsync(adminSession, tenantId);
        if (octoTenant == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        // AB#6759: a stale row names a tenant that is gone — or, worse, whose id now belongs to another
        // parent's tenant. Detaching it would fire delete events for, unregister and release the ownership
        // marker of that other tenant. Refuse before any side effect; RemoveStaleChildTenantEntryAsync cleans it.
        await EnsureLiveChildRowAsync(adminSession, octoTenant, "detach");

        // A tenant-created notification of this transaction must not follow the removal (see
        // NotifyPosTenantCreateAfterCommitAsync). Recorded before the side effects: a failure aborts the transaction.
        RecordRemovalInTransaction(adminSession, tenantId);

        Guid correlationId = Guid.NewGuid();

        try
        {
            // Distribute updates (pre) to inform other services.
            await _tenantNotifications.NotifyPreTenantDeleteAsync(tenantId, correlationId);

            var tenantRepository = GetTenantRepositoryAsAdmin();
            await tenantRepository.DeleteOneRtEntityAsync<RtTenant>(adminSession,
                TenantRegistryFilter(tenantId, octoTenant.DatabaseName), DeleteOptions.Erase);

            // Detach must be the exact inverse of attach across BOTH registries. Leaving the
            // platform-wide record behind kept a "detached" tenant fully resolvable from the system
            // context, and once the uniqueness check became global it would also have blocked every
            // re-attach of that tenant id (AB#4763). The system registry has always been written
            // normalized, so its filter takes the normalized name — unlike the local delete above,
            // which must match the record's stored (possibly legacy raw-cased) value.
            if (TenantId != _systemConfiguration.Value.SystemTenantId.NormalizeString())
            {
                await DeleteSystemRegistryRowIfPresentAsync(adminSession, tenantId, octoTenant.DatabaseName);
            }
            else
            {
                // AB#6759: issued from the system tenant, the row above was the registry row; the logical
                // parent's own row has to go as well, or the parent keeps listing a tenant that is gone.
                await RemoveRowFromRegisteredParentAsync(adminSession, octoTenant);
            }

            // AB#4945: detach is the one sanctioned ownership handover (the attach guard is strict,
            // no force override) — removing the marker releases the database for any instance.
            // Deliberately LAST and not best-effort: if the removal throws, the caller's transaction
            // aborts, the registry rows are restored, and the database stays consistently attached
            // here. The marker delete itself is non-transactional, but a marker removed just before
            // a registry rollback only means the tenant is re-claimable — the next resolve of this
            // instance re-stamps it lazily. AB#8796: only this instance's own marker is released — a
            // detach in the non-owning instance of a double registration leaves the owner's claim intact.
            await GetTenantOwnershipStore().RemoveIfOwnedByAsync(NormalizeDatabaseName(octoTenant.DatabaseName),
                OwnerInstanceIdentity);
            _serviceProvider.GetRequiredService<TenantOwnershipConflictTracker>().Clear(tenantId.NormalizeString());
        }
        finally
        {
            // Distribute updates (post) to inform other services: after the caller's commit, never on a rollback (the
            // registry rows are still there then); without a transaction at once.
            await NotifyPosTenantDeleteAfterCommitAsync(adminSession, tenantId, correlationId);
        }
    }

    #region Tenant move (AB#9631)

    /// <summary>
    ///     Test seam (AB#9631): runs after every check of a move passed and before its first write, inside the move's
    ///     transaction (argument: the tenant id). A test changes a registry row here from another session to prove that
    ///     a concurrent change aborts the move.
    /// </summary>
    internal Func<string, Task>? BeforeMoveWriteForTests { get; set; }

    /// <summary>
    ///     Test seam (AB#9631): replaces the commit of a move (argument: the move's session). A test throws here to prove
    ///     that a commit without a reported outcome is decided by reading the registry back.
    /// </summary>
    internal Func<IOctoAdminSession, Task>? CommitMoveForTests { get; set; }

    /// <inheritdoc />
    public async Task<TenantMovePlan> MoveChildTenantAsync(string tenantId, string newParentTenantId, bool dryRun)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        ArgumentValidation.ValidateString(nameof(newParentTenantId), newParentTenantId);
        var normalizedTenantId = tenantId.NormalizeString();
        var normalizedNewParentId = newParentTenantId.NormalizeString();
        var systemTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();

        // Refusals that need no registry read and reveal nothing.
        if (normalizedTenantId == systemTenantId)
        {
            throw MoveRefused(TenantMoveErrorCodes.SystemTenant,
                "The system tenant has no parent and cannot be moved.");
        }

        if (normalizedNewParentId == normalizedTenantId)
        {
            throw MoveRefused(TenantMoveErrorCodes.TargetIsTenant,
                $"Tenant '{normalizedTenantId}' cannot become its own parent.");
        }

        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        var committed = false;
        TenantMovePlan plan;
        RtTenant tenantRow;
        RtTenant? newParentRow;
        RtTenant? oldParentRow;
        try
        {
            // One read of the platform registry (it is small) for the checks, the ancestor walks and the report, in the
            // transaction. MongoDB detects only write-write conflicts, so every row a decision rests on is written
            // below (the tenant's row, and a versioned self-replace of the old parent and of the new parent's whole
            // ancestor chain): a concurrent change of any of them aborts the move.
            var rowsById = (await ReadRegistryAsync(() => GetSystemTenantRepositoryAsAdmin()
                    .GetRtEntitiesByTypeAsync<RtTenant>(session, RtEntityQueryOptions.Create()))).Items
                .GroupBy(r => r.TenantId.NormalizeString())
                .ToDictionary(g => g.Key, g => g.ToList());
            var platformRows = rowsById.ToDictionary(e => e.Key, e => e.Value[0]);

            platformRows.TryGetValue(normalizedTenantId, out var foundTenantRow);
            var oldParentId = foundTenantRow == null ? null : ParentOf(foundTenantRow, systemTenantId);

            // AB#4763: outside the system tenant a tenant that does not exist and one this tenant does not administer
            // get the same answer, so the call is no existence oracle. The system tenant administers every registered
            // tenant and is told exactly what is missing.
            if (foundTenantRow == null)
            {
                throw IsSystemTenant
                    ? MoveRefused(TenantMoveErrorCodes.TenantNotFound,
                        $"Tenant '{normalizedTenantId}' is not registered in this instance.")
                    : MoveNotAdministered(normalizedTenantId, normalizedNewParentId);
            }

            tenantRow = foundTenantRow;
            if (!await AdministersAsync(session, oldParentId!))
            {
                throw MoveNotAdministered(normalizedTenantId, normalizedNewParentId);
            }

            newParentRow = null;
            if (normalizedNewParentId != systemTenantId)
            {
                if (!platformRows.TryGetValue(normalizedNewParentId, out newParentRow))
                {
                    throw IsSystemTenant
                        ? MoveRefused(TenantMoveErrorCodes.NewParentNotFound,
                            $"The new parent '{normalizedNewParentId}' is not registered in this instance.")
                        : MoveNotAdministered(normalizedTenantId, normalizedNewParentId);
                }
            }

            if (!await AdministersAsync(session, normalizedNewParentId))
            {
                throw MoveNotAdministered(normalizedTenantId, normalizedNewParentId);
            }

            // Duplicate platform rows of a tenant on either chain would let an arbitrary row decide reach, cycle check
            // and write: fail closed (checked after the reach checks, so it reveals nothing to an unreached caller, and
            // before the already-child and cycle checks, so the answer does not depend on which row the read returned
            // first).
            var newParentAncestry = AncestorsOf(normalizedNewParentId, platformRows, systemTenantId);
            var tenantAncestry = AncestorsOf(normalizedTenantId, platformRows, systemTenantId);
            var duplicated = new[] { normalizedTenantId, oldParentId!, normalizedNewParentId }
                .Concat(tenantAncestry).Concat(newParentAncestry)
                .Where(id => rowsById.TryGetValue(id, out var rows) && rows.Count > 1)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (duplicated.Count > 0)
            {
                throw MoveRefused(TenantMoveErrorCodes.Failed,
                    $"The platform registry holds more than one row for tenant(s) {string.Join(", ", duplicated.Select(d => $"'{d}'"))}; " +
                    "repair the registry (ReviewTenantOwnership, ReconcileTenantRegistry) before moving.");
            }

            if (oldParentId == normalizedNewParentId)
            {
                throw MoveRefused(TenantMoveErrorCodes.AlreadyChild,
                    $"Tenant '{normalizedTenantId}' already is a child of '{normalizedNewParentId}'.");
            }

            if (newParentAncestry.Contains(normalizedTenantId))
            {
                throw MoveRefused(TenantMoveErrorCodes.Cycle,
                    $"The new parent '{normalizedNewParentId}' is a descendant of tenant '{normalizedTenantId}'; " +
                    "the move would make a cycle.");
            }

            // AB#8672: a database another OctoMesh instance owns is never re-registered here.
            var databaseName = NormalizeDatabaseName(tenantRow.DatabaseName);
            if (await FindForeignOwnerAsync(databaseName) != null)
            {
                throw MoveRefused(TenantMoveErrorCodes.OwnedByAnotherInstance,
                    $"The database of tenant '{normalizedTenantId}' is owned by another OctoMesh instance; move it " +
                    "there, or detach it there first.");
            }

            oldParentRow = oldParentId == systemTenantId ? null : platformRows.GetValueOrDefault(oldParentId!);

            // AB#8672: the move deletes the child row in the old parent's database and inserts one in the new parent's;
            // nothing is ever written into a database another instance owns, so a non-system parent whose database
            // another instance owns refuses the move too.
            foreach (var (parentId, parentRow) in new[] { (oldParentId!, oldParentRow), (normalizedNewParentId, newParentRow) })
            {
                if (parentRow != null &&
                    await FindForeignOwnerAsync(NormalizeDatabaseName(parentRow.DatabaseName)) != null)
                {
                    throw MoveRefused(TenantMoveErrorCodes.OwnedByAnotherInstance,
                        $"The database of parent tenant '{parentId}' is owned by another OctoMesh instance; the move " +
                        "would write its child registry there. Repair the registry (ReviewTenantOwnership) first.");
                }
            }

            var ancestorsAfter = new HashSet<string>(newParentAncestry) { normalizedNewParentId };
            var formerAncestors = tenantAncestry
                .Where(a => !ancestorsAfter.Contains(a))
                .ToList();
            var movedTenants = new List<string> { normalizedTenantId };
            movedTenants.AddRange(platformRows.Keys
                .Where(id => id != normalizedTenantId &&
                             AncestorsOf(id, platformRows, systemTenantId).Contains(normalizedTenantId))
                .OrderBy(id => id, StringComparer.Ordinal));

            var changes = new List<TenantMoveRegistryChange>
            {
                new(systemTenantId, "update",
                    $"platform registry row of '{normalizedTenantId}': parent '{oldParentId}' -> '{normalizedNewParentId}'")
            };
            if (oldParentRow != null)
            {
                changes.Add(new TenantMoveRegistryChange(oldParentRow.TenantId.NormalizeString(), "delete",
                    $"child row of '{normalizedTenantId}' in the registry of the old parent '{oldParentId}'"));
            }

            if (newParentRow != null)
            {
                changes.Add(new TenantMoveRegistryChange(normalizedNewParentId, "insert",
                    $"child row of '{normalizedTenantId}' in the registry of the new parent '{normalizedNewParentId}'"));
            }

            plan = new TenantMovePlan(normalizedTenantId, databaseName, oldParentId!, normalizedNewParentId, changes,
                formerAncestors, movedTenants, DryRun: dryRun, Moved: false);

            if (dryRun)
            {
                await session.AbortTransactionAsync();
                return plan;
            }

            if (BeforeMoveWriteForTests != null)
            {
                await BeforeMoveWriteForTests(normalizedTenantId);
            }

            await RunMoveStepAsync(TenantMoveSteps.NewParentConfirm, normalizedTenantId, async () =>
            {
                // Comment 6732211 (race of AB#9630): the new parent is confirmed by its RtId and version, not only by
                // its id. A parent detached, deleted or re-created under the same id since the read above fails here
                // (version conflict, not found, or a write conflict of the transaction), and nothing is written.
                // The same versioned self-replace confirms every row of the new parent's ancestor chain and the old
                // parent's row: a concurrent move that re-parents one of them (e.g. an ancestor of N under a
                // descendant of T, which would close a cycle with this move) then shares a written row with this
                // move, so one of the two aborts; and the old parent cannot leave this tenant's reach unnoticed.
                var confirmIds = new List<string>();
                if (newParentRow != null)
                {
                    confirmIds.Add(normalizedNewParentId);
                }

                confirmIds.AddRange(newParentAncestry);
                if (oldParentRow != null)
                {
                    confirmIds.Add(oldParentRow.TenantId.NormalizeString());
                }

                foreach (var id in confirmIds.Distinct(StringComparer.Ordinal))
                {
                    var row = platformRows[id];
                    await GetSystemTenantRepositoryAsAdmin().ReplaceOneRtEntityByIdAsync(session, row.RtId, row,
                        row.RtVersion);
                }
            });

            await RunMoveStepAsync(TenantMoveSteps.PlatformRow, normalizedTenantId, async () =>
            {
                // Written exactly like attach writes it: the system tenant id for a top-level tenant.
                tenantRow.ParentTenantId = normalizedNewParentId;
                await GetSystemTenantRepositoryAsAdmin().ReplaceOneRtEntityByIdAsync(session, tenantRow.RtId,
                    tenantRow, tenantRow.RtVersion);
            });

            await RunMoveStepAsync(TenantMoveSteps.OldParentRow, normalizedTenantId, async () =>
            {
                if (oldParentRow != null)
                {
                    await DeleteRegistryRowsAsync(session, oldParentRow.TenantId, oldParentRow.DatabaseName,
                        normalizedTenantId, row => NormalizeDatabaseName(row.DatabaseName) == databaseName);
                }
            });

            await RunMoveStepAsync(TenantMoveSteps.NewParentRow, normalizedTenantId, async () =>
            {
                if (newParentRow != null)
                {
                    // The parent-local row, written exactly like CreateChildTenantAsync writes it in the parent's
                    // context (no ParentTenantId). A stale row of the same id there goes first.
                    await DeleteRegistryRowsAsync(session, newParentRow.TenantId, newParentRow.DatabaseName,
                        normalizedTenantId, _ => true);
                    var parentRepository = GetTenantRepositoryAsAdmin(normalizedNewParentId,
                        NormalizeDatabaseName(newParentRow.DatabaseName));
                    await parentRepository.InsertOneRtEntityAsync(session,
                        new RtTenant { TenantId = normalizedTenantId, DatabaseName = databaseName });
                }
            });

            committed = true;
            try
            {
                if (CommitMoveForTests != null)
                {
                    await CommitMoveForTests(session);
                }
                else
                {
                    await session.CommitTransactionAsync();
                }
            }
            catch (MongoDB.Driver.MongoException ex) when (IsWriteConflict(ex) &&
                                                           !ex.HasErrorLabel("UnknownTransactionCommitResult"))
            {
                throw new TenantMoveException(TenantMoveErrorCodes.ConcurrentChange, TenantMoveSteps.Commit,
                    $"Tenant '{normalizedTenantId}' was not moved: a registry row it depends on changed concurrently. " +
                    "Nothing was changed; check the tenants and try again.", ex);
            }
            catch (Exception ex)
            {
                // CodeRabbit on #319: a commit that throws may still have committed on the server (the driver already
                // retried it once). The registry decides, never a guess.
                return await DecideMoveAfterUnclearCommitAsync(plan, oldParentId!, ex);
            }
        }
        catch when (!committed)
        {
            await session.AbortTransactionAsync();
            throw;
        }

        _logger.LogInformation(
            "Moved tenant '{TenantId}' from parent '{OldParentTenantId}' to '{NewParentTenantId}' (called in tenant " +
            "'{CallerTenantId}'); {MovedCount} tenant(s) moved with it, former ancestors: [{FormerAncestors}]",
            plan.TenantId, plan.OldParentTenantId, plan.NewParentTenantId, TenantId, plan.MovedTenantIds.Count,
            string.Join(", ", plan.FormerAncestors));
        return plan with { Moved = true };
    }

    /// <summary>
    ///     Whether this tenant administers <paramref name="tenantId" />: it is this tenant itself or one of its registered
    ///     children (the system tenant administers every registered tenant) - the reach of every child-tenant operation.
    /// </summary>
    private async Task<bool> AdministersAsync(IOctoAdminSession session, string tenantId)
    {
        var normalized = tenantId.NormalizeString();
        if (normalized == TenantId.NormalizeString() || IsSystemTenant)
        {
            return true;
        }

        return await IsChildTenantExistingAsync(session, normalized);
    }

    /// <summary>The parent a platform row names; the system tenant for a row without one.</summary>
    private static string ParentOf(RtTenant platformRow, string systemTenantId) =>
        string.IsNullOrWhiteSpace(platformRow.ParentTenantId)
            ? systemTenantId
            : platformRow.ParentTenantId.NormalizeString();

    /// <summary>
    ///     The registry ancestors of <paramref name="tenantId" />, nearest first, without the system tenant (it is an
    ///     ancestor of every tenant before and after a move). A cycle in a hand-edited registry ends the walk.
    /// </summary>
    private static List<string> AncestorsOf(string tenantId, IReadOnlyDictionary<string, RtTenant> platformRows,
        string systemTenantId)
    {
        var ancestors = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { tenantId };
        var current = tenantId;
        while (platformRows.TryGetValue(current, out var row))
        {
            var parent = ParentOf(row, systemTenantId);
            if (parent == systemTenantId || !visited.Add(parent))
            {
                break;
            }

            ancestors.Add(parent);
            current = parent;
        }

        return ancestors;
    }

    /// <summary>
    ///     Runs one write step of a move; a failure becomes a <see cref="TenantMoveException" /> that names the step
    ///     (a concurrent change of a row the move read is <see cref="TenantMoveErrorCodes.ConcurrentChange" />).
    /// </summary>
    private static async Task RunMoveStepAsync(string step, string tenantId, Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (TenantMoveException)
        {
            throw;
        }
        catch (Exception ex) when (ex is RtVersionConflictException or EntityNotFoundException ||
                                   ex is MongoDB.Driver.MongoException mongoException && IsWriteConflict(mongoException))
        {
            throw new TenantMoveException(TenantMoveErrorCodes.ConcurrentChange, step,
                $"Tenant '{tenantId}' was not moved: a registry row it depends on was changed, replaced or removed " +
                $"concurrently (step '{step}'). Nothing was changed; check the tenants and try again.", ex);
        }
        catch (Exception ex)
        {
            throw new TenantMoveException(TenantMoveErrorCodes.Failed, step,
                $"Tenant '{tenantId}' was not moved: step '{step}' failed ({ex.Message}). Nothing was changed.", ex);
        }
    }

    /// <summary>
    ///     Decides a move whose commit threw: the platform row naming the new parent and the new parent holding the child
    ///     row (or the new parent being the system tenant) means it committed; the old parent still named means nothing
    ///     changed. Anything else, or a registry that cannot be read, is reported as unknown with what was seen.
    /// </summary>
    private async Task<TenantMovePlan> DecideMoveAfterUnclearCommitAsync(TenantMovePlan plan, string oldParentId,
        Exception commitError)
    {
        string? seenParent;
        bool newParentHasRow;
        try
        {
            using var readSession = await GetAdminSessionAsync();
            var row = await GetRtSystemTenantAsync(readSession, plan.TenantId);
            seenParent = row == null ? null : ParentOf(row, _systemConfiguration.Value.SystemTenantId.NormalizeString());
            newParentHasRow = true;
            if (seenParent == plan.NewParentTenantId &&
                plan.RegistryChanges.Any(c => c.Change == "insert"))
            {
                var newParentRow = await GetRtSystemTenantAsync(readSession, plan.NewParentTenantId);
                newParentHasRow = newParentRow != null && (await GetRegistryRowsAsync(readSession,
                    GetTenantRepositoryAsAdmin(newParentRow.TenantId.NormalizeString(),
                        NormalizeDatabaseName(newParentRow.DatabaseName)), plan.TenantId)).Count > 0;
            }
        }
        catch (Exception readError)
        {
            _logger.LogError(readError,
                "The commit of the move of tenant '{TenantId}' to '{NewParentTenantId}' did not report its outcome, and " +
                "the registry could not be read back", plan.TenantId, plan.NewParentTenantId);
            throw new TenantMoveException(TenantMoveErrorCodes.OutcomeUnknown, TenantMoveSteps.Commit,
                $"The move of tenant '{plan.TenantId}' to '{plan.NewParentTenantId}' may or may not have been committed " +
                $"({commitError.Message}), and the registry could not be read back. Check it with GetTenants in " +
                $"'{plan.NewParentTenantId}' and '{oldParentId}' before you try again.", commitError);
        }

        if (seenParent == plan.NewParentTenantId && newParentHasRow)
        {
            _logger.LogWarning(commitError,
                "The commit of the move of tenant '{TenantId}' threw, but the registry shows it under " +
                "'{NewParentTenantId}': the move is committed", plan.TenantId, plan.NewParentTenantId);
            return plan with { Moved = true };
        }

        // An UnknownTransactionCommitResult may still be applied by the server after this read: then the old parent seen
        // here proves nothing, and the answer stays "unknown" (falls through below).
        var commitMayStillApply = commitError is MongoDB.Driver.MongoException mongoCommitError &&
                                  mongoCommitError.HasErrorLabel("UnknownTransactionCommitResult");
        if (seenParent == oldParentId && !commitMayStillApply)
        {
            throw new TenantMoveException(TenantMoveErrorCodes.Failed, TenantMoveSteps.Commit,
                $"Tenant '{plan.TenantId}' was not moved: the commit failed ({commitError.Message}) and the registry " +
                $"still shows it under '{oldParentId}'. Nothing was changed.", commitError);
        }

        throw new TenantMoveException(TenantMoveErrorCodes.OutcomeUnknown, TenantMoveSteps.Commit,
            $"The commit of the move of tenant '{plan.TenantId}' failed ({commitError.Message}), and the registry now " +
            $"names '{seenParent ?? "no row"}' as its parent. Check it with GetTenants before you try again.",
            commitError);
    }

    private static TenantMoveException MoveRefused(string code, string message) =>
        new(code, TenantMoveSteps.Check, message + " Nothing was changed.");

    private TenantMoveException MoveNotAdministered(string tenantId, string newParentId) =>
        new(TenantMoveErrorCodes.TenantManagementRequired, TenantMoveSteps.Check,
            $"Moving tenant '{tenantId}' under '{newParentId}' needs TenantManagement on its current parent and on the " +
            $"new parent: run it in a tenant that administers both (each is that tenant or one of its registered " +
            $"children). Tenant '{TenantId}' does not administer one of them, or one of them does not exist. Nothing " +
            "was changed.");

    #endregion Tenant move (AB#9631)

    /// <summary>
    ///     Filter that identifies exactly one registry record.
    /// </summary>
    /// <remarks>
    ///     Qualified with the database name on purpose. A delete filtered on the tenant id alone
    ///     removes an arbitrary match, so in an environment still holding the duplicates AB#4763
    ///     produced, one parent's detach or delete could unregister a different parent's live tenant.
    ///     The database name is chosen over ParentTenantId because it is populated on every record,
    ///     including ones written before ParentTenantId existed.
    ///     <para>
    ///     The database name is matched VERBATIM, not normalized: the comparison is case-sensitive
    ///     and the caller's value comes from the very record the filter has to re-identify. The
    ///     pre-AB#4763 attach wrote the operator's raw casing into the subtree-local registry, so
    ///     normalizing here made the local delete silently miss every such legacy record — the
    ///     tenant then survived its own deletion. Callers pass the value as stored in the registry
    ///     they are deleting from (raw from the local record; normalized for the system registry,
    ///     which has always been written normalized).
    ///     </para>
    /// </remarks>
    private static FieldFilterCriteria TenantRegistryFilter(string tenantId, string databaseNameAsStored)
    {
        return FieldFilterCriteria.Create()
            .FieldEquals(nameof(RtTenant.TenantId), tenantId.NormalizeString())
            .FieldEquals(nameof(RtTenant.DatabaseName), databaseNameAsStored);
    }

    /// <summary>
    ///     Delays between the attempts of a tenant-created or tenant-deleted notification published after a commit: the
    ///     first attempt runs at once, each further one after the next delay (three attempts in all). The retries run
    ///     inside the caller's commit call, so they are kept short.
    /// </summary>
    internal static readonly IReadOnlyList<TimeSpan> PosTenantCreateRetryDelays =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    /// <summary>Time one publish attempt of an after-commit notification (created or deleted) may take.</summary>
    internal static readonly TimeSpan PosTenantCreateAttemptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Publishes the tenant-created notification of a create or attach so that no service sees it before the
    ///     tenant is registered (rules in <see cref="NotifyPosTenantAfterCommitAsync" />).
    /// </summary>
    private Task NotifyPosTenantCreateAfterCommitAsync(IOctoAdminSession adminSession, string tenantId,
        Guid correlationId) =>
        NotifyPosTenantAfterCommitAsync(adminSession, TenantPostNotificationKind.Created, tenantId, correlationId);

    /// <summary>
    ///     Publishes the tenant-deleted notification of a drop or detach so that no service tears the tenant down before
    ///     its removal is committed, and none at all when the removal is rolled back (rules in
    ///     <see cref="NotifyPosTenantAfterCommitAsync" />).
    /// </summary>
    private Task NotifyPosTenantDeleteAfterCommitAsync(IOctoAdminSession adminSession, string tenantId,
        Guid correlationId) =>
        NotifyPosTenantAfterCommitAsync(adminSession, TenantPostNotificationKind.Deleted, tenantId, correlationId);

    /// <summary>
    ///     Publishes the post notification of a registry change (create, attach, drop, detach) once the change is
    ///     committed:
    ///     <list type="bullet">
    ///         <item>
    ///             inside a <see cref="TenantNotificationScope" /> of this session it is collected, and the engine
    ///             operation that owns the transaction publishes it after its commit (a failure reaches that operation);
    ///         </item>
    ///         <item>
    ///             inside a transaction the caller owns it is published after the commit (never on a rollback), with
    ///             a few attempts; a final failure is a warning naming the tenant and the recovery;
    ///         </item>
    ///         <item>without a transaction it is published at once, and a failure reaches the caller.</item>
    ///     </list>
    ///     A tenant-created notification is also skipped when the same transaction removed the tenant again after it.
    ///     A tenant-deleted notification is always published after the commit: the removal happened, even when the
    ///     same transaction created the tenant again (the services then see delete, then create, in that order).
    /// </summary>
    private async Task NotifyPosTenantAfterCommitAsync(IOctoAdminSession adminSession,
        TenantPostNotificationKind kind, string tenantId, Guid correlationId)
    {
        if (TenantNotificationScope.Current is { } scope &&
            scope.TryAdd(adminSession, kind, tenantId, correlationId, _tenantNotifications))
        {
            return;
        }

        if (adminSession is IOctoSessionInternal { IsTransactionActive: true } transaction)
        {
            if (kind == TenantPostNotificationKind.Deleted)
            {
                transaction.RegisterTransactionCallbacks(() => PublishPosTenantDeleteWithRetryAsync(tenantId,
                    correlationId));
                return;
            }

            var version = TenantTransactionNotificationState.RecordCreate(adminSession, tenantId);
            transaction.RegisterTransactionCallbacks(() =>
            {
                // A detach or drop (or another create or attach) of the tenant later in the same transaction decides
                // without a read; the registry read below stays as the second check.
                if (!TenantTransactionNotificationState.IsCurrentCreate(adminSession, tenantId, version))
                {
                    _logger.LogDebug(
                        "Tenant-created notification of tenant '{TenantId}' skipped: changed again in the same transaction",
                        tenantId);
                    return Task.CompletedTask;
                }

                return PublishPosTenantCreateWithRetryAsync(tenantId, correlationId);
            });
            return;
        }

        if (kind == TenantPostNotificationKind.Deleted)
        {
            await _tenantNotifications.NotifyPosTenantDeleteAsync(tenantId, correlationId);
        }
        else
        {
            await _tenantNotifications.NotifyPosTenantCreateAsync(tenantId, correlationId);
        }
    }

    private async Task PublishPosTenantCreateWithRetryAsync(string tenantId, Guid correlationId)
    {
        // The same transaction may have detached or dropped the tenant after creating or attaching it; then the event
        // would announce a tenant that is not registered (after its delete event). Read failures publish anyway.
        if (!await IsStillRegisteredChildAsync(tenantId))
        {
            _logger.LogDebug(
                "Tenant-created notification of tenant '{TenantId}' skipped: the tenant was removed in the same transaction",
                tenantId);
            return;
        }

        if (await PublishWithRetryAsync(() => _tenantNotifications.NotifyPosTenantCreateAsync(tenantId, correlationId),
                "Tenant-created", tenantId) is { } failure)
        {
            // The tenant is committed; only the event is missing. Nothing retries it later: the services set the
            // tenant up after a ClearCache of the tenant or their next restart.
            _logger.LogWarning(failure.Error,
                "Tenant '{TenantId}' is registered, but its tenant-created notification failed after {Attempts} " +
                "attempts (correlation {CorrelationId}); the services have not set it up. Run ClearCache for the " +
                "tenant (or restart the services) to set it up",
                tenantId, failure.Attempts, correlationId);
        }
    }

    private async Task PublishPosTenantDeleteWithRetryAsync(string tenantId, Guid correlationId)
    {
        if (await PublishWithRetryAsync(() => _tenantNotifications.NotifyPosTenantDeleteAsync(tenantId, correlationId),
                "Tenant-deleted", tenantId) is { } failure)
        {
            // The removal is committed; only the event is missing. Nothing retries it later: the services keep the
            // tenant's cached state until a ClearCache of the tenant or their next restart.
            _logger.LogWarning(failure.Error,
                "Tenant '{TenantId}' is removed (deleted or detached), but its tenant-deleted notification failed " +
                "after {Attempts} attempts (correlation {CorrelationId}); the services may still hold the tenant's " +
                "cached state. Run ClearCache for the tenant (or restart the services) to drop it",
                tenantId, failure.Attempts, correlationId);
        }
    }

    /// <summary>
    ///     Runs one publish with the after-commit attempts (<see cref="PosTenantCreateRetryDelays" />, each bounded by
    ///     <see cref="PosTenantCreateAttemptTimeout" />).
    /// </summary>
    /// <returns><c>null</c> when an attempt succeeded, else the last error and the number of attempts.</returns>
    private async Task<(Exception Error, int Attempts)?> PublishWithRetryAsync(Func<Task> publish, string what,
        string tenantId)
    {
        var delays = PosTenantCreateRetryDelays;
        for (var attempt = 1;; attempt++)
        {
            try
            {
                // Bounded: the attempts run inside the caller's commit call. A publish that is still pending when the
                // time is up is abandoned; if it completes later the services act on the event twice (idempotent).
                await publish().WaitAsync(PosTenantCreateAttemptTimeout);
                return null;
            }
            catch (Exception ex) when (attempt <= delays.Count)
            {
                _logger.LogDebug(ex,
                    "{What} notification of tenant '{TenantId}' failed (attempt {Attempt}); retrying",
                    what, tenantId, attempt);
                await Task.Delay(delays[attempt - 1]);
            }
            catch (Exception ex)
            {
                return (ex, attempt);
            }
        }
    }

    // ReSharper disable once UnusedMember.Global
    public async Task ClearChildTenantAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var octoTenant = await GetRtTenantAsync(adminSession, tenantId);
        if (octoTenant == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        // Before the update notification: the drop below re-checks, but no event may go out for a row the platform
        // registry does not confirm.
        await EnsureLiveChildRowAsync(adminSession, octoTenant, "clear");

        Guid correlationId = Guid.NewGuid();

        try
        {
            await _tenantNotifications.NotifyPreTenantUpdateAsync(tenantId, correlationId);

            // Clear empties the tenant: its archive entities go with the database, so their stream
            // data tables go too - keeping them would only orphan them (AB#4255).
            await DropChildTenantAsync(adminSession, tenantId, dropStreamData: true);
            using (TenantDatabasePrefixExemption.Begin(octoTenant.DatabaseName))
            {
                await CreateChildTenantAsync(adminSession, octoTenant.DatabaseName, tenantId);
            }
        }
        finally
        {
            // Inside a transaction when it ends (commit or rollback; not after a commit whose outcome is unknown), and
            // after the tenant-created notification of the re-create, which is registered first.
            if (adminSession is IOctoSessionInternal { IsTransactionActive: true } transaction)
            {
                Task PublishUpdate() => PublishTransactionCallbackAsync(
                    () => _tenantNotifications.NotifyPosTenantUpdateAsync(tenantId, correlationId), tenantId);
                transaction.RegisterTransactionCallbacks(PublishUpdate, PublishUpdate);
            }
            else
            {
                await _tenantNotifications.NotifyPosTenantUpdateAsync(tenantId, correlationId);
            }
        }
    }

    private static void RecordRemovalInTransaction(IOctoAdminSession adminSession, string tenantId)
    {
        if (adminSession is IOctoSessionInternal { IsTransactionActive: true })
        {
            TenantTransactionNotificationState.RecordRemoval(adminSession, tenantId);
        }
    }

    private async Task<bool> IsStillRegisteredChildAsync(string tenantId)
    {
        try
        {
            using var session = await GetAdminSessionAsync();
            session.StartTransaction();
            var exists = await IsChildTenantExistingAsync(session, tenantId);
            await session.CommitTransactionAsync();
            return exists;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Registration check of tenant '{TenantId}' failed; publishing anyway", tenantId);
            return true;
        }
    }

    private async Task PublishTransactionCallbackAsync(Func<Task> publish, string tenantId)
    {
        try
        {
            // Bounded like the tenant-created notification: it runs inside the caller's commit or the session's dispose.
            await publish().WaitAsync(PosTenantCreateAttemptTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tenant-updated notification of tenant '{TenantId}' failed after the transaction",
                tenantId);
        }
    }

    /// <summary>
    ///     Drops the stream data (CrateDB) tables of the archives collected into the deletion handle,
    ///     after the tenant database is gone (AB#4255). Exactly those archives' tables - the CrateDB
    ///     schema is shared by tenants whose ids differ only in <c>-</c>/<c>_</c>, so a schema-wide
    ///     drop would take another tenant's data. The Activated-archive guard in
    ///     <see cref="DisableStreamDataAsync" /> only ensures nothing is live at this point; the
    ///     tables of Disabled/Failed archives are still there. Best-effort like the user drop: the
    ///     tenant is already deleted, so a failure is logged with the tables that have to be dropped
    ///     by hand (every statement is idempotent). Skipped when no stream data backend is registered
    ///     or stream data is disabled at instance level (no CrateDB configured).
    /// </summary>
    private async Task DropStreamDataArchiveTablesAsync(string tenantId, string databaseName,
        IReadOnlyList<OctoObjectId> archives, bool streamDataModelPresent)
    {
        // Nothing to drop for a tenant that never had the stream data model: it does not touch CrateDB. A tenant that has the model
        // but no (more) archive can still own tenant-level state - the restore reconcile marker of an archive that was deleted later.
        if (archives.Count == 0 && !streamDataModelPresent)
        {
            return;
        }

        var factory = _serviceProvider.GetService<IStreamDataRepositoryFactory>();
        var instanceConfig = _serviceProvider.GetService<IOptions<StreamDataInstanceConfiguration>>();
        if (factory is null || instanceConfig?.Value.Enabled != true)
        {
            _logger.LogWarning(
                "Dropped database {DatabaseName} of tenant {TenantId}; the stream data tables of its {Count} " +
                "archive(s) were left alone because no stream data backend is enabled on this instance: {Tables}",
                databaseName, tenantId, archives.Count, DescribeArchiveTables(archives));
            return;
        }

        try
        {
            if (archives.Count > 0)
            {
                await factory.DeleteArchiveTablesAsync(tenantId, archives);
                _logger.LogInformation("Dropped the stream data tables of {Count} archive(s) of tenant {TenantId}",
                    archives.Count, tenantId);
            }

            // The tenant-level state (restore reconcile marker, rollup repair queue; AB#6968): a tenant re-created under this id must
            // not inherit a set marker.
            await factory.DeleteTenantStateAsync(tenantId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Dropped database {DatabaseName} of tenant {TenantId} but failed to drop the stream data (CrateDB) " +
                "tables of its archives; drop them manually in the tenant's schema (the __genmap, __rc and __sweep " +
                "side-tables exist only for rollup archives; also delete the rows of this tenant from __restore_reconcile " +
                "and __rollup_repair): {Tables}", databaseName, tenantId, DescribeArchiveTables(archives));
        }
    }

    /// <summary>Every table name of every archive, so the manual remediation in the log is complete.</summary>
    private static string DescribeArchiveTables(IReadOnlyList<OctoObjectId> archives)
    {
        return string.Join(", ", archives.Select(rtId => $"archive_{rtId}, archive_{rtId}__genmap, archive_{rtId}__rc, archive_{rtId}__sweep"));
    }

    /// <summary>
    ///     The ids of every archive of the child tenant - all statuses, a Created archive's
    ///     <c>DROP TABLE IF EXISTS</c> is harmless and a Failed one may own a partial table - or an
    ///     empty list when the tenant does not exist or never imported the System.StreamData model
    ///     (without the model no archive entity can exist, and enumerating the store would throw
    ///     CkCacheException). Read failures propagate: called before anything is deleted, so an
    ///     unreadable tenant fails the delete instead of leaking its tables.
    /// </summary>
    private async Task<(IReadOnlyList<OctoObjectId> Archives, bool ModelPresent)> CollectStreamDataArchivesAsync(
        IOctoAdminSession adminSession, string tenantId)
    {
        var child = await TryGetChildTenantContextAsync(adminSession, tenantId);
        if (child is null || !_cacheService.TryGetRtCkType(child.TenantId, ArchiveRtCkTypeId, out _))
        {
            return ([], false);
        }

        var archives = new List<OctoObjectId>();
        await foreach (var archive in child.GetArchiveRuntimeStore().EnumerateAsync())
        {
            archives.Add(archive.RtId);
        }

        return (archives, true);
    }

    // ReSharper disable once MemberCanBePrivate.Global
    public async Task DropChildTenantAsync(IOctoAdminSession adminSession, string tenantId, bool dropStreamData = false,
        bool overrideForeignOwnership = false)
    {
        // Single-call convenience: delete the metadata and drop the database in one go, within the
        // caller's transaction. Suitable for callers that have no concurrent tenant-resolve to race
        // against (create-rollback, tenant backup temp cleanup, tests). Race-sensitive callers that
        // delete a live tenant (e.g. the tenant delete REST endpoint) must instead call
        // DeleteChildTenantMetadataAsync, commit, then DropTenantDatabaseAsync so the physical drop
        // happens after the record deletion is durably gone. See DeleteChildTenantMetadataAsync.
        var handle = await DeleteChildTenantMetadataAsync(adminSession, tenantId, dropStreamData,
            overrideForeignOwnership);
        try
        {
            // The registry rows are deleted in the caller's transaction, so the post-delete notification waits for its
            // commit (never on a rollback); the database itself is dropped at once (DDL, no transaction).
            await DropTenantDatabaseCoreAsync(handle, tenantId,
                () => NotifyPosTenantDeleteAfterCommitAsync(adminSession, tenantId, handle.CorrelationId));
        }
        catch (TenantException e) when (e.IsDatabaseDropPending)
        {
            // Here the metadata deletion is not committed yet: the refusal aborts the caller's transaction and the
            // tenant stays registered, so it is the plain conflict, not a pending drop (AB#8807).
            throw TenantException.DatabaseNameNotAvailable(NormalizeDatabaseName(handle.DatabaseName));
        }
    }

    /// <inheritdoc />
    public async Task<TenantDeletionHandle> DeleteChildTenantMetadataAsync(IOctoAdminSession adminSession,
        string tenantId, bool dropStreamData = false, bool overrideForeignOwnership = false)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        RecordRemovalInTransaction(adminSession, tenantId);

        var tenantRepository = GetTenantRepositoryAsAdmin();

        var octoTenant = await GetRtTenantAsync(adminSession, tenantId);
        if (octoTenant == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        // AB#6759: never delete through a stale row. It names a tenant that no longer exists — or one whose id
        // (and possibly database name) a tenant under another parent now uses. Going on would fire delete events
        // for that other tenant, remove its registry row and drop its database. Refuse before any side effect;
        // RemoveStaleChildTenantEntryAsync removes just the stale row.
        await EnsureLiveChildRowAsync(adminSession, octoTenant, "delete");

        Guid correlationId = Guid.NewGuid();

        // AB#8807: the delete drops the database, and on a shared MongoDB server that database can belong to
        // another OctoMesh instance (a double registration from before AB#4945). Refuse before any event or write.
        var overriddenForeignMarker = await EnsureDatabaseNotOwnedByAnotherInstanceAsync(tenantId,
            octoTenant.DatabaseName, overrideForeignOwnership, correlationId);

        // Collected BEFORE the record deletion: this is the last moment the child resolves, and the
        // archive entities are gone with its database. Only when the caller drops the tenant for good;
        // a database swap (restore over an existing tenant) keeps the archives and their tables.
        var (streamDataArchives, streamDataModelPresent) = dropStreamData
            ? await CollectStreamDataArchivesAsync(adminSession, tenantId)
            : ([], false);

        await _tenantNotifications.NotifyPreTenantDeleteAsync(tenantId, correlationId);

        // Deletes the tenant entry from the current tenant. Qualified with the database name so a
        // leftover duplicate tenant id cannot make this remove a different parent's record (AB#4763).
        // The stored value is passed verbatim — a legacy attach record may hold the operator's raw
        // casing, and a normalized filter would silently miss it (see TenantRegistryFilter).
        await tenantRepository.DeleteOneRtEntityAsync<RtTenant>(adminSession,
            TenantRegistryFilter(tenantId, octoTenant.DatabaseName), DeleteOptions.Erase);

        // If the current tenant is not the system tenant, we need to delete the tenant entry in system
        // tenant too. That registry has always been written normalized, so it filters normalized.
        if (TenantId != _systemConfiguration.Value.SystemTenantId.NormalizeString())
        {
            await DeleteSystemRegistryRowIfPresentAsync(adminSession, tenantId, octoTenant.DatabaseName);
        }
        else
        {
            // AB#6759: deleted from the system tenant, the row above was the platform registry row. The logical
            // parent keeps its own row in its database; without this it went on listing the deleted tenant, and a
            // later tenant of the same name anywhere would have counted as that parent's descendant.
            await RemoveRowFromRegisteredParentAsync(adminSession, octoTenant);
        }

        return new TenantDeletionHandle(octoTenant.DatabaseName, correlationId, streamDataArchives, streamDataModelPresent)
        {
            OverriddenForeignMarker = overriddenForeignMarker
        };
    }

    /// <inheritdoc />
    public Task DropTenantDatabaseAsync(TenantDeletionHandle handle, string tenantId)
    {
        // The caller committed the metadata deletion before (two-phase delete): the notification goes out at once.
        return DropTenantDatabaseCoreAsync(handle, tenantId,
            () => _tenantNotifications.NotifyPosTenantDeleteAsync(tenantId, handle.CorrelationId));
    }

    private async Task DropTenantDatabaseCoreAsync(TenantDeletionHandle handle, string tenantId,
        Func<Task> notifyPosTenantDelete)
    {
        ArgumentValidation.Validate(nameof(handle), handle);
        ArgumentValidation.ValidateString(nameof(handle.DatabaseName), handle.DatabaseName);

        // dropDatabase is case-sensitive while the existence check compares case-insensitively, so a
        // record holding a mixed-case name used to drop nothing at all - and the orphaned database
        // then permanently blocked its own name behind a deliberately reason-free conflict (AB#4762).
        var normalizedDatabaseName = NormalizeDatabaseName(handle.DatabaseName);

        try
        {
            // AB#8807: the drop is the destructive step, and it can run long after the metadata guard - the delete
            // settle sweep re-drops a resurrected database 90 seconds or more later from a handle it builds out of
            // the lifecycle record. Another OctoMesh instance on the server may have claimed the name in between, so
            // the cross-instance ownership is re-checked right here, for every caller. Inside the try: the metadata
            // is gone either way, so the cache invalidation and the post-delete notification still run.
            // The check also RESERVES the database for this instance until the drop: an unmarked database gets this
            // instance's marker first (insert-if-absent), so another instance can no longer attach or restore it
            // between the check and the drop. The marker goes with the database; a refused drop releases it again.
            await ReserveDropTargetAsync(tenantId, normalizedDatabaseName, handle);

            // Drop BOTH spellings: databases from the create path are physically normalized, but a
            // legacy attach adopted the physical database under whatever casing the record holds.
            // MongoDB forbids two databases differing only in case, so at most one of the two
            // exists — and the registry-qualified metadata delete guarantees it is this tenant's.
            // dropDatabase on an absent name is a silent no-op.
            await _adminRepositoryClient.DropRepositoryAsync(normalizedDatabaseName);
            if (!string.Equals(handle.DatabaseName, normalizedDatabaseName, StringComparison.Ordinal))
            {
                await _adminRepositoryClient.DropRepositoryAsync(handle.DatabaseName);
            }

            // Drop the tenant's database user too. dropDatabase does NOT remove it — the account lives
            // in the authentication database, so every delete used to leave a live credential behind
            // whose database was gone, and a database later re-created under the same name would
            // silently inherit it. Best-effort: a failure here must not fail the delete, which has
            // already removed the tenant.
            try
            {
                await _adminRepositoryClient.DropUser(_systemConfiguration.Value.AuthenticationDatabaseName,
                    string.Format(_systemConfiguration.Value.DatabaseUser, normalizedDatabaseName));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Dropped database {DatabaseName} of tenant {TenantId} but failed to drop its database user; " +
                    "the credential has to be removed manually", normalizedDatabaseName, tenantId);
            }

            await DropStreamDataArchiveTablesAsync(tenantId, normalizedDatabaseName, handle.StreamDataArchives, handle.StreamDataModelPresent);
        }
        finally
        {
            // Dropping the database invalidates every connection already open in this process's cached
            // clients for it. Throw them away so a tenant re-created under the same name does not
            // inherit a pool that can only answer "requires authentication" (AB#4690). Other processes
            // do the same from the tenant lifecycle events.
            await InvalidateTenantRepositoryClientsAsync(tenantId, normalizedDatabaseName).ConfigureAwait(false);

            // AB#5157: the tenant's stream data went with its archives — drop its memoised coverage
            // (whole tenant) so a tenant re-created under the same id does not inherit stale answers.
            InvalidateArchiveCoverage(tenantId);

            await notifyPosTenantDelete();
        }
    }

    /// <inheritdoc />
    public async Task<bool> RemoveStaleChildTenantEntryAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var localRow = await GetRtTenantAsync(adminSession, tenantId);
        if (localRow == null || await MayBeLiveChildRowAsync(adminSession, localRow))
        {
            return false;
        }

        // Only the row in THIS tenant's registry goes: no events, no system registry change, no database drop —
        // whatever the id or database name points to today belongs to somebody else or to nobody.
        var tenantRepository = GetTenantRepositoryAsAdmin();
        await tenantRepository.DeleteOneRtEntityAsync<RtTenant>(adminSession,
            TenantRegistryFilter(localRow.TenantId, localRow.DatabaseName), DeleteOptions.Erase);

        _logger.LogWarning(
            "Removed stale child entry '{TenantId}' (database '{DatabaseName}') from the registry of tenant " +
            "'{ParentTenantId}': the tenant is not registered as its child any more (AB#6759)",
            localRow.TenantId, localRow.DatabaseName, TenantId);
        return true;
    }

    /// <summary>
    ///     Whether a row of THIS tenant's registry names a child the platform registry confirms: the system tenant's
    ///     registry holds the same tenant id with the same database and names this tenant as the parent. The local
    ///     row is only an index and is never trusted on its own: a tenant administrator could write it (before the
    ///     System model closed the type), and it would point this context at any database of the server. A platform
    ///     row without a parent id (written before the field existed) and a database registered to nobody are
    ///     not confirmed; the registry reconcile restores lost rows and backfills the parent id of a legacy row only
    ///     to the system tenant, and only when no other registry claims the row. In the system tenant
    ///     the row IS the platform registry row.
    /// </summary>
    private async Task<bool> IsRegisteredChildRowAsync(IOctoAdminSession adminSession, RtTenant localRow)
    {
        if (IsSystemTenant)
        {
            return true;
        }

        // Every platform row of the id counts (as in FilterRegisteredChildRowsAsync): with duplicate rows, an
        // arbitrary first one must not decide differently for the listing and for resolve or delete.
        var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();
        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, localRow.TenantId.NormalizeString());
        var systemRows = await ReadRegistryAsync(() =>
            systemTenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
        return systemRows.Items.Any(systemRow =>
            IsRegisteredChildOfThisTenant(systemRow, localRow.TenantId, localRow.DatabaseName));
    }

    /// <summary>
    ///     True when <paramref name="systemRow" /> (a row of the platform registry) names exactly this tenant id and
    ///     database and this tenant as the parent.
    /// </summary>
    private bool IsRegisteredChildOfThisTenant(RtTenant? systemRow, string tenantId, string databaseName) =>
        systemRow != null
        && string.Equals(systemRow.TenantId.NormalizeString(), tenantId.NormalizeString(), StringComparison.Ordinal)
        && string.Equals(NormalizeDatabaseName(systemRow.DatabaseName), NormalizeDatabaseName(databaseName),
            StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(systemRow.ParentTenantId)
        && string.Equals(systemRow.ParentTenantId.NormalizeString(), TenantId.NormalizeString(), StringComparison.Ordinal);

    /// <summary>True for the context of the system tenant, whose registry is the platform registry.</summary>
    private bool IsSystemTenant =>
        TenantId.NormalizeString() == _systemConfiguration.Value.SystemTenantId.NormalizeString();

    /// <summary>
    ///     The lenient counterpart of <see cref="IsRegisteredChildRowAsync" />, used ONLY to decide whether a local
    ///     row may be removed as stale (which removes nothing but that row): a confirmed child, a platform row without
    ///     a parent id, or a tenant that lost its platform row (its database exists and no tenant is registered on
    ///     it) keep their row, because the registry reconcile needs it to restore the platform row. Never use it to
    ///     resolve, detach, clear or drop a tenant.
    /// </summary>
    private async Task<bool> MayBeLiveChildRowAsync(IOctoAdminSession adminSession, RtTenant localRow)
    {
        if (IsSystemTenant)
        {
            return true;
        }

        var systemRow = await GetRtSystemTenantAsync(adminSession, localRow.TenantId);
        if (systemRow == null)
        {
            var databaseName = NormalizeDatabaseName(localRow.DatabaseName);
            return await GetRtSystemTenantByDatabaseNameAsync(adminSession, databaseName) == null
                   && await IsDatabaseExistingAsync(databaseName);
        }

        return string.Equals(NormalizeDatabaseName(systemRow.DatabaseName),
                   NormalizeDatabaseName(localRow.DatabaseName), StringComparison.Ordinal)
               && (string.IsNullOrWhiteSpace(systemRow.ParentTenantId) ||
                   string.Equals(systemRow.ParentTenantId, TenantId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Removes the platform registry row of a child (id and database). A live child that lost that row (AB#6941)
    ///     has none, and deleting it must still work: a missing row is not an error here (it used to throw "not
    ///     exactly one entity", which surfaced as HTTP 500).
    /// </summary>
    private async Task DeleteSystemRegistryRowIfPresentAsync(IOctoAdminSession adminSession, string tenantId,
        string databaseName)
    {
        // The system registry has always been written normalized, so its filter takes the normalized name.
        var normalizedDatabaseName = NormalizeDatabaseName(databaseName);
        var systemRow = await GetRtSystemTenantAsync(adminSession, tenantId);
        if (systemRow == null || NormalizeDatabaseName(systemRow.DatabaseName) != normalizedDatabaseName)
        {
            return;
        }

        await GetSystemTenantRepositoryAsAdmin().DeleteOneRtEntityAsync<RtTenant>(adminSession,
            TenantRegistryFilter(tenantId, normalizedDatabaseName), DeleteOptions.Erase);
    }

    /// <summary>
    ///     Throws "tenant does not exist" for a row the platform registry does not confirm, before anything with a
    ///     side effect.
    /// </summary>
    private async Task EnsureLiveChildRowAsync(IOctoAdminSession adminSession, RtTenant localRow, string operation)
    {
        if (await IsRegisteredChildRowAsync(adminSession, localRow))
        {
            return;
        }

        _logger.LogWarning(
            "Refused to {Operation} tenant '{TenantId}' from '{ParentTenantId}': the platform registry does not " +
            "register database '{DatabaseName}' under this id as its child (a stale or forged row, a lost registry " +
            "row or a legacy row without a parent id; the registry reconcile restores a lost row and gives an " +
            "unclaimed legacy row the system tenant as parent, a claimed one stays a conflict)",
            operation, localRow.TenantId, TenantId, localRow.DatabaseName);
        throw TenantException.TenantDoesNotExist(localRow.TenantId);
    }

    /// <summary>
    ///     Removes the row the logical parent keeps in its own registry for <paramref name="registryRow" /> (a row of
    ///     the platform registry). Only rows with the same database go, so a different tenant of the same id is
    ///     never touched. Nothing to do for children of the system tenant and for legacy rows without a parent id.
    /// </summary>
    private async Task RemoveRowFromRegisteredParentAsync(IOctoAdminSession adminSession, RtTenant registryRow)
    {
        var parentId = registryRow.ParentTenantId;
        var systemTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();
        if (string.IsNullOrWhiteSpace(parentId) || parentId.NormalizeString() == systemTenantId)
        {
            return;
        }

        var parentRow = await GetRtSystemTenantAsync(adminSession, parentId);
        if (parentRow == null)
        {
            _logger.LogWarning(
                "Tenant '{TenantId}' names parent '{ParentTenantId}', which is not registered; no parent row to remove " +
                "(AB#6759)", registryRow.TenantId, parentId);
            return;
        }

        var childDatabase = NormalizeDatabaseName(registryRow.DatabaseName);
        await DeleteRegistryRowsAsync(adminSession, parentRow.TenantId, parentRow.DatabaseName, registryRow.TenantId,
            row => NormalizeDatabaseName(row.DatabaseName) == childDatabase);
    }

    /// <summary>
    ///     Removes the stale rows naming <paramref name="normalizedTenantId" /> from the registries of all registered
    ///     tenants (AB#6759), each logged as a warning with the stale parent and the new one. Precondition: the id is
    ///     NOT in the platform registry (the namespace gate ran). A row is stale when its database is gone or is
    ///     registered to another tenant. A row whose database exists and is registered to nobody is a live tenant that
    ///     only lost its platform registry row (AB#6941): its id is taken, so the create is refused with the generic
    ///     conflict instead of orphaning that tenant. A registry that cannot be read is logged and skipped. Runs before
    ///     the create's own transaction, in one short transaction per registry.
    /// </summary>
    private async Task PurgeStaleChildRowsAsync(string normalizedTenantId, string requestedDatabaseName,
        Guid correlationId)
    {
        // Deliberately NOT in the caller's create transaction: reading every tenant's registry inside it would keep
        // one transaction open across all tenant databases, and any concurrent DDL there (another tenant being
        // created or dropped) aborts it. Each registry is checked in its own short transaction instead. Removing a
        // stale row is correct whether or not the create that follows succeeds, so nothing needs rolling back.
        var systemTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();
        List<RtTenant> owners;
        using (var registrySession = await GetAdminSessionAsync())
        {
            registrySession.StartTransaction();
            var registered = await ReadRegistryAsync(() => GetSystemTenantRepositoryAsAdmin()
                .GetRtEntitiesByTypeAsync<RtTenant>(registrySession, RtEntityQueryOptions.Create()));
            await registrySession.CommitTransactionAsync();
            owners = registered.Items
                .Where(t => t.TenantId.NormalizeString() != systemTenantId)
                .GroupBy(t => t.TenantId.NormalizeString())
                .Select(g => g.First())
                .ToList();
        }

        foreach (var owner in owners)
        {
            // A platform row whose database name MongoDB refuses is never opened (AB#10583: opening one made mongod
            // abort the open transactions of other sessions). Skipped like a registry that cannot be read.
            // A row edited by hand may have no database name at all: it counts as empty (invalid) and is skipped.
            var ownerDatabaseName = owner.DatabaseName ?? string.Empty;
            if (!MongoDatabaseNameRules.TryValidate(NormalizeDatabaseName(ownerDatabaseName),
                    out var invalidNameReason))
            {
                _logger.LogWarning(
                    "Could not check the registry of tenant '{OwnerTenantId}' for stale entries of '{TenantId}': " +
                    "{InvalidDatabaseNameReason}: {Reason} (AB#6759, AB#10583)",
                    owner.TenantId, normalizedTenantId, SystemContext.InvalidDatabaseNameReason, invalidNameReason);
                continue;
            }

            using var session = await GetAdminSessionAsync();
            session.StartTransaction();

            ITenantRepository repository;
            IReadOnlyList<RtTenant> rows;
            try
            {
                repository = GetTenantRepositoryAsAdmin(owner.TenantId.NormalizeString(),
                    NormalizeDatabaseName(ownerDatabaseName));
                rows = await GetRegistryRowsAsync(session, repository, normalizedTenantId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not check the registry of tenant '{OwnerTenantId}' for stale entries of '{TenantId}' (AB#6759)",
                    owner.TenantId, normalizedTenantId);
                await AbortQuietlyAsync(session);
                continue;
            }

            foreach (var row in rows)
            {
                var rowDatabase = NormalizeDatabaseName(row.DatabaseName);
                if (await GetRtSystemTenantByDatabaseNameAsync(session, rowDatabase) == null
                    && await IsDatabaseExistingAsync(rowDatabase))
                {
                    await AbortQuietlyAsync(session);
                    throw RejectTenantId(normalizedTenantId, requestedDatabaseName, correlationId,
                        $"the tenant id exists below another parent ('{owner.TenantId}') with a live database " +
                        $"('{rowDatabase}') that lost its platform registry row (AB#6941); reconcile the registry " +
                        "first (ReconcileTenantRegistry) - the stale-entry purge (AB#6759) never removes a live tenant");
                }

                await repository.DeleteOneRtEntityAsync<RtTenant>(session,
                    TenantRegistryFilter(row.TenantId, row.DatabaseName), DeleteOptions.Erase);
                _logger.LogWarning(
                    "Purged stale child entry '{TenantId}' (database '{StaleDatabaseName}') from the registry of " +
                    "'{StaleParentTenantId}' before registering the tenant under '{ParentTenantId}' (AB#6759)",
                    normalizedTenantId, row.DatabaseName, owner.TenantId, TenantId);
            }

            await session.CommitTransactionAsync();
        }
    }

    private static async Task AbortQuietlyAsync(IOctoAdminSession session)
    {
        try
        {
            await session.AbortTransactionAsync();
        }
        catch
        {
            // The driver may have aborted it already.
        }
    }

    private static async Task<IReadOnlyList<RtTenant>> GetRegistryRowsAsync(IOctoAdminSession adminSession,
        ITenantRepository repository, string childTenantId)
    {
        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, childTenantId.NormalizeString());
        var rows = await ReadRegistryAsync(() =>
            repository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
        return rows.Items.ToList();
    }

    /// <summary>Deletes the matching rows naming <paramref name="childTenantId" /> from one tenant's registry.</summary>
    private async Task<int> DeleteRegistryRowsAsync(IOctoAdminSession adminSession, string ownerTenantId,
        string ownerDatabaseName, string childTenantId, Func<RtTenant, bool> predicate)
    {
        // Same admin client as this context, so the caller's session (and transaction) applies to it.
        var repository = GetTenantRepositoryAsAdmin(ownerTenantId.NormalizeString(),
            NormalizeDatabaseName(ownerDatabaseName));
        var rows = await GetRegistryRowsAsync(adminSession, repository, childTenantId);

        var removed = 0;
        foreach (var row in rows.Where(predicate))
        {
            // The stored value verbatim (see TenantRegistryFilter).
            await repository.DeleteOneRtEntityAsync<RtTenant>(adminSession,
                TenantRegistryFilter(row.TenantId, row.DatabaseName), DeleteOptions.Erase);
            removed++;
        }

        return removed;
    }

    // ReSharper disable once MemberCanBePrivate.Global
    public async Task<bool> IsChildTenantExistingAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        // A child only when the platform registry confirms the local row: callers decide on this answer whether
        // they may touch the tenant's lifecycle record, capabilities or database.
        var octoTenant = await GetRtTenantAsync(adminSession, tenantId);
        return octoTenant != null && await IsRegisteredChildRowAsync(adminSession, octoTenant);
    }

    /// <summary>
    ///     Whether the caller intends to create a new database or to adopt an existing one.
    /// </summary>
    private enum TenantNamespaceMode
    {
        CreateNewDatabase,
        AttachExistingDatabase
    }

    /// <summary>
    ///     Single authority for both platform-wide namespaces: the tenant id and the database name.
    ///     Throws a conflict <see cref="TenantException" /> when either is unavailable.
    /// </summary>
    /// <remarks>
    ///     Must be called before any side effect. Both conflicts surface as a deliberately uniform,
    ///     reason-free message, because a caller may have neither knowledge of nor access to the
    ///     colliding resource; the real reason is logged here and nowhere else (AB#4763).
    ///     Rejections are logged, not audited: an audit event per rejected attempt would be an
    ///     unbounded write amplifier into the system database, since nothing rate-limits the callers
    ///     and runtime events are retained indefinitely.
    /// </remarks>
    private async Task EnsureTenantNamespaceAvailableAsync(IOctoAdminSession adminSession,
        string normalizedTenantId, string normalizedDatabaseName, TenantNamespaceMode mode, Guid correlationId)
    {
        ArgumentValidation.ValidateString(nameof(normalizedTenantId), normalizedTenantId);
        ArgumentValidation.ValidateString(nameof(normalizedDatabaseName), normalizedDatabaseName);

        ValidateTenantIdFormat(normalizedTenantId);
        ValidateDatabaseNameFormat(normalizedDatabaseName);

        var systemTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();
        var systemDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);

        // The system tenant has no RtTenant self-record anywhere, so the registry lookup below cannot
        // reserve it - the reservation has to come from the configuration.
        if (normalizedTenantId == systemTenantId)
        {
            throw RejectTenantId(normalizedTenantId, normalizedDatabaseName, correlationId,
                "the tenant id is reserved for the system tenant");
        }

        if (normalizedDatabaseName == systemDatabaseName)
        {
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                "the database name is reserved for the system tenant");
        }

        // MongoDB's own databases are never tenant databases. The create path already refuses them
        // because they exist, but attach adopts any existing database — without this an operator
        // could bind 'admin' or 'config' as a tenant, and the next delete would drop it.
        if (ReservedDatabaseNames.Contains(normalizedDatabaseName))
        {
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                "the database name is reserved by MongoDB itself");
        }

        EnsureDatabaseNameCarriesTenantDatabasePrefix(normalizedTenantId, normalizedDatabaseName, correlationId);

        var existingById = await GetRtSystemTenantAsync(adminSession, normalizedTenantId);
        if (existingById != null)
        {
            throw RejectTenantId(normalizedTenantId, normalizedDatabaseName, correlationId,
                $"the tenant id is already registered in the system tenant registry (parent " +
                $"'{existingById.ParentTenantId}', database '{existingById.DatabaseName}')");
        }

        var existingByDatabase = await GetRtSystemTenantByDatabaseNameAsync(adminSession, normalizedDatabaseName);
        if (existingByDatabase != null)
        {
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                $"the database is already registered to tenant '{existingByDatabase.TenantId}' (parent " +
                $"'{existingByDatabase.ParentTenantId}')");
        }

        var databaseExists = await IsDatabaseExistingAsync(normalizedDatabaseName);
        if (mode == TenantNamespaceMode.CreateNewDatabase && databaseExists)
        {
            // Cluster-wide and case-insensitive, so this also covers databases of other subtrees and
            // non-tenant databases. All of them collapse into the same generic message.
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                "a database with this name already exists in the cluster (another tenant's database, " +
                "a non-tenant database, or an orphan of a previous deletion)");
        }

        if (mode == TenantNamespaceMode.AttachExistingDatabase && !databaseExists)
        {
            // Same generic conflict as every other rejection, NOT "the database does not exist".
            // Answering the absent case differently turned attach into a cluster-wide existence
            // oracle: 409 meant taken, 400 meant free, and 204 meant free-and-adoptable, so any
            // caller could confirm a guessed database name anywhere on the platform (AB#4763).
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                "no database with this name exists, so there is nothing to attach");
        }

        if (mode == TenantNamespaceMode.AttachExistingDatabase)
        {
            // AB#4945 / AB#8796 cross-instance guard: the registry lookups above only cover THIS instance's
            // system database. On a shared MongoDB server another OctoMesh instance (different
            // SystemDatabaseName, Epic AB#4944) may own this database: its ownership marker names that
            // instance, that instance's system database registers it (a database from before the marker), or
            // it is that instance's system database. The decision is the one the restore and the delete use
            // (TenantDatabaseForeignOwnership). STRICT by decision: no force override; the owning instance has
            // to detach first (the one sanctioned handover). The rejection stays uniform and reason-free per
            // the AB#4763 rule — the owner goes to the log, never to the caller.
            var owner = await TenantDatabaseForeignOwnership.FindAsync(GetTenantOwnershipStore(),
                _serviceProvider.GetRequiredService<TenantDatabaseRegistrationLookup>(),
                _systemConfiguration.Value.SystemDatabaseName, normalizedDatabaseName);
            if (owner != null)
            {
                throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                    $"the database {owner.Description}" +
                    (owner.IsSystemDatabase ? string.Empty : "; detach it in the owning instance first"));
            }
        }
    }

    /// <summary>
    ///     Cross-instance ownership guard of the delete (AB#8807). Throws the uniform database-name conflict of
    ///     AB#4763 when <paramref name="databaseName" /> belongs to another OctoMesh instance on the same MongoDB
    ///     server (see <see cref="TenantDatabaseForeignOwnership" />); the owner goes to the log only. A deliberate
    ///     <paramref name="overrideForeignOwnership" /> lets the delete drop a database that only carries the marker
    ///     of another instance (an orphaned marker: no other instance registers it) and logs that as a warning
    ///     starting with "OWNERSHIP OVERRIDE". Another instance's system database and a database another instance
    ///     still registers are never dropped.
    /// </summary>
    /// <remarks>
    ///     Strict for double registrations: a database that this instance's marker names but another instance's
    ///     system database also registers is refused too, because that instance may still work on it. Detach the
    ///     tenant in the instance that does not use it first.
    /// </remarks>
    /// <returns>
    ///     The identity of the orphaned foreign marker the deliberate override let the delete go past, or null when no
    ///     override was needed. The drop honours the override only while exactly this marker is on the database.
    /// </returns>
    private async Task<TenantOwnershipMarkerIdentity?> EnsureDatabaseNotOwnedByAnotherInstanceAsync(string tenantId,
        string databaseName, bool overrideForeignOwnership, Guid correlationId)
    {
        var normalizedTenantId = tenantId.NormalizeString();
        var normalizedDatabaseName = NormalizeDatabaseName(databaseName);

        var owner = await FindForeignOwnerAsync(normalizedDatabaseName);
        if (owner == null)
        {
            return null;
        }

        if (!owner.CanBeOverridden || owner.ForeignMarker == null)
        {
            // Odin 2026-11-11: the override never drops a system database nor a database another live instance
            // still registers; it only covers an orphaned foreign marker.
            throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
                $"the delete would drop a database that {owner.Description}; this refusal cannot be overridden" +
                (owner.IsSystemDatabase
                    ? string.Empty
                    : " while that instance registers it - detach the tenant in the instance that does not use it"));
        }

        if (overrideForeignOwnership)
        {
            _logger.LogWarning(
                "OWNERSHIP OVERRIDE: deleting tenant '{TenantId}' drops database '{DatabaseName}', which {ForeignOwner} " +
                "(correlation {CorrelationId}). The administrator overrode the cross-instance ownership guard; the " +
                "other instance loses the data of this database", normalizedTenantId, normalizedDatabaseName,
                owner.Description, correlationId);
            return ToMarkerIdentity(owner.ForeignMarker);
        }

        throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
            $"the delete would drop a database that {owner.Description}; detach the tenant in this instance " +
            "instead (keeps the database), or override the ownership guard deliberately");
    }

    /// <summary>
    ///     The last cross-instance ownership check of a delete (AB#8807), right before the physical drop. Uses the same
    ///     decision as attach, restore and the metadata guard (<see cref="TenantDatabaseForeignOwnership" />) and throws
    ///     the uniform database-name conflict of AB#4763, flagged <see cref="TenantException.IsDatabaseDropPending" />,
    ///     when the database belongs to another OctoMesh instance - its system database, a database another instance
    ///     registers, or one carrying another instance's marker. The only exception is the deliberate override the
    ///     metadata guard granted for an orphaned foreign marker
    ///     (<see cref="TenantDeletionHandle.OverriddenForeignMarker" />, kept in the delete's tombstone for the settle
    ///     sweep); it is re-checked here on every call and applies only
    ///     while exactly that marker is still on the database, so a database another instance re-created under the
    ///     same name since then, or one another instance registers now, refuses the drop even then.
    /// </summary>
    /// <remarks>
    ///     After the (read-only) check the database is reserved for this instance until the drop (insert-if-absent
    ///     claim, AB#8807): an unmarked database - a legacy one, or one whose marker its owner just removed - could
    ///     otherwise be attached by another instance between the check and the drop; a claim another instance won
    ///     in between refuses the drop. Under the override the orphaned foreign marker is taken over for the same
    ///     reason, and only while it is still the marker the override was granted for. The claim goes with the
    ///     database. A database name only reachable in another casing (a legacy attach) cannot be claimed under the
    ///     normalized name; it is dropped after the check alone.
    /// </remarks>
    private async Task ReserveDropTargetAsync(string tenantId, string normalizedDatabaseName,
        TenantDeletionHandle handle)
    {
        if (!await IsDatabaseExistingAsync(normalizedDatabaseName))
        {
            return;
        }

        var normalizedTenantId = tenantId.NormalizeString();
        var store = GetTenantOwnershipStore();
        var claimTime = TenantOwnershipStore.NewClaimTime();

        // Read-only check first: nothing is ever written into a database another instance owns (its system database
        // above all) unless the override applies to exactly that database.
        var owner = await FindForeignOwnerAsync(normalizedDatabaseName);
        if (handle.OverriddenForeignMarker is { } overridden)
        {
            await ReserveOverriddenDropTargetAsync(store, normalizedTenantId, normalizedDatabaseName, handle,
                overridden, owner, claimTime);
            return;
        }

        if (owner != null)
        {
            throw RefuseDrop(normalizedTenantId, normalizedDatabaseName, handle, owner.Description);
        }

        TenantOwnershipRecord claim;
        try
        {
            claim = await store.StampIfAbsentAndGetAsync(normalizedDatabaseName, normalizedTenantId,
                OwnerInstanceIdentity, claimTime: claimTime);
        }
        catch (MongoDB.Driver.MongoException ex)
        {
            _logger.LogDebug(ex,
                "Could not reserve database '{DatabaseName}' of tenant '{TenantId}' before its drop; it is dropped " +
                "after the ownership check alone", normalizedDatabaseName, tenantId);
            return;
        }

        if (!string.Equals(claim.OwnerSystemDatabaseName, OwnerInstanceIdentity, StringComparison.Ordinal))
        {
            throw RefuseDrop(normalizedTenantId, normalizedDatabaseName, handle,
                $"another OctoMesh instance (owner system database '{claim.OwnerSystemDatabaseName}') claimed " +
                "concurrently, right before the drop");
        }

        // Exactly one drop attempt holds the database until its drop: the marker (inserted by this call, the
        // tenant's own, or left by an earlier attempt whose lease expired) gets this attempt's drop lease.
        await ReserveExclusivelyAsync(store, normalizedTenantId, normalizedDatabaseName, handle, claim, claimTime);
    }

    /// <summary>How long a drop attempt holds its reservation of a tenant database (AB#8807).</summary>
    internal static readonly TimeSpan DropReservationLease = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Makes the drop reservation exclusive to one drop attempt (AB#8807): the marker gets this attempt's stamp and
    ///     a drop lease of <see cref="DropReservationLease" />, conditional on the stamp it read and on no unexpired
    ///     lease of another attempt. Two overlapping attempts (the delete and the settle sweep, or the sweeps of two
    ///     replicas) can otherwise both reach the drop, and the later one could drop a database another instance
    ///     created under the same name after the first drop. The attempt that loses refuses as a pending drop; the
    ///     settle sweep retries once the lease has expired (a failed drop leaves its lease behind).
    /// </summary>
    private async Task ReserveExclusivelyAsync(TenantOwnershipStore store, string normalizedTenantId,
        string normalizedDatabaseName, TenantDeletionHandle handle, TenantOwnershipRecord ownMarker,
        DateTime claimTime)
    {
        if (!await store.TryReserveForDropAsync(normalizedDatabaseName, ownMarker, normalizedTenantId,
                OwnerInstanceIdentity, claimTime, claimTime + DropReservationLease))
        {
            throw RefuseDrop(normalizedTenantId, normalizedDatabaseName, handle,
                "is held by another drop attempt of this instance (its drop reservation is not expired yet), or " +
                "its marker changed right before this drop");
        }
    }

    /// <summary>
    ///     The drop under a granted override (AB#8807): it goes on only while the database still carries exactly the
    ///     foreign marker the metadata guard granted the override for - then that marker is taken over for this
    ///     instance - or the marker this instance took it over with on an earlier attempt (same tenant). Anything else
    ///     refuses: another instance may have re-created a database under the same name since the override was granted
    ///     (its marker is written before its registry row commits, so it looks like an orphaned foreign marker, but
    ///     with a new stamp), the marker was removed, or another instance registers the database now.
    /// </summary>
    private async Task ReserveOverriddenDropTargetAsync(TenantOwnershipStore store, string normalizedTenantId,
        string normalizedDatabaseName, TenantDeletionHandle handle, TenantOwnershipMarkerIdentity overridden,
        TenantDatabaseForeignOwner? owner, DateTime claimTime)
    {
        if (owner != null)
        {
            if (owner.CanBeOverridden && owner.ForeignMarker != null &&
                ToMarkerIdentity(owner.ForeignMarker) == overridden &&
                await store.TryReserveForDropAsync(normalizedDatabaseName, owner.ForeignMarker, normalizedTenantId,
                    OwnerInstanceIdentity, claimTime, claimTime + DropReservationLease))
            {
                // Takeover and drop reservation in one conditional update.
                return;
            }

            throw RefuseDrop(normalizedTenantId, normalizedDatabaseName, handle,
                $"{owner.Description}; the delete's ownership override was granted for the marker of owner system " +
                $"database '{overridden.OwnerSystemDatabaseName}' stamped {overridden.StampedAtUtc:O}, not for " +
                "this one");
        }

        var marker = await store.GetAsync(normalizedDatabaseName);
        if (marker != null &&
            string.Equals(marker.OwnerSystemDatabaseName, OwnerInstanceIdentity, StringComparison.Ordinal) &&
            string.Equals(marker.TenantId, normalizedTenantId, StringComparison.Ordinal))
        {
            // An earlier attempt of this delete took the overridden marker over; the drop failed after that. Only one
            // attempt may go on with that reservation.
            await ReserveExclusivelyAsync(store, normalizedTenantId, normalizedDatabaseName, handle, marker,
                claimTime);
            return;
        }

        throw RefuseDrop(normalizedTenantId, normalizedDatabaseName, handle,
            (marker == null
                ? "no longer carries the foreign marker"
                : $"carries the marker of owner system database '{marker.OwnerSystemDatabaseName}', tenant " +
                  $"'{marker.TenantId}', instead of the foreign marker") +
            $" the delete's ownership override was granted for (owner system database " +
            $"'{overridden.OwnerSystemDatabaseName}', stamped {overridden.StampedAtUtc:O})");
    }

    private static TenantOwnershipMarkerIdentity ToMarkerIdentity(TenantOwnershipRecord marker) =>
        new(marker.OwnerSystemDatabaseName, DateTime.SpecifyKind(marker.AttachedAtUtc, DateTimeKind.Utc));

    private TenantException RefuseDrop(string normalizedTenantId, string normalizedDatabaseName,
        TenantDeletionHandle handle, string foreignOwner)
    {
        _logger.LogWarning(
            "Refused to drop database '{DatabaseName}' of deleted tenant '{TenantId}' (correlation {CorrelationId}): " +
            "it is a database that {ForeignOwner}; it was claimed after the tenant's metadata was deleted, or the " +
            "delete settle sweep found it claimed. The database is left untouched and the delete stays pending. The " +
            "caller only sees a generic conflict message.", normalizedDatabaseName, normalizedTenantId,
            handle.CorrelationId, foreignOwner);
        return TenantException.DatabaseDropRefused(normalizedDatabaseName);
    }

    private Task<TenantDatabaseForeignOwner?> FindForeignOwnerAsync(string normalizedDatabaseName) =>
        TenantDatabaseForeignOwnership.FindAsync(GetTenantOwnershipStore(),
            _serviceProvider.GetRequiredService<TenantDatabaseRegistrationLookup>(),
            _systemConfiguration.Value.SystemDatabaseName, normalizedDatabaseName);

    /// <summary>
    ///     AB#8797: with a tenant-database prefix configured, a new tenant database must carry it. The name of a
    ///     tenant that was registered before (clear, restore over the tenant) is exempt through
    ///     <see cref="TenantDatabasePrefixExemption" />, so tenants from before the prefix keep their names. The
    ///     refusal is the uniform conflict of AB#4763; the prefix goes to the log only.
    /// </summary>
    private void EnsureDatabaseNameCarriesTenantDatabasePrefix(string normalizedTenantId,
        string normalizedDatabaseName, Guid correlationId)
    {
        var prefix = _systemConfiguration.Value.TenantDatabasePrefix;
        if (TenantDatabaseNames.CarriesPrefix(prefix, normalizedDatabaseName) ||
            TenantDatabasePrefixExemption.IsExempt(normalizedDatabaseName))
        {
            return;
        }

        throw RejectDatabaseName(normalizedTenantId, normalizedDatabaseName, correlationId,
            $"the database name does not start with this instance's tenant-database prefix '{prefix}' " +
            "(System:TenantDatabasePrefix)");
    }

    /// <summary>
    ///     The identity of THIS OctoMesh instance for tenant-database ownership (AB#4945): the
    ///     normalized system database name — the one value that is unique per instance on a shared
    ///     MongoDB server (Epic AB#4944 instance separation).
    /// </summary>
    private string OwnerInstanceIdentity => NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);

    private TenantOwnershipStore GetTenantOwnershipStore() =>
        _serviceProvider.GetRequiredService<TenantOwnershipStore>();

    /// <summary>
    ///     True when the ownership marker of <paramref name="normalizedDatabaseName" /> names this installation and
    ///     <paramref name="normalizedTenantId" />: the database itself says whose it is. An unmarked database and a
    ///     marker of another instance or another tenant id answer false.
    /// </summary>
    private protected async Task<bool> IsDatabaseMarkedForTenantAsync(string normalizedDatabaseName,
        string normalizedTenantId)
    {
        var marker = await GetTenantOwnershipStore().GetAsync(normalizedDatabaseName);
        return marker != null
               && string.Equals(marker.OwnerSystemDatabaseName, OwnerInstanceIdentity, StringComparison.Ordinal)
               && string.Equals(marker.TenantId.NormalizeString(), normalizedTenantId.NormalizeString(),
                   StringComparison.Ordinal);
    }

    private Exception RejectTenantId(string normalizedTenantId, string normalizedDatabaseName, Guid correlationId,
        string reason)
    {
        _logger.LogWarning(
            "Rejected tenant id '{TenantId}' (requested database '{DatabaseName}', correlation {CorrelationId}) " +
            "because {Reason}. The caller only sees a generic conflict message.",
            normalizedTenantId, normalizedDatabaseName, correlationId, reason);

        return TenantException.TenantIdNotAvailable(normalizedTenantId);
    }

    /// <summary>
    ///     A write that collided with an uncommitted write of another transaction (AB#8796): the second of two
    ///     concurrent ownership claims inside transactions.
    /// </summary>
    private static bool IsWriteConflict(MongoDB.Driver.MongoException exception) =>
        exception.HasErrorLabel("TransientTransactionError") ||
        exception is MongoDB.Driver.MongoCommandException { Code: 112 } ||
        exception is MongoDB.Driver.MongoWriteException { WriteError.Code: 112 };

    private Exception RejectDatabaseName(string normalizedTenantId, string normalizedDatabaseName, Guid correlationId,
        string reason)
    {
        _logger.LogWarning(
            "Rejected database name '{DatabaseName}' (requested for tenant '{TenantId}', correlation " +
            "{CorrelationId}) because {Reason}. The caller only sees a generic conflict message.",
            normalizedDatabaseName, normalizedTenantId, correlationId, reason);

        return TenantException.DatabaseNameNotAvailable(normalizedDatabaseName);
    }

    /// <summary>
    ///     Normalizes a database name. Culture-invariant on purpose: a culture-sensitive ToLower can
    ///     map characters differently than the case-insensitive comparison MongoDB does, which would
    ///     let a name pass the availability check and then collide.
    /// </summary>
    protected static string NormalizeDatabaseName(string databaseName)
    {
        return databaseName.Trim().ToLowerInvariant();
    }

    /// <summary>
    ///     Rejects tenant ids that cannot safely round-trip through a URL route segment. Validated up
    ///     front because an invalid id would otherwise fail deep inside the create path - inside the
    ///     try whose catch drops the database (AB#4762).
    /// </summary>
    private static void ValidateTenantIdFormat(string normalizedTenantId)
    {
        if (normalizedTenantId.Length > MaxTenantIdLength ||
            normalizedTenantId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
        {
            throw new ArgumentException(
                $"Tenant ID '{normalizedTenantId}' is invalid. Use at most {MaxTenantIdLength} ASCII " +
                "letters, digits, '-' or '_'.", nameof(normalizedTenantId));
        }
    }

    /// <summary>
    ///     Rejects database names MongoDB cannot accept, for the same reason as
    ///     <see cref="ValidateTenantIdFormat" />.
    /// </summary>
    private static void ValidateDatabaseNameFormat(string normalizedDatabaseName)
    {
        // MongoDB measures its limit in BYTES, so a name of multi-byte characters can pass a character
        // count and still be rejected at the first write - inside the create path, i.e. on exactly the
        // code path AB#4762 was about. The rules check bytes (MongoDatabaseNameRules).
        if (!MongoDatabaseNameRules.TryValidate(normalizedDatabaseName, out _))
        {
            throw new ArgumentException(
                $"Database name '{normalizedDatabaseName}' is invalid. Use at most " +
                $"{MongoDatabaseNameRules.MaxByteLength} bytes and none of " +
                $"{new string(MongoDatabaseNameRules.InvalidCharacters.Where(c => c != '\0').ToArray())}.",
                nameof(normalizedDatabaseName));
        }
    }

    public async Task<IResultSet<OctoTenant>> GetChildTenantsAsync(IOctoAdminSession adminSession, int? skip = null,
        int? take = null)
    {
        var tenantRepository = GetTenantRepositoryAsAdmin();

        // Direct children only (AB#5025). The system tenant's database doubles as the platform-wide
        // routing registry and therefore holds a row for EVERY tenant, with ParentTenantId naming the
        // logical parent — without this filter a tenant re-parented under a non-system tenant kept
        // showing up as a child of the system tenant. Rows written before the field existed and the
        // parent-local rows (which never carry ParentTenantId) match via null. Callers that need the
        // full registry use ISystemContext.GetAllTenantsAsync instead.
        var queryOptions = RtEntityQueryOptions.Create(LogicalOperators.Or)
            .FieldEquals(nameof(RtTenant.ParentTenantId), TenantId)
            .FieldEquals(nameof(RtTenant.ParentTenantId), null);

        if (!IsSystemTenant)
        {
            // Outside the system tenant the local rows are only an index: list just the children the platform
            // registry confirms, so a forged row neither shows up nor leads a caller into another tenant. The
            // registry is small, so it is filtered and paged in memory.
            var localRows = await ReadRegistryAsync(() =>
                tenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
            var confirmed = await FilterRegisteredChildRowsAsync(adminSession, localRows.Items);
            var page = confirmed.Skip(skip ?? 0);
            if (take != null)
            {
                page = page.Take(take.Value);
            }

            return new ResultSet<OctoTenant>(
                page.Select(d => new OctoTenant(d.TenantId, d.DatabaseName, d.ParentTenantId)).ToList(),
                confirmed.Count, null, null);
        }

        var result = await ReadRegistryAsync(() =>
            tenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions, skip, take));
        return new ResultSet<OctoTenant>(
            result.Items.Select(d => new OctoTenant(d.TenantId, d.DatabaseName, d.ParentTenantId)),
            result.TotalCount, null, null);
    }

    /// <summary>
    ///     The rows of <paramref name="localRows" /> (this tenant's own registry) that the platform registry confirms as
    ///     children of this tenant: same id, same database, this tenant as the parent. One read of the platform
    ///     registry for all of them.
    /// </summary>
    private async Task<IReadOnlyList<RtTenant>> FilterRegisteredChildRowsAsync(IOctoAdminSession adminSession,
        IEnumerable<RtTenant> localRows)
    {
        var platformRows = await ReadRegistryAsync(() => GetSystemTenantRepositoryAsAdmin()
            .GetRtEntitiesByTypeAsync<RtTenant>(adminSession, RtEntityQueryOptions.Create()));
        var platformById = platformRows.Items
            .GroupBy(r => r.TenantId.NormalizeString())
            .ToDictionary(g => g.Key, g => g.ToList());

        var confirmed = new List<RtTenant>();
        foreach (var row in localRows)
        {
            if (platformById.TryGetValue(row.TenantId.NormalizeString(), out var candidates) &&
                candidates.Any(c => IsRegisteredChildOfThisTenant(c, row.TenantId, row.DatabaseName)))
            {
                confirmed.Add(row);
            }
            else
            {
                _logger.LogWarning(
                    "Left child entry '{TenantId}' (database '{DatabaseName}') of tenant '{ParentTenantId}' out of the " +
                    "listing: the platform registry does not register it as this tenant's child", row.TenantId,
                    row.DatabaseName, TenantId);
            }
        }

        return confirmed;
    }

    public async Task<IResultSet<OctoTenant>> GetDirectChildTenantsAsync(IOctoAdminSession adminSession)
    {
        // The registry in this tenant's database is not guaranteed to hold ONLY the
        // direct children: the system tenant's database doubles as the platform-wide
        // registry, which also carries every deeper descendant (each stamped with its
        // real parent id). GetChildTenantsAsync deliberately keeps returning the whole
        // registry — several fleet-wide consumers (rollup orchestration, session sweep,
        // default-configuration init, identity's allowed-tenants resolve) depend on
        // seeing every hosted tenant through the system context. THIS method is the
        // strict variant for tree walks (AB#5151): only direct children, where a record
        // without a parent id predates the field and lives in its parent's database, so
        // it IS a direct child. Filtered in memory — the registry is small and the
        // null-or-equals disjunction has to include the legacy records.
        var tenantRepository = GetTenantRepositoryAsAdmin();

        var result = await ReadRegistryAsync(() =>
            tenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, RtEntityQueryOptions.Create()));
        IEnumerable<RtTenant> rows = result.Items
            .Where(d => d.ParentTenantId == null ||
                        string.Equals(d.ParentTenantId, TenantId, StringComparison.OrdinalIgnoreCase));
        if (!IsSystemTenant)
        {
            // Outside the system tenant only the children the platform registry confirms (see GetChildTenantsAsync).
            rows = await FilterRegisteredChildRowsAsync(adminSession, rows);
        }

        var directChildren = rows
            .Select(d => new OctoTenant(d.TenantId, d.DatabaseName, TenantId))
            .ToList();

        return new ResultSet<OctoTenant>(directChildren, directChildren.Count, null, null);
    }

    public async Task<OctoTenant> GetChildTenantAsync(IOctoAdminSession adminSession, string tenantId)
    {
        var octoTenant = await TryGetChildTenantAsync(adminSession, tenantId);
        if (octoTenant == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        return octoTenant;
    }

    public async Task<OctoTenant?> TryGetChildTenantAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var normalizedTenantId = tenantId.NormalizeString();

        var rtSystemTenant = await GetRtTenantAsync(adminSession, normalizedTenantId);
        if (rtSystemTenant == null || !await IsRegisteredChildRowAsync(adminSession, rtSystemTenant))
        {
            return null;
        }

        return new OctoTenant(rtSystemTenant.TenantId, rtSystemTenant.DatabaseName);
    }

    #endregion Tenant management

    #region Access management

    public async Task<ITenantContext> GetChildTenantContextAsync(string tenantId)
    {
        var tenantContext = await TryGetChildTenantContextAsync(tenantId);
        if (tenantContext == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        return tenantContext;
    }

    public async Task<ITenantContext?> TryGetChildTenantContextAsync(string tenantId)
    {
        using var systemSession = await GetAdminSessionAsync();
        systemSession.StartTransaction();

        var context = await TryGetChildTenantContextAsync(systemSession, tenantId);
        if (context == null)
        {
            await systemSession.AbortTransactionAsync();
            return null;
        }

        await systemSession.CommitTransactionAsync();

        return context;
    }

    /// <summary>
    ///     Builds a tenant context for a tenant whose database is already known, WITHOUT consulting the
    ///     installation's registry (AB#4924).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         🔴 <b>What it skips is the point, not a shortcut.</b> The registry route runs
    ///         <c>IsSystemTenantExistingAsync</c> first — <c>listDatabases</c> over the <b>admin</b>
    ///         connection plus a system CK-model read — and then looks the tenant's row up in the
    ///         system database. A caller that can do that holds the installation's admin and datasource
    ///         credentials. An adapter-pool member must not, so it is told where the tenant lives
    ///         instead of being allowed to find out.
    ///     </para>
    ///     <para>
    ///         🔴 <b>And it deliberately performs none of the four side effects
    ///         <see cref="TryGetChildTenantContextAsync(IOctoAdminSession,string)" /> performs</b> —
    ///         the system CK-model update, the stream-data model, the service-managed model imports and
    ///         the ownership stamp. Every one of them is a WRITE into the tenant's database made on
    ///         behalf of the installation that owns the tenant. A borrowed process running one of that
    ///         tenant's pipelines is not that installation, and an ownership marker written by it would
    ///         name the wrong owner. The tenant's own services have already done all four; a member
    ///         that repeated them would at best duplicate work and at worst overwrite a model while
    ///         somebody else's deploy was in flight.
    ///     </para>
    ///     <para>
    ///         The caller supplies the database name and is trusted for it; the credential that opens
    ///         it comes from <c>ITenantDatabaseCredentialSource</c>. Neither is verified against the
    ///         registry here — that verification IS the thing being avoided — so the two values have to
    ///         come from a party that is authorised to know them. For a pool member that party is the
    ///         communication controller, which resolved both before it granted the lease.
    ///     </para>
    /// </remarks>
    protected ITenantContext CreateDetachedTenantContext(string tenantId, string databaseName)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        ArgumentValidation.ValidateString(nameof(databaseName), databaseName);

        return new TenantContext(_loggerFactory, _systemConfiguration, _serviceProvider, tenantId,
            NormalizeDatabaseName(databaseName));
    }

    public async Task<ITenantContext> GetChildTenantContextAsync(IOctoAdminSession adminSession, string tenantId)
    {
        var tenantContext = await TryGetChildTenantContextAsync(adminSession, tenantId);
        if (tenantContext == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }

        return tenantContext;
    }

    public async Task<ITenantContext?> TryGetChildTenantContextAsync(IOctoAdminSession adminSession, string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var registryRecord = await GetRtTenantAsync(adminSession, tenantId.NormalizeString());
        if (registryRecord == null)
        {
            return null;
        }

        // The local row names the database the child context opens with the admin client, and the steps below write
        // into it (System model import, ownership stamp). Only a row the platform registry confirms is followed.
        if (!await IsRegisteredChildRowAsync(adminSession, registryRecord))
        {
            _logger.LogWarning(
                "Did not resolve child tenant '{TenantId}' of '{ParentTenantId}': the platform registry does not " +
                "register database '{DatabaseName}' under this id as its child", registryRecord.TenantId, TenantId,
                registryRecord.DatabaseName);
            return null;
        }

        var tenant = new OctoTenant(registryRecord.TenantId, registryRecord.DatabaseName);
        var context = new TenantContext(_loggerFactory, _systemConfiguration, _serviceProvider, tenantId,
            tenant.DatabaseName)
        {
            RegistrationKey = registryRecord.RtId.ToString()
        };

        var systemModelImported = await UpdateSystemCkModelAsync(tenant.DatabaseName, tenant.TenantId);
        await context.EnsureStreamDataCkModelIfEnabledAsync();
        if (systemModelImported)
        {
            // CK v2 (review G3 E-M2): the System import ran on this (parent) context for the child tenant.
            await context.RevalidateArchiveAccessAsync();
        }
        await context.EnsureServiceManagedCkModelsImportedAsync();

        // AB#4945 lazy ownership claim: tenants attached/created before the ownership marker
        // shipped get stamped on their next resolve, so the existing fleet becomes owned without a
        // migration script. Insert-if-absent — a pre-guard double attachment across two instances
        // is won by the first writer and never flaps.
        await StampOwnershipIfAbsentBestEffortAsync(tenant.TenantId, tenant.DatabaseName);

        return context;
    }

    /// <summary>
    ///     Best-effort, once-per-process-per-tenant lazy stamp of the ownership marker (AB#4945).
    ///     Mirrors the auto-import guard pattern: the guard entry is removed again on failure so a
    ///     transient error retries on the next resolve, and
    ///     <see cref="ClearTenantResolveImportGuards"/> clears it on tenant delete/update.
    /// </summary>
    private async Task StampOwnershipIfAbsentBestEffortAsync(string tenantId, string databaseName)
    {
        var key = tenantId.NormalizeString();
        if (!_ownershipStampAttempted.TryAdd(key, true))
        {
            // AB#8796: a recorded conflict is rechecked on resolve too (bounded by the tracker's interval), so it is
            // forgotten soon after the other instance detached the tenant.
            var tracker = _serviceProvider.GetRequiredService<TenantOwnershipConflictTracker>();
            if (tracker.HasConflict(key))
            {
                try
                {
                    await tracker.RecheckAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not recheck the ownership conflict of tenant '{TenantId}'", tenantId);
                }
            }

            return;
        }

        try
        {
            var marker = await GetTenantOwnershipStore().StampIfAbsentAndGetAsync(NormalizeDatabaseName(databaseName),
                key, OwnerInstanceIdentity);
            ReportOwnershipConflictIfForeign(key, NormalizeDatabaseName(databaseName), marker);
        }
        catch (Exception ex)
        {
            _ownershipStampAttempted.TryRemove(key, out _);
            _logger.LogDebug(ex,
                "Could not lazily stamp the ownership marker for tenant '{TenantId}' (database '{DatabaseName}'); " +
                "will retry on a later resolve", tenantId, databaseName);
        }
    }

    /// <summary>
    ///     AB#8796 "second line of defense" of AB#4945: a tenant this instance resolves while the
    ///     marker of its database names another instance is a double registration — both instances may
    ///     run controllers, schedulers and pipelines on it. Warn once per process and tenant and make the
    ///     health check report Degraded; never refuse the resolve and never overwrite the marker, so
    ///     existing tenants keep working until an operator detaches the tenant in one instance.
    /// </summary>
    private void ReportOwnershipConflictIfForeign(string normalizedTenantId, string normalizedDatabaseName,
        TenantOwnershipRecord marker)
    {
        var tracker = _serviceProvider.GetRequiredService<TenantOwnershipConflictTracker>();
        if (string.Equals(marker.OwnerSystemDatabaseName, OwnerInstanceIdentity, StringComparison.Ordinal))
        {
            tracker.Clear(normalizedTenantId);
            return;
        }

        if (tracker.Report(normalizedTenantId, normalizedDatabaseName, marker.OwnerSystemDatabaseName))
        {
            _logger.LogWarning(
                "Tenant '{TenantId}' resolves to database '{DatabaseName}', which is owned by another OctoMesh " +
                "instance (owner system database '{OwnerSystemDatabaseName}', stamped {StampedAtUtc:u}). Both " +
                "instances may be working on the same database; detach the tenant in one of them",
                normalizedTenantId, normalizedDatabaseName, marker.OwnerSystemDatabaseName, marker.AttachedAtUtc);
        }
    }

    public ITenantRepository GetSystemTenantRepository()
    {
        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);
        var normalizedTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();

        var result = GetTenantRepository(normalizedTenantId, normalizedDatabaseName);
        return result;
    }

    public ITenantRepository GetSystemTenantRepositoryAsAdmin()
    {
        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);
        var normalizedTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();

        var result = GetTenantRepositoryAsAdmin(normalizedTenantId, normalizedDatabaseName);
        return result;
    }


    public ITenantRepository GetTenantRepository()
    {
        var result = GetTenantRepository(TenantId, DatabaseName);
        return result;
    }

    public ITenantRepository GetTenantRepositoryAsAdmin()
    {
        var result = GetTenantRepositoryAsAdmin(TenantId, DatabaseName);
        return result;
    }

    /// <summary>
    ///     The repository of the engine maintenance services (CK model migrations, blueprints, secret maintenance, handed
    ///     out by <see cref="Blueprints.MongoRuntimeRepositoryProvider" />): the same repository as
    ///     <see cref="GetTenantRepository()" /> without the write rule of synced master data
    ///     (<see cref="SyncOriginWriteRules" />), so a migration or uninstall also reaches the copies a sync wrote.
    /// </summary>
    internal ITenantRepository GetMaintenanceTenantRepository()
    {
        return GetTenantRepository(TenantId, DatabaseName, maintenance: true);
    }

    private IStreamDataRepository? _streamDataRepository;
    private bool _streamDataRepositoryResolved;

    /// <inheritdoc />
    public async Task EnableStreamDataAsync()
    {
        // Concept §5 instance-level gate: tenants can only opt in if the deployment has
        // StreamData:Enabled = true. Without the gate, EnableStreamDataAsync would silently
        // proceed even on instances that haven't been configured for the CrateDB stack at all.
        var instanceConfig = _serviceProvider.GetService<IOptions<StreamDataInstanceConfiguration>>();
        if (instanceConfig?.Value.Enabled != true)
        {
            throw new StreamDataNotEnabledException(
                $"Cannot enable stream data for tenant '{TenantId}': StreamData is disabled at the instance level (set 'StreamData:Enabled' to true in appsettings).");
        }

        _logger.LogInformation("Enabling stream data for tenant '{TenantId}'", TenantId);

        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        try
        {
            await SetConfigurationAsync(session,
                StreamDataConfigurationKeys.StreamDataEnabledKey,
                StreamDataGlobalSettings.Enabled);
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }

        // Ensure the CrateDB table exists
        var repository = GetStreamDataRepository();
        if (repository != null)
        {
            await repository.EnsureDatabaseCreatedAsync();
        }
        else
        {
            _logger.LogWarning(
                "Stream data repository not available in DI. Table creation skipped for tenant '{TenantId}'. " +
                "Ensure AddCrateDbStreamDataRepository() was called during startup.",
                TenantId);
        }

        // Concept §5: the StreamData CK model is loaded only on tenants that opt into stream
        // data. Importing it here keeps the model lifecycle aligned with the feature flag —
        // disabling stream data later does NOT remove the model (entities and history are
        // preserved), but enabling brings everything required for archive management UI to work.
        await EnsureStreamDataCkModelImportedAsync();
    }

    /// <summary>
    /// Imports the StreamData CK model into the tenant. Idempotent — ImportCkModelAsync detects
    /// a model already present and short-circuits. Caller must verify the tenant flag first;
    /// the public entry point is <see cref="EnsureStreamDataCkModelIfEnabledAsync"/>.
    /// </summary>
    /// <remarks>
    /// The exact version comes from the registered <see cref="IStreamDataCkModelDescriptor"/> so
    /// a deploy that ships a newer model version (e.g. 1.0.0 → 1.1.0 adding CkRollupArchive)
    /// auto-upgrades previously-enabled tenants on the next tenant-resolve, no manual
    /// EnableStreamData call needed. When no descriptor is registered we fall back to the
    /// minimum version 1.0.0 to preserve the previous behaviour.
    ///
    /// Includes a downgrade guard: if the tenant already has a higher version installed than
    /// the descriptor's target, the import is skipped. Without this guard, a service that ships
    /// an older descriptor (or the bare 1.0.0 fallback) would silently overwrite the higher
    /// version — ImportCkModelAsync.DeletePreviousVersion strips every previous record of the
    /// model name before inserting, and IsExistingAsync only matches on exact version so it
    /// can't catch the downgrade case.
    /// </remarks>
    private async Task EnsureStreamDataCkModelImportedAsync()
    {
        var descriptor = _serviceProvider.GetService<IStreamDataCkModelDescriptor>();
        var modelId = descriptor?.CkModelId ?? new CkModelId("System.StreamData-1.0.0");
        await ImportEmbeddedCkModelWithDowngradeGuardAsync(modelId);
    }

    /// <summary>
    /// Imports an embedded CK model at its exact <paramref name="modelId"/> version, skipping when a
    /// higher version is already installed (downgrade guard). Shared by the StreamData descriptor path
    /// and the generic <see cref="EnsureServiceManagedCkModelsImportedAsync"/> path. Idempotent —
    /// ImportCkModelAsync short-circuits on an exact-version match.
    /// </summary>
    internal async Task ImportEmbeddedCkModelWithDowngradeGuardAsync(CkModelId modelId)
    {
        // The downgrade guard itself lives in ImportCkModelAsync(CkModelId, ...) since CK v2 F1.0-S1 (AB#5900),
        // shared with every other embedded/startup import.
        var operationResult = new OperationResult();
        await ImportCkModelAsync(modelId, operationResult);
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            _logger.LogError(
                "Failed to import embedded CK model '{CkModelId}' into tenant '{TenantId}'. Operation result: {Messages}",
                modelId, TenantId,
                string.Join("; ", operationResult.Messages.Select(m => $"{m.MessageNumber}: {m.MessageText}")));
        }
    }

    /// <inheritdoc />
    public Task ImportCkModelWithDowngradeGuardAsync(CkModelId ckModelId) =>
        ImportEmbeddedCkModelWithDowngradeGuardAsync(ckModelId);

    /// <summary>
    /// Per-process guard so the generic service-managed auto-import runs at most once per
    /// (tenant, model) in this process — mirrors <see cref="_streamDataAutoImportAttempted"/> and
    /// breaks the ImportCkModelAsync -> RetryPendingMigrations -> tenant-resolve -> here recursion.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> _serviceManagedCkModelsAttempted = new();

    /// <summary>
    /// Per-process guard of the lazy ownership stamp (AB#4945), keyed by normalized tenant id.
    /// Same lifecycle as the auto-import guards: cleared per tenant by
    /// <see cref="ClearTenantResolveImportGuards"/> on delete/update.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> _ownershipStampAttempted = new();

    /// <summary>
    /// Test-only: clears the per-process service-managed auto-import guard so a test can re-trigger
    /// <see cref="EnsureServiceManagedCkModelsImportedAsync"/> for a tenant/model already attempted in
    /// this process. Also clears the lazy ownership-stamp guard (AB#4945). Not used by production code.
    /// </summary>
    internal static void ResetServiceManagedCkModelImportGuardForTests()
    {
        _serviceManagedCkModelsAttempted.Clear();
        _ownershipStampAttempted.Clear();
    }

    /// <inheritdoc cref="ISystemContext.InvalidateTenantResolveImportGuards" />
    public void InvalidateTenantResolveImportGuards(string tenantId)
    {
        ClearTenantResolveImportGuards(tenantId);
        // AB#8796: the next resolve re-checks the marker; a detached or deleted tenant stops degrading health.
        _serviceProvider.GetRequiredService<TenantOwnershipConflictTracker>().Clear(tenantId.NormalizeString());
        // AB#9824: the runtime read guard's unknown-caller throttle is keyed by tenant; a pooled adapter drops it with
        // the lease, so no tenant state of the guard outlives the lease (null when the host did not opt in).
        _serviceProvider.GetService<RuntimeReadGuard>()?.ForgetTenant(tenantId);
    }

    /// <inheritdoc cref="ISystemContext.InvalidateTenantRepositoryClientsAsync" />
    public async Task InvalidateTenantRepositoryClientsAsync(string tenantId, string? databaseName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);
        var normalizedTenantId = tenantId.NormalizeString();

        if (string.IsNullOrEmpty(databaseName))
        {
            // Resolve from the tenant record while it still exists (delete publishes its pre-notification
            // before removing the record). Once it is gone the caller must supply the name.
            try
            {
                using var session = await GetAdminSessionAsync().ConfigureAwait(false);
                var tenant = await TryGetChildTenantAsync(session, normalizedTenantId).ConfigureAwait(false);
                databaseName = tenant?.DatabaseName;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not resolve the database name of tenant '{TenantId}' to invalidate its cached " +
                    "repository clients.", normalizedTenantId);
                return;
            }
        }

        if (string.IsNullOrEmpty(databaseName))
        {
            _logger.LogDebug(
                "No database name known for tenant '{TenantId}'; nothing to invalidate.", normalizedTenantId);
            return;
        }

        _logger.LogInformation(
            "Dropping cached repository clients of tenant '{TenantId}' (database '{DatabaseName}')",
            normalizedTenantId, databaseName);

        _serviceProvider.GetRequiredService<IAdminRepositoryAccess>().Invalidate(databaseName);
        _serviceProvider.GetRequiredService<IUserRepositoryAccess>().Invalidate(databaseName);
    }

    /// <summary>
    /// Removes the per-process tenant-resolve auto-import guards (<see cref="_serviceManagedCkModelsAttempted"/>
    /// and <see cref="_streamDataAutoImportAttempted"/>) for a single tenant, so the next resolve of that
    /// tenant re-runs <see cref="EnsureServiceManagedCkModelsImportedAsync"/> /
    /// <see cref="EnsureStreamDataCkModelIfEnabledAsync"/>.
    /// </summary>
    /// <remarks>
    /// Called from the Pre-update / Pre-delete tenant lifecycle events (see the
    /// <c>PreUpdatePreDeleteTenantConsumer</c>). Without this, a delete+recreate of a tenant within the
    /// same process lifetime hits the still-set guard and skips the auto-import, leaving the fresh tenant
    /// without its service-managed CK models (e.g. <c>System.UI</c>) — the AB#4294 regression that broke a
    /// re-initialised tenant. The tenant segment is matched case-insensitively so a differently-cased
    /// lifecycle-event tenant id still clears the guard that was set from the resolved context's id.
    /// </remarks>
    private static void ClearTenantResolveImportGuards(string tenantId)
    {
        foreach (var key in _serviceManagedCkModelsAttempted.Keys)
        {
            // Keys are "{TenantId}:{RegistrationKey}:{modelName}" — compare only the tenant segment.
            var separatorIndex = key.IndexOf(':');
            if (separatorIndex > 0 &&
                key.AsSpan(0, separatorIndex).Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            {
                _serviceManagedCkModelsAttempted.TryRemove(key, out _);
            }
        }

        foreach (var key in _streamDataAutoImportAttempted.Keys)
        {
            if (key.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            {
                _streamDataAutoImportAttempted.TryRemove(key, out _);
            }
        }

        foreach (var key in _ownershipStampAttempted.Keys)
        {
            if (key.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            {
                _ownershipStampAttempted.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Auto-imports every host-registered <see cref="IServiceManagedCkModelDescriptor"/> at its
    /// embedded version (with downgrade guard). Runs on tenant-resolve; no-op when no descriptors are
    /// registered (hosts that don't ship a service-managed model). Unlike the StreamData path this is
    /// not feature-gated — DI registration is the opt-in.
    /// </summary>
    internal async Task EnsureServiceManagedCkModelsImportedAsync()
    {
        foreach (var descriptor in _serviceProvider.GetServices<IServiceManagedCkModelDescriptor>())
        {
            var modelId = descriptor.CkModelId;
            // Keyed by the registry record as well: a tenant attached again (a restore) is a new record and is checked
            // again, also when no lifecycle notification cleared the memo. The tenant segment stays first, so
            // ClearTenantResolveImportGuards still matches it.
            if (!_serviceManagedCkModelsAttempted.TryAdd($"{TenantId}:{RegistrationKey}:{modelId.Name}", true)) continue;
            await ImportEmbeddedCkModelWithDowngradeGuardAsync(modelId);
        }
    }

    /// <summary>
    /// Per-process guard that prevents the auto-import hook from re-entering during the
    /// tenant-resolve recursion triggered by ImportCkModelAsync's pending-migrations check.
    /// Once a tenant has been auto-reconciled in this process, subsequent resolves skip the
    /// hook (manual EnableStreamDataAsync calls bypass this guard).
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> _streamDataAutoImportAttempted = new();

    /// <summary>
    /// Idempotent reconciliation hook for the tenant-resolve path: when a tenant has the
    /// StreamData feature flag set to <c>Enabled</c> AND the deployment instance flag is on,
    /// make sure the StreamData CK model is in its catalog. Lets a deploy that newly introduces
    /// the model auto-promote it to previously-enabled tenants without requiring an explicit
    /// EnableStreamData call (concept §5). No-op when either flag is off, or when the tenant
    /// has already been reconciled in this process.
    /// </summary>
    internal async Task EnsureStreamDataCkModelIfEnabledAsync()
    {
        // First-pass guard avoids the recursion through ImportCkModelAsync ->
        // RetryPendingMigrationsAsync -> CkModelUpgradeService -> tenant resolve -> here.
        if (!_streamDataAutoImportAttempted.TryAdd(TenantId, true)) return;

        var instanceConfig = _serviceProvider.GetService<IOptions<StreamDataInstanceConfiguration>>();
        if (instanceConfig?.Value.Enabled != true) return;

        try
        {
            if (!await IsStreamDataEnabledAsync()) return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not read stream-data tenant flag for '{TenantId}'; skipping StreamData CK model auto-import.",
                TenantId);
            return;
        }

        await EnsureStreamDataCkModelImportedAsync();
    }

    /// <inheritdoc />
    public async Task DisableStreamDataAsync()
    {
        // AB#4255: disabling is a verified precondition, not a teardown. An Activated archive still
        // accepts ingest and is still ticked by the rollup/recompute orchestrators (they gate on the
        // archive status, not on this flag), so the flag is only switched off once nothing is live.
        // Disabled/Failed/Created archives keep their entities and tables; the tenant drop removes
        // the tables with the database.
        var activated = await GetActivatedArchivesAsync();
        if (activated.Count > 0)
        {
            _logger.LogWarning(
                "Refused to disable stream data for tenant '{TenantId}': {Count} archive(s) still activated",
                TenantId, activated.Count);
            throw StreamDataDisableBlockedException.Create(TenantId, activated);
        }

        _logger.LogInformation("Disabling stream data for tenant '{TenantId}'", TenantId);

        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        try
        {
            await SetConfigurationAsync(session,
                StreamDataConfigurationKeys.StreamDataEnabledKey,
                StreamDataGlobalSettings.Disabled);
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }

    /// <summary>
    /// Every non-soft-deleted archive of the tenant whose status is <see cref="CkArchiveStatus.Activated"/>,
    /// or an empty list when the tenant has not imported the System.StreamData model (without the
    /// model no archive entity can exist, and enumerating the store would throw CkCacheException).
    /// Read failures propagate: an unreadable state must never read as "nothing is activated".
    /// </summary>
    private async Task<IReadOnlyList<ArchiveSnapshot>> GetActivatedArchivesAsync()
    {
        // Same tenant-level gate as GetRollupOrchestrator: the store's EnumerateAsync resolves the
        // RtArchive CK type from the cache and throws when the model was never imported.
        if (!_cacheService.TryGetRtCkType(TenantId, ArchiveRtCkTypeId, out _))
        {
            return [];
        }

        var activated = new List<ArchiveSnapshot>();
        await foreach (var archive in GetArchiveRuntimeStore().EnumerateAsync())
        {
            if (archive.Status == CkArchiveStatus.Activated)
            {
                activated.Add(archive);
            }
        }

        return activated;
    }

    /// <inheritdoc />
    public async Task<bool> IsStreamDataEnabledAsync()
    {
        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        try
        {
            var settings = await GetConfigurationAsync<StreamDataGlobalSettings>(
                session, StreamDataConfigurationKeys.StreamDataEnabledKey, null);
            await session.CommitTransactionAsync();
            return settings is { IsEnabled: true };
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public IStreamDataRepository? GetStreamDataRepository()
    {
        if (_streamDataRepositoryResolved)
        {
            return _streamDataRepository;
        }

        // Resolve the stream data factory from DI. If not registered
        // (caller didn't call AddCrateDbStreamDataRepository), return null.
        var factory = _serviceProvider.GetService<IStreamDataRepositoryFactory>();
        if (factory == null)
        {
            _streamDataRepositoryResolved = true;
            return null;
        }

        // Wire the per-tenant archive store into the repository so the per-archive status guard
        // (T14) and column-list lookup at insert time (T17) work. Both are no-ops when the
        // factory was registered without StreamData enabled, but with a tenant context in scope
        // the store is always available — we own its lifetime here. The rollup store is optional
        // and only needed for cascade-rollup chain-aware aggregation resolution; null when the
        // tenant doesn't have rollup support registered.
        _streamDataRepository = factory.Create(
            TenantId, GetArchiveRuntimeStore(), GetRollupArchiveRuntimeStore(), GetArchiveRecomputeStateStore());
        _streamDataRepositoryResolved = true;
        return _streamDataRepository;
    }

    private IArchiveRuntimeStore? _ckArchiveRuntimeStore;

    /// <inheritdoc />
    public IArchiveRuntimeStore GetArchiveRuntimeStore()
    {
        return _ckArchiveRuntimeStore ??= new MongoArchiveRuntimeStore(GetTenantRepository());
    }

    private IArchiveLifecycleService? _archiveLifecycleService;
    private bool _archiveLifecycleServiceResolved;

    /// <inheritdoc />
    public IArchiveLifecycleService? GetArchiveLifecycleService()
    {
        if (_archiveLifecycleServiceResolved)
        {
            return _archiveLifecycleService;
        }

        var streamData = GetStreamDataRepository();
        if (streamData is null)
        {
            _archiveLifecycleServiceResolved = true;
            return null;
        }

        var audit = _serviceProvider.GetService<IArchiveAuditTrail>()
                    ?? new LoggingArchiveAuditTrail(_loggerFactory.CreateLogger<LoggingArchiveAuditTrail>());
        // Pass the (optional) rollup store so DeleteAsync's source-in-use guard is active when
        // rollup support is wired in this deployment. Null = guard self-disables.
        _archiveLifecycleService = new ArchiveLifecycleService(
            TenantId,
            GetArchiveRuntimeStore(),
            streamData,
            audit,
            _loggerFactory.CreateLogger<ArchiveLifecycleService>(),
            GetRollupArchiveRuntimeStore(),
            // AB#4300: wire the recompute stores so disable/delete purges any queued recompute work
            // (pending ranges + the active job) instead of leaving an un-processable Pending ghost.
            GetArchiveRecomputeStateStore(),
            GetRecomputeJobStore(),
            // AB#5157: archive delete / clear drop the memoised coverage of the affected archive.
            coverageInvalidator: GetArchiveCoverageCache(),
            // CK v2 Phase 1 (engine F1.2-S2, review M12): activation refuses archive columns that reach a Hidden
            // attribute; the check needs the tenant's CK cache.
            ckCacheService: _cacheService);
        _archiveLifecycleServiceResolved = true;
        return _archiveLifecycleService;
    }

    // ---------- Archive coverage (AB#5157) ----------

    /// <summary>
    /// Process-wide fallback memo for hosts that resolve a tenant context without having registered
    /// the <see cref="ArchiveCoverageCache"/> singleton (neither <c>AddCrateDbStreamDataRepository</c>
    /// nor <c>AddStreamDataDatabase</c> ran). One instance per process so every tenant context still
    /// shares one cache; the miss is logged once.
    /// </summary>
    private static ArchiveCoverageCache? _fallbackCoverageCache;
    private static int _fallbackCoverageCacheWarned;
    private ArchiveCoverageCache? _coverageCache;

    /// <summary>
    /// The process-wide coverage memo: the DI singleton when registered, else the static fallback.
    /// Also handed out as <see cref="IArchiveCoverageInvalidator"/> to the lifecycle service and
    /// the recompute orchestrator so their invalidations hit the same memo the providers read.
    /// </summary>
    private ArchiveCoverageCache GetArchiveCoverageCache()
    {
        if (_coverageCache is not null)
        {
            return _coverageCache;
        }

        var cache = _serviceProvider.GetService<ArchiveCoverageCache>();
        if (cache is null)
        {
            cache = LazyInitializer.EnsureInitialized(
                ref _fallbackCoverageCache,
                () => new ArchiveCoverageCache(ArchiveCoverageCache.DefaultCacheTtl));
            if (Interlocked.Exchange(ref _fallbackCoverageCacheWarned, 1) == 0)
            {
                _logger.LogWarning(
                    "No ArchiveCoverageCache is registered in the service provider; using a process-wide " +
                    "default instance with a {CacheTtl} TTL. Register the stream data services " +
                    "(AddCrateDbStreamDataRepository / AddStreamDataDatabase) to make the TTL configurable",
                    ArchiveCoverageCache.DefaultCacheTtl);
            }
        }

        _coverageCache = cache;
        return cache;
    }

    /// <summary>
    /// Drops every memoised coverage answer of <paramref name="tenantId"/> (AB#5157) after its
    /// stream data is gone. Null-tolerant: nothing to invalidate when no cache was ever wired.
    /// </summary>
    private void InvalidateArchiveCoverage(string tenantId)
    {
        try
        {
            var invalidator = _serviceProvider.GetService<IArchiveCoverageInvalidator>()
                              ?? (IArchiveCoverageInvalidator?)_fallbackCoverageCache;
            invalidator?.Invalidate(tenantId);
        }
        catch (Exception ex)
        {
            // Best-effort: the tenant is already gone; a stale memo expires with its TTL anyway.
            _logger.LogDebug(ex, "Failed to invalidate the archive coverage cache of tenant {TenantId}", tenantId);
        }
    }

    private IArchiveCoverageProvider? _coverageProvider;
    private bool _coverageProviderResolved;

    /// <inheritdoc />
    public IArchiveCoverageProvider? GetArchiveCoverageProvider()
    {
        if (_coverageProviderResolved)
        {
            return _coverageProvider;
        }

        var streamData = GetStreamDataRepository();
        if (streamData is null)
        {
            _coverageProviderResolved = true;
            return null;
        }

        _coverageProvider = new CachedArchiveCoverageProvider(TenantId, streamData, GetArchiveCoverageCache());
        _coverageProviderResolved = true;
        return _coverageProvider;
    }

    private IArchiveFamilyCoverageService? _familyCoverageService;
    private bool _familyCoverageServiceResolved;

    /// <inheritdoc />
    public IArchiveFamilyCoverageService? GetArchiveFamilyCoverageService()
    {
        if (_familyCoverageServiceResolved)
        {
            return _familyCoverageService;
        }

        var provider = GetArchiveCoverageProvider();
        var rollupStore = GetRollupArchiveRuntimeStore();
        if (provider is null || rollupStore is null)
        {
            _familyCoverageServiceResolved = true;
            return null;
        }

        _familyCoverageService = new ArchiveFamilyCoverageService(
            GetArchiveRuntimeStore(),
            rollupStore,
            new RollupDependencyGraph(rollupStore),
            provider);
        _familyCoverageServiceResolved = true;
        return _familyCoverageService;
    }

    private IRollupArchiveRuntimeStore? _rollupStore;

    /// <inheritdoc />
    public IRollupArchiveRuntimeStore? GetRollupArchiveRuntimeStore()
    {
        return _rollupStore ??= new MongoRollupArchiveRuntimeStore(GetTenantRepository());
    }

    private ITimeRangeArchiveRuntimeStore? _timeRangeStore;

    /// <inheritdoc />
    public ITimeRangeArchiveRuntimeStore? GetTimeRangeArchiveRuntimeStore()
    {
        return _timeRangeStore ??= new MongoTimeRangeArchiveRuntimeStore(GetTenantRepository());
    }

    private IArchiveRecomputeStateStore? _archiveRecomputeStateStore;

    /// <inheritdoc />
    public IArchiveRecomputeStateStore GetArchiveRecomputeStateStore()
    {
        return _archiveRecomputeStateStore ??= new MongoArchiveRecomputeStateStore(GetTenantRepository());
    }

    private IRecomputeJobStore? _recomputeJobStore;

    /// <inheritdoc />
    public IRecomputeJobStore GetRecomputeJobStore()
    {
        return _recomputeJobStore ??= new MongoRecomputeJobStore(GetTenantRepository());
    }

    private IRollupArchiveLifecycleService? _rollupLifecycleService;
    private bool _rollupLifecycleServiceResolved;

    /// <inheritdoc />
    public IRollupArchiveLifecycleService? GetRollupArchiveLifecycleService()
    {
        if (_rollupLifecycleServiceResolved)
        {
            return _rollupLifecycleService;
        }

        var rollupStore = GetRollupArchiveRuntimeStore();
        if (rollupStore is null)
        {
            _rollupLifecycleServiceResolved = true;
            return null;
        }

        // The create path resolves the source archive's TargetCkTypeId through the shared
        // CkArchive store. Always available — GetArchiveRuntimeStore is non-nullable.
        var archiveStore = GetArchiveRuntimeStore();

        var audit = _serviceProvider.GetService<IArchiveAuditTrail>()
                    ?? new LoggingArchiveAuditTrail(_loggerFactory.CreateLogger<LoggingArchiveAuditTrail>());
        _rollupLifecycleService = new RollupArchiveLifecycleService(
            TenantId,
            rollupStore,
            archiveStore,
            audit,
            _loggerFactory.CreateLogger<RollupArchiveLifecycleService>(),
            // AB#4184, Phase 6: the stream-data repository lets RewindWatermarkAsync clear recompute
            // generation pointers over the rewound range. Null when stream data is not enabled.
            GetStreamDataRepository());
        _rollupLifecycleServiceResolved = true;
        return _rollupLifecycleService;
    }

    private IRollupOrchestrator? _rollupOrchestrator;

    private static readonly RtCkId<CkTypeId> RollupArchiveRtCkTypeId =
        new("System.StreamData", "RollupArchive");

    /// <summary>
    /// The abstract archive base type; present exactly when the System.StreamData model is imported.
    /// Used as the tenant-level gate before enumerating archives (AB#4255).
    /// </summary>
    private static readonly RtCkId<CkTypeId> ArchiveRtCkTypeId =
        new("System.StreamData", "Archive");

    /// <inheritdoc />
    public IRollupOrchestrator? GetRollupOrchestrator()
    {
        if (_rollupOrchestrator != null)
        {
            return _rollupOrchestrator;
        }

        var streamData = GetStreamDataRepository();
        var rollupStore = GetRollupArchiveRuntimeStore();
        if (streamData is null || rollupStore is null)
        {
            // Service-level wiring is missing — orchestrator stays disabled for every tenant.
            return null;
        }

        // Tenant-level gate: the orchestrator's tick calls IRollupArchiveRuntimeStore.EnumerateAsync,
        // which delegates to GetRtEntitiesByTypeAsync<RtRollupArchive>(). That lookup throws
        // CkCacheException if the tenant has not imported the System.StreamData CK model
        // (i.e. the tenant has not opted into stream data). The cache check has to run again on
        // every call rather than being memoised because EnsureStreamDataCkModelIfEnabledAsync can
        // auto-import the model later in this same process — and at that point the next tick
        // should wire the orchestrator without requiring a restart.
        if (!_cacheService.TryGetRtCkType(TenantId, RollupArchiveRtCkTypeId, out _))
        {
            return null;
        }

        var audit = _serviceProvider.GetService<IArchiveAuditTrail>()
                    ?? new LoggingArchiveAuditTrail(_loggerFactory.CreateLogger<LoggingArchiveAuditTrail>());
        // AB#4306: opt-in provisional refresh of each rollup's current open bucket. Read from the
        // same RollupOrchestratorOptions the hosted service binds (StreamData:Rollup); default off.
        var refreshOpenBucket =
            _serviceProvider.GetService<IOptions<RollupOrchestratorOptions>>()?.Value.RefreshOpenBucket ?? false;
        _rollupOrchestrator = new RollupOrchestrator(
            TenantId,
            GetArchiveRuntimeStore(),
            rollupStore,
            streamData,
            audit,
            _loggerFactory.CreateLogger<RollupOrchestrator>(),
            refreshOpenBucket: refreshOpenBucket);
        return _rollupOrchestrator;
    }

    private IRecomputeOrchestrator? _recomputeOrchestrator;

    /// <inheritdoc />
    public IRecomputeOrchestrator? GetRecomputeOrchestrator()
    {
        if (_recomputeOrchestrator != null)
        {
            return _recomputeOrchestrator;
        }

        var streamData = GetStreamDataRepository();
        var rollupStore = GetRollupArchiveRuntimeStore();
        if (streamData is null || rollupStore is null)
        {
            return null;
        }

        // Same tenant-level gate as GetRollupOrchestrator: skip until the tenant has imported the
        // System.StreamData CK model (otherwise the stores' EnumerateAsync throws CkCacheException).
        if (!_cacheService.TryGetRtCkType(TenantId, RollupArchiveRtCkTypeId, out _))
        {
            return null;
        }

        // The CrateDB stream-data repository doubles as the recompute executor (it owns the wired
        // CrateDB clients). If a non-Crate repository is ever plugged in, recompute stays disabled.
        if (streamData is not IArchiveRecomputeExecutor executor)
        {
            return null;
        }

        var audit = _serviceProvider.GetService<IArchiveAuditTrail>()
                    ?? new LoggingArchiveAuditTrail(_loggerFactory.CreateLogger<LoggingArchiveAuditTrail>());

        // AB#4283: a decade-long recompute/backfill is split into bucket-aligned chunks, which bounds
        // the per-bucket aggregation statements and the duration of one chunk. The rows a chunk's
        // copy and sweep statements touch are bounded inside the executor, by row-counted slices
        // (AB#6283, StreamData:Recompute:SliceTargetRows) — the chunk size is not what keeps a
        // statement inside its time budget. Overridable via
        // OCTO_StreamData__RecomputeMaxBucketsPerChunk for tuning against a specific cluster.
        var maxBucketsPerChunk = ResolveRecomputeMaxBucketsPerChunk();

        _recomputeOrchestrator = new RecomputeOrchestrator(
            TenantId,
            GetArchiveRuntimeStore(),
            rollupStore,
            new RollupDependencyGraph(rollupStore),
            GetArchiveRecomputeStateStore(),
            GetRecomputeJobStore(),
            executor,
            // AB#4269: backfill resolves the source archive's earliest timestamp via the stream-data
            // repository (the same CrateDB instance the executor wraps), then recomputes [min, now).
            streamData,
            audit,
            _loggerFactory.CreateLogger<RecomputeOrchestrator>(),
            () => DateTime.UtcNow,
            // AB#9016: late-delivery debounce and the rtId cap (StreamData:Recompute:LateDataDebounce / MaxScopedRtIds).
            _serviceProvider.GetService<IOptions<RecomputeLateDataOptions>>()?.Value ?? new RecomputeLateDataOptions(),
            maxBucketsPerChunk,
            // AB#5157: a committed recompute changes what the rollup holds — drop its memoised coverage.
            coverageInvalidator: GetArchiveCoverageCache());
        return _recomputeOrchestrator;
    }

    /// <summary>
    /// Resolves the recompute chunk size (AB#4283). Honours the
    /// <c>OCTO_StreamData__RecomputeMaxBucketsPerChunk</c> environment override when it parses to a
    /// positive integer; otherwise falls back to <see cref="RecomputeOrchestrator.DefaultMaxBucketsPerChunk"/>.
    /// </summary>
    private int ResolveRecomputeMaxBucketsPerChunk()
    {
        var raw = Environment.GetEnvironmentVariable("OCTO_StreamData__RecomputeMaxBucketsPerChunk");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return RecomputeOrchestrator.DefaultMaxBucketsPerChunk;
    }

    #endregion Access management

    #region Configuration

    public async Task<TValueType?> GetConfigurationAsync<TValueType>(IOctoAdminSession adminSession, string key,
        TValueType? defaultValue) where
        TValueType
        : class
    {
        ArgumentValidation.ValidateString(nameof(key), key);
        var o = await GetConfigAsync(adminSession, key, defaultValue);

        return o;
    }

    public async Task<string?> GetConfigurationAsync(IOctoAdminSession adminSession, string key,
        string? defaultValue = null)
    {
        ArgumentValidation.ValidateString(nameof(key), key);
        return await GetConfigAsync(adminSession, key, defaultValue);
    }


    public async Task SetConfigurationAsync<TValueType>(IOctoAdminSession adminSession, string key, TValueType value)
        where TValueType : struct

    {
        ArgumentValidation.ValidateString(nameof(key), key);
        await SetConfigurationAsync(adminSession, key, (object)value);
    }

    public async Task SetConfigurationAsync(IOctoAdminSession adminSession, string key, string value)
    {
        ArgumentValidation.ValidateString(nameof(key), key);
        await SetConfigurationAsync(adminSession, key, (object)value);
    }

    public async Task SetConfigurationAsync(IOctoAdminSession adminSession, string key, object value)
    {
        ArgumentValidation.ValidateString(nameof(key), key);

        var tenantRepository = GetTenantRepositoryAsAdmin();

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenantConfiguration.RtWellKnownName), FieldFilterOperator.Equals, key);

        var resultSet = await ReadRegistryAsync(() =>
            tenantRepository.GetRtEntitiesByTypeAsync<RtTenantConfiguration>(adminSession, queryOptions));
        var configuration = resultSet.Items.FirstOrDefault();
        if (configuration == null)
        {
            configuration = new RtTenantConfiguration { RtWellKnownName = key, ConfigurationValue = value.Serialize() };
            await tenantRepository.InsertOneRtEntityAsync(adminSession, configuration);
        }
        else
        {
            configuration.ConfigurationValue = value.Serialize();
            await tenantRepository.ReplaceOneRtEntityByIdAsync(adminSession, configuration.RtId, configuration);
        }
    }

    public async Task DeleteConfigurationAsync(IOctoAdminSession adminSession, string key)
    {
        ArgumentValidation.ValidateString(nameof(key), key);

        var tenantRepository = GetTenantRepositoryAsAdmin();

        var fieldFilterCriteria = FieldFilterCriteria
            .Create()
            .FieldEquals(nameof(RtTenantConfiguration.RtWellKnownName), key);

        await tenantRepository.DeleteOneRtEntityAsync<RtTenantConfiguration>(adminSession, fieldFilterCriteria,
            DeleteOptions.Erase);
    }

    #endregion Configuration

    #region Construction Kits

    public Task ImportCkModelAsync(CkCompiledModelRoot ckCompiledModelRoot)
    {
        ArgumentNullException.ThrowIfNull(ckCompiledModelRoot);
        ArgumentNullException.ThrowIfNull(ckCompiledModelRoot.ModelId);

        // AB#9325: a caller-supplied compiled model never installs, replaces or downgrades a service-managed model
        // (System, System.*), whatever entry point queued it (bot ImportCk/ImportCkBatch jobs, a Hangfire job enqueued
        // before the asset repository's own refusal, any future producer of the bus commands). Refused before anything
        // is read or written. Service-managed models come only through the CkModelId overload (embedded/startup and
        // blueprint import, downgrade-guarded).
        if (ServiceManagedCkModels.IsServiceManaged(ckCompiledModelRoot.ModelId.Name))
        {
            _logger.LogWarning(
                "Refused caller import of service-managed CK model '{CkModelId}' into tenant '{TenantId}' ({Code}): " +
                "service-managed models are installed only by the platform services",
                ckCompiledModelRoot.ModelId, TenantId, ServiceManagedCkModels.RefusalCode);
            CkModelImportDiagnostics.RecordServiceManagedImportRefused();
            throw ServiceManagedCkModelImportRefusedException.Create(ckCompiledModelRoot.ModelId.FullName);
        }

        return ImportCompiledCkModelAsync(ckCompiledModelRoot);
    }

    /// <summary>
    ///     Test seam only (internal, never reachable from another assembly than the engine's tests): installs a compiled
    ///     service-managed model the way a service's embedded import would, without the AB#9325 refusal of the caller
    ///     overload. Tests use it to put a tenant on a specific System version.
    /// </summary>
    internal Task ImportServiceManagedCompiledCkModelForTestsAsync(CkCompiledModelRoot ckCompiledModelRoot) =>
        ImportCompiledCkModelAsync(ckCompiledModelRoot);

    private async Task ImportCompiledCkModelAsync(CkCompiledModelRoot ckCompiledModelRoot)
    {
        Guid correlationId = Guid.NewGuid();

        // Use the admin data source for the import flow: UpdateCollectionsAsync may need to run
        // `collMod` to reconcile the changeStreamPreAndPostImages option on existing collections,
        // which requires the `collMod` action — not granted to the tenant `readWrite` user.
        // This matches the pattern used by UpdateIndexesAsync (schema-level ops run as admin).
        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        var tenantDatabaseSourceIdentifier = new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId);

        // CK v2 F1.0-S1 (AB#5900, decision Q5): an explicit import of a model that is not service-managed may
        // downgrade — it is the operator's escape hatch — but it is never silent.
        var installedBefore =
            await EmbeddedCkModelImportGuard.FindInstalledAsync(repositoryDataSource, ckCompiledModelRoot.ModelId.Name);
        if (installedBefore != null && installedBefore.ModelId.Version.CompareTo(ckCompiledModelRoot.ModelId.Version) > 0)
        {
            _logger.LogWarning(
                "Explicit downgrade of CK model '{CkModelName}' in tenant '{TenantId}' from '{InstalledModelId}' to '{ImportedModelId}'",
                ckCompiledModelRoot.ModelId.Name, TenantId, installedBefore.ModelId, ckCompiledModelRoot.ModelId);
            CkModelImportDiagnostics.RecordExplicitDowngrade(ckCompiledModelRoot.ModelId.Name);
        }

        // Capture schema versions BEFORE importing (for migration detection)
        var schemaSnapshotCapturedAtUtc = DateTime.UtcNow;
        var previousSchemaVersions = await GetSchemaVersionsDirectAsync(tenantDatabaseSourceIdentifier);

        // Capture declared display rules BEFORE importing (for backfill sweep detection, AB#4812)
        var displayRulesBeforeImport = await GetDeclaredDisplayRulesDirectAsync(tenantDatabaseSourceIdentifier);

        // If the compiled model contains inline migration data, make it available
        // to the migration content provider so migrations can run without NuGet references
        CompiledModelCkMigrationContentProvider? compiledMigrationProvider = null;
        if (ckCompiledModelRoot.Migrations != null)
        {
            compiledMigrationProvider = _serviceProvider.GetService<CompiledModelCkMigrationContentProvider>();
            compiledMigrationProvider?.SetMigrationData(
                ckCompiledModelRoot.ModelId, ckCompiledModelRoot.Migrations);
        }

        try
        {
            _logger.LogInformation("Importing CK Model '{CkModelId}' into tenant '{TenantId}'",
                ckCompiledModelRoot.ModelId, TenantId);

            await _tenantNotifications.NotifyPreTenantUpdateAsync(TenantId, correlationId);

            try
            {
                await _ckModelRepositoryService.UpdateModelAsync(ckCompiledModelRoot,
                    tenantDatabaseSourceIdentifier);

                _logger.LogInformation("CK Model '{CkModelId}' imported into tenant '{TenantId}'",
                    ckCompiledModelRoot.ModelId, TenantId);

                // Run migrations after successful import
                await RunCkModelMigrationsForImportAsync(TenantId, ckCompiledModelRoot.ModelId,
                    previousSchemaVersions, schemaSnapshotCapturedAtUtc);

                // Invalidate cache so the next access triggers a fresh load with all currently-available models
                if (_cacheService.IsTenantLoaded(TenantId))
                {
                    _cacheService.Unload(TenantId);
                }

                // Enqueue backfill sweeps for types whose display rules changed (AB#4812)
                await EnqueueDisplayRuleSweepsAsync(displayRulesBeforeImport, tenantDatabaseSourceIdentifier);

                // CK v2 (review G3 E-M2): a model change may make a column of an active archive reach Hidden.
                await RevalidateArchiveAccessAsync();
            }
            catch (ModelValidationException ex)
            {
                // Re-throw for explicit imports (CLI / API). Unlike service startup (the CkModelId
                // overload below), this overload is called by the user and must report failures.
                _logger.LogError(
                    "Import of CK model '{CkModelId}' for tenant '{TenantId}' failed due to missing dependencies: {Message}",
                    ckCompiledModelRoot.ModelId, TenantId, ex.Message);
                throw;
            }

            // Only send the notification after a successful import (not in finally).
            // Sending this on failure would trigger other services to re-process unnecessarily,
            // potentially causing an import loop.
            await _tenantNotifications.NotifyPosTenantUpdateAsync(TenantId, correlationId);
        }
        finally
        {
            compiledMigrationProvider?.ClearMigrationData(ckCompiledModelRoot.ModelId);
        }
    }

    public async Task ImportCkModelAsync(CkModelId ckModelId, OperationResult operationResult)
    {
        Guid correlationId = Guid.NewGuid();

        // Use the admin data source for the import flow: UpdateCollectionsAsync may need to run
        // `collMod` to reconcile the changeStreamPreAndPostImages option on existing collections,
        // which requires the `collMod` action — not granted to the tenant `readWrite` user.
        // This matches the pattern used by UpdateIndexesAsync (schema-level ops run as admin).
        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(DatabaseName, TenantId);
        // GuardAgainstDowngrade: ExecuteImport repeats the by-name decision under the import lock (G-H1).
        var tenantDatabaseSourceIdentifier = new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId,
            GuardAgainstDowngrade: true);

        // CK v2 F1.0-S1 (AB#5900): this overload is the embedded/startup import of every service, so it never
        // replaces a newer installed version (by name). A skip sends no notification and runs no migration.
        var (decision, installed) =
            await EmbeddedCkModelImportGuard.EvaluateAsync(repositoryDataSource, ckModelId, TenantId, _logger);
        if (decision != EmbeddedImportDecision.Import)
        {
            if (decision != EmbeddedImportDecision.AlreadyInstalled)
            {
                operationResult.AddMessage(EmbeddedCkModelImportGuard.SkipWarning(ckModelId, installed!));
            }

            // AB#8667: another service may have installed this version after our cache was loaded.
            UnloadCkCacheIfItLacks(TenantId, installed);

            if (installed!.ModelState == ModelState.ResolveFailed)
            {
                // G-M1: before F1.0 a restart re-imported a ResolveFailed model of the service's own version, which
                // healed it once its dependencies were satisfiable. The guard no longer re-imports, so re-validate
                // here (no import) — otherwise the model waits for an unrelated import, possibly for weeks.
                await RevalidateAsync(tenantDatabaseSourceIdentifier);
            }
            else if (decision == EmbeddedImportDecision.AlreadyInstalled)
            {
                // Even though the model is already imported, check for pending migrations.
                // A previous migration attempt may have failed, leaving the MigrationHistory
                // at an older version while the CkModel schema is already at the target version.
                await RetryPendingMigrationsAsync(ckModelId);
            }

            return;
        }

        // Loaded and dependency-checked BEFORE the Pre notification (G-L1): a missing dependency is the expected
        // transient case of a parallel startup and must not leave an unpaired Pre notification behind.
        var ckCompiledModelRoot =
            await _catalogService.GetAsync(ckModelId, operationResult);

        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            throw TenantException.ErrorDuringSystemModelLoad(operationResult);
        }

        if (ckCompiledModelRoot == null)
        {
            throw TenantException.ModelNotFoundInACatalog(ckModelId);
        }

        // Range-retaining models are checked against their ranges (+ floor), classic models against their exact
        // pins — the same requirements the resolver uses (CkCompiledModelRoot.GetResolutionRanges).
        var missingDependencies = new List<CkModelIdVersionRange>();
        foreach (var requirement in ckCompiledModelRoot.GetResolutionRanges())
        {
            if (!(await _ckModelRepositoryService.IsExistingAsync(requirement, tenantDatabaseSourceIdentifier)).Exists)
            {
                missingDependencies.Add(requirement);
            }
        }

        if (missingDependencies.Count > 0)
        {
            LogSkippedForMissingDependencies(ckModelId, string.Join(", ", missingDependencies));
            return;
        }

        // Capture schema versions BEFORE importing (for migration detection)
        var schemaSnapshotCapturedAtUtc = DateTime.UtcNow;
        var previousSchemaVersions = await GetSchemaVersionsDirectAsync(tenantDatabaseSourceIdentifier);

        // Capture declared display rules BEFORE importing (for backfill sweep detection, AB#4812)
        var displayRulesBeforeImport = await GetDeclaredDisplayRulesDirectAsync(tenantDatabaseSourceIdentifier);

        _logger.LogInformation("Importing CK Model '{CkModelId}' into tenant '{TenantId}'", ckModelId, TenantId);

        await _tenantNotifications.NotifyPreTenantUpdateAsync(TenantId, correlationId);

        try
        {
            await _ckModelRepositoryService.UpdateModelAsync(ckCompiledModelRoot, tenantDatabaseSourceIdentifier);

            if (tenantDatabaseSourceIdentifier.ImportOutcome.SkippedUnderLock)
            {
                // Another service installed this or a newer version while we waited for the lock (G-H1).
                var installedNow = await EmbeddedCkModelImportGuard.FindInstalledAsync(repositoryDataSource,
                    ckModelId.Name);
                if (installedNow != null && installedNow.ModelId != ckModelId)
                {
                    operationResult.AddMessage(EmbeddedCkModelImportGuard.SkipWarning(ckModelId, installedNow));
                }

                // Pair the Pre notification; nothing was imported here, so no migration. The cache may still have
                // been loaded before the other service's import, and its Pos notification can arrive before this
                // process listens to the bus (AB#8667) - drop a cache that does not hold the installed version.
                UnloadCkCacheIfItLacks(TenantId, installedNow);
                await _tenantNotifications.NotifyPosTenantUpdateAsync(TenantId, correlationId);
                return;
            }

            _logger.LogInformation("CK Model '{CkModelId}' imported into tenant '{TenantId}'", ckModelId, TenantId);

            // Run migrations after successful import
            await RunCkModelMigrationsForImportAsync(TenantId, ckModelId, previousSchemaVersions,
                schemaSnapshotCapturedAtUtc);

            // Invalidate cache so the next access triggers a fresh load with all currently-available models
            if (_cacheService.IsTenantLoaded(TenantId))
            {
                _cacheService.Unload(TenantId);
            }

            // Enqueue backfill sweeps for types whose display rules changed (AB#4812)
            await EnqueueDisplayRuleSweepsAsync(displayRulesBeforeImport, tenantDatabaseSourceIdentifier);

            // CK v2 (review G3 E-M2): a model change may make a column of an active archive reach Hidden.
            await RevalidateArchiveAccessAsync();
        }
        catch (ModelValidationException ex)
        {
            // Dependencies were checked above; this is a validation failure of the model itself or a dependency
            // that disappeared in between. Not added to operationResult as an error (transient during startup).
            // No post-update notification (AB#5900): nothing was imported, and announcing a failed import made
            // every service — this one included — re-run its tenant setup, an import ping-pong. The unpaired Pre
            // is the accepted cost of this rare path.
            LogSkippedForMissingDependencies(ckModelId, ex.Message);
            return;
        }

        // Only send the notification after a successful import (not in finally).
        // Sending this on failure would trigger other services to re-process unnecessarily,
        // potentially causing an import loop.
        await _tenantNotifications.NotifyPosTenantUpdateAsync(TenantId, correlationId);
    }

    private void LogSkippedForMissingDependencies(CkModelId ckModelId, string details)
    {
        // Gracefully handle missing dependencies - this can happen when services start
        // in parallel and a dependent CK model is still being imported by another service.
        // A RabbitMQ tenant update notification will be sent when the dependency is ready,
        // allowing this import to succeed on the next attempt.
        _logger.LogWarning(
            "Skipping CK model '{CkModelId}' import for tenant '{TenantId}' due to missing dependencies: {Message}. " +
            "This import will be retried when the dependent CK model becomes available.",
            ckModelId, TenantId, details);
    }

    /// <summary>
    ///     AB#8667: an embedded import that installs nothing (the version is already there, a newer one is, or another
    ///     service installed it while this one waited for the import lock) left a loaded CK cache alone - but at
    ///     service start that cache is often loaded <em>before</em> another service's import of the same model, and
    ///     that service's <c>PosUpdateTenant</c> is published before this process listens to the bus, so nothing
    ///     ever unloads it. The cache (and the GraphQL schema built from it) then misses the new types until a manual
    ///     ClearCache. Unloads the cache only when it lacks the installed <c>Available</c> version - an in-memory
    ///     check, so tenants whose models did not change keep their cache and pay nothing.
    /// </summary>
    private void UnloadCkCacheIfItLacks(string tenantId, InstalledCkModel? installed)
    {
        if (installed is { ModelState: ModelState.Available })
        {
            UnloadCkCacheIfItLacks(tenantId, installed.ModelId);
        }
    }

    /// <inheritdoc cref="UnloadCkCacheIfItLacks(string, InstalledCkModel?)" />
    private void UnloadCkCacheIfItLacks(string tenantId, CkModelId? installedModelId)
    {
        if (installedModelId == null || !_cacheService.IsTenantLoaded(tenantId))
        {
            return;
        }

        try
        {
            if (_cacheService.GetCkModelIds(tenantId).Contains(installedModelId))
            {
                return;
            }

            _logger.LogInformation(
                "CK cache of tenant '{TenantId}' does not hold the installed CK model '{CkModelId}' (imported by another " +
                "service after the cache was loaded); unloading it (AB#8667)", tenantId, installedModelId);
            _cacheService.Unload(tenantId);
        }
        catch (CkCacheException)
        {
            // Unloaded concurrently (or created but not yet filled): the next access loads it fresh either way.
        }
    }

    /// <summary>
    ///     CK v2 F1.0-S2 (AB#5901, G-M1): re-validates the tenant's models without an import. When a model recovers,
    ///     the CK cache is unloaded and a Pre/Post tenant-update pair is sent (other services reload their caches).
    ///     Nothing is sent when nothing changed, so a model that keeps failing cannot start a notification loop.
    /// </summary>
    private async Task RevalidateAsync(TenantDatabaseSourceIdentifier sourceIdentifier)
    {
        var recovered = await _ckModelRepositoryService.RevalidateAsync(sourceIdentifier);
        if (recovered.Count == 0)
        {
            return;
        }

        if (_cacheService.IsTenantLoaded(TenantId))
        {
            _cacheService.Unload(TenantId);
        }

        // A recovered model is back in the cache: its archives are checked like after an import (E-M2).
        await RevalidateArchiveAccessAsync();

        var correlationId = Guid.NewGuid();
        await _tenantNotifications.NotifyPreTenantUpdateAsync(TenantId, correlationId);
        await _tenantNotifications.NotifyPosTenantUpdateAsync(TenantId, correlationId);
    }

    /// <summary>
    ///     CK v2 (engine F1.2-S2, review G3 E-M2): after a CK model import or a re-validation that changed the model
    ///     set, every ACTIVE archive of the tenant is re-checked with <c>IArchiveLifecycleService.RevalidateAccessAsync</c>
    ///     — an archive whose column now reaches a Hidden attribute goes <c>Failed</c> and stops ingesting. Activation
    ///     already refuses such columns; this covers a model change after activation. Best-effort: a failure here is
    ///     logged as ERROR and does not fail the import that already succeeded. Skipped when the tenant has stream data
    ///     disabled, no stream-data repository is registered or the System.StreamData model is not installed.
    ///     Public through <see cref="ITenantContext.RevalidateArchiveAccessAsync" /> (AB#6247): the stream-data services run
    ///     it on <c>PosUpdateTenant</c> for model imports of other services.
    /// </summary>
    public async Task RevalidateArchiveAccessAsync()
    {
        try
        {
            var lifecycleService = GetArchiveLifecycleService();
            if (lifecycleService == null || !await IsStreamDataEnabledAsync())
            {
                return;
            }

            // The import unloaded the cache; the access check reads the CK graph of the new model set.
            await LoadCacheForTenantAsync();
            if (!_cacheService.TryGetRtCkType(TenantId, ArchiveRtCkTypeId, out _))
            {
                return;
            }

            var activated = new List<OctoObjectId>();
            await foreach (var archive in GetArchiveRuntimeStore().EnumerateAsync())
            {
                // AB#6247: an archive Failed on Hidden columns is re-checked too, so a later model change that makes more
                // of its columns Hidden extends the recorded list (the read paths hide all of them).
                if (archive.Status == CkArchiveStatus.Activated || archive.IsFailedOnHiddenColumns)
                {
                    activated.Add(archive.RtId);
                }
            }

            foreach (var archiveRtId in activated)
            {
                await lifecycleService.RevalidateAccessAsync(archiveRtId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Re-checking the archives of tenant '{TenantId}' against Hidden attributes failed after a CK model change",
                TenantId);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsCkModelSatisfiedAsync(CkModelId minimumModelId)
    {
        var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);

        var r = await _ckModelRepositoryService.IsExistingAsync(
            new CkModelIdVersionRange(minimumModelId.Name, minimumModelId.Version.ToString()),
            new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId));
        return r.Exists;
    }

    /// <inheritdoc />
    public async Task<CkUpgradeGuardResult> EvaluateCkUpdateAsync(IReadOnlyCollection<CkCompiledModelRoot> updateSet,
        IReadOnlyCollection<CkModelId>? availableDependentVersions = null,
        CancellationToken cancellationToken = default)
    {
        // Read-only: the tenant's own (non-admin) data source, no import lock, no session transaction.
        var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);
        return await _serviceProvider.GetRequiredService<ITenantUpgradeGuard>().EvaluateAsync(
            new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId), updateSet,
            availableDependentVersions, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CkUpgradeGuardResult> EvaluateExplicitCkImportAsync(
        IReadOnlyCollection<CkCompiledModelRoot> updateSet, IReadOnlyCollection<CkModelId>? availableDependentVersions = null,
        CancellationToken cancellationToken = default)
    {
        var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);
        return await _serviceProvider.GetRequiredService<ITenantUpgradeGuard>().EvaluateAsync(
            new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId), updateSet,
            availableDependentVersions, cancellationToken, includeServiceManagedModels: true);
    }

    public async Task<OperationResult> ValidateCkModelAsync(CkCompiledModelRoot ckCompiledModelRoot)
    {
        ArgumentNullException.ThrowIfNull(ckCompiledModelRoot);

        // AB#8492: read-only, so the tenant data source (not the admin one the import needs for collMod).
        var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);
        var operationResult = new OperationResult();
        await _ckModelRepositoryService.ValidateModelAsync(ckCompiledModelRoot, operationResult,
            new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId));
        return operationResult;
    }

    public async Task<bool> IsCkModelExistingAsync(CkModelId ckModelId)
    {
        var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);

        var r = await _ckModelRepositoryService.IsExistingAsync(
            ckModelId.ToVersionRange(),
            new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId));
        return r.Exists;
    }

    public async Task CustomizeCkEnumAsync(CkId<CkEnumId> ckEnumId, ICollection<CkEnumUpdate> ckEnumUpdates,
        CancellationToken? cancellationToken = null)
    {
        Guid correlationId = Guid.NewGuid();

        try
        {
            var repositoryDataSource = CreateRepositoryDataSource(DatabaseName);

            await _tenantNotifications.NotifyPreTenantUpdateAsync(TenantId, correlationId);
            await _ckModelRepositoryService.CustomizeCkEnumAsync(
                ckEnumId,
                ckEnumUpdates, new TenantDatabaseSourceIdentifier(null, repositoryDataSource, TenantId), cancellationToken);
        }
        finally
        {
            await _tenantNotifications.NotifyPosTenantUpdateAsync(TenantId, correlationId);
        }
    }

    #endregion

    #region Private methods

    private ITenantRepository GetTenantRepository(string tenantId, string databaseName, bool maintenance = false)
    {
        var repositoryDataSource = CreateRepositoryDataSource(databaseName);

        var tenantRepository = new TenantRepository(tenantId, _metricsContext, _cacheService, _modelLoaderService,
            repositoryDataSource,
            maintenance ? _bulkRtMutation : _syncOriginGuardedBulkRtMutation,
            _serviceProvider.GetService<IDataSecurityFilterFactory>(),
            _serviceProvider.GetService<IDataPermissionResolver>(),
            GetRepositoryAuditEventSink(),
            _loggerFactory.CreateLogger<TenantRepository>(),
            _serviceProvider.GetService<RuntimeQueryTimeLimitSettings>(),
            _serviceProvider.GetService<RuntimeReadGuard>());
        return tenantRepository;
    }

    private ITenantRepository GetTenantRepositoryAsAdmin(string tenantId, string databaseName)
    {
        var repositoryDataSource = CreateRepositoryDataSourceAsAdmin(databaseName, tenantId);

        var tenantRepository = new TenantRepository(tenantId, _metricsContext, _cacheService, _modelLoaderService,
            repositoryDataSource,
            _syncOriginGuardedBulkRtMutation,
            _serviceProvider.GetService<IDataSecurityFilterFactory>(),
            _serviceProvider.GetService<IDataPermissionResolver>(),
            GetRepositoryAuditEventSink(),
            _loggerFactory.CreateLogger<TenantRepository>(),
            _serviceProvider.GetService<RuntimeQueryTimeLimitSettings>(),
            _serviceProvider.GetService<RuntimeReadGuard>());
        return tenantRepository;
    }

    /// <summary>
    ///     The audit sink of the tenant repositories: the engine's <see cref="AggregatingAuditEventSink" /> around the
    ///     host's sink (AB#7279), so AuditOnly violations published per repository call are aggregated per (tenant,
    ///     subject, type, action); events without an aggregation key pass through unchanged. Falls back to the plain
    ///     sink for hosts that register the engine without it.
    /// </summary>
    private IAuditEventSink? GetRepositoryAuditEventSink()
    {
        return _serviceProvider.GetService<AggregatingAuditEventSink>() ??
               _serviceProvider.GetService<IAuditEventSink>();
    }

    private IMongoDbRepositoryDataSource CreateRepositoryDataSource(string databaseName)
    {
        return new MongoDbRepositoryDataSource(_loggerFactory.CreateLogger<MongoDbRepositoryDataSource>(),
            _serviceProvider.GetRequiredService<IUserRepositoryAccess>(), databaseName, TenantId, _cacheService);
    }

    protected IMongoDbRepositoryDataSource CreateRepositoryDataSourceAsAdmin(string databaseName, string tenantId)
    {
        return new MongoDbRepositoryDataSource(_loggerFactory.CreateLogger<MongoDbRepositoryDataSource>(),
            _adminRepositoryClient, databaseName, tenantId, _cacheService);
    }

    /// <summary>
    ///     Looks a tenant up in THIS context's own registry, i.e. among the caller's direct children.
    ///     The counterpart <see cref="GetRtSystemTenantAsync" /> searches the platform-wide registry -
    ///     the two must never be swapped (AB#4763).
    /// </summary>
    private async Task<RtTenant?> GetRtTenantAsync(IOctoAdminSession adminSession,
        string tenantId)
    {
        var tenantRepository = GetTenantRepositoryAsAdmin();

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, tenantId.NormalizeString());

        var resultSet = await ReadRegistryAsync(() =>
            tenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
        return FirstAndWarnOnDuplicates(resultSet, $"tenant id '{tenantId.NormalizeString()}'",
            $"the registry of tenant '{TenantId}'");
    }

    /// <summary>
    ///     Runs an engine-internal registry or configuration lookup (filtered by an id, no take) outside the runtime
    ///     read guard's attribution: such a lookup runs inside a node when a node reads another tenant, and must not
    ///     be reported as that node's unbounded read nor use up its one report per execution. The
    ///     whole-registry walks of the engine (the stale-row purge on tenant create, the registry-row lookup and the
    ///     system reconcile walk) run here too, so they raise no unknown-caller warning. Only these
    ///     lookups are suppressed, never a node's own read.
    /// </summary>
    private protected static async Task<TResult> ReadRegistryAsync<TResult>(Func<Task<TResult>> lookup)
    {
        using (RuntimeReadScope.Suppress())
        {
            return await lookup().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Looks a tenant up in the PLATFORM-WIDE registry held by the system tenant. This is the
    ///     authority for tenant-id uniqueness; the subtree-local counterpart is
    ///     <see cref="GetRtTenantAsync" />.
    /// </summary>
    /// <remarks>
    ///     This used to be a verbatim copy of <see cref="GetRtTenantAsync" /> and therefore queried the
    ///     current tenant's own database, which made the "global" uniqueness check blind to everything
    ///     outside the caller's own children (AB#4763). Passing this context's admin session to a
    ///     repository on the system database is safe: <see cref="CreateRepositoryDataSourceAsAdmin" />
    ///     reuses this context's admin client and only re-targets the database name, exactly like the
    ///     registry insert and delete already do.
    /// </remarks>
    private async Task<RtTenant?> GetRtSystemTenantAsync(IOctoAdminSession adminSession,
        string tenantId)
    {
        var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, tenantId.NormalizeString());

        var resultSet = await ReadRegistryAsync(() =>
            systemTenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
        return FirstAndWarnOnDuplicates(resultSet, $"tenant id '{tenantId.NormalizeString()}'",
            "the system tenant registry");
    }

    /// <summary>
    ///     Finds the tenant that the platform-wide registry maps to a database name, so a database
    ///     already claimed by another tenant cannot be claimed a second time (AB#4763).
    /// </summary>
    protected async Task<RtTenant?> GetRtSystemTenantByDatabaseNameAsync(IOctoAdminSession adminSession,
        string normalizedDatabaseName)
    {
        var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenant.DatabaseName), FieldFilterOperator.Equals, normalizedDatabaseName);

        var resultSet = await ReadRegistryAsync(() =>
            systemTenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession, queryOptions));
        return FirstAndWarnOnDuplicates(resultSet, $"database name '{normalizedDatabaseName}'",
            "the system tenant registry");
    }

    /// <summary>
    ///     Returns the first match and warns when the lookup was ambiguous.
    /// </summary>
    /// <remarks>
    ///     Deliberately does NOT impose a sort order. Which row wins decides which database a tenant
    ///     resolves to and which database a delete drops, so ordering rows that were already ambiguous
    ///     could silently move a live tenant onto a different database. Duplicates are typically a
    ///     leftover of AB#4763; the namespace gate no longer lets them through, but nothing at the
    ///     database level enforces uniqueness (the Tenant CK type's TenantId index is NOT unique), so
    ///     two creates racing through the gate in separate transactions can still both commit.
    ///     Surfacing duplicates so an operator can clean them up is the useful behaviour, changing
    ///     resolution underneath a running tenant is not.
    /// </remarks>
    private RtTenant? FirstAndWarnOnDuplicates(IResultSet<RtTenant> resultSet, string lookupDescription,
        string registryDescription)
    {
        var matches = resultSet.Items.ToList();
        if (matches.Count > 1)
        {
            _logger.LogWarning(
                "Ambiguous tenant lookup for {Lookup} in {Registry}: {Count} records match, mapped to databases " +
                "[{DatabaseNames}]. This is corruption (typically an AB#4763 leftover, or two creates that raced " +
                "the namespace gate) and must be cleaned up manually; resolution is left unchanged and picks an " +
                "arbitrary one.",
                lookupDescription, registryDescription, matches.Count,
                string.Join(", ", matches.Select(m => m.DatabaseName)));
        }

        return matches.FirstOrDefault();
    }

    protected async Task<bool> IsDatabaseExistingAsync(string databaseName)
    {
        return await _adminRepositoryClient.IsRepositoryExistingAsync(databaseName);
    }

    private async Task<TType?> GetConfigAsync<TType>(IOctoSession systemSession, string key, TType? defaultValue)
    {
        var tenantRepository = GetTenantRepositoryAsAdmin();

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenantConfiguration.RtWellKnownName), FieldFilterOperator.Equals, key);

        var resultSet = await ReadRegistryAsync(() =>
            tenantRepository.GetRtEntitiesByTypeAsync<RtTenantConfiguration>(systemSession, queryOptions));
        var configuration = resultSet.Items.FirstOrDefault();
        if (configuration == null || configuration.ConfigurationValue == null)
        {
            return defaultValue;
        }

        var result = configuration.ConfigurationValue.Deserialize<TType>();
        return result;
    }

    #endregion Private methods
}
