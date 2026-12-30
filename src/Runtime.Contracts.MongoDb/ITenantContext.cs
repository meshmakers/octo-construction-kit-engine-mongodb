using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelRepositories;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.UpgradeGuard;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.StreamData;

namespace Meshmakers.Octo.Runtime.Contracts.MongoDb;

/// <summary>
///     Represents a tenant context, that allows the management operations of a tenant.
/// </summary>
public interface ITenantContext
{
    /// <summary>
    ///     Returns the tenant id of the context.
    /// </summary>
    string TenantId { get; }

    /// <summary>
    /// Returns the database name of the tenant context.
    /// </summary>
    string DatabaseName { get; }

    /// <summary>
    ///     Gets the system session object
    /// </summary>
    /// <returns></returns>
    Task<IOctoAdminSession> GetAdminSessionAsync();

    #region Access Management

    /// <summary>
    ///     Gets a child tenant context.
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>Tenant context</returns>
    Task<ITenantContext> GetChildTenantContextAsync(string tenantId);

    /// <summary>
    ///     Tries to get a child tenant context.
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>Tenant context or null if not found</returns>
    Task<ITenantContext?> TryGetChildTenantContextAsync(string tenantId);

    /// <summary>
    ///     Gets a child tenant context.
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>Tenant context</returns>
    Task<ITenantContext> GetChildTenantContextAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///     Tries to get a child tenant context. Outside the system tenant only for a child the platform registry
    ///     confirms (same tenant id, same database, this tenant as the parent); a row of this tenant's own registry
    ///     alone resolves nothing and the context's side effects (System model import, ownership stamp) do not run.
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>Tenant context or null if not found</returns>
    Task<ITenantContext?> TryGetChildTenantContextAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///     Returns an object that allows access to the system tenant repository.
    /// </summary>
    /// <returns></returns>
    ITenantRepository GetSystemTenantRepository();


    /// <summary>
    ///     Returns an object that allows access to the system tenant repository as admin.
    /// </summary>
    /// <returns></returns>
    ITenantRepository GetSystemTenantRepositoryAsAdmin();

    /// <summary>
    ///     Returns an object that allows access to the tenant repository.
    /// </summary>
    /// <returns></returns>
    ITenantRepository GetTenantRepository();

    /// <summary>
    /// Returns an object that allows access to the tenant repository as admin.
    /// </summary>
    /// <returns></returns>
    ITenantRepository GetTenantRepositoryAsAdmin();

    /// <summary>
    /// Loads the cache for the tenant.
    /// </summary>
    /// <returns></returns>
    Task LoadCacheForTenantAsync();

    /// <summary>
    /// Returns the stream data repository for this tenant, or null if stream data is not enabled.
    /// </summary>
    IStreamDataRepository? GetStreamDataRepository();

    /// <summary>
    /// Returns the archive runtime store for this tenant. Reads and writes <c>CkArchive</c>
    /// entities through MongoDB. Used by the archive lifecycle service (concept §11).
    /// </summary>
    IArchiveRuntimeStore GetArchiveRuntimeStore();

    /// <summary>
    /// Returns the archive lifecycle service for this tenant, or null if stream data is not
    /// enabled (no <see cref="IStreamDataRepository"/> available). Composes the tenant-scoped
    /// dependencies (<see cref="IArchiveRuntimeStore"/>, <see cref="IStreamDataRepository"/>,
    /// <see cref="IArchiveAuditTrail"/>) so callers don't have to.
    /// </summary>
    IArchiveLifecycleService? GetArchiveLifecycleService();

    /// <summary>
    /// Returns the tenant-scoped archive coverage provider (AB#5157) — measured
    /// <c>availableFrom</c>/<c>availableTo</c> per archive, memoised in the process-wide coverage
    /// cache — or null if stream data is not enabled (no <see cref="IStreamDataRepository"/>).
    /// </summary>
    IArchiveCoverageProvider? GetArchiveCoverageProvider();

    /// <summary>
    /// Returns the archive family coverage service (AB#5157) — the coverage of a base archive and
    /// every rollup rung derived from it — or null if stream data is not enabled (no
    /// <see cref="IStreamDataRepository"/>). Composes the tenant's stores, dependency graph and
    /// <see cref="IArchiveCoverageProvider"/> so callers don't have to.
    /// </summary>
    IArchiveFamilyCoverageService? GetArchiveFamilyCoverageService();

    /// <summary>
    /// Returns the rollup-archive runtime store for this tenant, or null if no rollup store is
    /// wired up (deployments without rollup support). Reads and writes <c>CkRollupArchive</c>
    /// entities through MongoDB. Used by the rollup lifecycle service and orchestrator
    /// (rollup-archives concept §3, §5).
    /// </summary>
    IRollupArchiveRuntimeStore? GetRollupArchiveRuntimeStore();

