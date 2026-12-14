using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Runtime.Contracts.MongoDb;

public interface ISystemContext : ITenantContext
{
    /// <summary>
    /// Returns true if the system tenant exists.
    /// </summary>
    /// <remarks>
    /// This method checks if the database exists and the system model is available.
    /// </remarks>
    /// <returns></returns>
    Task<bool> IsSystemTenantExistingAsync();

    /// <summary>
    /// Creates the system tenant.
    /// </summary>
    /// <returns></returns>
    Task CreateSystemTenantAsync();
    
    /// <summary>
    /// Clears data of the system tenant.
    /// </summary>
    /// <returns></returns>
    Task ClearSystemTenantAsync();
    
    /// <summary>
    /// Deletes the system tenant.
    /// </summary>
    /// <returns></returns>
    Task DeleteSystemTenantAsync();

    /// <summary>
    /// Gets every tenant registered on this installation, regardless of its logical parent tenant.
    /// </summary>
    /// <remarks>
    /// The system database doubles as the platform-wide routing registry, so this enumerates the
    /// full registry. Use this for installation-wide concerns (token cleanup, CORS, health checks,
    /// observability). For the logical hierarchy — direct children of a tenant — use
    /// <see cref="ITenantContext.GetChildTenantsAsync"/>, which filters by parent (AB#5025).
    /// </remarks>
    /// <param name="adminSession">Admin session to read the registry</param>
    /// <param name="skip">Number of tenants to skip</param>
    /// <param name="take">Number of tenants to take</param>
    /// <returns>List of all registered tenants</returns>
    Task<IResultSet<OctoTenant>> GetAllTenantsAsync(IOctoAdminSession adminSession, int? skip = null,
        int? take = null);

    /// <summary>
    /// Repairs the system registry (AB#6941): walks the tenant tree through the parent-local registries (the same
    /// walk as the descendants listing) and inserts every tenant that a parent registers but the system registry
    /// lacks, with <see cref="OctoTenant.ParentTenantId"/> set to that parent and id and database name normalized.
    /// </summary>
    /// <remarks>
    /// Create and attach below a non-system parent write both rows; a tenant that lost (or never got) its system
    /// row is invisible to everything that iterates <see cref="GetAllTenantsAsync"/> — client mirror provisioning,
    /// token cleanup, CORS, health checks. Rows that disagree with the parent-local registry (other parent, other
    /// database, database name used by another tenant) and registries that cannot be read are reported as
    /// conflicts and never touched; nothing is ever deleted, and the only change is the parent-id backfill below. A row whose database does not exist is the
    /// leftover of a deleted tenant (AB#6759): it is reported as a conflict whose reason starts with "stale entry" and
    /// is never inserted, so the dry run doubles as the read-only detector for stale child entries. A row whose database's
    /// ownership marker does not name this installation and that tenant id is reported as an "unverified entry" and never
    /// inserted: a parent-local row is a claim, the marker in the database is the evidence. Missing rows are collected
    /// over the whole walk and inserted afterwards only when exactly one parent registry names the id with one
    /// database, no other missing id names that database and the parent is registered; otherwise every claim is an
    /// "ambiguous claim" (or "unregistered parent") conflict and nothing is inserted for it. An inserted row always
    /// gets the system tenant as parent, never the claiming parent (the marker proves the tenant id, not the parent;
    /// AB#10583); the claim of a non-system parent is reported as an "unproven parent claim" conflict for an
    /// operator to re-parent by hand. Several platform rows of
    /// one id are one "duplicate platform row" conflict and are never changed. The walk reads the registry of every
    /// platform row (also of tenants no parent-local row leads to); when any registry cannot be read, nothing is
    /// inserted, no parent id is backfilled, and those rows are "incomplete walk" conflicts. Platform rows without a
    /// parent id that no other tenant's registry names get the system tenant as the parent
    /// (<see cref="TenantRegistryReconcileResult.ParentBackfilled"/>); a legacy row another tenant's registry names is a
    /// conflict ("unconfirmed parent") and stays unchanged, because a parent-local row is no proof; child
    /// resolves follow only platform rows that name the resolving parent. Idempotent: a second run inserts nothing.
    /// The walk reads through detached contexts, so it has none of the resolve-time side effects (CK imports,
    /// ownership stamps). With <paramref name="apply"/> false (the default) nothing is written.
    /// </remarks>
    /// <param name="adminSession">Admin session of the system tenant; with <paramref name="apply"/> the caller
    /// starts and commits the transaction.</param>
    /// <param name="apply">True to write the missing rows, false for a dry run.</param>
    Task<TenantRegistryReconcileResult> ReconcileTenantRegistryAsync(IOctoAdminSession adminSession,
        bool apply = false);

