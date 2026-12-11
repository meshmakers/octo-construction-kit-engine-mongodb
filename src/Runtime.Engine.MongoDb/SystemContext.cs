using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb;

// ReSharper disable once UnusedMember.Global
public class SystemContext : TenantContext, ISystemContext
{
    private readonly IServiceProvider _serviceProvider;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SystemContext" /> class.
    /// </summary>
    /// <param name="loggerFactory"></param>
    /// <param name="systemConfiguration"></param>
    /// <param name="serviceProvider"></param>
    public SystemContext(ILoggerFactory loggerFactory,
        IOptions<OctoSystemConfiguration> systemConfiguration,
        IServiceProvider serviceProvider)
        : base(loggerFactory, systemConfiguration, serviceProvider,
            systemConfiguration.Value.SystemTenantId.NormalizeString(),
            NormalizeDatabaseName(systemConfiguration.Value.SystemDatabaseName))
    {
        _serviceProvider = serviceProvider;
    }

    #region System database handling

    // ReSharper disable once MemberCanBePrivate.Global
    public async Task CreateSystemTenantAsync()
    {
        if (await IsSystemTenantExistingAsync())
        {
            throw TenantException.SystemTenantAlreadyExisting();
        }

        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);
        var normalizedTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();

        // IsSystemTenantExistingAsync above is false whenever the System CK model is missing or older than
        // the embedded version (a newer one counts as existing since CK v2 F1.0-S1, AB#5900) - even when
        // the database itself is present and full of data.
        // Bootstrapping over it used to run into the database-exists guard inside the try below, whose
        // catch then dropped the entire platform database (AB#4762). Refuse instead: the caller must
        // repair the CK model, not re-create the tenant. Deliberately explicit rather than generic -
        // this path has no untrusted caller and it fails host startup.
        // An infrastructure-only shell is exempt from the refusal (AB#4854): on a virgin server the
        // engine's own plumbing (lifecycle probe index, a setup-retry record from an earlier failed
        // attempt) can materialize the system database before this bootstrap runs, and refusing to
        // bootstrap over that shell wedged every fresh install — the datasource user was never created.
        var databaseExisted = await IsDatabaseExistingAsync(normalizedDatabaseName);
        if (databaseExisted && !await IsDatabaseMaterializedOnlyByInfrastructureAsync(normalizedDatabaseName))
        {
            throw TenantException.SystemTenantDatabaseNotBootstrappable(normalizedDatabaseName);
        }

        // Guards the destructive rollback below (mirrors CreateChildTenantAsync, AB#4762): it stays
        // false until we have provably created the database ourselves. Nothing that runs before it
        // is set may ever reach the drop — in particular a racing second replica whose
        // CreateTenantInternalAsync throws because the name was taken in the meantime.
        var databaseCreated = false;