    /// <summary>
    /// Returns the time-range archive runtime store for this tenant, or null if not wired.
    /// Loads <c>TimeRangeArchive</c> metadata snapshots from MongoDB; data inserts go through
    /// <see cref="IStreamDataRepository.InsertTimeRangeAsync"/> directly. Time-range concept §3.
    /// </summary>
    ITimeRangeArchiveRuntimeStore? GetTimeRangeArchiveRuntimeStore();

    /// <summary>
    /// Returns the per-archive recompute-state store for this tenant (AB#4184): the dirty-window
    /// ledger, the pending recompute-range work list, and the recompute observability fields, all
    /// held as runtime-state attributes on the archive entity.
    /// </summary>
    IArchiveRecomputeStateStore GetArchiveRecomputeStateStore();

    /// <summary>
    /// Returns the recompute-job history store for this tenant (AB#4184): the persistent, queryable
    /// per-run records that back <c>recomputeJobsFor</c> and the coalesce policy.
    /// </summary>
    IRecomputeJobStore GetRecomputeJobStore();

    /// <summary>
    /// Returns the recompute orchestrator for this tenant (AB#4184), or <c>null</c> if stream data is
    /// disabled / not wired for the tenant. Drives optimistic rollup recompute (the periodic
    /// background service ticks it; the manual API calls <c>RecomputeArchiveAsync</c>).
    /// </summary>
    IRecomputeOrchestrator? GetRecomputeOrchestrator();

    /// <summary>
    /// Returns the rollup lifecycle service for this tenant, or null if no rollup support is
    /// wired (no <see cref="IRollupArchiveRuntimeStore"/> available). Backs the rollup-only
    /// mutations from rollup-archives concept §9 (freeze / unfreeze / rewind).
    /// </summary>
    IRollupArchiveLifecycleService? GetRollupArchiveLifecycleService();

    /// <summary>
    /// Returns the rollup orchestrator for this tenant, or null when stream data is not enabled
    /// (no <see cref="IStreamDataRepository"/> available). Tick-based: callers (background
    /// hosted services, manual triggers) drive <c>TickAsync</c>; the orchestrator walks every
    /// Activated rollup, processes due buckets, and advances watermarks. Rollup-archives
    /// concept §5.
    /// </summary>
    IRollupOrchestrator? GetRollupOrchestrator();

    /// <summary>
    /// Enables stream data for this tenant: sets the configuration flag and
    /// creates the CrateDB table if needed.
    /// </summary>
    Task EnableStreamDataAsync();

    /// <summary>
    /// Disables stream data for this tenant: sets the configuration flag to disabled. The
    /// System.StreamData model, the archive entities and their tables are kept (re-enabling
    /// restores access; the tenant drop removes the tables with the database).
    /// </summary>
    /// <remarks>
    /// Verified precondition, not a teardown (AB#4255): refused with
    /// <see cref="StreamDataDisableBlockedException"/> - naming the archives - while any archive of
    /// the tenant is still <see cref="Meshmakers.Octo.Runtime.Contracts.StreamData.CkArchiveStatus.Activated"/>,
    /// because an activated archive still accepts ingest and is still processed by the rollup and
    /// recompute orchestrators. The check runs regardless of the current flag value. A tenant
    /// without the System.StreamData model has no archives and disables without a check.
    /// </remarks>
    Task DisableStreamDataAsync();

    /// <summary>
    /// Returns true if stream data is enabled for this tenant.
    /// </summary>
    Task<bool> IsStreamDataEnabledAsync();

    /// <summary>
    /// CK v2 (AB#6247, N2): re-checks every activated archive of the tenant against Hidden attributes with the CK model
    /// set the tenant holds now. An archive whose column reaches a Hidden attribute goes <c>Failed</c> with its reason and
    /// Hidden columns recorded. The import of the service that imported the model runs it already; services that own
    /// stream data call it when another service announces a model change (<c>PosUpdateTenant</c>, octo-common-services),
    /// because the importing service (identity, communication controller, platform services) has no stream-data
    /// repository. Does nothing without a stream-data repository, with stream data disabled or without System.StreamData;
    /// best-effort (a failure is logged, not thrown). The default implementation does nothing.
    /// </summary>
    Task RevalidateArchiveAccessAsync() => Task.CompletedTask;

    #endregion Access Management

    #region Tenant Management

    /// <summary>
    /// Creates a new child tenant with the given database name and tenant id.
    /// </summary>
    /// <param name="adminSession">Admin session to perform the operation</param>
    /// <param name="databaseName">The database name for the new tenant</param>
    /// <param name="tenantId">The unique tenant identifier</param>
    Task CreateChildTenantAsync(IOctoAdminSession adminSession, string databaseName, string tenantId);

