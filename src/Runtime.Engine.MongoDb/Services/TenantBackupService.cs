using System.Runtime.CompilerServices;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

/// <summary>
/// Service for backing up and restoring tenants with lifecycle management.
/// Handles orchestration of tenant detachment/attachment and database backup/restore operations.
/// </summary>
internal class TenantBackupService(
    ISystemContext systemContext,
    IRepositoryOpsService repositoryOpsService,
    ILogger<TenantBackupService> logger,
    TenantOwnershipStore tenantOwnershipStore,
    TenantDatabaseRegistrationLookup registrationLookup,
    SystemDatabaseMarkerStore systemDatabaseMarkerStore,
    RestoreSystemModelGuard systemModelGuard,
    RestoredTenantSanitizer restoredTenantSanitizer,
    ITenantLifecycleStore? tenantLifecycleStore = null,
    IOptions<OctoSystemConfiguration>? systemConfiguration = null) : ITenantBackupService
{
    /// <inheritdoc />
    public async Task<CommandResult> BackupTenantAsync(string tenantId, string archiveFilePath,
        bool detachTenant = false, TimeSpan? timeout = null, CancellationToken? cancellationToken = null)
    {
        // Outside the try: a dump that throws after a committed detach whose notification failed must still name the
        // recovery in its failure result.
        string? deleteNotificationWarning = null;
        try
        {
            logger.LogInformation("Starting backup for tenant '{TenantId}' to archive '{ArchiveFilePath}'",
                tenantId, archiveFilePath);

            // Verify system tenant exists
            if (!await systemContext.IsSystemTenantExistingAsync())
            {
                var errorMessage = "System tenant does not exist";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // Find the tenant context
            var tenantContext = await systemContext.TryFindTenantContextAsync(tenantId);
            if (tenantContext == null)
            {
                var errorMessage = $"Tenant '{tenantId}' not found";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // Optionally detach tenant before backup
            if (detachTenant)
            {
                logger.LogInformation("Detaching tenant '{TenantId}' before backup", tenantId);
                // The tenant-deleted notification is published here, after the commit: the services tear the tenant
                // down when they receive it, so it must not go out while the detach can still roll back.
                using var session = await systemContext.GetAdminSessionAsync();
                using var notification = TenantNotificationScope.Begin(session);
                session.StartTransaction();
                await systemContext.DetachChildTenantAsync(session, tenantId);
                await session.CommitTransactionAsync();
                logger.LogInformation("Tenant '{TenantId}' detached successfully", tenantId);
                deleteNotificationWarning = await PublishTenantDeletedAsync(notification, tenantId, "detached");
            }

            // Perform the backup
            logger.LogInformation("Executing mongodump for database '{DatabaseName}'",
                tenantContext.DatabaseName);
            var dumpOptions = MongoDumpOptions.ForTenantArchive(tenantContext.DatabaseName, archiveFilePath);
            var result = await repositoryOpsService.ExecuteMongoDumpAsync(dumpOptions, timeout, cancellationToken);

            if (result.Success)
            {
                logger.LogInformation(
                    "Backup completed successfully for tenant '{TenantId}' to '{ArchiveFilePath}'",
                    tenantId, archiveFilePath);
            }
            else
            {
                logger.LogError("Backup failed for tenant '{TenantId}': {Error}", tenantId, result.Error);
            }

            AppendWarning(result, deleteNotificationWarning);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during backup of tenant '{TenantId}'", tenantId);
            var failure = CommandResult.Failure($"Exception during backup: {ex.Message}");
            AppendWarning(failure, deleteNotificationWarning);
            return failure;
        }
    }

    /// <inheritdoc />
    public async Task<CommandResult> CloneTenantToTempAsync(string sourceTenantId, string tempTenantId,
        string tempDatabaseName, TimeSpan? timeout = null, CancellationToken? cancellationToken = null)
    {
        // The intermediate archive lands in the per-process temp dir under a unique-per-call
        // file name. Path.GetTempFileName creates an empty file as a side-effect (atomic
        // O_CREAT|O_EXCL) — we then overwrite that file with the mongodump archive.
        // Cleanup runs in finally so a failed clone doesn't leak the archive.
        var tempArchive = Path.GetTempFileName();
        try
        {
            logger.LogInformation(
                "Cloning tenant '{SourceTenantId}' to temp tenant '{TempTenantId}' (database '{TempDatabaseName}', staging archive '{Archive}')",
                sourceTenantId, tempTenantId, tempDatabaseName, tempArchive);

            // Look up the source DB name — RestoreTenantAsync uses it for the
            // mongorestore --nsFrom/--nsTo namespace mapping when target DB name differs.
            var sourceContext = await systemContext.TryFindTenantContextAsync(sourceTenantId);
            if (sourceContext == null)
            {
                return CommandResult.Failure($"Source tenant '{sourceTenantId}' not found.");
            }
            var sourceDatabaseName = sourceContext.DatabaseName;

            var backupResult = await BackupTenantAsync(sourceTenantId, tempArchive,
                detachTenant: false, timeout, cancellationToken);
            if (!backupResult.Success)
            {
                return CommandResult.Failure(
                    $"Clone failed at backup step for source tenant '{sourceTenantId}': {backupResult.Error}");
            }

            var restoreResult = await RestoreTenantAsync(tempTenantId, tempDatabaseName, tempArchive,
                sourceDatabaseName, dropExistingTenant: false, attachTenant: true, timeout, cancellationToken,
                keepIdentity: true);
            if (!restoreResult.Success)
            {
                return CommandResult.Failure(
                    $"Clone failed at restore step (temp tenant '{tempTenantId}'): {restoreResult.Error}");
            }

            logger.LogInformation(
                "Clone of tenant '{SourceTenantId}' to '{TempTenantId}' complete",
                sourceTenantId, tempTenantId);
            return new CommandResult
            {
                Success = true, ExitCode = 0,
                TenantCreatedNotificationFailed = restoreResult.TenantCreatedNotificationFailed,
                IdentityHandling = restoreResult.IdentityHandling,
                Output = restoreResult.TenantCreatedNotificationFailed ? restoreResult.Output : string.Empty
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Error cloning tenant '{SourceTenantId}' to '{TempTenantId}'", sourceTenantId, tempTenantId);
            return CommandResult.Failure($"Exception during clone: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempArchive))
                {
                    File.Delete(tempArchive);
                }
            }
            catch (Exception cleanupEx)
            {
                logger.LogWarning(cleanupEx,
                    "Failed to delete intermediate clone archive '{Archive}' — manual cleanup may be required",
                    tempArchive);
            }
        }
    }

    /// <inheritdoc />
    public async Task<CommandResult> RestoreTenantAsync(string tenantId, string databaseName,
        string archiveFilePath, string? sourceDatabaseName = null, bool dropExistingTenant = true,
        bool attachTenant = true, TimeSpan? timeout = null, CancellationToken? cancellationToken = null,
        bool overrideForeignOwnership = false, bool keepIdentity = false)
    {
        try
        {
            logger.LogInformation(
                "Starting restore for tenant '{TenantId}' from archive '{ArchiveFilePath}' to database '{DatabaseName}'",
                tenantId, archiveFilePath, databaseName);

            // Verify system tenant exists
            if (!await systemContext.IsSystemTenantExistingAsync())
            {
                var errorMessage = "System tenant does not exist";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // Check if archive file exists and has content
            if (!File.Exists(archiveFilePath))
            {
                var errorMessage = $"Archive file not found: {archiveFilePath}";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            var archiveFileInfo = new FileInfo(archiveFilePath);
            if (archiveFileInfo.Length == 0)
            {
                var errorMessage =
                    $"Archive file is empty (0 bytes): {archiveFilePath}. The upload may not have completed successfully.";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // The restore runs mongorestore --drop against the operator-supplied database name. The
            // registry check further down cannot protect the system database (the system tenant has
            // no RtTenant self-record — the same blind spot the namespace gate covers via the
            // configuration, AB#4762) nor MongoDB's own databases, so both are refused explicitly
            // here — and BEFORE the dropExistingTenant block, which is itself destructive.
            var normalizedTargetDatabaseName = databaseName.Trim();
            if (string.Equals(normalizedTargetDatabaseName, systemContext.DatabaseName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return CommandResult.Failure(RefuseRestore(tenantId, normalizedTargetDatabaseName,
                    "it is the system database of this instance; the restore would overwrite the entire platform"));
            }

            if (string.Equals(normalizedTargetDatabaseName, "admin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedTargetDatabaseName, "local", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedTargetDatabaseName, "config", StringComparison.OrdinalIgnoreCase))
            {
                var errorMessage =
                    $"Database '{databaseName}' is reserved by MongoDB itself and can never be a tenant " +
                    $"database. Refusing to restore tenant '{tenantId}' into it.";
                logger.LogError("Restore failed for tenant '{TenantId}': {ErrorMessage}", tenantId, errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // AB#8672: the checks above and the registry check further down only know THIS instance. On a
            // shared MongoDB server the target can belong to another OctoMesh instance (different
            // SystemDatabaseName, Epic AB#4944), and mongorestore --drop would destroy it before the attach
            // guard (AB#4945) refuses the result. Runs before the dropExistingTenant block, which is itself
            // destructive.
            var (foreignOwnershipRefusal, approvedForeignMarker) = await CheckForeignOwnershipAsync(tenantId,
                normalizedTargetDatabaseName, overrideForeignOwnership, attachTenant,
                cancellationToken ?? CancellationToken.None);
            if (foreignOwnershipRefusal != null)
            {
                return CommandResult.Failure(foreignOwnershipRefusal);
            }

            var (prefixRefusal, prefixExemptName) = await CheckTenantDatabasePrefixAsync(tenantId, normalizedTargetDatabaseName);
            using var prefixExemption = prefixExemptName != null ? TenantDatabasePrefixExemption.Begin(prefixExemptName) : null;
            if (prefixRefusal != null)
            {
                return CommandResult.Failure(prefixRefusal);
            }

            // AB#4829: the restore mongorestores into an UNREGISTERED database first and attaches
            // only afterwards — so a restore that targets the tenant id or database name of a tenant
            // deleted moments ago races the delete settle sweep, which sees "registry absent +
            // database exists + no owner" and would drop the restore mid-flight. Refuse while the
            // Deleting tombstone stands; the sweep clears it within roughly two minutes.
            if (tenantLifecycleStore is not null)
            {
                var normalizedTenantId = tenantId.NormalizeString();
                var lifecycleRecords = await tenantLifecycleStore
                    .ListAsync(cancellationToken ?? CancellationToken.None);
                var settling = lifecycleRecords.FirstOrDefault(r =>
                    r.State == TenantLifecycleState.Deleting
                    && (r.TenantId == normalizedTenantId
                        || string.Equals(r.DatabaseName, normalizedTargetDatabaseName,
                            StringComparison.OrdinalIgnoreCase)));
                if (settling is not null)
                {
                    var errorMessage =
                        $"A deletion involving tenant '{settling.TenantId}' (database " +
                        $"'{settling.DatabaseName}') is still settling. Refusing to restore into its " +
                        "namespace until the settle sweep has completed the delete; retry in a couple " +
                        "of minutes.";
                    logger.LogError("Restore failed for tenant '{TenantId}': {ErrorMessage}", tenantId,
                        errorMessage);
                    return CommandResult.Failure(errorMessage);
                }
            }

            // AB#4367: determine the archive's source database(s) from its prelude so a restore
            // under a different database name gets the namespace mapping instead of silently
            // restoring nothing. Runs before the drop block so a doomed restore never destroys
            // an existing target tenant.
            var detectedDatabases = MongoArchivePreludeReader.TryReadSourceDatabases(archiveFilePath);
            var effectiveSourceDatabaseName = sourceDatabaseName;
            if (!string.IsNullOrEmpty(sourceDatabaseName))
            {
                if (detectedDatabases.Count > 0 && !detectedDatabases.Contains(sourceDatabaseName))
                {
                    var errorMessage =
                        $"Archive contains database(s) '{string.Join("', '", detectedDatabases)}' but source " +
                        $"database '{sourceDatabaseName}' was specified — nothing would be restored. " +
                        "Pass the database name the archive was dumped from.";
                    logger.LogError(
                        "Restore of tenant '{TenantId}' rejected: {ErrorMessage}", tenantId, errorMessage);
                    return CommandResult.Failure(errorMessage);
                }
            }
            else if (detectedDatabases.Count == 1)
            {
                effectiveSourceDatabaseName = detectedDatabases[0];
                logger.LogInformation(
                    "Auto-detected source database '{SourceDatabaseName}' from archive prelude",
                    effectiveSourceDatabaseName);
            }
            else if (detectedDatabases.Count > 1 && !detectedDatabases.Contains(databaseName))
            {
                var errorMessage =
                    $"Archive contains multiple databases ('{string.Join("', '", detectedDatabases)}'). " +
                    "Specify the source database name to restore.";
                logger.LogError("Restore of tenant '{TenantId}' rejected: {ErrorMessage}", tenantId, errorMessage);
                return CommandResult.Failure(errorMessage);
            }
            else if (detectedDatabases.Count == 0)
            {
                logger.LogWarning(
                    "Could not detect the source database from archive '{ArchiveFilePath}' — assuming it matches the target database '{DatabaseName}'",
                    archiveFilePath, databaseName);
            }

            // The restore below runs with Drop = true against an operator-supplied database name, so it
            // silently overwrites whatever lives there. Everything else validating that name happens
            // AFTER the data is already gone (the attach at the end), which made this a second route to
            // the AB#4762 data loss. Refuse up front when the name belongs to a different tenant - before the
            // existing tenant is dropped, so a refused restore destroys nothing.
            // (The system database and MongoDB's own databases are refused earlier — they carry no
            // RtTenant registry record, so this lookup is blind to them.)
            var claimingTenantId = await systemContext.TryGetTenantIdByDatabaseNameAsync(databaseName);
            if (claimingTenantId != null && !string.Equals(claimingTenantId, tenantId.NormalizeString(),
                    StringComparison.Ordinal))
            {
                var errorMessage =
                    $"Database '{databaseName}' is registered to tenant '{claimingTenantId}'. Refusing to restore " +
                    $"tenant '{tenantId}' into it, because the restore would overwrite that tenant's data.";
                logger.LogError("Restore failed for tenant '{TenantId}': {ErrorMessage}", tenantId, errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            // AB#8672: the ownership check above only reads. Before anything is dropped or written, the restore
            // CLAIMS the target for this instance (insert-if-absent marker with a claim token) and holds the claim
            // through the whole restore, so another instance can neither attach nor restore the database in
            // between. mongorestore leaves the claim alone (the marker collections are excluded from the restore);
            // the attach at the end takes it over, and a restore that ends without attach or fails releases it.
            var claim = new RestoreClaim(tenantOwnershipStore, databaseName, tenantId.NormalizeString(),
                systemContext.DatabaseName.Trim().ToLowerInvariant(),
                await systemContext.IsDatabaseExistingAsync(databaseName));
            var claimRefusal = await claim.AcquireAsync(approvedForeignMarker,
                cancellationToken ?? CancellationToken.None);
            if (claimRefusal != null)
            {
                return CommandResult.Failure(RefuseRestore(tenantId, databaseName, claimRefusal));
            }

            var restored = false;
            try
            {
                var result = await RestoreClaimedTargetAsync(tenantId, databaseName, archiveFilePath,
                    effectiveSourceDatabaseName, detectedDatabases, dropExistingTenant, attachTenant,
                    overrideForeignOwnership, keepIdentity, claim, timeout, cancellationToken);
                restored = result.Success;
                return result;
            }
            finally
            {
                if (!restored || !attachTenant)
                {
                    // Failed: release the claim (and the database the claim materialized, when nothing else got into
                    // it). Restored without attach: the database stays unowned like any detached database.
                    await claim.ReleaseAsync(dropIfOnlyTheClaim: !restored);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during restore of tenant '{TenantId}'", tenantId);
            return CommandResult.Failure($"Exception during restore: {ex.Message}");
        }
    }

    /// <summary>
    ///     The destructive part of the restore, under the claim of <paramref name="claim" /> (AB#8672): drop the existing
    ///     tenant if asked, mongorestore, attach. A tenant-deleted notification of the drop that could not be published
    ///     is named in the result's <see cref="CommandResult.Output" />, whatever the result: also when a later step
    ///     throws, the failure result carries it (the same failure the caller's catch would return, plus the warning).
    /// </summary>
    private async Task<CommandResult> RestoreClaimedTargetAsync(string tenantId, string databaseName,
        string archivePath, string? effectiveSourceDatabaseName, IReadOnlyList<string> detectedDatabases,
        bool dropExistingTenant, bool attachTenant, bool overrideForeignOwnership, bool keepIdentity,
        RestoreClaim claim, TimeSpan? timeout, CancellationToken? cancellationToken)
    {
        var deleteNotificationWarning = new StrongBox<string?>();
        var droppedFromParent = new StrongBox<string?>();
        CommandResult result;
        try
        {
            result = await RestoreClaimedTargetCoreAsync(tenantId, databaseName, archivePath,
                effectiveSourceDatabaseName, detectedDatabases, dropExistingTenant, attachTenant,
                overrideForeignOwnership, keepIdentity, claim, deleteNotificationWarning, droppedFromParent, timeout,
                cancellationToken);
        }
        catch (Exception ex) when (deleteNotificationWarning.Value != null || droppedFromParent.Value != null)
        {
            logger.LogError(ex, "Error during restore of tenant '{TenantId}'", tenantId);
            result = CommandResult.Failure($"Exception during restore: {ex.Message}");
        }

        AppendWarning(result, deleteNotificationWarning.Value);
        NameTheLostParent(result, tenantId, droppedFromParent.Value);
        return result;
    }

    private async Task<CommandResult> RestoreClaimedTargetCoreAsync(string tenantId, string databaseName,
        string archivePath, string? effectiveSourceDatabaseName, IReadOnlyList<string> detectedDatabases,
        bool dropExistingTenant, bool attachTenant, bool overrideForeignOwnership, bool keepIdentity,
        RestoreClaim claim,
        StrongBox<string?> deleteNotificationWarning, StrongBox<string?> droppedFromParent, TimeSpan? timeout,
        CancellationToken? cancellationToken)
    {
        var existingTenantContext = await systemContext.TryFindTenantContextAsync(tenantId);

        // AB#9630: a restore over an existing tenant keeps the tenant's position in the tenant tree. Its parent is read
        // here, from the platform registry only (never from the archive or the caller) and before anything is dropped;
        // a parent that is not registered refuses the restore while the existing tenant is still intact.
        string? parentToKeep = null;
        if (existingTenantContext != null && dropExistingTenant && systemContext is TenantContext parentLookupContext)
        {
            var (parentTenantId, parentRefusal) = await parentLookupContext.GetParentToKeepForRestoreAsync(tenantId);
            if (parentRefusal != null)
            {
                logger.LogError("Restore of tenant '{TenantId}' refused: {Message}", tenantId, parentRefusal);
                return CommandResult.Failure(parentRefusal);
            }

            parentToKeep = parentTenantId;
        }
        else if (existingTenantContext != null && dropExistingTenant)
        {
            // A system context that is not the engine's TenantContext (a decorator or proxy) cannot read the parent:
            // the restored tenant is then attached under the system tenant as before. Said in the log, never silent.
            logger.LogWarning(
                "Restore of tenant '{TenantId}': the system context is not the engine's tenant context, so the " +
                "tenant's parent cannot be kept; the restored tenant is attached under the system tenant (AB#9630)",
                tenantId);
        }

        var identityPlan = await PlanIdentityAsync(tenantId, databaseName, archivePath, effectiveSourceDatabaseName,
            keepIdentity, existingTenantContext, dropExistingTenant, timeout,
            cancellationToken ?? CancellationToken.None);

        StagedRestore? staged = null;
        try
        {
            if (existingTenantContext != null && dropExistingTenant && systemContext is TenantContext engineSystemContext)
            {
                // The restore replaces an existing tenant. The whole dump is restored into a staging database
                // and checked there, genuine older models are raised there, and only a staging database that passed is
                // copied over the target after the drop. No check, raise or catalog read runs after the drop.
                // The copy replaces only the collections of the staged archive. A target that is not the existing
                // tenant's own database but already holds collections would keep the ones the dump lacks, unchecked:
                // refused before anything is changed.
                if (!string.Equals(TenantDatabaseRegistrationLookup.Normalize(existingTenantContext.DatabaseName),
                        TenantDatabaseRegistrationLookup.Normalize(databaseName), StringComparison.Ordinal) &&
                    await engineSystemContext.HoldsRestoredDataForRestoreAsync(databaseName))
                {
                    var message = $"The restore of tenant '{tenantId}' was refused before the existing tenant was " +
                                  $"replaced: the target database '{databaseName}' is not the tenant's database " +
                                  $"'{existingTenantContext.DatabaseName}' and already holds data. Restore into the " +
                                  "tenant's own database or into a database that does not exist. The existing tenant " +
                                  $"'{tenantId}' was not changed.";
                    logger.LogError("Restore of tenant '{TenantId}': {Message}", tenantId, message);
                    return CommandResult.Failure(message);
                }

                staged = await StageAndCheckAsync(engineSystemContext, tenantId, databaseName, archivePath,
                    effectiveSourceDatabaseName, detectedDatabases, identityPlan, timeout,
                    cancellationToken ?? CancellationToken.None);
                if (staged.Failure != null)
                {
                    return CommandResult.Failure(staged.Failure);
                }
            }
            else
            {
                // Before anything destructive: the CK collections of the dump go into a scratch database and their
                // service-managed models are checked there. A dump the check refuses writes nothing into the target.
                // The full check (with the raise of genuine older models) runs again on the restored target.
                var preCheckRefusal = await PreCheckSystemModelsAsync(tenantId, databaseName, archivePath,
                    effectiveSourceDatabaseName, timeout, cancellationToken ?? CancellationToken.None);
                if (preCheckRefusal != null)
                {
                    return CommandResult.Failure(preCheckRefusal);
                }
            }

            return await RestoreIntoTargetAsync(tenantId, databaseName, archivePath, effectiveSourceDatabaseName,
                detectedDatabases, dropExistingTenant, attachTenant, overrideForeignOwnership, claim,
                deleteNotificationWarning, droppedFromParent, existingTenantContext, staged, parentToKeep,
                identityPlan, timeout, cancellationToken);
        }
        finally
        {
            staged?.DeleteArchive(logger);
        }
    }

    /// <summary>
    ///     Drops the existing tenant if asked, restores the dump (or, for a staged restore, the checked staging copy) into
    ///     the target, checks it when it was not staged, and attaches.
    /// </summary>
    private async Task<CommandResult> RestoreIntoTargetAsync(string tenantId, string databaseName,
        string archivePath, string? effectiveSourceDatabaseName, IReadOnlyList<string> detectedDatabases,
        bool dropExistingTenant, bool attachTenant, bool overrideForeignOwnership, RestoreClaim claim,
        StrongBox<string?> deleteNotificationWarning, StrongBox<string?> droppedFromParent,
        ITenantContext? existingTenantContext, StagedRestore? staged, string? parentToKeep,
        RestoreIdentityPlan identityPlan, TimeSpan? timeout, CancellationToken? cancellationToken)
    {
        // Check if tenant exists and optionally drop it
        if (existingTenantContext != null)
        {
            if (!dropExistingTenant)
            {
                var errorMessage = $"Tenant '{tenantId}' already exists and dropExistingTenant is false";
                logger.LogError(errorMessage);
                return CommandResult.Failure(errorMessage);
            }

            logger.LogInformation("Tenant '{TenantId}' already exists, dropping it before restore", tenantId);
            if (parentToKeep != null)
            {
                // AB#9630: named before the drop, so the parent is on record also when a later step fails.
                logger.LogInformation(
                    "Tenant '{TenantId}' is a child of '{ParentTenantId}'; the restore attaches it there again",
                    tenantId, parentToKeep);
            }

            // The delete has its own ownership guard (AB#8807) for the existing tenant's database. The
            // administrator's override was checked against the restore TARGET only (AB#8672), so it
            // covers the drop only when the existing tenant lives in that very database; a different
            // database of the existing tenant is dropped only when the delete guard lets it go on its own.
            var existingDatabaseIsTarget = string.Equals(
                TenantDatabaseRegistrationLookup.Normalize(existingTenantContext.DatabaseName),
                TenantDatabaseRegistrationLookup.Normalize(databaseName),
                StringComparison.Ordinal);
            using (var session = await systemContext.GetAdminSessionAsync())
            using (var dropNotification = TenantNotificationScope.Begin(session))
            {
                session.StartTransaction();
                await systemContext.DropChildTenantAsync(session, tenantId,
                    overrideForeignOwnership: overrideForeignOwnership && existingDatabaseIsTarget);
                await session.CommitTransactionAsync();
                logger.LogInformation("Tenant '{TenantId}' dropped successfully", tenantId);
                // From here on a failure leaves no registry row of the tenant: its result names the parent it had.
                droppedFromParent.Value = parentToKeep;

                // After the commit (see the detach of the backup); a failure does not stop the restore.
                deleteNotificationWarning.Value =
                    await PublishTenantDeletedAsync(dropNotification, tenantId, "dropped");
            }

            if (existingDatabaseIsTarget)
            {
                // The claim went with the dropped database: claim the target again before mongorestore writes into
                // it. Until then the database does not exist, so no attach can take it.
                claim.TargetDropped();
                var reclaimRefusal = await claim.AcquireAsync(approvedForeignMarker: null,
                    cancellationToken ?? CancellationToken.None);
                if (reclaimRefusal != null)
                {
                    return CommandResult.Failure(RefuseRestore(tenantId, databaseName, reclaimRefusal));
                }
            }
        }
        else
        {
            logger.LogInformation("Tenant '{TenantId}' does not exist, proceeding with restore", tenantId);
        }

        // Perform the restore
        logger.LogInformation("Executing mongorestore for database '{DatabaseName}'", databaseName);
        var restoreOptions = new MongoRestoreOptions
        {
            Database = databaseName,
            // A staged restore copies the checked staging database (its dump), never the caller's archive again.
            Archive = staged?.ArchivePath ?? archivePath,
            Gzip = true,
            Drop = true,
            // AB#8672: the archive carries the ownership markers of the instance it was dumped from. They are never
            // restored: the claim of this restore stays in place, and a restored copy never looks like a database
            // of the source instance (its tenant marker or its system-database marker).
            NsExclude = [$"*.{TenantOwnershipStore.CollectionName}", $"*.{SystemDatabaseMarkerStore.CollectionName}"]
        };

        // Enable namespace mapping if restoring to a different database name
        var restoreSourceDatabaseName = staged?.StagingDatabaseName ?? effectiveSourceDatabaseName;
        if (!string.IsNullOrEmpty(restoreSourceDatabaseName) && restoreSourceDatabaseName != databaseName)
        {
            restoreOptions.NsFrom = $"{restoreSourceDatabaseName}.*";
            restoreOptions.NsTo = $"{databaseName}.*";
            logger.LogInformation(
                "Using namespace mapping: '{NsFrom}' -> '{NsTo}'",
                restoreOptions.NsFrom, restoreOptions.NsTo);
        }

        var result = await repositoryOpsService.ExecuteMongoRestoreAsync(restoreOptions, timeout,
            cancellationToken);

        if (!result.Success)
        {
            logger.LogError("Restore failed for tenant '{TenantId}': {Error}", tenantId, result.Error);
            return result;
        }

        // AB#4367: a mongorestore whose --nsInclude matched no namespace exits 0 with
        // "0 documents restored" and writes nothing - the target then holds no more than the claim of this
        // restore. Turn that silent no-op into a descriptive failure instead of a misleading downstream attach error.
        if (await tenantOwnershipStore.HoldsOnlyMarkersAsync(databaseName, cancellationToken ?? CancellationToken.None))
        {
            var archiveInfo = detectedDatabases.Count > 0
                ? $" The archive contains database(s) '{string.Join("', '", detectedDatabases)}'."
                : string.Empty;
            var errorMessage =
                $"mongorestore completed but restored no data into database '{databaseName}' — " +
                $"no namespaces in the archive matched.{archiveInfo}";
            logger.LogError("Restore failed for tenant '{TenantId}': {ErrorMessage}", tenantId, errorMessage);
            return CommandResult.Failure(errorMessage);
        }

        // A restored copy of a dumped system database is a tenant database and must not look like another
        // instance's system database. The marker collection is excluded from the restore above; this removes one an
        // older mongorestore without namespace exclusion may still have written.
        await systemDatabaseMarkerStore.RemoveAsync(databaseName, cancellationToken ?? CancellationToken.None);

        // A staged restore copied a staging database that was already stripped before the drop.
        var sanitizeReport = staged?.SanitizeReport ?? RestoreSanitizeReport.Nothing;
        if (staged == null)
        {
            var (sanitizeFailure, targetSanitizeReport) = await SanitizeRestoredTargetAsync(tenantId, databaseName,
                identityPlan, claim, cancellationToken ?? CancellationToken.None);
            if (sanitizeFailure != null)
            {
                return CommandResult.Failure(sanitizeFailure);
            }

            sanitizeReport = targetSanitizeReport;
        }

        result.IdentityHandling = identityPlan.Handling;
        AppendWarning(result, identityPlan.Summary);
        AppendWarning(result, sanitizeReport.Describe());

        // The service-managed models of the dump (System, System.*) must be genuine published ones before the tenant can
        // become reachable: manipulated, unknown or too new models refuse the restore, genuine older ones are raised to
        // the platform's version here, while the database is still unattached. Also for a restore without attach, so a
        // checked database is all a restore ever leaves behind. A staged restore copied a staging database that already
        // passed this check (and its raise) before the drop: nothing is checked or raised after the drop.
        var keptCreatedDatabaseUser = false;
        if (staged == null)
        {
            var (systemModelRefusal, keptUser) = await CheckSystemModelsAsync(tenantId, databaseName, attachTenant,
                cancellationToken ?? CancellationToken.None);
            if (systemModelRefusal != null)
            {
                // The restored database holds the refused content: drop it again when this restore created it (a new
                // name, or the existing tenant's database this restore dropped). A database that existed before
                // unattached stays unattached as mongorestore left it (see the restore section of the docs).
                claim.DropRestoredDatabase();
                return CommandResult.Failure(systemModelRefusal);
            }

            keptCreatedDatabaseUser = keptUser;
        }

        logger.LogInformation("Database '{DatabaseName}' restored successfully for tenant '{TenantId}'",
            databaseName, tenantId);

        // Optionally attach tenant after restore. The attach finds this restore's claim (a marker of this instance)
        // and takes it over in its transaction.
        if (attachTenant)
        {
            logger.LogInformation("Attaching tenant '{TenantId}' to database '{DatabaseName}'",
                tenantId, databaseName);
            // The tenant-created notification is published here, after the commit: the services set the tenant up
            // when they receive it and must find it registered. A failed publish does not fail the restore (the data is
            // restored and attached); it is reported on the result, so the caller can surface it.
            var attached = false;
            try
            {
                using var session = await systemContext.GetAdminSessionAsync();
                using var notification = TenantNotificationScope.Begin(session);
                session.StartTransaction();
                if (parentToKeep != null && systemContext is TenantContext attachContext)
                {
                    // AB#9630: back under the parent the tenant had before the drop - the platform row names it and the
                    // parent's registry gets its child row, in this one transaction. A failure throws before the commit,
                    // so no registry row of the tenant is left behind, and its message names the parent.
                    try
                    {
                        await attachContext.AttachRestoredChildTenantAsync(session, databaseName, tenantId,
                            parentToKeep);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Tenant '{tenantId}' was restored into database '{databaseName}' but could not be " +
                            $"attached under its parent '{parentToKeep}': {ex.Message} No registry row was written; " +
                            "the database stays unattached.", ex);
                    }
                }
                else
                {
                    await systemContext.AttachChildTenantAsync(session, databaseName, tenantId);
                }

                await session.CommitTransactionAsync();
                attached = true;

                logger.LogInformation(
                    "Tenant '{TenantId}' successfully restored and attached to database '{DatabaseName}'",
                    tenantId, databaseName);

                try
                {
                    await notification.PublishAsync();
                }
                catch (Exception ex)
                {
                    var warning =
                        $"Tenant '{tenantId}' was restored and attached to database '{databaseName}', but the " +
                        $"tenant-created notification failed ({ex.Message}). The services have not set the tenant up: " +
                        "run ClearCache for the tenant.";
                    logger.LogWarning(ex, "Restore of tenant '{TenantId}': {Warning}", tenantId, warning);
                    result.TenantCreatedNotificationFailed = true;
                    result.Output = string.IsNullOrEmpty(result.Output)
                        ? warning
                        : result.Output + Environment.NewLine + warning;
                }
            }
            catch when (!attached && keptCreatedDatabaseUser && systemContext is TenantContext engineSystemContext)
            {
                // The check created the tenant database user for its raise and kept it for the attach; the attach did
                // not commit (also when the session could not be opened), so the database stays unattached and the
                // user must not outlive the restore (attach after a raise). An attached tenant keeps its user.
                await engineSystemContext.DropTenantDatabaseUserForRestoreAsync(databaseName);
                throw;
            }
        }

        return result;
    }

    /// <summary>
    ///     Strips the restored, still unattached target. When that fails the restore fails closed: the database is
    ///     never attached and is dropped again when this restore created it, and the returned error names it.
    /// </summary>
    private async Task<(string? Failure, RestoreSanitizeReport Report)> SanitizeRestoredTargetAsync(
        string tenantId, string databaseName, RestoreIdentityPlan identityPlan, RestoreClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            var report = await restoredTenantSanitizer.SanitizeAsync(databaseName, tenantId.NormalizeString(),
                identityPlan.Handling, targetIdentityDatabaseName: null, identityPlan.MirrorChildTenantIds,
                cancellationToken);
            return (null, report);
        }
        catch (Exception exception)
        {
            claim.DropRestoredDatabase();
            if (exception is OperationCanceledException)
            {
                throw;
            }

            logger.LogError(exception,
                "Restore of tenant '{TenantId}' refused: the restored database '{DatabaseName}' could not be stripped",
                tenantId, databaseName);
            return ($"The restored database '{databaseName}' could not be stripped of the values a restore never " +
                    $"takes over ({exception.Message}). The tenant '{tenantId}' was not attached; the database is " +
                    "dropped again when this restore created it.", RestoreSanitizeReport.Nothing);
        }
    }

    /// <summary>
    ///     What the restore does with the archive's identity data, the text the result carries for it, and the tenants
    ///     the restored client mirror rows may name.
    /// </summary>
    private sealed record RestoreIdentityPlan(RestoredIdentityHandling Handling, string? TargetIdentityDatabaseName,
        string Summary, IReadOnlySet<string> MirrorChildTenantIds);

    /// <summary>
    ///     Reads the archive's recorded source and decides what happens to its identity data. A foreign archive restored
    ///     over an existing tenant keeps that tenant's identity data, copied from its database into the staging database
    ///     before the drop. Logged; a keepIdentity takeover as a warning.
    /// </summary>
    private async Task<RestoreIdentityPlan> PlanIdentityAsync(string tenantId, string databaseName, string archivePath,
        string? effectiveSourceDatabaseName, bool keepIdentity, ITenantContext? existingTenantContext,
        bool dropExistingTenant, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        var archiveSource = await ReadArchiveSourceAsync(tenantId, databaseName, archivePath,
            effectiveSourceDatabaseName, timeout, cancellationToken);
        var handling = RestoreIdentityDecision.Decide(archiveSource, tenantId.NormalizeString(),
            systemContext.DatabaseName, keepIdentity);
        var keepsTargetIdentity = handling == RestoredIdentityHandling.DroppedForeignArchive &&
                                  existingTenantContext != null && dropExistingTenant &&
                                  systemContext is TenantContext;
        var summary = RestoreIdentityDecision.Describe(handling, archiveSource, keepsTargetIdentity);
        if (handling == RestoredIdentityHandling.TakenOverByKeepIdentity)
        {
            logger.LogWarning("Restore of tenant '{TenantId}' takes over foreign identity data (keepIdentity): {Summary}",
                tenantId, summary);
        }
        else
        {
            logger.LogInformation("Restore of tenant '{TenantId}': {Summary}", tenantId, summary);
        }

        return new RestoreIdentityPlan(handling, keepsTargetIdentity ? existingTenantContext!.DatabaseName : null,
            summary, await ReadRegisteredDescendantsAsync(tenantId));
    }

    /// <summary>
    ///     The registered descendants of <paramref name="tenantId" />, the only tenants a restored client mirror row may
    ///     name. None when the registry cannot be read: every mirror row is then removed.
    /// </summary>
    private async Task<IReadOnlySet<string>> ReadRegisteredDescendantsAsync(string tenantId)
    {
        try
        {
            using var session = await systemContext.GetAdminSessionAsync();
            var registry = await systemContext.GetAllTenantsAsync(session);
            return RegisteredDescendants.Of(registry.Items, tenantId, systemContext.TenantId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Restore of tenant '{TenantId}': the tenant registry could not be read, every client mirror row of the " +
                "archive is removed", tenantId);
            return new HashSet<string>();
        }
    }

    /// <summary>
    ///     The source tenant the archive records: its ownership marker, restored alone into a scratch database and read
    ///     there. <c>null</c> (a foreign archive) when the archive carries no marker or it cannot be read: a failed read
    ///     only takes away the archive's identity data and never aborts the restore.
    /// </summary>
    private async Task<ArchiveSourceTenant?> ReadArchiveSourceAsync(string tenantId, string databaseName,
        string archivePath, string? effectiveSourceDatabaseName, TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        if (systemContext is not TenantContext engineSystemContext)
        {
            return null;
        }

        var scratchDatabaseName = NewRestoreDatabaseName("restoresource_");
        var sourceDatabaseName = string.IsNullOrEmpty(effectiveSourceDatabaseName)
            ? databaseName
            : effectiveSourceDatabaseName;
        try
        {
            var restore = await repositoryOpsService.ExecuteMongoRestoreAsync(new MongoRestoreOptions
            {
                Database = scratchDatabaseName,
                Archive = archivePath,
                Gzip = true,
                Drop = true,
                NsFrom = $"{sourceDatabaseName}.{TenantOwnershipStore.CollectionName}",
                NsTo = $"{scratchDatabaseName}.{TenantOwnershipStore.CollectionName}"
            }, timeout, cancellationToken);
            if (!restore.Success)
            {
                logger.LogWarning(
                    "Restore of tenant '{TenantId}': the source tenant of the archive could not be read ({Error}); " +
                    "the archive counts as foreign", tenantId, restore.Error);
                return null;
            }

            return await restoredTenantSanitizer.ReadArchiveSourceAsync(scratchDatabaseName, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Restore of tenant '{TenantId}': reading the source tenant of the archive failed; the archive counts " +
                "as foreign", tenantId);
            return null;
        }
        finally
        {
            await engineSystemContext.DropRestoreCheckDatabaseAsync(scratchDatabaseName);
        }
    }

    /// <summary>
    ///     Restores only the CK collections of the archive into a scratch database
    ///     (<c>&lt;prefix&gt;restorecheck_&lt;id&gt;</c>), checks their service-managed models without raising anything and
    ///     drops the scratch database again. Returns the refusal message, or null. A failing scratch restore fails closed.
    /// </summary>
    private async Task<string?> PreCheckSystemModelsAsync(string tenantId, string databaseName, string archivePath,
        string? effectiveSourceDatabaseName, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (systemContext is not TenantContext engineSystemContext)
        {
            return (await CheckSystemModelsAsync(tenantId, databaseName, attachTenant: false, cancellationToken))
                .Refusal;
        }

        var scratchDatabaseName = NewRestoreDatabaseName("restorecheck_");
        var sourceDatabaseName = string.IsNullOrEmpty(effectiveSourceDatabaseName)
            ? databaseName
            : effectiveSourceDatabaseName;
        // Named, so an operator can drop a scratch database a crashed process left behind.
        logger.LogInformation(
            "Restore of tenant '{TenantId}': checking the service-managed CK models of the dump in scratch database " +
            "'{ScratchDatabaseName}'", tenantId, scratchDatabaseName);
        try
        {
            var options = new MongoRestoreOptions
            {
                Database = scratchDatabaseName,
                Archive = archivePath,
                Gzip = true,
                Drop = true,
                NsFrom = $"{sourceDatabaseName}.Ck*",
                NsTo = $"{scratchDatabaseName}.Ck*"
            };
            var restore = await repositoryOpsService.ExecuteMongoRestoreAsync(options, timeout, cancellationToken);
            if (!restore.Success)
            {
                var message = $"{RestoreSystemModelGuard.RefusalCode}: the restore of tenant '{tenantId}' was refused " +
                              "before the attach: the CK models of the dump could not be read for the check " +
                              $"({restore.Error}).";
                logger.LogError("Restore of tenant '{TenantId}': {Message}", tenantId, message);
                return message;
            }

            var result = await systemModelGuard.CheckAsync(engineSystemContext, tenantId, scratchDatabaseName,
                cancellationToken);
            return result.IsRefused ? systemModelGuard.ReportRefusal(tenantId, result).Message(tenantId) : null;
        }
        finally
        {
            await engineSystemContext.DropRestoreCheckDatabaseAsync(scratchDatabaseName);
        }
    }

    /// <summary>
    ///     A database name of this restore's own: this instance's tenant database prefix (so on a shared MongoDB server it
    ///     is recognisably this instance's), <paramref name="kind" /> and 20 random hex digits, which keep it within
    ///     MongoDB's 64-byte database names for the longest prefix.
    /// </summary>
    private string NewRestoreDatabaseName(string kind) =>
        $"{systemConfiguration?.Value.TenantDatabasePrefix ?? string.Empty}{kind}" + Guid.NewGuid().ToString("N")[..20];

    /// <summary>
    ///     The first half of a restore that replaces an existing tenant: restores the whole dump into a staging
    ///     database <c>&lt;prefix&gt;restorestage_&lt;id&gt;</c>, runs the full check of service-managed models there and
    ///     raises genuine older ones (with migrations), and dumps the checked staging database into a temp archive, which
    ///     the caller restores into the target after the drop. Nothing of the existing tenant is touched here. Whatever the
    ///     outcome, the staging database is dropped again, the database user the raise created for it is gone (the check
    ///     never keeps it) and this process's CK cache of the tenant id is unloaded (the raise ran under that id while the
    ///     existing tenant is still attached); on a failure the temp archive is deleted too.
    /// </summary>
    private async Task<StagedRestore> StageAndCheckAsync(TenantContext engineSystemContext, string tenantId,
        string databaseName, string archivePath, string? effectiveSourceDatabaseName,
        IReadOnlyList<string> detectedDatabases, RestoreIdentityPlan identityPlan, TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var stagingDatabaseName = NewRestoreDatabaseName("restorestage_");
        var sourceDatabaseName = string.IsNullOrEmpty(effectiveSourceDatabaseName)
            ? databaseName
            : effectiveSourceDatabaseName;
        // Named, so an operator can drop a staging database a crashed process left behind.
        logger.LogInformation(
            "Restore of tenant '{TenantId}': the restore replaces the existing tenant; restoring and checking the dump " +
            "in staging database '{StagingDatabaseName}' first", tenantId, stagingDatabaseName);
        string? stagedArchive = null;
        var staged = false;
        try
        {
            var restore = await repositoryOpsService.ExecuteMongoRestoreAsync(new MongoRestoreOptions
            {
                Database = stagingDatabaseName,
                Archive = archivePath,
                Gzip = true,
                Drop = true,
                NsFrom = $"{sourceDatabaseName}.*",
                NsTo = $"{stagingDatabaseName}.*",
                NsExclude = [$"*.{TenantOwnershipStore.CollectionName}", $"*.{SystemDatabaseMarkerStore.CollectionName}"]
            }, timeout, cancellationToken);
            if (!restore.Success)
            {
                return StagedRestore.Failed(StagingFailure(tenantId,
                    $"the dump could not be restored into the staging database ({restore.Error})"));
            }

            // Before the drop: a dump that restores nothing must not replace the existing tenant with an empty database.
            // Ownership and system-database markers are excluded from the staging restore, and so from its dump.
            if (!await engineSystemContext.HoldsRestoredDataForRestoreAsync(stagingDatabaseName))
            {
                var archiveInfo = detectedDatabases.Count > 0
                    ? $" The archive contains database(s) '{string.Join("', '", detectedDatabases)}'."
                    : string.Empty;
                return StagedRestore.Failed(StagingFailure(tenantId,
                    $"mongorestore restored no data from database '{sourceDatabaseName}' of the archive — no " +
                    $"namespaces in the archive matched.{archiveInfo}"));
            }

            var sanitizeReport = await restoredTenantSanitizer.SanitizeAsync(stagingDatabaseName,
                tenantId.NormalizeString(), identityPlan.Handling, identityPlan.TargetIdentityDatabaseName,
                identityPlan.MirrorChildTenantIds, cancellationToken);

            // The CK cache is keyed by tenant id: the live tenant's cache must not serve the raise's migrations, and the
            // staging models the raise loads must not serve the live tenant longer than the raise.
            engineSystemContext.UnloadCkCacheForRestore(tenantId);
            var check = await systemModelGuard.EnforceAsync(engineSystemContext, tenantId, stagingDatabaseName,
                keepDatabaseUser: false, cancellationToken);
            engineSystemContext.UnloadCkCacheForRestore(tenantId);
            if (check.IsRefused)
            {
                return StagedRestore.Failed(check.Message(tenantId) +
                                            $" The existing tenant '{tenantId}' was not changed.");
            }

            stagedArchive = Path.Combine(Path.GetTempPath(), $"restorestage-{Guid.NewGuid():N}.archive");
            logger.LogInformation(
                "Restore of tenant '{TenantId}': the checked staging database is dumped into temp archive '{Archive}'",
                tenantId, stagedArchive);
            var dump = await repositoryOpsService.ExecuteMongoDumpAsync(
                MongoDumpOptions.ForArchive(stagingDatabaseName, stagedArchive), timeout, cancellationToken);
            if (!dump.Success)
            {
                return StagedRestore.Failed(StagingFailure(tenantId,
                    $"the checked staging database could not be dumped for the copy ({dump.Error})"));
            }

            staged = true;
            return new StagedRestore(null, stagedArchive, stagingDatabaseName) { SanitizeReport = sanitizeReport };
        }
        finally
        {
            engineSystemContext.UnloadCkCacheForRestore(tenantId);
            await engineSystemContext.DropRestoreCheckDatabaseAsync(stagingDatabaseName);
            if (!staged)
            {
                StagedRestore.DeleteFile(stagedArchive, logger);
            }
        }
    }

    private string StagingFailure(string tenantId, string reason)
    {
        var message = $"The restore of tenant '{tenantId}' failed before the existing tenant was replaced: {reason}. " +
                      $"The existing tenant '{tenantId}' was not changed.";
        logger.LogError("Restore of tenant '{TenantId}': {Message}", tenantId, message);
        return message;
    }

    /// <summary>
    ///     The outcome of <see cref="StageAndCheckAsync" />: a failure message, or the temp archive of the checked staging
    ///     database (dumped from <see cref="StagingDatabaseName" />, which is already dropped) that the caller deletes.
    /// </summary>
    private sealed record StagedRestore(string? Failure, string? ArchivePath, string? StagingDatabaseName)
    {
        public RestoreSanitizeReport SanitizeReport { get; init; } = RestoreSanitizeReport.Nothing;

        public static StagedRestore Failed(string message) => new(message, null, null);

        public void DeleteArchive(ILogger log) => DeleteFile(ArchivePath, log);

        public static void DeleteFile(string? path, ILogger log)
        {
            if (path == null)
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to delete the staged restore archive '{Archive}'; delete it by hand", path);
            }
        }
    }

    /// <summary>
    ///     Runs the restore check of service-managed models on the restored, unattached database; returns the refusal
    ///     message, or null when the restore may go on, and whether the check kept a database user it created for the
    ///     raise (the attach needs it; a failed attach drops it). Fails closed when the check cannot run.
    /// </summary>
    private async Task<(string? Refusal, bool KeptCreatedDatabaseUser)> CheckSystemModelsAsync(string tenantId,
        string databaseName, bool attachTenant, CancellationToken cancellationToken)
    {
        if (systemContext is not TenantContext engineSystemContext)
        {
            var message = $"{RestoreSystemModelGuard.RefusalCode}: the restore of tenant '{tenantId}' was refused " +
                          "before the attach: the service-managed CK models of the dump cannot be checked by this host.";
            logger.LogError("Restore of tenant '{TenantId}': {Message}", tenantId, message);
            return (message, false);
        }

        var result = await systemModelGuard.EnforceAsync(engineSystemContext, tenantId, databaseName,
            keepDatabaseUser: attachTenant, cancellationToken);
        return result.IsRefused ? (result.Message(tenantId), false) : (null, result.KeptCreatedDatabaseUser);
    }

    /// <summary>
    ///     Publishes the tenant-deleted notification collected by <paramref name="notification" /> after the commit of a
    ///     drop or detach this service ran itself. A failure does not fail the operation (the removal is committed); it
    ///     is logged and returned as the warning for the result.
    /// </summary>
    /// <returns><c>null</c> when it was published, else the warning naming the tenant and the recovery.</returns>
    private async Task<string?> PublishTenantDeletedAsync(TenantNotificationScope notification, string tenantId,
        string removal)
    {
        try
        {
            await notification.PublishAsync();
            return null;
        }
        catch (Exception ex)
        {
            var warning =
                $"Tenant '{tenantId}' was {removal}, but the tenant-deleted notification failed ({ex.Message}). " +
                "The services may still hold the tenant's cached state: run ClearCache for the tenant.";
            logger.LogWarning(ex, "Tenant '{TenantId}': {Warning}", tenantId, warning);
            return warning;
        }
    }

    /// <summary>
    ///     AB#9630: a restore that failed after it dropped a child tenant left no registry row of the tenant. The error
    ///     names the parent the tenant had and says that neither a new restore nor an attach puts it back there, because
    ///     both go by the registry, which no longer names that parent. A result that succeeded, or whose error already
    ///     carries the note, is left as it is.
    /// </summary>
    internal static void NameTheLostParent(CommandResult result, string tenantId, string? droppedFromParent)
    {
        if (result.Success || droppedFromParent == null)
        {
            return;
        }

        var note = $"Tenant '{tenantId}' was dropped and is no longer registered; it was a child of " +
                   $"'{droppedFromParent}'. A new restore or an attach puts it under the system tenant, not under " +
                   $"'{droppedFromParent}': moving it back under '{droppedFromParent}' needs a repair of the tenant " +
                   "registry (see AB#9631).";
        if (result.Error.Contains(note, StringComparison.Ordinal))
        {
            return;
        }

        result.Error = string.IsNullOrEmpty(result.Error) ? note : result.Error + " " + note;
    }

    private static void AppendWarning(CommandResult result, string? warning)
    {
        if (warning == null)
        {
            return;
        }

        result.Output = string.IsNullOrEmpty(result.Output) ? warning : result.Output + Environment.NewLine + warning;
    }

    /// <summary>
    ///     The ownership claim a restore holds on its target from before the first destructive step until the attach
    ///     (AB#8672). Only a claim THIS restore inserted is ever released; a marker of this instance that was there
    ///     before (a restore over the instance's own tenant) is left alone.
    /// </summary>
    internal sealed class RestoreClaim(TenantOwnershipStore store, string databaseName, string tenantId,
        string ownerSystemDatabaseName, bool databaseExistedBefore)
    {
        private readonly DateTime _claimTime = TenantOwnershipStore.NewClaimTime();
        private bool _inserted;
        private bool _materializedByClaim = !databaseExistedBefore;
        private bool _dropRestoredDatabase;

        /// <summary>The restore dropped the target (the existing tenant's database): a new claim materializes it again.</summary>
        public void TargetDropped() => _materializedByClaim = true;

        /// <summary>
        ///     The restore refused the restored content: the release drops the database when this restore created it,
        ///     whatever it holds, as long as it still carries exactly this restore's claim.
        /// </summary>
        public void DropRestoredDatabase() => _dropRestoredDatabase = true;

        /// <summary>
        ///     Claims the target; returns the logged refusal reason when another instance holds it.
        ///     <paramref name="approvedForeignMarker" /> is the foreign marker the ownership guard granted the
        ///     deliberate override for (null: no override); only exactly that marker is taken over (AB#8672).
        /// </summary>
        public async Task<string?> AcquireAsync(TenantOwnershipMarkerIdentity? approvedForeignMarker,
            CancellationToken cancellationToken)
        {
            var marker = await store.StampIfAbsentAndGetAsync(databaseName, tenantId, ownerSystemDatabaseName,
                cancellationToken, _claimTime);
            if (string.Equals(marker.OwnerSystemDatabaseName, ownerSystemDatabaseName, StringComparison.Ordinal))
            {
                _inserted |= TenantOwnershipStore.IsClaim(marker, ownerSystemDatabaseName, tenantId, _claimTime);
                return null;
            }

            // The ownership guard granted the deliberate override for one foreign marker: take over exactly that
            // marker and only while it is still on the database. Another instance may have attached or re-created the
            // database since the check - its marker carries another stamp - and its data must not be replaced.
            if (approvedForeignMarker != null &&
                string.Equals(marker.OwnerSystemDatabaseName, approvedForeignMarker.OwnerSystemDatabaseName,
                    StringComparison.Ordinal) &&
                marker.AttachedAtUtc == approvedForeignMarker.StampedAtUtc &&
                await store.TryTakeOverMarkerAsync(databaseName, marker, tenantId, ownerSystemDatabaseName,
                    _claimTime, cancellationToken))
            {
                _inserted = true;
                return null;
            }

            return $"another OctoMesh instance (owner system database '{marker.OwnerSystemDatabaseName}', tenant " +
                   $"'{marker.TenantId}') claimed the database concurrently, after the ownership check of this " +
                   "restore; nothing was dropped or written by the restore";
        }

        /// <summary>
        ///     Releases a claim this restore inserted. With <paramref name="dropIfOnlyTheClaim" />, a database the claim
        ///     materialized (a new name, or the existing tenant's database this restore dropped) and nothing else got
        ///     into is dropped again, so a failed restore leaves no empty database behind that would block the name.
        /// </summary>
        public async Task ReleaseAsync(bool dropIfOnlyTheClaim)
        {
            if (!_inserted)
            {
                return;
            }

            if (_dropRestoredDatabase && _materializedByClaim &&
                await store.TryDropClaimedDatabaseAsync(databaseName, ownerSystemDatabaseName, tenantId, _claimTime))
            {
                return;
            }

            if (dropIfOnlyTheClaim && _materializedByClaim &&
                await store.TryDropIfOnlyClaimAsync(databaseName, ownerSystemDatabaseName, tenantId, _claimTime))
            {
                return;
            }

            await store.TryRemoveClaimAsync(databaseName, ownerSystemDatabaseName, tenantId, _claimTime);
        }
    }

    /// <summary>
    ///     Cross-instance ownership guard of the restore (AB#8672). Returns the refusal message when the
    ///     target database belongs to another OctoMesh instance on the same MongoDB server, or null when the
    ///     restore may proceed. The refusal message is the uniform conflict of attach and delete
    ///     (<see cref="TenantException.DatabaseNameNotAvailable" />); the reason with the owner is logged only
    ///     (<see cref="RefuseRestore" />). A database belongs to another instance when it is that instance's system
    ///     database, when its ownership marker (AB#4945) names another instance, or when another instance's
    ///     system database registers it (a tenant from before the marker shipped). A deliberate
    ///     <paramref name="overrideForeignOwnership" /> lets the restore proceed into another instance's
    ///     tenant database and logs the override as a warning naming the owner; another instance's system
    ///     database is never overwritten. Nor does the override restore and attach a database another
    ///     instance still registers: the attach guard (AB#8796) would refuse the attach after the data was
    ///     already replaced, and a successful attach would register one database in two instances.
    /// </summary>
    /// <returns>
    ///     The refusal (or null) and, when the override was granted for a database carrying another instance's
    ///     marker, the identity of that marker: the claim takes over exactly that marker and refuses any other.
    /// </returns>
    private async Task<(string? Refusal, TenantOwnershipMarkerIdentity? ApprovedForeignMarker)>
        CheckForeignOwnershipAsync(string tenantId, string databaseName, bool overrideForeignOwnership,
            bool attachTenant, CancellationToken cancellationToken)
    {
        var ownInstance = TenantDatabaseRegistrationLookup.Normalize(systemContext.DatabaseName);

        // The decision is the one attach and delete use (TenantDatabaseForeignOwnership, AB#8796); only the
        // messages are the restore's own. This instance's system database is refused here as well.
        var isOwnSystemDatabase = string.Equals(TenantDatabaseRegistrationLookup.Normalize(databaseName),
            ownInstance, StringComparison.Ordinal);
        var owner = isOwnSystemDatabase
            ? null
            : await TenantDatabaseForeignOwnership.FindAsync(tenantOwnershipStore, registrationLookup,
                systemContext.DatabaseName, databaseName, cancellationToken);

        if (isOwnSystemDatabase || owner?.IsSystemDatabase == true)
        {
            var whose = isOwnSystemDatabase ? "this instance" : "another OctoMesh instance on this MongoDB server";
            return (RefuseRestore(tenantId, databaseName,
                $"it is the system database of {whose}; the restore would overwrite that entire instance. " +
                "This refusal cannot be overridden"), null);
        }

        if (owner == null)
        {
            return (null, null);
        }

        var foreignRegistrations = owner.ForeignRegistrations;
        var marker = owner.ForeignMarker;
        var foreignOwner = marker != null
            ? $"is owned by another OctoMesh instance (owner system database " +
              $"'{marker.OwnerSystemDatabaseName}', tenant '{marker.TenantId}', stamped {marker.AttachedAtUtc:u})"
            : $"is registered as a tenant database by another OctoMesh instance (system database " +
              $"'{string.Join("', '", foreignRegistrations)}')";

        if (overrideForeignOwnership && attachTenant && foreignRegistrations.Count > 0)
        {
            return (RefuseRestore(tenantId, databaseName,
                $"it is registered as a tenant database by another OctoMesh instance (system database " +
                $"'{string.Join("', '", foreignRegistrations)}'); the ownership override cannot restore and attach " +
                "into it, because the attach would register one database in two instances. Detach the tenant in " +
                "that instance first, or restore without attaching"), null);
        }

        if (overrideForeignOwnership)
        {
            logger.LogWarning(
                "OWNERSHIP OVERRIDE: restoring tenant '{TenantId}' into database '{DatabaseName}', which {ForeignOwner}. " +
                "The administrator overrode the cross-instance ownership guard; the other instance's data in " +
                "this database is replaced", tenantId, databaseName, foreignOwner);
            return (null, marker != null
                ? new TenantOwnershipMarkerIdentity(marker.OwnerSystemDatabaseName,
                    DateTime.SpecifyKind(marker.AttachedAtUtc, DateTimeKind.Utc))
                : null);
        }

        return (RefuseRestore(tenantId, databaseName,
            $"it {foreignOwner}; the restore would overwrite the other instance's data. Detach the tenant in the " +
            "owning instance first, choose another database name, or override the ownership guard deliberately"), null);
    }

    /// <summary>
    ///     AB#8797: with a tenant-database prefix configured, a restore into a new database name without the prefix is
    ///     refused HERE, before anything is dropped or written - the attach at the end would refuse it only after
    ///     mongorestore filled the database. A restore over the tenant's own current database (a tenant from before
    ///     the prefix, same id, same name) is allowed: the returned name is exempted from the prefix rule of
    ///     the attach. Returns the refusal message (or null) and the name to exempt (or null). The caller opens the
    ///     exemption scope itself: an <see cref="AsyncLocal{T}" /> set inside this async method would not flow back.
    /// </summary>
    private async Task<(string? Refusal, string? ExemptDatabaseName)> CheckTenantDatabasePrefixAsync(string tenantId,
        string targetDatabaseName)
    {
        var prefix = systemConfiguration?.Value.TenantDatabasePrefix;
        if (TenantDatabaseNames.CarriesPrefix(prefix, targetDatabaseName))
        {
            return (null, null);
        }

        var existing = await systemContext.TryFindTenantContextAsync(tenantId);
        if (existing != null &&
            string.Equals(existing.DatabaseName, targetDatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return (null, targetDatabaseName);
        }

        var refusal = RefuseRestore(tenantId, targetDatabaseName,
            $"it does not start with this instance's tenant-database prefix '{prefix}' (System:TenantDatabasePrefix); " +
            "use a name with the prefix, or restore over the tenant's own existing database");
        return (refusal, null);
    }

    /// <summary>
    ///     A refused restore (AB#8672) returns the uniform conflict of attach and delete,
    ///     <see cref="TenantException.DatabaseNameNotAvailable" />: naming the owner instance, its tenant or its
    ///     system database to the caller would let it probe the other instances on the MongoDB server (AB#4763).
    ///     The full reason goes to the server log as a warning.
    /// </summary>
    private string RefuseRestore(string tenantId, string databaseName, string reason)
    {
        logger.LogWarning(
            "Refused the restore of tenant '{TenantId}' into database '{DatabaseName}' because {Reason}. " +
            "The caller only sees a generic conflict message.", tenantId, databaseName, reason);
        return TenantException.DatabaseNameNotAvailable(databaseName).Message;
    }
}