        try
        {
            Guid correlationId = Guid.NewGuid();
            // Distribute updates (pre) to inform other services.
            await _tenantNotifications.NotifyPreTenantCreateAsync(normalizedTenantId, correlationId);

            // Create the database
            await CreateTenantInternalAsync(normalizedDatabaseName, allowInfrastructureMaterializedDatabase: true);
            databaseCreated = true;

            // Restore the tenant system model on the newly created repository
            var ckModelRepository = CreateRepositoryDataSourceAsAdmin(normalizedDatabaseName, normalizedTenantId);

            OperationResult operationResult = new();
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

            await _ckModelRepositoryService.UpdateModelAsync(ckCompiledModelRoot,
                new TenantDatabaseSourceIdentifier(null, ckModelRepository, normalizedTenantId));

            // AB#8672: mark the database as a system database at once, so an instance without any tenant
            // is recognised by the other instances on the server.
            await TryStampSystemDatabaseMarkerAsync();

            // Distribute updates (post) to inform other services.
            await _tenantNotifications.NotifyPosTenantCreateAsync(normalizedTenantId, correlationId);
        }
        catch (Exception e)
        {
            // Roll back the (partially) created system database + user before surfacing the failure
            // (AB#1958). The event-log write is a no-op while the system tenant itself does not yet
            // exist, but the database/user rollback prevents a half-created system tenant.
            // Drop ONLY what this operation created from nothing (AB#4854): a pre-existing
            // infrastructure shell holds other services' durable bookkeeping (setup-retry queue,
            // lifecycle records, locks) and was possibly just fully bootstrapped by a racing
            // replica — the database of an attempt that started over an existing shell is kept.
            await CleanupFailedTenantCreationAsync(normalizedDatabaseName, normalizedTenantId,
                Guid.NewGuid(), e, dropDatabaseAndUser: databaseCreated && !databaseExisted);
            throw TenantException.CreateSystemTenantFailed(e);
        }
    }

    // ReSharper disable once UnusedMember.Global
    public async Task ClearSystemTenantAsync()
    {
        if (!await IsSystemTenantExistingAsync())
        {
            throw TenantException.SystemTenantDatabaseNotExisting();
        }

        await DeleteSystemTenantAsync();
        await CreateSystemTenantAsync();
    }


    // ReSharper disable once UnusedMember.Global
    public async Task DeleteSystemTenantAsync()
    {
        if (!await IsSystemTenantExistingAsync())
        {
            throw TenantException.SystemTenantDatabaseNotExisting();
        }

        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);
        var normalizedTenantId = _systemConfiguration.Value.SystemTenantId.NormalizeString();
        Guid correlationId = Guid.NewGuid();

        try
        {
            await _tenantNotifications.NotifyPreTenantDeleteAsync(normalizedTenantId, correlationId);
            await _adminRepositoryClient.DropRepositoryAsync(normalizedDatabaseName);
        }
        catch (MongoCommandException)
        {
            throw TenantException.DeleteSystemTenantFailed();
        }
        finally
        {
            await _tenantNotifications.NotifyPosTenantDeleteAsync(normalizedTenantId, correlationId);
        }
    }

    public async Task<ITenantContext> FindTenantContextAsync(string tenantId)
    {
        var tenantContext = await TryFindTenantContextAsync(tenantId);
        if (tenantContext == null)
        {
            throw TenantException.TenantDoesNotExist(tenantId);
        }
        return tenantContext;
    }

    public async Task<bool> IsTenantRegisteredAsync(string tenantId)
    {
        if (tenantId.NormalizeString() == TenantId)
        {
            return await IsSystemTenantExistingAsync();
        }

        if (!await IsSystemTenantExistingAsync())
        {
            // Without the system tenant the registry is unreadable; report unregistered so callers
            // treat this like the quiet bootstrap skip the setup path already performs.
            return false;
        }

        // Pure registry read — deliberately NOT TryGetChildTenantContextAsync, whose resolve runs the
        // CK model auto-imports; this probe gates per-CK-import events and must stay cheap (AB#4829).
        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        var exists = await IsChildTenantExistingAsync(session, tenantId);
        await session.CommitTransactionAsync();
        return exists;
    }

    public async Task<ITenantContext?> TryFindTenantContextAsync(string tenantId)
    {
        // 🔴 AB#4924 — before anything that needs installation-wide authority. The probe below opens
        // the ADMIN connection (listDatabases) and reads the system CK model, and the registry lookup
        // after it reads the system database; a process that must do both holds the installation's
        // admin and datasource credentials. An adapter-pool member holds neither: it is told where the
        // leased tenant lives, by the party that resolved it before granting the lease.
        //
        // Optional on purpose — GetService, not GetRequiredService. No host registers a source unless
        // it is a pool member, and one that does not takes the unchanged path below.
        // A tenant restore that raises a service-managed model of its still unattached database: its migrations resolve
        // exactly that tenant id, in exactly that async flow, to the restored database (RestoringTenantScope). Detached
        // like a leased tenant: no System or service-managed import into the restored database from here.
        if (RestoringTenantScope.TryGetDatabaseName(tenantId, out var restoringDatabaseName))
        {
            return CreateDetachedTenantContext(tenantId, restoringDatabaseName);
        }

        // A tenant created with a blueprint: its registry entry is still in the creating transaction (AB#8796), so the
        // blueprint's CK model install resolves exactly that tenant id, in exactly that async flow, to its new database
        // (CreatingTenantScope, AB#10060). The creation already imported the System model; the first resolve after the
        // commit runs the registry path with its imports as before.
        if (CreatingTenantScope.TryGetDatabaseName(tenantId, out var creatingDatabaseName))
        {
            return CreateDetachedTenantContext(tenantId, creatingDatabaseName);
        }

        var locationSource = _serviceProvider.GetService<ITenantLocationSource>();
        if (locationSource is not null
            && locationSource.TryGetDatabaseName(tenantId, out var leasedDatabaseName))
        {
            return CreateDetachedTenantContext(tenantId, leasedDatabaseName);
        }

        if (!await IsSystemTenantExistingAsync())
        {
            throw TenantException.SystemTenantDatabaseNotExisting();
        }

        ITenantContext tenantContext = this;
        if (tenantId.NormalizeString() != TenantId)
        {
            var childTenantContext = await TryGetChildTenantContextAsync(tenantId);
            if (childTenantContext == null)
            {
                return null;
            }
            tenantContext = childTenantContext;
        }
        else
        {
            // The system tenant resolves to `this` and bypasses TryGetChildTenantContextAsync, so the
            // service-managed descriptor import (e.g. System.UI into octosystem) must fire here too.
            await EnsureServiceManagedCkModelsImportedAsync();
        }

        return tenantContext;
    }


    public async Task<ITenantRepository> FindTenantRepositoryAsync(string tenantId)
    {
        var tenantContext = await FindTenantContextAsync(tenantId);
        return tenantContext.GetTenantRepository();
    }

    /// <inheritdoc />
    public ITenantRepository GetRegisteredTenantRepository(OctoTenant tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);

        if (tenant.TenantId.NormalizeString() == TenantId)
        {
            return GetTenantRepository();
        }

        // Same detached construction the adapter-pool path uses (AB#4924): a TenantContext is only wiring,
        // the repository it hands out opens connections lazily. Nothing here touches MongoDB.
        return CreateDetachedTenantContext(tenant.TenantId, tenant.DatabaseName).GetTenantRepository();
    }

    /// <inheritdoc />
    public async Task<TenantDatabaseUserEnsureResult> EnsureTenantDatabaseUserAsync(string tenantId)
    {
        ArgumentValidation.ValidateString(nameof(tenantId), tenantId);

        var normalizedTenantId = tenantId.NormalizeString();
        string databaseName;
        if (normalizedTenantId == TenantId)
        {
            databaseName = DatabaseName;
        }
        else
        {
            // Pure registry read, no CK import and no tenant-database access: this runs precisely because
            // the tenant database cannot be opened with its own user.
            using var session = await GetAdminSessionAsync();
            session.StartTransaction();
            var tenant = await TryGetChildTenantAsync(session, normalizedTenantId);
            await session.CommitTransactionAsync();
            if (tenant == null)
            {
                return TenantDatabaseUserEnsureResult.TenantNotRegistered;
            }

            databaseName = tenant.DatabaseName;
        }

        var normalizedDatabaseName = NormalizeDatabaseName(databaseName);
        var user = string.Format(_systemConfiguration.Value.DatabaseUser, normalizedDatabaseName);
        var created = await _adminRepositoryClient.EnsureUserAsync(
            _systemConfiguration.Value.AuthenticationDatabaseName, normalizedDatabaseName, user,
            _systemConfiguration.Value.DatabaseUserPassword);
        if (!created)
        {
            return TenantDatabaseUserEnsureResult.AlreadyPresent;
        }

        // Error level on purpose: the user of a registered tenant vanished, which should not happen.
        _serviceProvider.GetRequiredService<ILogger<SystemContext>>().LogError(
            "The MongoDB user '{DatabaseUser}' of tenant '{TenantId}' (database '{DatabaseName}') was missing and " +
            "has been re-created; tenant access failed with authentication errors until now",
            user, normalizedTenantId, normalizedDatabaseName);
        // Connections opened while the user was missing never authenticated; do not let a cached client hand them out.
        await InvalidateTenantRepositoryClientsAsync(normalizedTenantId, normalizedDatabaseName)
            .ConfigureAwait(false);
        return TenantDatabaseUserEnsureResult.Created;
    }

    public async Task<ITenantRepository?> TryFindTenantRepositoryAsync(string tenantId)
    {
        var tenantContext = await TryFindTenantContextAsync(tenantId);
        if (tenantContext == null)
        {
            return null;
        }
        return tenantContext.GetTenantRepository();
    }

    // ReSharper disable once MemberCanBePrivate.Global
    public async Task<bool> IsSystemTenantExistingAsync()
    {
        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);

        if (await IsDatabaseExistingAsync(normalizedDatabaseName))
        {
            // An infrastructure-only shell is not an existing system tenant (AB#4854). The check must
            // run BEFORE the CK model read below: that read uses the datasource-user connection, and
            // on a shell that user does not exist yet — the read then fails the whole probe with an
            // authentication error instead of answering "false", wedging every caller at startup.
            if (await IsDatabaseMaterializedOnlyByInfrastructureAsync(normalizedDatabaseName))
            {
                return false;
            }

            // By name, embedded version or newer (CK v2 F1.0-S1, G-H2): the downgrade guard keeps a newer System
            // that another service installed, and an exact check would report this database as having no usable
            // System model — an older identity then refuses to start ("carries no usable System CK model") and
            // older services throw SystemTenantDatabaseNotExisting on every request.
            if (await IsCkModelSatisfiedAsync(SystemCkIds.CkModelId))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<IResultSet<OctoTenant>> GetAllTenantsAsync(IOctoAdminSession adminSession, int? skip = null,
        int? take = null)
    {
        var tenantRepository = GetTenantRepositoryAsAdmin();

        // Deliberately unfiltered: the system database doubles as the platform-wide routing registry,
        // so this returns every tenant of the installation regardless of its logical parent. This is
        // the enumeration for installation-wide concerns (token cleanup, CORS, health checks,
        // observability); GetChildTenantsAsync returns direct children only (AB#5025).
        // Engine-internal registry read, suppressed: the mesh adapter's cross-tenant guard reads the registry inside
        // the node, and that read must not take the node's one report for its own read (AB#9824).
        var result = await ReadRegistryAsync(() => tenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession,
            RtEntityQueryOptions.Create(), skip, take));
        // Carry the logical parent (AB#5311): the registry rows are stamped with it, and a consumer
        // walking the hierarchy from this enumeration (identity's scoped tenant discovery) otherwise
        // sees every tenant as a direct child of the system tenant.
        return new ResultSet<OctoTenant>(
            result.Items.Select(d => new OctoTenant(d.TenantId, d.DatabaseName, d.ParentTenantId)),
            result.TotalCount, null, null);
    }

    /// <inheritdoc />
    public async Task<TenantOwnershipReviewResult> ReviewTenantOwnershipAsync(IOctoAdminSession adminSession,
        bool stamp = false)
    {
        var tenants = new List<(string TenantId, string DatabaseName, bool DatabaseExists)>();
        foreach (var tenant in (await GetAllTenantsAsync(adminSession)).Items)
        {
            var databaseName = NormalizeDatabaseName(tenant.DatabaseName);
            tenants.Add((tenant.TenantId.NormalizeString(), databaseName, await IsDatabaseExistingAsync(databaseName)));
        }

        return await _serviceProvider.GetRequiredService<TenantOwnershipReview>().RunAsync(
            NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName), tenants, stamp);
    }

    /// <summary>
    ///     Start of the conflict reason for a stale parent-local row (AB#6759); a dry run lists them under this marker.
    /// </summary>
    public const string StaleEntryReasonPrefix = "stale entry";

    /// <summary>
    ///     Start of the conflict reason for a parent-local row whose database's ownership marker does not name this
    ///     installation and that tenant: the reconcile never inserts it.
    /// </summary>
    public const string UnverifiedEntryReasonPrefix = "unverified entry";

    /// <summary>
    ///     Start of the conflict reason for a platform row without a parent id that the registry of a tenant other
    ///     than the system tenant names: the reconcile never sets that parent on its own.
    /// </summary>
    public const string UnconfirmedParentReasonPrefix = "unconfirmed parent";

    /// <summary>
    ///     Start of the conflict reason for a tenant the platform registry lacks that more than one parent registry
    ///     names (or whose database another missing id names as well): the reconcile inserts none of the claims.
    /// </summary>
    public const string AmbiguousClaimReasonPrefix = "ambiguous claim";

    /// <summary>
    ///     Start of the conflict reason for a lost tenant the reconcile restored under the system tenant although a
    ///     non-system parent's registry claims it: the claim is no proof (the ownership marker names the tenant, not
    ///     the parent, and a copy of a lost tenant's row planted before System 2.11.0 passes it), so an operator
    ///     re-parents the row by hand once the real parent is confirmed.
    /// </summary>
    /// <remarks>
    ///     Deliberately not starting with <see cref="UnconfirmedParentReasonPrefix" />, so a caller that sorts conflicts
    ///     by prefix does not count a restored tenant as an untouched legacy row.
    /// </remarks>
    public const string UnprovenParentClaimReasonPrefix = "unproven parent claim";

    /// <summary>
    ///     Start of the conflict reason for a missing tenant whose only claiming parent has no platform row itself and
    ///     was not inserted by the same run (for example because its own claim was ambiguous).
    /// </summary>
    public const string UnregisteredParentReasonPrefix = "unregistered parent";

    /// <summary>
    ///     Start of the conflict reason for a tenant id the platform registry holds more than one row for: the
    ///     reconcile changes none of them (no parent-id backfill).
    /// </summary>
    public const string DuplicatePlatformRowReasonPrefix = "duplicate platform row";

    /// <summary>
    ///     Start of the conflict reason for every missing tenant of a run in which a registry could not be read: a
    ///     competing claim may be in that registry, so the reconcile inserts nothing (fail closed).
    /// </summary>
    public const string IncompleteWalkReasonPrefix = "incomplete walk";

    /// <summary>
    ///     Reason, inside the "could not be read" conflict of a tenant, when its platform row names a database name
    ///     MongoDB does not accept (<see cref="MongoDatabaseNameRules" />). The walk never opens such a database (in
    ///     AB#10583 opening one made mongod abort the open transactions of other sessions); the registry counts as
    ///     unreadable, so the run fails closed exactly as for a read that failed.
    /// </summary>
    public const string InvalidDatabaseNameReason = "invalid database name";

    /// <summary>
    ///     Sets the parent id of platform rows written before the field existed. Child resolves, listings and deletes
    ///     only follow a platform row that names the resolving tenant as the parent, so a legacy row without one is
    ///     unreachable from any parent but the system tenant until it is set. A row that no other tenant's registry
    ///     names is a child of the system tenant (its registry is where it lives) and gets the system tenant id. A row
    ///     that another tenant's registry names is reported as a conflict and stays unchanged: that registry row is
    ///     only the claim of the parent (a tenant administrator could write it before System 2.11.0), and nothing in
    ///     the database proves it, so adopting it would hand the tenant to whoever planted the row. There is no
    ///     automated re-parent yet: the tenant stays reachable from the system tenant only. Detach and attach is
    ///     no way out (the detach removes the platform row and the ownership marker, and the attach then refuses
    ///     the claiming parent's remaining row), see docs/tenant-registry-and-clients.md.
    /// </summary>
    private async Task<IReadOnlyList<TenantRegistryReconcileEntry>> BackfillParentTenantIdsAsync(
        IOctoAdminSession adminSession, IReadOnlyDictionary<string, HashSet<string>> parentClaims,
        IReadOnlyList<string> unreadable, List<TenantRegistryReconcileConflict> conflicts, bool apply)
    {
        var backfilled = new List<TenantRegistryReconcileEntry>();
        if (parentClaims.Count == 0)
        {
            return backfilled;
        }

        var systemTenantRepository = GetSystemTenantRepositoryAsAdmin();
        var rows = await ReadRegistryAsync(() => systemTenantRepository.GetRtEntitiesByTypeAsync<RtTenant>(adminSession,
            RtEntityQueryOptions.Create()));
        foreach (var row in rows.Items.Where(r => string.IsNullOrWhiteSpace(r.ParentTenantId)))
        {
            var childId = row.TenantId.NormalizeString();
            if (!parentClaims.TryGetValue(childId, out var claims))
            {
                continue;
            }

            if (claims.Count > 0)
            {
                conflicts.Add(new TenantRegistryReconcileConflict(childId, string.Join(", ", claims.Order()),
                    $"{UnconfirmedParentReasonPrefix}: the platform row has no parent id and the registry of " +
                    $"{string.Join(", ", claims.Order())} names it; a parent-local row is no proof, so the parent id is " +
                    "not set; the tenant stays reachable from the system tenant only (do not detach it: there is no " +
                    "automated re-parent yet)"));
                continue;
            }

            if (unreadable.Count > 0)
            {
                // Fail closed, as for the inserts: "no other registry names it" is only known when every registry
                // was read; an unread one may be the real parent's.
                conflicts.Add(new TenantRegistryReconcileConflict(childId, TenantId.NormalizeString(),
                    $"{IncompleteWalkReasonPrefix}: the platform row has no parent id and the registry of " +
                    $"{string.Join(", ", unreadable.Order(StringComparer.OrdinalIgnoreCase))} could not be read, so " +
                    "another parent's claim may be missing; the parent id is not set until every registry can be read"));
                continue;
            }

            var parentId = TenantId.NormalizeString();
            if (apply)
            {
                row.ParentTenantId = parentId;
                await systemTenantRepository.ReplaceOneRtEntityByIdAsync(adminSession, row.RtId, row);
            }

            backfilled.Add(new TenantRegistryReconcileEntry(childId, NormalizeDatabaseName(row.DatabaseName),
                parentId));
        }

        return backfilled;
    }

    /// <summary>
    ///     Inserts the platform rows the walk found missing, in the order the walk found them (a parent before its
    ///     children). A row is inserted only when exactly one parent registry names the id, with one database, no
    ///     other missing id names that database, and the parent itself is registered (before the run or by it).
    ///     Everything else is reported and nothing of it is written: when two registries claim a tenant that lost its
    ///     platform row, one of the claims may be a row a tenant administrator planted before System 2.11.0 (a copy
    ///     of the real row passes the marker check, which names the tenant, not the parent). For the same reason a
    ///     single claim is no proof either: the row is inserted with the system tenant as parent, never the claiming
    ///     parent, and a claim of a non-system parent is reported as "unproven parent claim" so that an operator
    ///     re-parents the row by hand (docs/tenant-registry-and-clients.md). No non-system tenant gains a tenant from
    ///     the reconcile.
    /// </summary>
    private async Task InsertUnambiguousCandidatesAsync(IOctoAdminSession adminSession,
        IReadOnlyDictionary<string, List<(string ParentId, string DatabaseName)>> candidates,
        IReadOnlyList<string> candidateOrder, IReadOnlyDictionary<string, OctoTenant> byId,
        IReadOnlyList<string> unreadable, List<TenantRegistryReconcileEntry> inserted,
        List<TenantRegistryReconcileConflict> conflicts, bool apply)
    {
        if (unreadable.Count > 0)
        {
            // Fail closed: an unread registry may hold the competing claim of the real parent, so "exactly one claim"
            // cannot be decided. Nothing is inserted until every registry can be read.
            var parents = string.Join(", ", unreadable.Order(StringComparer.OrdinalIgnoreCase));
            foreach (var childId in candidateOrder)
            {
                foreach (var claim in candidates[childId].OrderBy(c => c.ParentId, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(c => c.DatabaseName, StringComparer.OrdinalIgnoreCase))
                {
                    conflicts.Add(new TenantRegistryReconcileConflict(childId, claim.ParentId,
                        $"{IncompleteWalkReasonPrefix}: the registry of {parents} could not be read, so another " +
                        "parent's claim may be missing; nothing is inserted until every registry can be read"));
                }
            }

            return;
        }

        var idsByDatabase = candidates
            .SelectMany(kv => kv.Value.Select(c => (c.DatabaseName, TenantId: kv.Key)))
            .GroupBy(x => x.DatabaseName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key,
                g => g.Select(x => x.TenantId).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var registered = new HashSet<string>(byId.Keys, StringComparer.OrdinalIgnoreCase) { TenantId };

        foreach (var childId in candidateOrder)
        {
            var claims = candidates[childId];
            if (claims.Count > 1)
            {
                var parents = string.Join(", ", claims.Select(c => c.ParentId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
                var databases = string.Join(", ", claims.Select(c => c.DatabaseName)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
                foreach (var claim in claims.OrderBy(c => c.ParentId, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(c => c.DatabaseName, StringComparer.OrdinalIgnoreCase))
                {
                    conflicts.Add(new TenantRegistryReconcileConflict(childId, claim.ParentId,
                        $"{AmbiguousClaimReasonPrefix}: the registries of {parents} name this id (databases " +
                        $"{databases}) and the platform registry has no row for it; a parent-local row is only a " +
                        "claim, so none is inserted. To clear it, an operator removes the false row from the " +
                        "claiming parent's own database by hand (callers cannot write System/Tenant and the " +
                        "stale-entry removal keeps the row) and runs the reconcile again; see " +
                        "docs/tenant-registry-and-clients.md"));
                }

                continue;
            }

            var (parentId, childDatabase) = claims[0];
            if (idsByDatabase[childDatabase].Count > 1)
            {
                conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                    $"{AmbiguousClaimReasonPrefix}: database '{childDatabase}' is named by the ids " +
                    $"{string.Join(", ", idsByDatabase[childDatabase])}; none of them is inserted"));
                continue;
            }

            if (!registered.Contains(parentId))
            {
                conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                    $"{UnregisteredParentReasonPrefix}: parent '{parentId}' has no platform row and this run did not " +
                    "insert one; the row is not inserted"));
                continue;
            }

            // The marker proves the tenant id, not the parent: the row goes under the system tenant.
            var systemParentId = TenantId.NormalizeString();
            if (apply)
            {
                await GetSystemTenantRepositoryAsAdmin().InsertOneRtEntityAsync(adminSession,
                    new RtTenant { TenantId = childId, ParentTenantId = systemParentId, DatabaseName = childDatabase });
            }

            registered.Add(childId);
            inserted.Add(new TenantRegistryReconcileEntry(childId, childDatabase, systemParentId));
            if (!string.Equals(parentId, systemParentId, StringComparison.OrdinalIgnoreCase))
            {
                conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                    $"{UnprovenParentClaimReasonPrefix}: the registry of '{parentId}' names this lost tenant; a " +
                    "parent-local row is no proof, so the platform row is restored with the system tenant as parent " +
                    "and the tenant is reachable from the system tenant only. Once the real parent is confirmed, an " +
                    "operator re-parents the row by hand; see docs/tenant-registry-and-clients.md"));
            }
        }
    }

    /// <inheritdoc />
    public async Task<TenantRegistryReconcileResult> ReconcileTenantRegistryAsync(IOctoAdminSession adminSession,
        bool apply = false)
    {
        var systemId = TenantId;
        var registry = (await GetAllTenantsAsync(adminSession)).Items.ToList();
        var byId = new Dictionary<string, OctoTenant>(StringComparer.OrdinalIgnoreCase);
        var byDatabase = new Dictionary<string, OctoTenant>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in registry)
        {
            byId.TryAdd(tenant.TenantId, tenant);
            byDatabase.TryAdd(NormalizeDatabaseName(tenant.DatabaseName), tenant);
        }

        var inserted = new List<TenantRegistryReconcileEntry>();
        var conflicts = new List<TenantRegistryReconcileConflict>();
        var alreadyPresent = 0;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { systemId };

        // Several platform rows of one id (duplicates of AB#4763) are reported once and never backfilled: which of
        // them is the tenant is not the reconcile's call.
        var duplicateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in registry.GroupBy(t => t.TenantId, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            duplicateIds.Add(group.Key);
            var databases = string.Join(", ", group.Select(t => NormalizeDatabaseName(t.DatabaseName))
                .Order(StringComparer.OrdinalIgnoreCase));
            conflicts.Add(new TenantRegistryReconcileConflict(group.Key, systemId,
                $"{DuplicatePlatformRowReasonPrefix}: the platform registry holds {group.Count()} rows for this id " +
                $"(databases {databases}); none of them is changed"));
        }

        // Platform rows without a parent id, and the parents whose own registry names them (to backfill the id).
        var parentClaims = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in registry.Where(t => string.IsNullOrWhiteSpace(t.ParentTenantId) &&
                                                   !duplicateIds.Contains(t.TenantId)))
        {
            parentClaims.TryAdd(tenant.TenantId, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        // Rows the platform registry lacks, collected during the walk and inserted only afterwards, when exactly one
        // parent claims the id: a first-claim-wins insert would hand a tenant that lost its platform row to whoever
        // planted a copy of its row and happened to be walked first.
        var candidates = new Dictionary<string, List<(string ParentId, string DatabaseName)>>(
            StringComparer.OrdinalIgnoreCase);
        var candidateOrder = new List<string>();

        // Start with the tenants the system registry itself names as direct children: rows without a parent id
        // predate the field and belong to the registry owner.
        var queue = new Queue<(string TenantId, string DatabaseName)>();
        // Every (tenant id, database) pair is read at most once; the refill below reads every pair of the platform
        // registry, so a tenant with duplicate platform rows has the registry of each of its databases read.
        var queuedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string PairKey(string tenantId, string databaseName) =>
            tenantId.NormalizeString() + "\n" + NormalizeDatabaseName(databaseName);
        foreach (var tenant in registry.Where(t => t.ParentTenantId == null ||
                                                   string.Equals(t.ParentTenantId, systemId,
                                                       StringComparison.OrdinalIgnoreCase)))
        {
            if (visited.Add(tenant.TenantId))
            {
                queuedPairs.Add(PairKey(tenant.TenantId, tenant.DatabaseName));
                queue.Enqueue((tenant.TenantId, tenant.DatabaseName));
            }
        }

        var walked = 0;
        var unreadable = new List<string>();
        while (true)
        {
            if (queue.Count == 0)
            {
                // Registered tenants that no parent-local row led to (their parent's row is missing or in conflict)
                // are walked too: a missing tenant counts as claimed by one parent only when every registered
                // registry was read, so a parent the tree walk misses cannot leave a planted copy as the only claim.
                // Each platform row counts: of a tenant with duplicate rows, every database is read.
                foreach (var tenant in registry.OrderBy(t => t.TenantId, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(t => NormalizeDatabaseName(t.DatabaseName), StringComparer.OrdinalIgnoreCase))
                {
                    if (queuedPairs.Add(PairKey(tenant.TenantId, tenant.DatabaseName)))
                    {
                        visited.Add(tenant.TenantId);
                        queue.Enqueue((tenant.TenantId, tenant.DatabaseName));
                    }
                }

                if (queue.Count == 0)
                {
                    break;
                }
            }

            var (parentId, parentDatabase) = queue.Dequeue();
            walked++;

            // Checked before any call to the server: a name MongoDB refuses is never opened. The registry counts as
            // unreadable (fail closed), with the same consequences as a read that failed. The normalized name is
            // checked because that is the name the detached context opens.
            if (!MongoDatabaseNameRules.TryValidate(NormalizeDatabaseName(parentDatabase), out var invalidNameReason))
            {
                conflicts.Add(new TenantRegistryReconcileConflict(parentId, parentId,
                    $"the registry of tenant '{parentId}' could not be read, its children were not checked: " +
                    $"{InvalidDatabaseNameReason}: {invalidNameReason}"));
                unreadable.Add(parentId);
                continue;
            }

            IReadOnlyList<RtTenant> localRows;
            try
            {
                var context = CreateDetachedTenantContext(parentId, parentDatabase);
                using var session = await context.GetAdminSessionAsync();
                session.StartTransaction();
                localRows = (await ReadRegistryAsync(() => context.GetTenantRepositoryAsAdmin()
                    .GetRtEntitiesByTypeAsync<RtTenant>(session, RtEntityQueryOptions.Create()))).Items.ToList();
                await session.CommitTransactionAsync();
            }
            catch (Exception ex)
            {
                conflicts.Add(new TenantRegistryReconcileConflict(parentId, parentId,
                    $"the registry of tenant '{parentId}' could not be read, its children were not checked: {ex.Message}"));
                unreadable.Add(parentId);
                continue;
            }

            foreach (var row in localRows)
            {
                var childId = row.TenantId.NormalizeString();
                var childDatabase = NormalizeDatabaseName(row.DatabaseName);

                if (byId.TryGetValue(childId, out var existing))
                {
                    if (!string.Equals(NormalizeDatabaseName(existing.DatabaseName), childDatabase,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                            $"the system registry names database '{existing.DatabaseName}', the registry of '{parentId}' names '{childDatabase}'"));
                        continue;
                    }

                    if (existing.ParentTenantId != null &&
                        !string.Equals(existing.ParentTenantId, parentId, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                            $"the system registry names parent '{existing.ParentTenantId}'"));
                        continue;
                    }

                    // A system row without a parent id (written before the field existed): the claim of this parent is
                    // recorded, and the backfill after the walk reports it as a conflict instead of adopting it.
                    if (parentClaims.TryGetValue(childId, out var claims))
                    {
                        claims.Add(parentId);
                    }

                    alreadyPresent++;
                }
                else if (byDatabase.TryGetValue(childDatabase, out var holder))
                {
                    conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                        $"database '{childDatabase}' is registered for tenant '{holder.TenantId}'"));
                    continue;
                }
                else if (!await IsDatabaseExistingAsync(childDatabase))
                {
                    // AB#6759: a parent-local row whose database is gone is the leftover of a deleted tenant (a
                    // delete from the system tenant used to leave it behind). Inserting it would resurrect the
                    // tenant as registered without data. Reported, never inserted, and not walked into.
                    conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                        $"{StaleEntryReasonPrefix}: database '{childDatabase}' does not exist; the row is the " +
                        "leftover of a deleted tenant and is not inserted"));
                    continue;
                }
                else if (!await IsDatabaseMarkedForTenantAsync(childDatabase, childId))
                {
                    // The parent-local row is only a claim of the parent: anyone who could write that registry could
                    // name any database of the server. The database itself must say it belongs to this tenant of this
                    // installation (its ownership marker) before the platform registry adopts it.
                    conflicts.Add(new TenantRegistryReconcileConflict(childId, parentId,
                        $"{UnverifiedEntryReasonPrefix}: the ownership marker of database '{childDatabase}' does not " +
                        $"name this installation and tenant '{childId}'; the row is not inserted. No automated step " +
                        "restores such a tenant (a system-tenant attach of this id is refused as a lost-row case, " +
                        "and the stale-entry removal keeps the row); see docs/tenant-registry-and-clients.md"));
                    continue;
                }
                else
                {
                    if (!candidates.TryGetValue(childId, out var claims))
                    {
                        claims = [];
                        candidates[childId] = claims;
                        candidateOrder.Add(childId);
                    }

                    if (!claims.Any(c => string.Equals(c.ParentId, parentId, StringComparison.OrdinalIgnoreCase) &&
                                         string.Equals(c.DatabaseName, childDatabase,
                                             StringComparison.OrdinalIgnoreCase)))
                    {
                        claims.Add((parentId, childDatabase));
                    }
                }

                if (visited.Add(childId))
                {
                    queuedPairs.Add(PairKey(childId, childDatabase));
                    queue.Enqueue((childId, childDatabase));
                }
            }
        }

        await InsertUnambiguousCandidatesAsync(adminSession, candidates, candidateOrder, byId, unreadable, inserted,
            conflicts, apply);

        var parentBackfilled = await BackfillParentTenantIdsAsync(adminSession, parentClaims, unreadable, conflicts,
            apply);

        var result = new TenantRegistryReconcileResult
        {
            Applied = apply,
            Inserted = inserted,
            ParentBackfilled = parentBackfilled,
            AlreadyPresent = alreadyPresent,
            Conflicts = conflicts,
            Visited = walked
        };
        _serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SystemContext>()
            .LogInformation("Tenant registry reconcile (AB#6941): {Summary}", result.Summary);
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> IsSystemDatabaseBootstrappableAsync()
    {
        var normalizedDatabaseName = NormalizeDatabaseName(_systemConfiguration.Value.SystemDatabaseName);

        return !await IsDatabaseExistingAsync(normalizedDatabaseName)
               || await IsDatabaseMaterializedOnlyByInfrastructureAsync(normalizedDatabaseName);
    }

    #endregion TenantId Context Handling

    #region Construction Kit Model Handling

    public Task EnsureSystemCkModelAsync()
    {
        // The infrastructure-shell guard (AB#4854) lives inside UpdateSystemCkModelAsync, at the
        // seed decision itself. A guard here would be check-then-act: a shell that materializes
        // between this method's probe and the seed would still be seeded, re-creating the wedge.
        return EnsureSystemCkModelAndRevalidateArchivesAsync();
    }

    private async Task EnsureSystemCkModelAndRevalidateArchivesAsync()
    {
        if (await UpdateSystemCkModelAsync(DatabaseName, TenantId))
        {
            // CK v2 (review G3 E-M2): archives of the system tenant are checked after a System import too.
            await RevalidateArchiveAccessAsync();
        }

        // AB#8672: the service that ensures the System CK model on every start (identity) stamps the
        // system-database marker, so an instance that predates the marker gets it on its first start with
        // this version. Only over an existing system tenant: on a virgin server the bootstrap stamps it.
        if (await IsSystemTenantExistingAsync())
        {
            await TryStampSystemDatabaseMarkerAsync();
        }
    }

    /// <summary>
    ///     Stamps the system-database marker (AB#8672, idempotent). A failure never fails the bootstrap or the start:
    ///     the instance keeps running, logs a warning and its health check reports <c>Degraded</c> with the reason
    ///     (<see cref="ITenantOwnershipConflicts.SystemDatabaseMarkerProblem" />), because without the marker the
    ///     other instances on the server recognise this system database only while it registers a tenant. The next
    ///     successful stamp clears the state.
    /// </summary>
    private async Task TryStampSystemDatabaseMarkerAsync()
    {
        var tracker = _serviceProvider.GetRequiredService<TenantOwnershipConflictTracker>();
        try
        {
            await _serviceProvider.GetRequiredService<SystemDatabaseMarkerStore>()
                .StampIfAbsentAsync(DatabaseName, TenantId);
            tracker.ClearSystemDatabaseMarkerProblem();
        }
        catch (Exception ex)
        {
            tracker.ReportSystemDatabaseMarkerProblem($"stamping '{DatabaseName}' failed ({ex.GetType().Name}: {ex.Message})");
            _serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SystemContext>().LogWarning(ex,
                "Could not stamp the system-database marker into '{DatabaseName}'; other OctoMesh instances on " +
                "this server recognise it as a system database only while it registers a tenant. The health check " +
                "reports Degraded until the next successful stamp", DatabaseName);
        }
    }

    #endregion Construction Kit Model Handling

    #region Backup and Restore

    public Task<CommandResult> BackupTenantAsync(string tenantId, string archiveFilePath,
        bool detachTenant = false, TimeSpan? timeout = null, CancellationToken? cancellationToken = null)
    {
        var backupService = _serviceProvider.GetRequiredService<ITenantBackupService>();
        return backupService.BackupTenantAsync(tenantId, archiveFilePath, detachTenant, timeout, cancellationToken);
    }

    public Task<CommandResult> RestoreTenantAsync(string tenantId, string databaseName, string archiveFilePath,
        string? sourceDatabaseName = null, bool dropExistingTenant = true, bool attachTenant = true,
        TimeSpan? timeout = null, CancellationToken? cancellationToken = null, bool overrideForeignOwnership = false,
        bool keepIdentity = false)
    {
        var backupService = _serviceProvider.GetRequiredService<ITenantBackupService>();
        return backupService.RestoreTenantAsync(tenantId, databaseName, archiveFilePath, sourceDatabaseName,
            dropExistingTenant, attachTenant, timeout, cancellationToken, overrideForeignOwnership, keepIdentity);
    }

    public Task<CommandResult> CloneTenantToTempAsync(string sourceTenantId, string tempTenantId,
        string tempDatabaseName, TimeSpan? timeout = null, CancellationToken? cancellationToken = null)
    {
        var backupService = _serviceProvider.GetRequiredService<ITenantBackupService>();
        return backupService.CloneTenantToTempAsync(sourceTenantId, tempTenantId, tempDatabaseName,
            timeout, cancellationToken);
    }

    Task<bool> ISystemContext.IsDatabaseExistingAsync(string databaseName)
    {
        // Bridges the protected TenantContext helper onto the interface so consumers
        // (e.g. TenantBackupService post-restore verification) can check database existence.
        return IsDatabaseExistingAsync(databaseName);
    }

    /// <inheritdoc />
    public async Task<string?> TryGetTenantIdByDatabaseNameAsync(string databaseName)
    {
        // Commit on success only — a commit in a finally block would run after a failed read and
        // its own failure would mask the original exception. Disposing the session aborts an
        // uncommitted transaction, matching the read-session pattern used elsewhere.
        using var session = await GetAdminSessionAsync();
        session.StartTransaction();
        var owner = await GetRtSystemTenantByDatabaseNameAsync(session, NormalizeDatabaseName(databaseName));
        await session.CommitTransactionAsync();
        return owner?.TenantId;
    }

    #endregion
}