    /// <summary>
    /// Creates a new child tenant with the given database name, tenant id, and optionally applies a blueprint.
    /// </summary>
    /// <param name="adminSession">Admin session to perform the operation</param>
    /// <param name="databaseName">The database name for the new tenant</param>
    /// <param name="tenantId">The unique tenant identifier</param>
    /// <param name="blueprintId">Optional blueprint to apply after creating the tenant</param>
    /// <returns>The result of the blueprint application, or null if no blueprint was specified</returns>
    Task<BlueprintApplicationResult?> CreateChildTenantAsync(IOctoAdminSession adminSession, string databaseName,
        string tenantId, BlueprintId? blueprintId);

    /// <summary>
    ///     Registers an existing database as a child tenant of this tenant (both registry rows and the ownership marker).
    ///     Only the system tenant may attach (AB#10583): any other tenant gets the generic "database name not available"
    ///     conflict, because nothing proves it was the database's last parent, and an adopted database could then be
    ///     deleted by it. A tenant detached from a non-system parent is therefore re-attached by an operator through the
    ///     system tenant, and becomes a child of the system tenant.
    /// </summary>
    /// <param name="adminSession">Admin session to perform the operation</param>
    /// <param name="databaseName">The existing database to attach</param>
    /// <param name="tenantId">The tenant id to register it under</param>
    Task AttachChildTenantAsync(IOctoAdminSession adminSession, string databaseName, string tenantId);

    /// <summary>
    ///     Detaches a child tenant: removes its registry rows and releases the ownership of its database, which stays.
    /// </summary>
    /// <remarks>
    ///     The post-delete notification goes out after the commit of the caller's transaction (none on a rollback), or at
    ///     once without a transaction.
    /// </remarks>
    Task DetachChildTenantAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///     Moves the registered tenant <paramref name="tenantId" /> under <paramref name="newParentTenantId" /> (AB#9631):
    ///     its platform registry row names the new parent, the old parent's registry loses its child row and the new
    ///     parent's registry gets one, all in one transaction this method owns. The tenant's database is not touched;
    ///     its data, capabilities and services keep running.
    /// </summary>
    /// <remarks>
    ///     This tenant must administer both parents: each is this tenant itself or one of its registered children (the
    ///     system tenant administers every registered tenant). The tenant and the new parent are looked up in the
    ///     platform registry; the rows of the new parent, of its ancestors and of the old parent are confirmed by RtId and
    ///     version and the tenant's row is written by RtId and version, so a concurrent change of any of them (also a
    ///     concurrent move that would close a cycle) aborts the move. Duplicate platform rows on either chain refuse it.
    ///     A commit that does not report its outcome (the driver retries it once) is decided by reading the registry back.
    /// </remarks>
    /// <param name="tenantId">The tenant to move.</param>
    /// <param name="newParentTenantId">The new parent (the system tenant id makes it top-level).</param>
    /// <param name="dryRun">When true, checks everything and returns the plan without writing.</param>
    /// <exception cref="TenantMoveException">The move is refused or failed; the code and step say why and where.</exception>
    Task<TenantMovePlan> MoveChildTenantAsync(string tenantId, string newParentTenantId, bool dryRun);

    /// <summary>
    ///     Empties a child tenant: drops it - including the stream data tables of its archives, the
    ///     entities are gone with the database - and re-creates it under the same database name.
    /// </summary>
    Task ClearChildTenantAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///     Deletes the tenant metadata and drops the tenant database in one go, within the caller's
    ///     transaction (see <see cref="DeleteChildTenantMetadataAsync" /> for when that is safe).
    ///     The post-delete notification goes out after the commit of that transaction (none on a
    ///     rollback), or at once without a transaction.
    /// </summary>
    /// <param name="adminSession">Admin session to perform the operation.</param>
    /// <param name="tenantId">The tenant to drop.</param>
    /// <param name="dropStreamData">
    ///     Whether the tenant's stream data (CrateDB) tables go with the database. True means "the
    ///     tenant and everything it owns is gone"; the default false is for callers that only swap
    ///     the database - a restore over an existing tenant, a create-rollback - and must leave the
    ///     tables of the archives that continue to exist afterwards alone (AB#4255).
    /// </param>
    /// <param name="overrideForeignOwnership">
    ///     Deliberate administrator override of the cross-instance ownership guard of the delete (AB#8807). By
    ///     default the delete is refused before any side effect when the tenant's database belongs to another
    ///     OctoMesh instance on the same MongoDB server: its ownership marker (AB#4945) names another system
    ///     database, or another instance's system database registers it. The refusal is the uniform conflict of
    ///     AB#4763; the owner is written to the server log only. When true, the delete drops a database that only
    ///     carries another instance's marker (an orphaned marker: no other instance registers it) and logs the
    ///     override as a warning starting with "OWNERSHIP OVERRIDE" that names the owner. Another instance's system
    ///     database and a database another instance still registers are never dropped.
    /// </param>
    Task DropChildTenantAsync(IOctoAdminSession adminSession, string tenantId, bool dropStreamData = false,
        bool overrideForeignOwnership = false);