    /// <summary>
    ///     Lists the tenant databases of this instance whose ownership is not unambiguous (AB#8796): no
    ///     ownership marker, the marker of another OctoMesh instance, or a registration in another system
    ///     database on the same MongoDB server as well, or a registry row that names a system database. With
    ///     <paramref name="stamp"/> it writes the marker of this instance only for unambiguous databases — no
    ///     marker, registered only here and not a system database — and leaves every other database untouched;
    ///     they stay listed. It never writes into another instance's system database or into a database another
    ///     instance registers. Idempotent: a second run stamps nothing new and
    ///     lists the same ambiguous databases. Without <paramref name="stamp"/> nothing is written.
    /// </summary>
    /// <remarks>
    ///     Reads the registries of all system databases on the server with the admin client. A registry row
    ///     whose database does not exist is counted, never stamped (stamping would create the database).
    ///     A double registration is resolved by detaching the tenant in one of the instances.
    /// </remarks>
    /// <param name="adminSession">Admin session of the system tenant.</param>
    /// <param name="stamp">True to stamp the unambiguous unmarked databases, false to list only.</param>
    Task<TenantOwnershipReviewResult> ReviewTenantOwnershipAsync(IOctoAdminSession adminSession, bool stamp = false);

    /// <summary>
    /// Gets based on the tenant id the tenant context.
    /// </summary>
    /// <param name="tenantId">The tenant id (also supports the system tenant id)</param>
    /// <returns></returns>
    Task<ITenantContext> FindTenantContextAsync(string tenantId);

    /// <summary>
    /// Gets based on the tenant id the tenant context.
    /// </summary>
    /// <param name="tenantId">The tenant id (also supports the system tenant id)</param>
    /// <returns>The tenant context or null if not found</returns>
    Task<ITenantContext?> TryFindTenantContextAsync(string tenantId);

    /// <summary>
    /// Lightweight registry-only probe: whether <paramref name="tenantId"/> is the system tenant or
    /// has a tenant record in the system registry. Unlike <see cref="TryFindTenantContextAsync"/> it
    /// builds no tenant context and triggers no resolve-time CK model imports, so it is cheap enough
    /// to gate high-frequency event consumers (AB#4829). Returns false when the system tenant itself
    /// is not available (the registry is unreadable then — callers treat that like the quiet
    /// bootstrap skip the setup path already performs).
    /// </summary>
    Task<bool> IsTenantRegisteredAsync(string tenantId);

    /// <summary>
    /// Gets based on the tenant id the tenant repository.
    /// </summary>
    /// <param name="tenantId">The tenant id (also supports the system tenant id)</param>
    /// <returns>The tenant repository</returns>
    Task<ITenantRepository> FindTenantRepositoryAsync(string tenantId);

    /// <summary>
    /// Tries to get based on the tenant id the tenant repository.
    /// </summary>
    /// <param name="tenantId">The tenant id (also supports the system tenant id)</param>
    /// <returns>The tenant repository or null if not found</returns>
    Task<ITenantRepository?> TryFindTenantRepositoryAsync(string tenantId);

    /// <summary>
    /// Lightweight repository access for a tenant that is already known from the registry (AB#6308).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Takes the tenant's database name from <paramref name="tenant"/> (an entry read via
    /// <see cref="GetAllTenantsAsync"/> or <see cref="ITenantContext.TryGetChildTenantAsync"/>) and builds
    /// the repository without any I/O: no <see cref="IsSystemTenantExistingAsync"/> probe
    /// (2x <c>listDatabases</c>, <c>listCollections</c>, system CK-model read), no registry lookup, no admin
    /// session and none of the resolve-time side effects of <see cref="FindTenantRepositoryAsync"/>
    /// (system / stream-data / service-managed CK-model imports, ownership stamp).
    /// </para>
    /// <para>
    /// Use it for read paths that touch a handful of collections in many tenants per request, such as
    /// token issuance or tenant discovery. Use <see cref="FindTenantRepositoryAsync"/> where the tenant must be
    /// brought up to date or its existence verified. The caller is trusted for <paramref name="tenant"/>: it
    /// must come from the registry, it is not verified here. A registered tenant whose database or CK model is
    /// missing fails on the first query, like any other repository access.
    /// </para>
    /// </remarks>
    /// <param name="tenant">A registered tenant, including its database name (the system tenant is supported).</param>
    /// <returns>The tenant repository, never null.</returns>
    ITenantRepository GetRegisteredTenantRepository(OctoTenant tenant);