    /// <summary>
    ///     Deletes only the tenant metadata records (in the current and system tenant repositories)
    ///     within the caller's transaction and raises the pre-delete notification. The physical
    ///     tenant database is <b>not</b> dropped here.
    /// </summary>
    /// <remarks>
    ///     This is the first phase of a race-safe delete: the caller must
    ///     <see cref="IOctoAdminSession" />.<c>CommitTransactionAsync</c> the returned metadata
    ///     deletion and only then call <see cref="DropTenantDatabaseAsync" />. Dropping the database
    ///     before the record deletion is committed leaves a window in which a concurrent
    ///     tenant-resolve re-creates the database via CK-model auto-import (the resolve still finds
    ///     the committed tenant record), resurrecting the just-dropped database.
    ///     <para>
    ///     Deleting from the system tenant also removes the row the logical parent keeps in its own registry
    ///     (AB#6759). A stale row of this tenant's registry — the tenant is not registered as its child any more —
    ///     is refused with "tenant does not exist" before any event or write, so the database or events of a tenant
    ///     that now uses the id are never touched; remove such a row with <see cref="RemoveStaleChildTenantEntryAsync" />.
    ///     </para>
    /// </remarks>
    /// <param name="adminSession">Admin session whose transaction the record deletion joins.</param>
    /// <param name="tenantId">The tenant to delete.</param>
    /// <param name="dropStreamData">
    ///     When true, the tenant's archives are collected into the handle (while the tenant is still
    ///     resolvable - before the record is deleted) so that <see cref="DropTenantDatabaseAsync" />
    ///     drops their stream data tables with the database. A read failure propagates before
    ///     anything is deleted. False (the default) leaves the tables alone, see
    ///     <see cref="DropChildTenantAsync" /> (AB#4255).
    /// </param>
    /// <param name="overrideForeignOwnership">
    ///     Deliberate override of the cross-instance ownership guard (AB#8807), see
    ///     <see cref="DropChildTenantAsync" />. The guard runs here, before the pre-delete notification and the
    ///     record deletion, so a refused delete leaves the tenant, its records and its database untouched.
    /// </param>
    /// <returns>A handle carrying the database name, correlation id and archives for the drop phase.</returns>
    Task<TenantDeletionHandle> DeleteChildTenantMetadataAsync(IOctoAdminSession adminSession, string tenantId,
        bool dropStreamData = false, bool overrideForeignOwnership = false);

    /// <summary>
    ///     Drops the physical tenant database and raises the post-delete notification. Must be called
    ///     only <b>after</b> the <see cref="DeleteChildTenantMetadataAsync" /> transaction has been
    ///     committed, so a concurrent tenant-resolve can no longer find the tenant record and
    ///     re-create the database.
    /// </summary>
    /// <remarks>
    ///     Also drops the stream data (CrateDB) tables of the archives listed in the handle - exactly
    ///     those, never "everything in the tenant's schema" (two tenants whose ids differ only in
    ///     <c>-</c>/<c>_</c> share a schema) - when a stream data backend is registered and stream data
    ///     is enabled at instance level (AB#4255). Like the database-user drop this is best-effort:
    ///     the tenant is already deleted, a failure is logged as an error naming the tables that have
    ///     to be dropped manually. Detach does not go through here and keeps the tables for a later
    ///     attach.
    ///     <para>
    ///         Right before the drop the cross-instance ownership is checked again (AB#8807), for every
    ///         caller - also the delete settle sweep, which drops a resurrected database from a handle built
    ///         out of the lifecycle record. A database that belongs to another OctoMesh instance on the server
    ///         (its system database, registered by it, or carrying its marker) is never dropped: the call throws
    ///         the uniform <see cref="TenantException.DatabaseNameNotAvailable" /> conflict and leaves the database
    ///         untouched; the cache invalidation and the post-delete notification still run. Only an override the
    ///         metadata deletion granted for an orphaned foreign marker
    ///         (<see cref="TenantDeletionHandle.ForeignOwnershipOverridden" />) lets that case through.
    ///     </para>
    /// </remarks>
    /// <param name="handle">The handle returned by <see cref="DeleteChildTenantMetadataAsync" />.</param>
    /// <param name="tenantId">The tenant whose database is dropped (used for the notification).</param>
    Task DropTenantDatabaseAsync(TenantDeletionHandle handle, string tenantId);

    /// <summary>
    ///     Removes a stale entry from this tenant's own child registry (AB#6759): a row naming a tenant that is not
    ///     registered as this tenant's child any more — deleted elsewhere (e.g. from the system tenant), or its id
    ///     now used by a tenant under another parent or in another database.
    /// </summary>
    /// <remarks>
    ///     Removes only that one row: no tenant events, no change to the platform registry, no database drop, so a
    ///     tenant that reuses the id or the database name is never touched. Returns false — and changes nothing —
    ///     when the row is missing or may name a live child: a confirmed child (delete that with
    ///     <see cref="DeleteChildTenantMetadataAsync" />), a platform row without a parent id, or a tenant that lost
    ///     its platform row (its database exists and no tenant is registered on it; the registry reconcile needs the
    ///     row). Delete, detach and clear refuse every row the platform registry does not confirm. Always false in
    ///     the system tenant, whose registry is the platform registry itself.
    /// </remarks>
    /// <param name="adminSession">Admin session; the caller starts and commits the transaction.</param>
    /// <param name="tenantId">The child tenant id as listed by this tenant.</param>
    /// <returns>True when a stale row was removed.</returns>
    Task<bool> RemoveStaleChildTenantEntryAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///     Returns true if a child tenant with the given name exists: outside the system tenant only when the
    ///     platform registry confirms this tenant's row (same id, same database, this tenant as the parent).
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>True, if the tenant exists</returns>
    Task<bool> IsChildTenantExistingAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    /// Gets the direct child tenants of the current tenant.
    /// </summary>
    /// <remarks>
    /// Filters by <c>ParentTenantId</c> (own tenant id, or unset for records written before the
    /// field existed and for parent-local records, which never carry it) — on the system tenant,
    /// whose database doubles as the platform-wide routing registry, tenants re-parented under
    /// another tenant are therefore NOT returned (AB#5025). For the full registry use
    /// <c>ISystemContext.GetAllTenantsAsync</c>.
    /// </remarks>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="skip">Number of tenants to skip</param>
    /// <param name="take">Number of tenants to take</param>
    /// <returns>List of direct child tenants</returns>
    Task<IResultSet<OctoTenant>> GetChildTenantsAsync(IOctoAdminSession adminSession, int? skip = null,
        int? take = null);

    /// <summary>
    ///     Gets ONLY the direct child tenants of the current tenant (AB#5151). Unlike
    ///     <see cref="GetChildTenantsAsync" /> — which returns the tenant's whole registry and,
    ///     on the system tenant, therefore every hosted tenant including deeper descendants —
    ///     this filters to records whose parent is the current tenant (a record without a
    ///     parent id predates the field and counts as a direct child). Use it for tree walks;
    ///     fleet-wide consumers stay on <see cref="GetChildTenantsAsync" />.
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <returns>List of direct child tenants, each stamped with the current tenant as parent</returns>
    Task<IResultSet<OctoTenant>> GetDirectChildTenantsAsync(IOctoAdminSession adminSession);

    /// <summary>
    ///    Gets a child tenant description object with the given name
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>The tenant description object</returns>
    Task<OctoTenant> GetChildTenantAsync(IOctoAdminSession adminSession, string tenantId);

    /// <summary>
    ///    Tries to get a child tenant description object with the given name; null for a row the platform registry
    ///    does not confirm (see <see cref="IsChildTenantExistingAsync" />).
    /// </summary>
    /// <param name="adminSession">Admin session to get the tenant context</param>
    /// <param name="tenantId">The tenant id</param>
    /// <returns>The tenant description object or null if not found</returns>
    Task<OctoTenant?> TryGetChildTenantAsync(IOctoAdminSession adminSession, string tenantId);

    #endregion Tenant Management

    #region Configuration

    Task<TValueType?> GetConfigurationAsync<TValueType>(IOctoAdminSession adminSession, string key,
        TValueType? defaultValue) where
        TValueType : class;

    Task<string?> GetConfigurationAsync(IOctoAdminSession adminSession, string key, string? defaultValue = null);

    Task SetConfigurationAsync<TValueType>(IOctoAdminSession adminSession, string key, TValueType value)
        where TValueType : struct;

    Task SetConfigurationAsync(IOctoAdminSession adminSession, string key, string value);

    Task SetConfigurationAsync(IOctoAdminSession adminSession, string key, object value);
    Task DeleteConfigurationAsync(IOctoAdminSession adminSession, string key);