    /// <summary>
    /// Re-ensures the MongoDB user of a registered tenant's database through the admin connection (AB#8177).
    /// </summary>
    /// <remarks>
    /// The tenant database user is created only when a tenant is created or attached. If it disappears later
    /// (restored or re-created MongoDB, manual cleanup), every access to that tenant's database fails with an
    /// authentication error and nothing re-creates the user. The tenant setup retry calls this before it retries,
    /// so one retry cycle heals the tenant. Idempotent and cheap (one <c>usersInfo</c> when the user exists).
    /// Throws when the admin connection is not available or not authorized, so callers wrap it best-effort.
    /// </remarks>
    /// <param name="tenantId">The tenant id (also supports the system tenant id).</param>
    /// <returns>What happened to the user, see <see cref="TenantDatabaseUserEnsureResult"/>.</returns>
    Task<TenantDatabaseUserEnsureResult> EnsureTenantDatabaseUserAsync(string tenantId);

    /// <summary>
    /// Ensures that the system construction kit model is imported into the tenant with the correct version.
    /// </summary>
    /// <returns>></returns>
    Task EnsureSystemCkModelAsync();

    /// <summary>
    /// Invalidates the per-process tenant-resolve auto-import guards for the given tenant so the next
    /// resolve re-imports its service-managed CK models (e.g. <c>System.UI</c>) and StreamData model.
    /// </summary>
    /// <remarks>
    /// Call this from the Pre-update / Pre-delete tenant lifecycle events. A delete+recreate of a tenant
    /// within one process lifetime would otherwise skip the guarded auto-import and leave the fresh tenant
    /// without those models (AB#4294 regression). Safe no-op when the tenant has no guard entries. A pooled adapter
    /// calls it when a lease ends; it also drops the tenant's recorded ownership conflict and the runtime read
    /// guard's unknown-caller throttle of the tenant (AB#9824).
    /// </remarks>
    /// <param name="tenantId">The tenant whose resolve-import guards should be cleared.</param>
    void InvalidateTenantResolveImportGuards(string tenantId);

    /// <summary>
    /// Drops the cached MongoDB repository clients — and with them their connection pools — for a tenant's
    /// database, so the next access builds a fresh client that authenticates anew.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The admin and user repository clients are cached per database name for the lifetime of the process.
    /// Dropping a tenant also drops its database user, which invalidates the authentication of every
    /// connection already open in those pools: the driver does not re-authenticate an existing connection,
    /// so each one keeps failing with MongoDB error 13 (<c>"... requires authentication"</c>) even after the
    /// tenant is re-created and the user exists again. That is what left a re-created tenant unusable until
    /// the process was restarted (AB#4690).
    /// </para>
    /// <para>
    /// Call this from the tenant delete and create lifecycle events. The database name is resolved from the
    /// tenant record when <paramref name="databaseName"/> is not supplied; pass it explicitly when the
    /// record is already gone. Safe no-op when nothing is cached.
    /// </para>
    /// </remarks>
    /// <param name="tenantId">The tenant whose cached repository clients should be dropped.</param>
    /// <param name="databaseName">Its database name; resolved from the tenant record when omitted.</param>
    Task InvalidateTenantRepositoryClientsAsync(string tenantId, string? databaseName = null,
        CancellationToken cancellationToken = default);

    #region Backup and Restore

    /// <summary>
    /// Creates a backup of a tenant's database to a gzipped archive file.
    /// </summary>
    /// <param name="tenantId">The tenant ID to backup</param>
    /// <param name="archiveFilePath">Path where the backup archive will be created</param>
    /// <param name="detachTenant">If true, detaches the tenant before backup (default: false)</param>
    /// <param name="timeout">Timeout for dump operation</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Command result indicating success or failure of the backup operation</returns>
    Task<CommandResult> BackupTenantAsync(string tenantId, string archiveFilePath,
        bool detachTenant = false, TimeSpan? timeout = null, CancellationToken? cancellationToken = null);