    #endregion Configuration

    #region Database Maintenance

    /// <summary>
    ///     Creates indexes for the RtAssociations collection if they don't already exist.
    ///     This method is typically called during migrations to ensure optimal query performance.
    /// </summary>
    /// <returns>A task representing the asynchronous operation</returns>
    Task CreateRtAssociationIndexesAsync();

    /// <summary>
    /// Updates all indexes in the tenant database.
    /// This method can be used to ensure that all indexes are up to date and optimized for
    /// the current data and query patterns.
    /// </summary>
    /// <param name="adminSession">An admin session to perform the operation</param>
    /// <returns></returns>
    Task UpdateIndexesAsync(IOctoAdminSession adminSession);

    /// <summary>
    ///     Rebuilds the CK Ascending indexes of the tenant that are still in the legacy shape in the paging tiebreak
    ///     shape <c>{ckTypeId, attributes…, _id, rtState}</c> (AB#8960), collection by collection: each new index is
    ///     built next to the legacy one, the legacy one is dropped after it, so the collection never lacks the index.
    ///     Idempotent. Until a collection is upgraded its pages sort without the <c>_id</c> tiebreak; afterwards with
    ///     it. A CK import and <see cref="UpdateIndexesAsync" /> keep legacy indexes; this is the only way to replace
    ///     them. Building an index reads the whole collection: on large tenants run it in a maintenance window.
    ///     <para>
    ///         AB#9302: the upgrade holds the tenant's index update lock only while it works on one collection; between
    ///         two collections the lock is free and the CK metadata is read again. A CK import (or
    ///         <see cref="UpdateIndexesAsync" />) that starts meanwhile waits for the collection being upgraded, not for
    ///         the whole tenant (its own wait stays 90 s; after that collection the upgrade gives it the chance to take
    ///         the lock, not a guaranteed turn); the
    ///         upgrade continues with the remaining collections, including collections the import changed or created.
    ///         This reduces contention; it is no bound - the import can wait through several sections. One collection's
    ///         index builds measured locally: 2.1 s for 1,000,000 documents
    ///         with one legacy index; a collection with tens of millions of documents or several legacy indexes can
    ///         still make an import wait longer than its 90 s.
    ///         MongoDB's own locks of an index build still briefly block readers of the collection being upgraded;
    ///         in production windows upgrade the system tenant separately.
    ///     </para>
    /// </summary>
    /// <param name="adminSession">An admin session to perform the operation</param>
    /// <param name="cancellationToken">Stops before the next collection; an index build already started finishes.</param>
    Task UpgradeTiebreakIndexesAsync(IOctoAdminSession adminSession, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This tenant context does not support the tiebreak index upgrade.");

    /// <summary>
    ///     Reads, per CK type of the tenant, which declared indexes exist, failed or are missing. The indexes in the
    ///     database decide, the recorded states add the error and the time: an index is
    ///     <see cref="CkDeclaredIndexState.Missing" /> when the model declares it and the database does not hold it, also
    ///     when no state was ever recorded. Read-only, takes no lock and builds nothing.
    ///     <para>
    ///         Cost: a fixed number of queries for the CK metadata and one index list per collection that stores a
    ///         selected type, eight at a time; nothing is read per type. A filter without a declared index reads one
    ///         query.
    ///     </para>
    ///     <para>
    ///         The error texts hold no entity values, for every caller: the text of a duplicate key error ends at the
    ///         key. Types of models that are not <c>Available</c> are left out.
    ///     </para>
    /// </summary>
    /// <param name="filter">Selects the types; null for every type of the tenant.</param>
    /// <param name="cancellationToken">Stops between two reads.</param>
    /// <returns>One entry per evaluated type, ordered by type id; also for a type that declares no index.</returns>
    Task<IReadOnlyList<CkTypeIndexStates>> GetIndexStatesAsync(CkIndexStateFilter? filter = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This tenant context does not support reading the index states.");

    /// <summary>
    ///     Removes the surplus copies of every association (origin, role, target) the tenant stores more than once and
    ///     then builds the unique association index, so no writer can store a second copy again. The oldest document of
    ///     each association is kept; only active documents count (archived ones are left alone). Logs the number of
    ///     surplus documents per role and in total, never attribute values. With <paramref name="dryRun" /> it only
    ///     counts and removes nothing. Idempotent: a second run finds nothing to remove. A normal index update never
    ///     removes duplicates; it builds the index only in a tenant without them.
    /// </summary>
    /// <param name="adminSession">An admin session to perform the operation</param>
    /// <param name="dryRun">Only count, remove nothing and build no index.</param>
    /// <param name="cancellationToken">Stops between the delete batches.</param>
    Task<RtAssociationDeduplicationResult> DeduplicateRtAssociationsAsync(IOctoAdminSession adminSession,
        bool dryRun, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This tenant context does not support the association deduplication.");

    #endregion Database Maintenance

    #region Construction Kits

    /// <summary>
    ///     Caller import of a compiled construction kit model into the tenant (CLI/API <c>ImportCk</c>, catalog imports,
    ///     the bot's <c>ImportCk</c> / <c>ImportCkBatch</c> jobs - every caller-initiated import ends here).
    ///     <para>
    ///         A service-managed model (<see cref="ServiceManagedCkModels.IsServiceManaged" />: <c>System</c>,
    ///         <c>System.*</c>) is refused in every version, with or without an installed one, before anything is read or
    ///         written: <see cref="ServiceManagedCkModelImportRefusedException" /> (code <c>CK_SERVICE_MANAGED_MODEL</c>,
    ///         AB#9325). Service-managed models enter a tenant only through
    ///         <see cref="ImportCkModelAsync(CkModelId, OperationResult)" /> (embedded/startup and blueprint import).
    ///     </para>
    ///     <para>
    ///         Any other model: this method has no guard of its own; the <b>API</b> endpoint judges the file with
    ///         <see cref="EvaluateExplicitCkImportAsync" /> before it queues the import and refuses a breaking one unless
    ///         forced (AB#6966). A downgrade is allowed here - the operator's escape hatch - but logged as WARN
    ///         <c>explicit downgrade from X to Y</c> and counted in <c>octo.ck.explicit_import.downgraded</c> (CK v2
    ///         F1.0-S1, AB#5900). Like every import, it ends with the re-validation of all installed models, which returns
    ///         <c>ResolveFailed</c> models whose dependencies became satisfiable to <c>Available</c> (AB#5901).
    ///     </para>
    /// </summary>
    /// <param name="ckCompiledModelRoot">The caller-supplied compiled model.</param>
    /// <exception cref="ServiceManagedCkModelImportRefusedException">The model is service-managed.</exception>
    Task ImportCkModelAsync(CkCompiledModelRoot ckCompiledModelRoot);

    /// <summary>
    ///     Validates a compiled CK model against the models installed in this tenant <b>without importing it</b>
    ///     (AB#8492): the checks the import runs before it writes - CK language (message 91), <c>minEngineVersion</c>
    ///     (message 126), system model references (message 145, CkModelSystemReferenceMismatch) - and the
    ///     resolution of the model's dependencies and elements against the installed models (a refused dependency is message
    ///     146, CkModelDependencyNotResolvable; every number is from the engine message catalog). Strictly read-only: no import lock, no tenant write, no notification,
    ///     no job, no cache change. A missing or unsatisfiable dependency is reported as an error message, not thrown.
    ///     The caller checks <see cref="OperationResult.HasErrors" />; an empty result means the import would pass these
    ///     checks (the tenant upgrade guard, <see cref="EvaluateExplicitCkImportAsync" />, is a separate question).
    /// </summary>
    /// <param name="ckCompiledModelRoot">The compiled candidate model.</param>
    /// <returns>The messages of the validation; no error means valid.</returns>
    Task<OperationResult> ValidateCkModelAsync(CkCompiledModelRoot ckCompiledModelRoot);

    /// <summary>
    ///     Tenant upgrade guard (CK v2 F2.5, AB#6867): computes which installed models importing
    ///     <paramref name="updateSet" /> would break (turn <c>ResolveFailed</c>), without importing anything. Strictly
    ///     read-only: no tenant write, no job, no catalog access - it judges the compiled candidates against the models
    ///     persisted in the tenant. The set is judged as the post-state, so a dependent that the set replaces with a
    ///     version that fits is not a blocker. Only <c>Available</c> installed models are dependents; models that are
    ///     already <c>ResolveFailed</c>, service-managed (<c>System</c>, <c>System.*</c>) candidates and candidates of
    ///     another major than the installed one are never reported.
    /// </summary>
    /// <param name="updateSet">The compiled candidate models the caller intends to import together.</param>
    /// <param name="availableDependentVersions">
    ///     Optional versions the caller could additionally import (for example from the catalogs); used only to fill
    ///     <see cref="CkUpgradeBlocker.SuggestedDependentUpdate" />.
    /// </param>
    /// <param name="cancellationToken">Cancels the evaluation.</param>
    Task<CkUpgradeGuardResult> EvaluateCkUpdateAsync(IReadOnlyCollection<CkCompiledModelRoot> updateSet,
        IReadOnlyCollection<CkModelId>? availableDependentVersions = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     The tenant upgrade guard for an <b>explicit</b> caller (CK v2 F2.5, AB#6966): the file import
    ///     (<c>ImportCk</c>) and its read-only preview (<c>CheckUpgrade</c>). Identical to
    ///     <see cref="EvaluateCkUpdateAsync" /> except that service-managed candidates (<c>System</c>, <c>System.*</c>)
    ///     are judged as replacements too, in either direction (a downgrade that breaks an installed model is a blocker,
    ///     one that breaks nothing is not). Service-driven paths (embedded/startup import, blueprint apply/update, FixAll,
    ///     batch import) keep using <see cref="EvaluateCkUpdateAsync" /> and never judge System.
    /// </summary>
    /// <param name="updateSet">The compiled candidate models the caller intends to import together.</param>
    /// <param name="availableDependentVersions">Optional versions used only to fill the suggestion of a blocker.</param>
    /// <param name="cancellationToken">Cancels the evaluation.</param>
    Task<CkUpgradeGuardResult> EvaluateExplicitCkImportAsync(IReadOnlyCollection<CkCompiledModelRoot> updateSet,
        IReadOnlyCollection<CkModelId>? availableDependentVersions = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Embedded/startup import of a construction kit model from the catalogs (service tenant setup,
    ///     service-managed and StreamData models, blueprint dependencies). Downgrade-guarded by model NAME
    ///     (CK v2 F1.0-S1, AB#5900): nothing installed or an older version → import; the same version →
    ///     short-circuit (retries pending migrations of an <c>Available</c> model); a newer version of the same
    ///     major → skip, INFO <c>downgrade prevented</c>; a higher major → skip, WARN <c>service is too old for the
    ///     tenant</c>. Skips are counted in <c>octo.ck.embedded_import.skipped</c> (tags <c>model</c>, <c>reason</c>)
    ///     and send no tenant-update notification. An import that fails with missing dependencies is logged and
    ///     swallowed, also without a notification.
    /// </summary>
    /// <param name="ckModelId">The construction kit model id to load</param>
    /// <param name="operationResult">Object that contains validation messages during load of construction kits</param>
    /// <returns></returns>
    Task ImportCkModelAsync(CkModelId ckModelId, OperationResult operationResult);

    /// <summary>
    ///     Imports the given CK model version, but skips the import when the tenant already has a
    ///     strictly-newer version installed (downgrade guard). Since CK v2 F1.0-S1 (AB#5900) this is the same
    ///     guard as <see cref="ImportCkModelAsync(CkModelId, OperationResult)" />; it additionally logs errors of
    ///     the operation result. Use this when a service ensures its own
    ///     embedded (source-generated) model version is present without ever clobbering a newer one a
    ///     sibling deploy may have installed — e.g. a feature-service importing its model on enable.
    ///     Idempotent: a no-op when the exact version is already present.
    /// </summary>
    /// <param name="ckModelId">The embedded CK model id (name + version) to ensure is present.</param>
    Task ImportCkModelWithDowngradeGuardAsync(CkModelId ckModelId);

    /// <summary>
    ///     Returns true if a construction kit model with EXACTLY the given id (name and version) is installed and
    ///     <c>Available</c>. Exact means exact: since the embedded-import downgrade guard (CK v2 F1.0-S1, AB#5900) a
    ///     tenant may legitimately have a NEWER version than the one a service embeds, and this method then returns
    ///     false. To ask "is my embedded version or a newer one installed", use <see cref="IsCkModelSatisfiedAsync" />.
    /// </summary>
    /// <param name="ckModelId">The construction kit model id to check</param>
    /// <returns>True, if the construction kit model exists</returns>
    Task<bool> IsCkModelExistingAsync(CkModelId ckModelId);

    /// <summary>
    ///     Returns true if a construction kit model with the name of <paramref name="minimumModelId" /> is installed
    ///     and <c>Available</c> at that version or a newer one (any major). This is the check a service needs for its
    ///     own embedded model after CK v2 F1.0-S1 (AB#5900): the guard keeps a newer installed version, so an exact
    ///     check (<see cref="IsCkModelExistingAsync" />) reports a usable model as missing.
    /// </summary>
    /// <param name="minimumModelId">The model name and the lowest acceptable version, typically the embedded id.</param>
    Task<bool> IsCkModelSatisfiedAsync(CkModelId minimumModelId);

    /// <summary>
    ///     Customizes CkEnum values in the repository
    /// </summary>
    /// <param name="ckEnumId">Construction kit enum id</param>
    /// <param name="ckEnumUpdates">Describes the updates to the enum</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns></returns>
    Task CustomizeCkEnumAsync(CkId<CkEnumId> ckEnumId, ICollection<CkEnumUpdate> ckEnumUpdates,
        CancellationToken? cancellationToken = null);

    #endregion
}