    /// <summary>
    /// Restores a tenant's database from a gzipped archive file.
    /// </summary>
    /// <param name="tenantId">The tenant ID to restore</param>
    /// <param name="databaseName">The database name to restore to</param>
    /// <param name="archiveFilePath">Path to the backup archive file</param>
    /// <param name="sourceDatabaseName">Optional source database name in the archive. If provided and different from databaseName, enables namespace mapping to restore to a different database name.</param>
    /// <param name="dropExistingTenant">If true, drops existing tenant before restore (default: true)</param>
    /// <param name="attachTenant">If true, attaches the tenant after restore (default: true)</param>
    /// <param name="timeout">Timeout for restore operation</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="overrideForeignOwnership">
    /// Deliberate administrator override of the cross-instance ownership guard (AB#8672). By default the
    /// restore is refused when the target database belongs to another OctoMesh instance on the same MongoDB
    /// server: it is another instance's system database, its ownership marker names a different system
    /// database, or another instance's system database registers it. When true, the restore overwrites a
    /// tenant database of another instance anyway and logs the override as a warning naming the owner. Never
    /// overrides the refusal of a system database (this instance's or another's), MongoDB's databases or a
    /// database registered to another tenant of this instance. A database another instance still registers
    /// is restored with the override only when <paramref name="attachTenant"/> is false: attaching it would
    /// register one database in two instances, so detach it in that instance first.
    /// </param>
    /// <param name="keepIdentity">
    /// Takes the identity data of a foreign archive over (a migration between tenants). By default the identity data of
    /// an archive that does not record this tenant of this installation as its source is dropped, and a restore over an
    /// existing tenant keeps that tenant's identity data. The opt-in is logged and named in the result. Shadow users and
    /// clients, client mirror copies, persisted tokens, authorizations, grants and sessions, data protection keys and
    /// verified external identifiers are never taken over, also from the tenant's own archive.
    /// </param>
    /// <returns>Command result indicating success or failure of the restore operation</returns>
    Task<CommandResult> RestoreTenantAsync(string tenantId, string databaseName, string archiveFilePath,
        string? sourceDatabaseName = null, bool dropExistingTenant = true, bool attachTenant = true,
        TimeSpan? timeout = null, CancellationToken? cancellationToken = null, bool overrideForeignOwnership = false,
        bool keepIdentity = false);

    /// <summary>
    /// Clones an existing tenant into a new temporary tenant via dump+restore. The caller
    /// is responsible for calling <see cref="ITenantContext.DropChildTenantAsync"/> on the
    /// temp tenant when done — this method does not auto-cleanup the temp tenant.
    /// </summary>
    /// <remarks>
    /// AB#4209 Step 5 — used by the <c>DumpTenant --clean</c> orchestrator
    /// (bot-services) to clone a tenant into an isolated temp tenant before stripping
    /// <c>overlay:*</c> URI entries and re-dumping. Cloning isolates the cleanup from the
    /// live tenant so OIDC traffic against the source is unaffected.
    /// </remarks>
    /// <param name="sourceTenantId">The tenant to clone from. Must be attached.</param>
    /// <param name="tempTenantId">The new tenant ID to attach the clone as. Must not already exist.</param>
    /// <param name="tempDatabaseName">The new database name to restore the clone into. Must not already exist.</param>
    /// <param name="timeout">Timeout applied to each of the underlying dump + restore steps independently.</param>
    /// <param name="cancellationToken">Cancellation token propagated to both steps.</param>
    Task<CommandResult> CloneTenantToTempAsync(string sourceTenantId, string tempTenantId,
        string tempDatabaseName, TimeSpan? timeout = null, CancellationToken? cancellationToken = null);

    /// <summary>
    /// Checks whether a physical database with the given name exists.
    /// </summary>
    /// <param name="databaseName">The database name to check (used verbatim, no normalization)</param>
    Task<bool> IsDatabaseExistingAsync(string databaseName);

    /// <summary>
    /// Whether the system tenant may be bootstrapped: true when the system database does not exist,
    /// or exists only as an infrastructure shell — materialized by the engine's own plumbing
    /// collections (tenant lifecycle, setup retry, locks) before the system tenant was created
    /// (AB#4854). A system database carrying any real collection reports false; the AB#4762
    /// protection (never bootstrap over — let alone drop — a database with data) is unchanged.
    /// </summary>
    Task<bool> IsSystemDatabaseBootstrappableAsync();

    /// <summary>
    /// Returns the id of the tenant that the platform-wide registry maps to the given database name,
    /// or <c>null</c> when no tenant claims it.
    /// </summary>
    /// <remarks>
    /// Lets callers that write to a database outside the tenant create/attach paths — above all the
    /// restore, which runs <c>mongorestore --drop</c> against an operator-supplied name — check first
    /// that they are not about to overwrite another tenant's data (AB#4762).
    /// </remarks>
    /// <param name="databaseName">The database name to look up; normalized internally.</param>
    Task<string?> TryGetTenantIdByDatabaseNameAsync(string databaseName);

    #endregion
}
