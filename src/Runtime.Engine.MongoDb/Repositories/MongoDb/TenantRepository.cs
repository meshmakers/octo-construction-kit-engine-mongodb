using Meshmakers.Common.Metrics.Context;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.PreDocumentModifications;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Serialization;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

using DeleteOptions = Meshmakers.Octo.Runtime.Contracts.Repositories.DeleteOptions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

internal class TenantRepository(
    string tenantId,
    IMetricsContext metricsContext,
    ICkCacheService ckCacheService,
    IModelLoaderService modelLoaderService,
    IMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
    IBulkRtMutation bulkRtMutation,
    IDataSecurityFilterFactory? dataSecurityFilterFactory = null,
    IDataPermissionResolver? dataPermissionResolver = null,
    IAuditEventSink? auditEventSink = null,
    ILogger? logger = null,
    RuntimeQueryTimeLimitSettings? runtimeQueryTimeLimit = null,
    RuntimeReadGuard? runtimeReadGuard = null)
    : RuntimeRepositoryBase(tenantId, ckCacheService, mongoDbRepositoryDataSource, bulkRtMutation,
        dataPermissionResolver, auditEventSink, logger), ITenantRepository,
        ISecureSessionFactory, ISyncWriterSessionFactory
{
    private readonly ILogger? _logger = logger;

    /// <summary>
    ///     The host's runtime query time limit (AB#8897), or null when the host did not opt in
    ///     (<c>AddRuntimeQueryTimeLimit</c>). Settable for tests.
    /// </summary>
    internal RuntimeQueryTimeLimitSettings? QueryTimeLimitSettings { get; set; } = runtimeQueryTimeLimit;

    /// <summary>
    ///     Handed to every time limiter this repository creates (<see cref="RuntimeQueryTimeLimiter.MaxTimeObserver" />).
    ///     Null in production; set by tests (AB#8897) to prove which limit reached the MongoDB options.
    /// </summary>
    internal Action<string, TimeSpan?>? RuntimeQueryMaxTimeObserver { get; set; }

    /// <summary>
    ///     The host's runtime read guard (AB#9824), or null when the host did not opt in (<c>AddRuntimeReadGuard</c>):
    ///     unbounded reads are then neither logged nor counted. Settable for tests. The guard only observes; it never
    ///     changes a read.
    /// </summary>
    internal RuntimeReadGuard? ReadGuard { get; set; } = runtimeReadGuard;

    /// <summary>
    ///     AB#8917: the aggregation bounds of a runtime query built now - the caller's
    ///     (<see cref="RuntimeAggregationBound.Current" />, e.g. the asset repository's per request), else the host's
    ///     <see cref="ReadGuard" /> (engine-direct callers such as the mesh adapter), else none: without both an
    ///     aggregation is not bounded, as before.
    /// </summary>
    private RuntimeAggregationLimits? CurrentAggregationLimits() =>
        RuntimeAggregationBound.Current ?? ReadGuard?.ResolveAggregationLimits(TenantId);

    /// <summary>
    ///     Reports a single-origin read to the <see cref="ReadGuard" /> and returns its result unchanged. An aggregation
    ///     within its own bound is not reported: it has no take, but it is bounded. Above that bound it has its own signal
    ///     and is reported here as before.
    /// </summary>
    private IResultSet<TDocument> ObserveRead<TDocument>(IResultSet<TDocument> result, string readKind,
        RtCkId<CkTypeId> ckTypeId, int? take, int? keyCount, bool aggregationWithinBound = false)
    {
        var guard = ReadGuard;
        if (guard != null && !aggregationWithinBound && guard.IsCandidate(take, keyCount))
        {
            guard.Observe(TenantId, readKind, ckTypeId.ToString(), take, keyCount, CountItems(result.Items));
        }

        return result;
    }

    /// <summary>
    ///     The key count a read hands to the runtime read guard: the number of ids only when the list has entries.
    ///     <c>AddIdFilter</c> ignores an empty list, so a read with an empty key list is not limited by it (AB#9824).
    /// </summary>
    internal static int? KeyCount<TId>(IReadOnlyCollection<TId>? ids) => ids is { Count: > 0 } ? ids.Count : null;

    /// <summary>
    ///     Reports a multiple-origin read (entities summed over the origins) to the <see cref="ReadGuard" /> (AB#9824)
    ///     and returns its result unchanged. The take applies per origin: a read unbounded per origin is reported as
    ///     unbounded, a bounded one records its effective size (take x <paramref name="originCount" /> x
    ///     <paramref name="directions" />).
    /// </summary>
    private IMultipleOriginResultSet<TDocument> ObserveMultipleOriginRead<TDocument>(
        IMultipleOriginResultSet<TDocument> result, string readKind, string ckTypeId, int? take, int? keyCount,
        int originCount, int directions = 1)
    {
        var guard = ReadGuard;
        if (guard == null)
        {
            return result;
        }

        if (!guard.IsCandidate(take, keyCount))
        {
            guard.ObserveBatch(TenantId, readKind, ckTypeId, take, keyCount, originCount, directions);
        }
        else
        {
            long? returned = 0;
            foreach (var resultSet in result.Values)
            {
                var count = CountItems(resultSet.Items);
                returned = count == null || returned == null ? null : returned + count;
            }

            guard.Observe(TenantId, readKind, ckTypeId, take, keyCount, returned);
        }

        return result;
    }

    /// <summary>The number of items without enumerating them (a lazy sequence is never run twice), or null.</summary>
    private static long? CountItems<TDocument>(IEnumerable<TDocument> items) =>
        items.TryGetNonEnumeratedCount(out var count) ? count : null;

    /// <summary>
    ///     The time limiter of a runtime query on <paramref name="ckTypeId" /> (AB#8897), or null when neither the host
    ///     configured a limit nor a <see cref="RuntimeQueryTimeLimit" /> scope is active: the query then
    ///     runs exactly as before.
    /// </summary>
    internal RuntimeQueryTimeLimiter? CreateRuntimeQueryTimeLimiter(string ckTypeId)
    {
        if (QueryTimeLimitSettings == null && RuntimeQueryTimeLimit.Current == null)
        {
            return null;
        }

        return new RuntimeQueryTimeLimiter(TenantId, ckTypeId, QueryTimeLimitSettings?.MaxTime,
            _logger)
        {
            MaxTimeObserver = RuntimeQueryMaxTimeObserver
        };
    }

    /// <summary>
    ///     Direct access to the Mongo data source for engine-internal maintenance work that needs
    ///     collection-level writes without the ApplyChanges pipeline (e.g. the display-rule sweep).
    /// </summary>
    internal IMongoDbRepositoryDataSource DataSource => mongoDbRepositoryDataSource;

    /// <summary>
    ///     AB#7126: the write guard refuses a change of an entity the caller may not see with exactly the exception
    ///     the write path raises for a missing entity (see <c>MongoDbDataSourceCollection</c>, exception helpers):
    ///     an update, replace or archive reports the missing id, an erase the id filter that matched nothing.
    /// </summary>
    protected override Exception CreateEntityNotFoundException(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtDataAction action, DeleteStrategies deleteStrategy)
    {
        return action == RtDataAction.Delete && deleteStrategy != DeleteStrategies.Archive
            ? EntityNotFoundException.FilterNotMatching<RtEntity>(rtId.ToString())
            : EntityNotFoundException.IdNotFound(nameof(RtEntity), rtId.ToString());
    }

    #region Transaction Handling

    protected override async Task RefreshCkCacheServiceAsync(ICkCacheService ckCacheService)
    {
        // AB#8677: the cache load resolves the dependencies of all Available models inside one transaction. While
        // another service imports or upgrades a model in place, no Available version of that model may exist for a
        // moment, and the transaction's snapshot never sees the promotion. Retry the load with a new transaction once
        // the running imports are done, instead of failing the tenant (and the host). A failure while no import runs
        // is retried once (the import may have ended between the failure and the check) and then thrown as it is.
        //
        // AB#10878: the same window without an Available version hides a model nothing depends on (a leaf such as
        // System.Identity) without any failure - the load would publish a cache without it, and every lookup of its
        // types would fail until the next reload. The loader therefore refuses a snapshot that holds Importing models;
        // while their import runs (its lock is held) the load waits for it within the same budget and loads again. When
        // the budget runs out with the import still running, or the wait fails, the load throws the refusal marked as
        // CkModelImportInProgress (a clear error; callers such as tenant setup retry), and never publishes a cache
        // without the model. When the running imports cannot be read, the load looks once more and then throws the
        // refusal unmarked. Only an Importing row confirmed to have no running import is a failed import's leftover
        // (or one that just finished): it is loaded once more, and then as before, without that model.
        var deadline = DateTime.UtcNow + CkModelImportInProgress.DefaultWaitTimeout;
        var retriedWithoutImport = false;
        var refuseWhileModelsImport = true;
        var retriedWithoutRunningImport = false;
        var lookupRetried = false;
        while (true)
        {
            try
            {
                using var session = await mongoDbRepositoryDataSource.GetSessionAsync();
                session.StartTransaction();

                await modelLoaderService.LoadAsync(TenantId, session, mongoDbRepositoryDataSource,
                    refuseWhileModelsImport);

                await session.CommitTransactionAsync();
                return;
            }
            catch (CkModelsImportingException ex)
            {
                var importing = ex.ModelNames;
                var running = await TryGetModelsBeingImportedAsync();
                if (running is null)
                {
                    if (!lookupRetried)
                    {
                        // The lookup failed: load (and look) once more before giving up.
                        lookupRetried = true;
                        continue;
                    }

                    // Without knowing whether the import still runs, a cache without the model is never published.
                    throw;
                }

                if (running.Any(importing.Contains))
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero &&
                        await TryWaitUntilImportsFinishedAsync(remaining, importing.Contains))
                    {
                        continue;
                    }

                    _logger?.LogWarning(
                        "The CK models {ModelNames} of tenant {TenantId} were still being imported after the wait; " +
                        "the CK cache is not loaded (AB#10878)", string.Join(", ", importing), TenantId);
                    CkModelImportInProgress.Mark(ex, importing);
                    throw;
                }

                if (!retriedWithoutRunningImport)
                {
                    // The import may have ended between the snapshot and the lookup: look once more.
                    retriedWithoutRunningImport = true;
                    continue;
                }

                _logger?.LogWarning(
                    "The CK models {ModelNames} of tenant {TenantId} are in state Importing without a running import " +
                    "(left by a failed import); loading the CK cache without them", string.Join(", ", importing),
                    TenantId);
                refuseWhileModelsImport = false;
            }
            catch (ModelValidationException ex)
            {
                // The lookups only classify the failure; they must never replace it (like
                // DatabaseCkModelRepository.MarkIfOtherImportsRunAsync). A failed lookup throws the original
                // exception unmarked; a failed wait for a running import throws it marked, the import did run.
                var running = await TryGetModelsBeingImportedAsync();
                if (running is null)
                {
                    throw;
                }

                if (running.Count == 0)
                {
                    if (retriedWithoutImport)
                    {
                        throw;
                    }

                    retriedWithoutImport = true;
                    continue;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !await TryWaitUntilImportsFinishedAsync(remaining))
                {
                    CkModelImportInProgress.Mark(ex, running);
                    throw;
                }
            }
        }
    }

    /// <summary>The models being imported, or <c>null</c> when they could not be read (logged).</summary>
    private async Task<IReadOnlyList<string>?> TryGetModelsBeingImportedAsync()
    {
        try
        {
            return await mongoDbRepositoryDataSource.GetModelsBeingImportedAsync();
        }
        catch (Exception lookupException)
        {
            _logger?.LogWarning(lookupException,
                "Could not read the running CK model imports after the CK cache load of tenant {TenantId} failed",
                TenantId);
            return null;
        }
    }

    /// <summary>Whether the running imports finished within <paramref name="timeout" />; <c>false</c> when the wait failed (logged).</summary>
    private async Task<bool> TryWaitUntilImportsFinishedAsync(TimeSpan timeout, Func<string, bool>? isRelevant = null)
    {
        try
        {
            return await CkModelImportInProgress.WaitUntilFinishedAsync(mongoDbRepositoryDataSource,
                isRelevant ?? (_ => true), timeout);
        }
        catch (Exception waitException)
        {
            _logger?.LogWarning(waitException,
                "Could not wait for the running CK model imports after the CK cache load of tenant {TenantId} failed",
                TenantId);
            return false;
        }
    }

    public override async Task<IOctoSession> GetSessionAsync()
    {
        return await mongoDbRepositoryDataSource.GetSessionAsync();
    }

    public async Task<IOctoSession> GetSessionAsync(RtSecurityContext securityContext)
    {
        return await mongoDbRepositoryDataSource.GetSessionAsync(securityContext);
    }

    /// <inheritdoc />
    public async Task<IOctoSession> GetSyncWriterSessionAsync(RtSecurityContext securityContext,
        string sourceTenantId)
    {
        ArgumentNullException.ThrowIfNull(securityContext);
        if (string.IsNullOrWhiteSpace(sourceTenantId))
        {
            throw new ArgumentException("A sync-writer session needs the id of its source tenant.",
                nameof(sourceTenantId));
        }

        var session = await mongoDbRepositoryDataSource.GetSessionAsync(securityContext);
        if (session is not OctoSession octoSession)
        {
            session.Dispose();
            throw new NotSupportedException("The data source cannot open a sync-writer session.");
        }

        octoSession.MarkAsSyncWriter(sourceTenantId.Trim());
        return session;
    }

    public IOctoSession GetSession()
    {
        return mongoDbRepositoryDataSource.GetSession();
    }

    public IOctoSession GetSession(RtSecurityContext securityContext)
    {
        return mongoDbRepositoryDataSource.GetSession(securityContext);
    }

    /// <summary>
    ///     Builds the caller's data-permission read filter for this query (AB#4973). Null for system
    ///     sessions and unrestricted tenants — query shapes and cache keys then stay byte-identical to
    ///     the pre-permission behavior. Publishes an audit event when the queried type is restricted by
    ///     AuditOnly policies only; <paramref name="action" /> names what the filter is used for (AB#7279): a
    ///     query (<c>read</c>) or the pre-filter of an update, replace or delete, so a write is not reported
    ///     as a read.
    /// </summary>
    private Task<RtDataSecurityQueryFilter?> CreateSecurityFilterAsync(IOctoSession session,
        CkTypeGraph queriedCkTypeGraph, string action = DataPermissionAudit.Actions.Read)
    {
        return CreateSecurityFilterAsync(session,
            queriedCkTypeGraph.GetAllDerivedTypes(true).Select(t => t.ToRtCkId().SemanticVersionedFullName),
            queriedCkTypeGraph.CkTypeId.ToRtCkId().SemanticVersionedFullName, action);
    }

    /// <summary>
    ///     Same filter for a query over several types (the implementers of a CK interface, AB#7019): the audit event
    ///     names <paramref name="queriedName" /> when any of <paramref name="queriedTypeIds" /> is restricted by an
    ///     AuditOnly policy.
    /// </summary>
    private async Task<RtDataSecurityQueryFilter?> CreateSecurityFilterAsync(IOctoSession session,
        IEnumerable<string> queriedTypeIds, string queriedName, string action = DataPermissionAudit.Actions.Read)
    {
        if (dataSecurityFilterFactory == null)
        {
            return null;
        }

        var securityContext = session.GetSecurityContext();
        if (securityContext.IsSystem)
        {
            return null;
        }

        var securityFilter = await dataSecurityFilterFactory.CreateAsync(this, securityContext).ConfigureAwait(false);
        if (securityFilter == null)
        {
            return null;
        }

        if (securityFilter.AuditDeniedCkTypeIds.Count > 0 && AuditEventSink != null)
        {
            if (queriedTypeIds.Any(t => securityFilter.AuditDeniedCkTypeIds.Contains(t)))
            {
                // Aggregated per (tenant, subject, type, action) by the AggregatingAuditEventSink the tenant
                // context hands in (AB#7279): this runs once per repository call, i.e. per query of a ForEach.
                // AB#10636: the client id names the caller in the event's log form and the counter, never the subject.
                await DataPermissionAudit.PublishReadViolationAsync(AuditEventSink, TenantId,
                        securityContext.SubjectId, queriedName, action, securityContext.ClientId)
                    .ConfigureAwait(false);
            }
        }

        // AB#10501: the default reader rule in AuditOnly returns every row and reports the would-deny read, judged by
        // the queried type and its derived types (the rows a query returns may be of any of them). Aggregated per
        // (tenant, subject, type, path) and window by the AggregatingAuditEventSink; the counter counts every one.
        if (securityFilter.DefaultReadAudit is { } defaultReadAudit && queriedTypeIds.Any(defaultReadAudit.Denies))
        {
            await DataPermissionAudit.PublishDefaultReadViolationAsync(AuditEventSink, TenantId,
                    securityContext.SubjectId, securityContext.PrincipalKind.ToString(), securityContext.Roles,
                    queriedName, action, securityContext.ClientId)
                .ConfigureAwait(false);
        }

        return securityFilter;
    }

    /// <summary>
    ///     AB#10501 (AC4): the default reader rule in AuditOnly also reports the would-deny reads of the types a query
    ///     reaches beyond its root: direct association targets, navigation targets of a graph-by-type query and the
    ///     nodes of a deep graph. In Enforce these rows are cut, so the AuditOnly survey must name them. One event per
    ///     denied type (named by that type), aggregated like the root's.
    /// </summary>
    private async Task PublishReachedTypesDefaultReadAuditAsync(IOctoSession session,
        RtDataSecurityQueryFilter? securityFilter, IEnumerable<string> reachedTypeIds,
        string action = DataPermissionAudit.Actions.Read)
    {
        if (securityFilter?.DefaultReadAudit is not { } defaultReadAudit)
        {
            return;
        }

        var securityContext = session.GetSecurityContext();
        foreach (var typeId in reachedTypeIds.Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal))
        {
            if (!defaultReadAudit.Denies(typeId))
            {
                continue;
            }

            await DataPermissionAudit.PublishDefaultReadViolationAsync(AuditEventSink, TenantId,
                    securityContext.SubjectId, securityContext.PrincipalKind.ToString(), securityContext.Roles,
                    typeId, action, securityContext.ClientId)
                .ConfigureAwait(false);
        }
    }

    private static bool AuditsDefaultRead(RtDataSecurityQueryFilter? securityFilter) =>
        securityFilter?.DefaultReadAudit != null;

    private static IEnumerable<string> SelfAndDerivedNames(CkTypeGraph typeGraph) =>
        typeGraph.GetAllDerivedTypes(true).Select(t => t.ToRtCkId().SemanticVersionedFullName);

    private async Task<List<string>> NavigationTargetTypeNamesAsync(IEnumerable<NavigationPair> navigationPairs)
    {
        var names = new List<string>();
        foreach (var pair in navigationPairs)
        {
            names.AddRange(SelfAndDerivedNames(await GetCkTypeGraphAsync(pair.TargetCkTypeId)));
            names.AddRange(await NavigationTargetTypeNamesAsync(pair.InnerNavigationPairs));
        }

        return names;
    }

    private static IEnumerable<string> DeepGraphNodeTypeNames(IEnumerable<RtDeepGraphQueryResult> rows) =>
        rows.SelectMany(row => row.Associations
            .Select(a => a.TargetCkTypeId?.SemanticVersionedFullName ?? string.Empty)
            .Prepend(row.Id.CkTypeId.SemanticVersionedFullName));

    #endregion Transaction Handling

    #region Data manipulation

    protected override async Task DeleteManyRtEntitiesAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, DeleteOptions deleteOptions)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var mutation = new Mutation<TEntity>(ckCacheService, TenantId, ckTypeGraph, BulkRtMutation,
            mongoDbRepositoryDataSource, deleteOptions);
        mutation.AddFieldFilterCriteria(fieldFilterCriteria);
        mutation.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TEntity>(await CreateSecurityFilterAsync(session, ckTypeGraph,
                DataPermissionAudit.Actions.Delete)));
        await mutation.DeleteManyAsync(session).ConfigureAwait(false);
    }

    protected override async Task DeleteOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, DeleteOptions deleteOptions)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var mutation = new Mutation<TEntity>(ckCacheService, TenantId, ckTypeGraph, BulkRtMutation,
            mongoDbRepositoryDataSource, deleteOptions);
        mutation.AddFieldFilterCriteria(fieldFilterCriteria);
        mutation.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TEntity>(await CreateSecurityFilterAsync(session, ckTypeGraph,
                DataPermissionAudit.Actions.Delete)));
        await mutation.DeleteOneAsync(session).ConfigureAwait(false);
    }

    protected override async Task UpdateOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var mutation = new Mutation<TEntity>(ckCacheService, TenantId, ckTypeGraph, BulkRtMutation,
            mongoDbRepositoryDataSource, DeleteOptions.Default);
        mutation.AddFieldFilterCriteria(fieldFilterCriteria);
        mutation.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TEntity>(await CreateSecurityFilterAsync(session, ckTypeGraph,
                DataPermissionAudit.Actions.Update)));
        await mutation.UpdateOneAsync(session, rtEntity).ConfigureAwait(false);
    }

    protected override async Task UpdateManyRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var mutation = new Mutation<TEntity>(ckCacheService, TenantId, ckTypeGraph, BulkRtMutation,
            mongoDbRepositoryDataSource, DeleteOptions.Default);
        mutation.AddFieldFilterCriteria(fieldFilterCriteria);
        mutation.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TEntity>(await CreateSecurityFilterAsync(session, ckTypeGraph,
                DataPermissionAudit.Actions.Update)));
        await mutation.UpdateManyAsync(session, rtEntity).ConfigureAwait(false);
    }

    protected override async Task ReplaceOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var mutation = new Mutation<TEntity>(ckCacheService, TenantId, ckTypeGraph, BulkRtMutation,
            mongoDbRepositoryDataSource, DeleteOptions.Default);
        mutation.AddFieldFilterCriteria(fieldFilterCriteria);
        mutation.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TEntity>(await CreateSecurityFilterAsync(session, ckTypeGraph,
                DataPermissionAudit.Actions.Replace)));
        await mutation.ReplaceOneAsync(session, rtEntity).ConfigureAwait(false);
    }

    #endregion Data manipulation

    #region Data query

    public async Task<IResultSet<CkModel>> GetCkModelsAsync(IOctoSession session, List<CkModelId>? ckModelIds,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkModelQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session,
        IReadOnlyList<CkModelId> ckModelIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAttributeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddModelIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session,
        IReadOnlyList<CkId<CkAttributeId>> ckAttributeIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAttributeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckAttributeIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session,
        IReadOnlyList<RtCkId<CkAttributeId>> rtCkAttributeIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAttributeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddRtCkIdFilter(rtCkAttributeIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkTypeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddModelIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session, IReadOnlyList<CkId<CkTypeId>> ckTypeIds,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkTypeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckTypeIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session,
        IReadOnlyList<RtCkId<CkTypeId>> rtCkTypeIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkTypeQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddRtCkIdFilter(rtCkTypeIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkRecordQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddModelIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session, List<CkId<CkRecordId>> ckRecordIds,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkRecordQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckRecordIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session,
        List<RtCkId<CkRecordId>> rtCkRecordIds, RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkRecordQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddRtCkIdFilter(rtCkRecordIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session,
        IReadOnlyList<CkModelId> ckModelIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAssociationRoleQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddModelIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session,
        List<CkId<CkAssociationRoleId>> ckAssociationRoleIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAssociationRoleQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckAssociationRoleIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session,
        List<RtCkId<CkAssociationRoleId>> ckAssociationRoleIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkAssociationRoleQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddRtCkIdFilter(ckAssociationRoleIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        var query = new CkEnumQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddModelIdFilter(ckModelIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, List<CkId<CkEnumId>> ckEnumIds,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkEnumQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(ckEnumIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, List<RtCkId<CkEnumId>> rtCkEnumIds,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = new CkEnumQuery(metricsContext, mongoDbRepositoryDataSource);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddRtCkIdFilter(rtCkEnumIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);

        return await query.ExecuteQuery(session, skip, take);
    }

    public async Task<IResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session, OctoObjectId originRtId,
        RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId,
        RtCkId<CkTypeId> targetCkTypeId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
    {
        var result = await GetRtAssociationTargetsAsync(session, [originRtId], originCkTypeId, roleId,
            targetCkTypeId,
            graphDirection, rtIds, queryOptions, skip, take);

        return result.First().Value;
    }

    public async Task<IResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session,
        OctoObjectId originRtId,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TOriginEntity : RtEntity
        where TTargetEntity : RtEntity, new()
    {
        var result = await GetRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(session, [originRtId],
            roleId,
            graphDirection, targetRtIds, queryOptions, skip, take);

        return result.First().Value;
    }

    public async Task<IResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TTargetEntity>(IOctoSession session,
        OctoObjectId originRtId, RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null) where TTargetEntity : RtEntity, new()
    {
        var targetCkTypeId = RtEntityExtensions.GetRtCkTypeId<TTargetEntity>();

        var result = await GetRtAssociationTargetsAsync<TTargetEntity>(session, [originRtId], originCkTypeId, roleId,
            graphDirection,
            targetRtIds, [targetCkTypeId], queryOptions, skip, take);

        return result.First().Value;
    }

    public Task<IMultipleOriginResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        RtCkId<CkTypeId> targetCkTypeId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
    {
        return GetRtAssociationTargetsAsync<RtEntity>(session, originRtIds, originCkTypeId, roleId, graphDirection,
            targetRtIds, [targetCkTypeId], queryOptions, skip, take);
    }

    public Task<IMultipleOriginResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        IEnumerable<RtCkId<CkTypeId>> targetCkTypeIds,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
    {
        return GetRtAssociationTargetsAsync<RtEntity>(session, originRtIds, originCkTypeId, roleId, graphDirection,
            targetRtIds, targetCkTypeIds, queryOptions, skip, take);
    }

    public Task<IMultipleOriginResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TOriginEntity,
        TTargetEntity>(
        IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TOriginEntity : RtEntity
        where TTargetEntity : RtEntity, new()
    {
        var originCkTypeId = RtEntityExtensions.GetRtCkTypeId<TOriginEntity>();
        var targetCkTypeId = RtEntityExtensions.GetRtCkTypeId<TTargetEntity>();

        return GetRtAssociationTargetsAsync<TTargetEntity>(session, originRtIds, originCkTypeId, roleId, graphDirection,
            targetRtIds, [targetCkTypeId], queryOptions, skip, take);
    }

    /// <summary>
    ///     The direct association query of one direction (<see cref="GraphDirections.Inbound" /> or
    ///     <see cref="GraphDirections.Outbound" />) with every option and the caller's security filter applied, as
    ///     <see cref="GetRtAssociationTargetsAsync{TTargetEntity}" /> runs it. Internal so that tests can render its
    ///     pipelines.
    /// </summary>
    internal async Task<MultipleOriginDirectAssociationsRtQuery<TTargetEntity>>
        CreateRtAssociationTargetsQueryAsync<TTargetEntity>(IOctoSession session,
            IReadOnlyList<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId,
            RtCkId<CkAssociationRoleId> roleId, GraphDirections direction, IReadOnlyList<OctoObjectId>? targetRtIds,
            IReadOnlyList<RtCkId<CkTypeId>> targetCkTypeIds, RtEntityQueryOptions queryOptions)
        where TTargetEntity : RtEntity, new()
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var originTypeGraph = await GetCkTypeGraphAsync(originCkTypeId);

        // Build type graphs for all target types
        var targetTypeGraphs = new List<CkTypeGraph>();
        foreach (var targetCkTypeId in targetCkTypeIds)
        {
            targetTypeGraphs.Add(await GetCkTypeGraphAsync(targetCkTypeId));
        }

        var securityFilter = await CreateSecurityFilterAsync(session, originTypeGraph);
        // The filter applies to the targets: AuditOnly names the target types it would deny (AC4).
        await PublishReachedTypesDefaultReadAuditAsync(session, securityFilter,
            targetTypeGraphs.SelectMany(SelfAndDerivedNames));

        var query =
            new MultipleOriginDirectAssociationsRtQuery<TTargetEntity>(ckCacheService, TenantId,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false,
                originRtIds,
                originTypeGraph, roleId, direction, targetTypeGraphs);

        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(targetRtIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);
        query.AggregationLimits = CurrentAggregationLimits();
        query.AddGeospatialFilters(queryOptions.GeospatialFilters);
        query.AddAttributeSelection(queryOptions);
        query.SetSecurityPreFilter(DataSecurityFilterRenderer.Build<TTargetEntity>(securityFilter));
        return query;
    }

    private async Task<IMultipleOriginResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<
        TTargetEntity>(
        IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds,
        IEnumerable<RtCkId<CkTypeId>> targetCkTypeIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TTargetEntity : RtEntity, new()
    {
        // Materialise once — an "Any" traversal runs the same origin set through two directed queries.
        var originRtIdList = originRtIds as IReadOnlyList<OctoObjectId> ?? originRtIds.ToList();
        var targetCkTypeIdList = targetCkTypeIds as IReadOnlyList<RtCkId<CkTypeId>> ?? targetCkTypeIds.ToList();

        async Task<IMultipleOriginResultSet<TTargetEntity>> RunAsync(GraphDirections direction)
        {
            var query = await CreateRtAssociationTargetsQueryAsync<TTargetEntity>(session, originRtIdList,
                originCkTypeId, roleId, direction, targetRtIds, targetCkTypeIdList, queryOptions);
            return await query.ExecuteQuery(session, skip, take);
        }

        // Inbound / Outbound follow a single directed lookup (unchanged behaviour).
        var associationCkTypeId = targetCkTypeIdList.Count > 0 ? targetCkTypeIdList[0].ToString() : "unknown";
        if (graphDirection != GraphDirections.Any)
        {
            return ObserveMultipleOriginRead(await RunAsync(graphDirection), RuntimeReadKinds.AssociationTargets,
                associationCkTypeId, take, KeyCount(targetRtIds), originRtIdList.Count);
        }

        // Any = Inbound | Outbound. Associations are stored directed (originRtId -> targetRtId), so a
        // single MongoDB lookup can only follow one side; the direct-associations query therefore only
        // supports one direction at a time. Run both directed queries and merge per origin. Directed
        // edges are disjoint across the two directions, so the counts simply sum; targets are still
        // de-duplicated by RtId to stay correct for a self/symmetric association where the same entity
        // is reachable on both ends of the same role.
        var inboundResult = await RunAsync(GraphDirections.Inbound);
        var outboundResult = await RunAsync(GraphDirections.Outbound);
        return ObserveMultipleOriginRead(MergeAssociationResultSets(inboundResult, outboundResult),
            RuntimeReadKinds.AssociationTargets, associationCkTypeId, take, KeyCount(targetRtIds),
            originRtIdList.Count, 2);
    }

    private static IMultipleOriginResultSet<TTargetEntity> MergeAssociationResultSets<TTargetEntity>(
        IMultipleOriginResultSet<TTargetEntity> first, IMultipleOriginResultSet<TTargetEntity> second)
        where TTargetEntity : RtEntity, new()
    {
        var merged = new List<QueryMultipleResult<TTargetEntity>>();

        foreach (var originId in first.Keys.Union(second.Keys))
        {
            first.TryGetValue(originId, out var a);
            second.TryGetValue(originId, out var b);

            var targets = new List<TTargetEntity>();
            var seen = new HashSet<OctoObjectId>();
            long totalCount = 0;

            foreach (var resultSet in new[] { a, b })
            {
                if (resultSet == null)
                {
                    continue;
                }

                totalCount += resultSet.TotalCount;
                foreach (var target in resultSet.Items)
                {
                    if (seen.Add(target.RtId))
                    {
                        targets.Add(target);
                    }
                }
            }

            merged.Add(new QueryMultipleResult<TTargetEntity>
            {
                Id = originId,
                TotalCount = totalCount,
                Targets = targets
            });
        }

        return new MultipleOriginResultSet<TTargetEntity>(merged);
    }

    public async Task<IResultSet<TTargetEntity>> GetIndirectRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session,
        OctoObjectId originRtId,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection) where TOriginEntity : RtEntity where TTargetEntity : RtEntity, new()
    {
        var queryOptions = RtEntityQueryOptions.Create();
        var originCkTypeId = RtEntityExtensions.GetRtCkTypeId<TOriginEntity>();
        var originRtEntityId = new RtEntityId(originCkTypeId, originRtId);

        var resultSets = await GetIndirectRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(session,
            [originRtId], roleId,
            graphDirection, null, queryOptions);
        return resultSets[originRtEntityId];
    }

    public async Task<IResultSet<RtEntity>> GetIndirectRtAssociationTargetsAsync(IOctoSession session,
        RtEntityId originRtEntityId,
        RtCkId<CkAssociationRoleId> roleId, RtCkId<CkTypeId> targetCkTypeId, GraphDirections graphDirection)
    {
        var queryOptions = RtEntityQueryOptions.Create();

        var resultSets = await GetIndirectRtAssociationTargetsAsync(session, [originRtEntityId.RtId],
            originRtEntityId.CkTypeId,
            roleId,
            graphDirection, null, targetCkTypeId, queryOptions);
        return resultSets[originRtEntityId];
    }

    public async Task<IMultipleOriginResultSet<TTargetEntity>> GetIndirectRtAssociationTargetsAsync<TOriginEntity,
        TTargetEntity>(
        IOctoSession session, IEnumerable<OctoObjectId> originRtIds,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null) where TOriginEntity : RtEntity where TTargetEntity : RtEntity, new()
    {
        var originCkTypeId = RtEntityExtensions.GetRtCkTypeId<TOriginEntity>();
        var targetCkTypeId = RtEntityExtensions.GetRtCkTypeId<TTargetEntity>();

        var ckCacheService = await GetCkCacheServiceAsync();
        var originTypeGraph = await GetCkTypeGraphAsync(originCkTypeId);
        var targetTypeGraph = await GetCkTypeGraphAsync(targetCkTypeId);
        var originRtIdList = originRtIds as IReadOnlyCollection<OctoObjectId> ?? originRtIds.ToList();

        var hierarchicalRtQuery =
            new MultipleOriginIndirectAssociationsRtQuery<TTargetEntity>(ckCacheService, TenantId,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false,
                originRtIdList,
                originTypeGraph, roleId, graphDirection, targetTypeGraph);

        hierarchicalRtQuery.AddFieldFilterCriteria(queryOptions);
        hierarchicalRtQuery.AddIdFilter(rtIds);
        hierarchicalRtQuery.AddTextSearchFilter(queryOptions.TextSearchFilter);
        hierarchicalRtQuery.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        hierarchicalRtQuery.AddPostStagesToPipeline(queryOptions.SortOrders);
        hierarchicalRtQuery.AddFieldAggregation(queryOptions.FieldAggregation);
        hierarchicalRtQuery.AddResultAggregation(queryOptions.ResultAggregation);
        hierarchicalRtQuery.AggregationLimits = CurrentAggregationLimits();
        hierarchicalRtQuery.AddGeospatialFilters(queryOptions.GeospatialFilters);
        hierarchicalRtQuery.AddAttributeSelection(queryOptions);
        hierarchicalRtQuery.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<TTargetEntity>(await CreateSecurityFilterAsync(session, targetTypeGraph)));

        return ObserveMultipleOriginRead(await hierarchicalRtQuery.ExecuteQuery(session, skip, take),
            RuntimeReadKinds.IndirectAssociationTargets, targetCkTypeId.ToString(), take, KeyCount(rtIds),
            originRtIdList.Count);
    }

    public async Task<IMultipleOriginResultSet<RtEntity>> GetIndirectRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds,
        RtCkId<CkTypeId> targetCkTypeId,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null)
    {
        var originRtIdList = originRtIds as IReadOnlyCollection<OctoObjectId> ?? originRtIds.ToList();
        var hierarchicalRtQuery = await CreateIndirectRtAssociationTargetsQueryAsync(session, originRtIdList,
            originCkTypeId, roleId, graphDirection, targetRtIds, targetCkTypeId, queryOptions);

        return ObserveMultipleOriginRead(await hierarchicalRtQuery.ExecuteQuery(session, skip, take),
            RuntimeReadKinds.IndirectAssociationTargets, targetCkTypeId.ToString(), take, KeyCount(targetRtIds),
            originRtIdList.Count);
    }

    /// <summary>
    ///     The indirect association query of the non-generic <c>GetIndirectRtAssociationTargetsAsync</c>
    ///     with all its filters, not yet run (tests observe its stages).
    /// </summary>
    internal async Task<MultipleOriginIndirectAssociationsRtQuery<RtEntity>> CreateIndirectRtAssociationTargetsQueryAsync(
        IOctoSession session, IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds,
        RtCkId<CkTypeId> targetCkTypeId, RtEntityQueryOptions queryOptions)
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var originTypeGraph = await GetCkTypeGraphAsync(originCkTypeId);
        var targetTypeGraph = await GetCkTypeGraphAsync(targetCkTypeId);

        var hierarchicalRtQuery =
            new MultipleOriginIndirectAssociationsRtQuery<RtEntity>(ckCacheService, TenantId,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false,
                originRtIds,
                originTypeGraph, roleId, graphDirection, targetTypeGraph);

        hierarchicalRtQuery.AddFieldFilterCriteria(queryOptions);
        hierarchicalRtQuery.AddIdFilter(targetRtIds);
        hierarchicalRtQuery.AddTextSearchFilter(queryOptions.TextSearchFilter);
        hierarchicalRtQuery.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        hierarchicalRtQuery.AddPostStagesToPipeline(queryOptions.SortOrders);
        hierarchicalRtQuery.AddFieldAggregation(queryOptions.FieldAggregation);
        hierarchicalRtQuery.AddResultAggregation(queryOptions.ResultAggregation);
        hierarchicalRtQuery.AggregationLimits = CurrentAggregationLimits();
        hierarchicalRtQuery.AddGeospatialFilters(queryOptions.GeospatialFilters);
        hierarchicalRtQuery.AddAttributeSelection(queryOptions);
        hierarchicalRtQuery.SetSecurityPreFilter(
            DataSecurityFilterRenderer.Build<RtEntity>(await CreateSecurityFilterAsync(session, targetTypeGraph)));

        return hierarchicalRtQuery;
    }

    public async Task<IResultSet<RtDeepGraphQueryResult>> GetRtDeepGraphAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds,
        RtCkId<CkTypeId> originCkTypeId,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null)
    {
        var originTypeGraph = await GetCkTypeGraphAsync(originCkTypeId);

        // AB#6734: a restricted caller gets the traversal without paging, which is then pruned of every
        // node it may not read and paged afterwards (a page cut before the pruning would be short).
        var securityFilter = await CreateSecurityFilterAsync(session, originTypeGraph);
        var enforce = securityFilter is { HasEnforcement: true };

        var hierarchicalDeepRtGraphQuery = new MultipleOriginHierarchicalDeepRtGraphQuery(mongoDbRepositoryDataSource,
            queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false, originRtIds,
            originTypeGraph, SystemCkIds.RtCkParentChildRoleId);
        hierarchicalDeepRtGraphQuery.AddFieldFilterCriteria(queryOptions);
        hierarchicalDeepRtGraphQuery.AddTextSearchFilter(queryOptions.TextSearchFilter);
        hierarchicalDeepRtGraphQuery.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        hierarchicalDeepRtGraphQuery.AddPostStagesToPipeline(queryOptions.SortOrders);
        hierarchicalDeepRtGraphQuery.AddFieldAggregation(queryOptions.FieldAggregation);
        hierarchicalDeepRtGraphQuery.AddResultAggregation(queryOptions.ResultAggregation);
        hierarchicalDeepRtGraphQuery.AggregationLimits = CurrentAggregationLimits();
        hierarchicalDeepRtGraphQuery.AddGeospatialFilters(queryOptions.GeospatialFilters);

        if (!enforce)
        {
            var result = await hierarchicalDeepRtGraphQuery.ExecuteQuery(session, skip, take);
            await PublishReachedTypesDefaultReadAuditAsync(session, securityFilter,
                DeepGraphNodeTypeNames(result.Items));
            return ObserveRead(result, RuntimeReadKinds.DeepGraph, originCkTypeId, take, null);
        }

        var unpaged = await hierarchicalDeepRtGraphQuery.ExecuteQuery(session);
        // An enforced data policy in the tenant prunes here; AuditOnly of the default rule still names the nodes.
        await PublishReachedTypesDefaultReadAuditAsync(session, securityFilter, DeepGraphNodeTypeNames(unpaged.Items));
        return ObserveRead(await PruneDeepGraphAsync(session, securityFilter!, unpaged.Items, skip, take),
            RuntimeReadKinds.DeepGraph, originCkTypeId, take, null);
    }

    public async Task<IResultSet<RtDeepGraphQueryResult>> GetRtDeepGraphAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds,
        RtCkId<CkTypeId> originCkTypeId,
        RtEntityQueryOptions queryOptions,
        IReadOnlyCollection<RtDeepGraphFollowSpec>? followSpecs,
        int? skip = null, int? take = null)
    {
        if (followSpecs == null || followSpecs.Count == 0)
        {
            // Fall back to the hard-wired ParentChild traversal — byte-identical to the
            // parameterless overload.
            return await GetRtDeepGraphAsync(session, originRtIds, originCkTypeId, queryOptions, skip, take);
        }

        var originTypeGraph = await GetCkTypeGraphAsync(originCkTypeId);
        var securityFilter = await CreateSecurityFilterAsync(session, originTypeGraph);
        var directedQuery = new MultipleOriginDirectedRoleDeepRtGraphQuery(mongoDbRepositoryDataSource,
            queryOptions.GlobalFilter?.IncludeArchived ?? false, originRtIds, originTypeGraph, followSpecs);

        if (securityFilter is not { HasEnforcement: true })
        {
            var result = await directedQuery.ExecuteQuery(session, skip, take);
            await PublishReachedTypesDefaultReadAuditAsync(session, securityFilter,
                DeepGraphNodeTypeNames(result.Items));
            return ObserveRead(result, RuntimeReadKinds.DeepGraph, originCkTypeId, take, null);
        }

        // AB#6734: prune first, page afterwards (see the parameterless overload).
        var unpaged = await directedQuery.ExecuteQuery(session);
        // An enforced data policy in the tenant prunes here; AuditOnly of the default rule still names the nodes.
        await PublishReachedTypesDefaultReadAuditAsync(session, securityFilter, DeepGraphNodeTypeNames(unpaged.Items));
        return ObserveRead(await PruneDeepGraphAsync(session, securityFilter, unpaged.Items, skip, take),
            RuntimeReadKinds.DeepGraph, originCkTypeId, take, null);
    }

    /// <summary>
    ///     Removes from a deep-graph result everything the caller may not read (AB#6734): the rows of
    ///     denied nodes and every association that points to a denied node (target id and type). The
    ///     decision per node mirrors <see cref="DataSecurityFilterRenderer.Build{TEntity}" />: unprotected
    ///     or allowed types pass, owned-only types are checked against the stored entity with the very
    ///     same rendered predicate, everything else is denied. Nodes that are only reachable through a
    ///     denied node stay if the caller may read them (their own data is not hidden by the graph).
    ///     Aggregations cannot be recomputed on the pruned set and are therefore not returned.
    /// </summary>
    private async Task<IResultSet<RtDeepGraphQueryResult>> PruneDeepGraphAsync(IOctoSession session,
        RtDataSecurityQueryFilter securityFilter, IEnumerable<RtDeepGraphQueryResult> rows, int? skip, int? take)
    {
        var all = rows.ToList();

        var ownedOnlyTypes = new HashSet<string>(securityFilter.OwnedOnlyCkTypeIds, StringComparer.Ordinal);

        // Distinct nodes: row ids and association targets.
        var nodes = new Dictionary<(OctoObjectId RtId, string CkTypeId), bool>();
        foreach (var row in all)
        {
            nodes.TryAdd((row.Id.RtId, row.Id.CkTypeId.SemanticVersionedFullName), false);
            foreach (var association in row.Associations)
            {
                nodes.TryAdd((association.TargetRtId, association.TargetCkTypeId?.SemanticVersionedFullName ?? string.Empty), false);
            }
        }

        var ownedCandidates = new Dictionary<string, List<OctoObjectId>>(StringComparer.Ordinal);
        foreach (var node in nodes.Keys.ToList())
        {
            // AB#10501: IsFullyReadable also covers the default deny of the default reader rule (an empty or
            // unknown type id of an association target is then denied).
            if (securityFilter.IsFullyReadable(node.CkTypeId))
            {
                nodes[node] = true;
            }
            else if (securityFilter.SubjectId != null && ownedOnlyTypes.Contains(node.CkTypeId))
            {
                if (!ownedCandidates.TryGetValue(node.CkTypeId, out var ids))
                {
                    ownedCandidates[node.CkTypeId] = ids = [];
                }

                ids.Add(node.RtId);
            }
            // else: protected and neither allowed nor owned-only for this caller: stays denied.
        }

        foreach (var (ckTypeIdName, ids) in ownedCandidates)
        {
            var typeGraph = await GetCkTypeGraphAsync(new RtCkId<CkTypeId>(ckTypeIdName));
            var predicate = Builders<RtEntity>.Filter.And(
                DataSecurityFilterRenderer.Build<RtEntity>(securityFilter)!,
                Builders<RtEntity>.Filter.In(x => x.RtId, ids));
            var readable = await mongoDbRepositoryDataSource.GetRtDatabaseCollection<RtEntity>(typeGraph)
                .Aggregate(session).Match(predicate).ToListAsync();
            foreach (var entity in readable)
            {
                nodes[(entity.RtId, ckTypeIdName)] = true;
            }
        }

        bool IsReadable(OctoObjectId rtId, string ckTypeId) => nodes[(rtId, ckTypeId)];

        var pruned = new List<RtDeepGraphQueryResult>();
        foreach (var row in all)
        {
            if (!IsReadable(row.Id.RtId, row.Id.CkTypeId.SemanticVersionedFullName))
            {
                continue;
            }

            pruned.Add(new RtDeepGraphQueryResult
            {
                Id = row.Id,
                Associations = row.Associations
                    .Where(a => IsReadable(a.TargetRtId, a.TargetCkTypeId?.SemanticVersionedFullName ?? string.Empty))
                    .ToList()
            });
        }

        var total = pruned.Count;
        IEnumerable<RtDeepGraphQueryResult> page = pruned;
        if (skip.HasValue)
        {
            page = page.Skip(skip.Value);
        }

        if (take.HasValue)
        {
            page = page.Take(take.Value);
        }

        return new ResultSet<RtDeepGraphQueryResult>(page.ToList(), total, null, null);
    }

    protected override async Task<IResultSet<TEntity>> GetRtEntitiesByTypeAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null)
    {
        var query = await CreateRtEntitiesByTypeQueryAsync<TEntity>(session, ckTypeId, queryOptions);
        return ObserveRead(await query.ExecuteQuery(session, skip, take), RuntimeReadKinds.ByType, ckTypeId, take,
            null, query.IsAggregationWithinBound);
    }

    /// <inheritdoc />
    public async Task<IResultSet<RtEntity>> GetRtEntitiesByTypeAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions, int? skip, int? take, bool includeTotalCount)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(queryOptions);

        var query = await CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, ckTypeId, queryOptions);
        return ObserveRead(await query.ExecuteQuery(session, skip, take, includeTotalCount), RuntimeReadKinds.ByType,
            ckTypeId, take, null, query.IsAggregationWithinBound);
    }

    /// <inheritdoc />
    public async Task<long> CountRtEntitiesByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(queryOptions);

        var query = await CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, ckTypeId, queryOptions);
        return await query.ExecuteCount(session);
    }

    /// <summary>
    ///     The query behind <see cref="GetRtEntitiesByTypeAsync{TEntity}" /> and
    ///     <see cref="CountRtEntitiesByTypeAsync" />: one construction, so the count always applies the same security,
    ///     type, field, search and geospatial filters (and the same validation) as the item query (AB#8895).
    /// </summary>
    internal async Task<SingleOriginRtQuery<TEntity>> CreateRtEntitiesByTypeQueryAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions) where TEntity : RtEntity, new()
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);
        var query =
            new SingleOriginRtQuery<TEntity>(metricsContext, ckCacheService, TenantId, ckTypeGraph,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false, _logger);
        query.AddSecurityFilter(await CreateSecurityFilterAsync(session, ckTypeGraph));
        query.AddFieldFilterCriteria(queryOptions);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);
        query.AggregationLimits = CurrentAggregationLimits();
        query.AddGeospatialFilters(queryOptions.GeospatialFilters);
        query.AddAttributeSelection(queryOptions);
        query.TimeLimiter = CreateRuntimeQueryTimeLimiter(ckTypeId.ToString());
        return query;
    }

    /// <summary>
    ///     Test hook: handed to every interface query of this repository as
    ///     <see cref="RtInterfaceQueryExecutor.PipelineObserver" /> (AB#8902), so that tests see the collection fetches.
    /// </summary>
    internal Action<string, IReadOnlyList<BsonDocument>>? InterfacePipelineObserver { get; set; }

    /// <inheritdoc />
    public async Task<RtInterfaceQueryResult> GetRtEntitiesByInterfaceAsync(IOctoSession session,
        RtCkId<CkInterfaceId> ckInterfaceId, RtEntityQueryOptions queryOptions, int skip, int take,
        bool includeTotalCount = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(queryOptions);

        var ckCacheService = await GetCkCacheServiceAsync();
        CkInterfaceGraph interfaceGraph;
        try
        {
            interfaceGraph = ckCacheService.GetRtCkInterface(TenantId, ckInterfaceId);
        }
        catch (CkCacheException)
        {
            // The tenant cache exists (GetCkCacheServiceAsync loaded it); only the interface is unknown.
            throw InterfaceQueryException.UnknownInterface(ckInterfaceId);
        }

        RtInterfaceQueryExecutor.Validate(ckInterfaceId, interfaceGraph, queryOptions, skip, take);

        var securityFilter = await CreateSecurityFilterAsync(session,
            interfaceGraph.ImplementingTypes.Select(t => t.ToRtCkId().SemanticVersionedFullName),
            ckInterfaceId.ToString());
        var executor = new RtInterfaceQueryExecutor(metricsContext, ckCacheService, TenantId,
            mongoDbRepositoryDataSource)
        {
            TimeLimiter = CreateRuntimeQueryTimeLimiter(ckInterfaceId.ToString()),
            PipelineObserver = InterfacePipelineObserver
        };
        var plans = executor.BuildPlans(ckInterfaceId, interfaceGraph, queryOptions, securityFilter);
        return await executor.ExecuteAsync(session, plans, skip, take, includeTotalCount).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     AB#11227: the read by id applies the caller's read filter (enforced data policies and the default reader rule)
    ///     like every query; before, it read the document by its id alone, so any caller read any entity whose id it
    ///     knew. A denied entity reads as not found (null), as a query returns no row for it. System sessions and callers
    ///     without an enforced restriction keep the plain id read (archived entities included, as before).
    /// </remarks>
    public override async Task<RtEntity?> GetRtEntityByRtIdAsync(IOctoSession session, RtEntityId rtEntityId)
    {
        return await GetRtEntityByRtIdFilteredAsync<RtEntity>(session, rtEntityId.CkTypeId, rtEntityId.RtId)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>AB#11227: applies the caller's read filter, see the non-generic overload.</remarks>
    public override async Task<TEntity?> GetRtEntityByRtIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId)
        where TEntity : class
    {
        return await GetRtEntityByRtIdFilteredAsync<TEntity>(session, RtEntityExtensions.GetRtCkTypeId<TEntity>(),
            rtId).ConfigureAwait(false);
    }

    private async Task<TEntity?> GetRtEntityByRtIdFilteredAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId) where TEntity : RtEntity, new()
    {
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId).ConfigureAwait(false);
        var collection = mongoDbRepositoryDataSource.GetRtDatabaseCollection<TEntity>(ckTypeGraph);
        var securityFilter = DataSecurityFilterRenderer.Build<TEntity>(
            await CreateSecurityFilterAsync(session, ckTypeGraph).ConfigureAwait(false));
        if (securityFilter == null)
        {
            return await collection.DocumentAsync(session, rtId).ConfigureAwait(false);
        }

        var filter = Builders<TEntity>.Filter.And(Builders<TEntity>.Filter.BuildIdFilter(rtId), securityFilter);
        var documents = await collection.FindManyAsync(session, filter, take: 1).ConfigureAwait(false);
        return documents.FirstOrDefault();
    }

    protected override async Task<IResultSet<TEntity>> GetRtEntitiesByIdAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId,
        IReadOnlyList<OctoObjectId> rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null)
    {
        if (!rtIds.Any())
        {
            return new ResultSet<TEntity>(new List<TEntity>(), 0, null, null);
        }

        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);

        var query =
            new SingleOriginRtQuery<TEntity>(metricsContext, ckCacheService, TenantId, ckTypeGraph,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false, _logger);
        query.AddSecurityFilter(await CreateSecurityFilterAsync(session, ckTypeGraph));
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(rtIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);
        query.AggregationLimits = CurrentAggregationLimits();
        query.AddGeospatialFilters(queryOptions.GeospatialFilters);
        query.AddAttributeSelection(queryOptions);
        query.TimeLimiter = CreateRuntimeQueryTimeLimiter(ckTypeId.ToString());

        return ObserveRead(await query.ExecuteQuery(session, skip, take), RuntimeReadKinds.ById, ckTypeId, take,
            rtIds.Count, query.IsAggregationWithinBound);
    }

    /// <inheritdoc />
    public async Task<long> CountRtEntitiesGraphByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(queryOptions);
        ArgumentNullException.ThrowIfNull(navigationPairs);

        var (query, _) = await CreateRtEntitiesGraphByTypeQueryAsync(session, ckTypeId, queryOptions, navigationPairs);
        return await query.ExecuteCount(session);
    }

    /// <summary>
    ///     The query behind <see cref="GetRtEntitiesGraphByTypeAsync" /> and
    ///     <see cref="CountRtEntitiesGraphByTypeAsync" /> (AB#8895), with the security filter the result cache keys on.
    ///     Navigation field filters are merged into <paramref name="navigationPairs" /> here.
    /// </summary>
    internal async Task<(SingleOriginRtQuery<RtEntityGraphItem> Query, RtDataSecurityQueryFilter? SecurityFilter)>
        CreateRtEntitiesGraphByTypeQueryAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
            RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs)
    {
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);

        // We analyze FieldFilters and search for navigation properties, we assign them to the correct roleIdDirectionPairs
        // and remove them from the FieldFilters
        var ckCacheService = await GetCkCacheServiceAsync();
        if (queryOptions.FieldFilters != null)
        {
            RtPathEvaluator.MergeFieldFilterToNavigationPairs(ckCacheService, TenantId, ckTypeGraph.CkTypeId,
                navigationPairs.ToArray(), queryOptions.FieldFilters);
        }

        var securityQueryFilter = await CreateSecurityFilterAsync(session, ckTypeGraph);
        // Navigation lookups apply the filter to the reached types: AuditOnly names those it would deny (AC4).
        if (AuditsDefaultRead(securityQueryFilter))
        {
            await PublishReachedTypesDefaultReadAuditAsync(session, securityQueryFilter,
                await NavigationTargetTypeNamesAsync(navigationPairs));
        }
        var query =
            new SingleOriginRtQuery<RtEntityGraphItem>(metricsContext, ckCacheService, TenantId, ckTypeGraph,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false, _logger);
        query.AddSecurityFilter(securityQueryFilter);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);
        query.AggregationLimits = CurrentAggregationLimits();
        query.AddGeospatialFilters(queryOptions.GeospatialFilters);
        query.AddNavigationProperties(navigationPairs, queryOptions.NavigationFilterMode);
        query.AddAttributeSelection(queryOptions);
        query.TimeLimiter = CreateRuntimeQueryTimeLimiter(ckTypeId.ToString());
        return (query, securityQueryFilter);
    }

    public override Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByTypeAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions,
        ICollection<NavigationPair> navigationPairs, int? skip = null, int? take = null)
    {
        return GetRtEntitiesGraphByTypeAsync(session, ckTypeId, queryOptions, navigationPairs, skip, take, true);
    }

    /// <inheritdoc />
    public async Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByTypeAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs,
        int? skip, int? take, bool includeTotalCount)
    {
        var (query, securityQueryFilter) =
            await CreateRtEntitiesGraphByTypeQueryAsync(session, ckTypeId, queryOptions, navigationPairs);

        // Use query result cache for Filter mode with navigation pairs and pagination
        if (!queryOptions.DisableCaching
            && queryOptions.NavigationFilterMode == NavigationFilterMode.Filter
            && navigationPairs.Count > 0 && (skip.HasValue || take.HasValue))
        {
            // The security segment keeps cached id lists caller-classification-specific (AB#4973);
            // unrestricted callers keep byte-identical keys.
            var cacheKey = QueryResultCacheService.ComputeCacheKey(ckTypeId, queryOptions, navigationPairs) +
                           DataSecurityFilterRenderer.ComputeCacheKeySegment(securityQueryFilter);
            var cacheService = ((MongoDbRepositoryDataSource)mongoDbRepositoryDataSource).CreateQueryResultCacheService();

            var cached = await cacheService.TryGetAsync(cacheKey);
            if (cached == null)
            {
                // Cache miss: collect all matching IDs and store them
                var allIds = await query.CollectMatchingEntityIds(session);
                await cacheService.StoreAsync(cacheKey, allIds);
                cached = (allIds, allIds.Count);
            }

            // Extract page from cached IDs
            var pageIds = cached.Value.EntityIds
                .Skip(skip ?? 0)
                .Take(take ?? int.MaxValue)
                .ToList();

            return ObserveRead(await query.ExecuteEnrichmentForIds(session, pageIds, cached.Value.TotalCount),
                RuntimeReadKinds.GraphByType, ckTypeId, take, null, query.IsAggregationWithinBound);
        }

        return ObserveRead(await query.ExecuteQuery(session, skip, take, includeTotalCount),
            RuntimeReadKinds.GraphByType, ckTypeId, take, null, query.IsAggregationWithinBound);
    }

    public override async Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByIdAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions queryOptions, IEnumerable<NavigationPair> roleIdDirectionPairs, int? skip = null,
        int? take = null)
    {
        if (!rtIds.Any())
        {
            return new ResultSet<RtEntityGraphItem>(new List<RtEntityGraphItem>(), 0, null, null);
        }

        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);

        var query =
            new SingleOriginRtQuery<RtEntityGraphItem>(metricsContext, ckCacheService, TenantId, ckTypeGraph,
                mongoDbRepositoryDataSource,
                queryOptions.Language, queryOptions.GlobalFilter?.IncludeArchived ?? false, _logger);
        var securityQueryFilter = await CreateSecurityFilterAsync(session, ckTypeGraph);
        // Navigation lookups apply the filter to the reached types: AuditOnly names those it would deny (AC4).
        if (AuditsDefaultRead(securityQueryFilter))
        {
            await PublishReachedTypesDefaultReadAuditAsync(session, securityQueryFilter,
                await NavigationTargetTypeNamesAsync(roleIdDirectionPairs));
        }

        query.AddSecurityFilter(securityQueryFilter);
        query.AddFieldFilterCriteria(queryOptions);
        query.AddIdFilter(rtIds);
        query.AddTextSearchFilter(queryOptions.TextSearchFilter);
        query.AddAttributeSearchFilter(queryOptions.AttributeSearchFilter);
        query.AddPostStagesToPipeline(queryOptions.SortOrders);
        query.AddFieldAggregation(queryOptions.FieldAggregation);
        query.AddResultAggregation(queryOptions.ResultAggregation);
        query.AggregationLimits = CurrentAggregationLimits();
        query.AddGeospatialFilters(queryOptions.GeospatialFilters);
        query.AddNavigationProperties(roleIdDirectionPairs);
        query.AddAttributeSelection(queryOptions);
        query.TimeLimiter = CreateRuntimeQueryTimeLimiter(ckTypeId.ToString());

        return ObserveRead(await query.ExecuteQuery(session, skip, take), RuntimeReadKinds.GraphById, ckTypeId, take,
            rtIds.Count, query.IsAggregationWithinBound);
    }

    #endregion Data query

    #region Subscriptions

    public Task<IUpdateStream<RtEntity>> WatchRtEntitiesAsync(RtCkId<CkTypeId> ckTypeId,
        WatchStreamFilter watchStreamFilter,
        CancellationToken cancellationToken = default)
    {
        return WatchRtEntitiesAsync<RtEntity>(ckTypeId, watchStreamFilter, cancellationToken);
    }

    public Task<IUpdateStream<TEntity>> WatchRtEntitiesAsync<TEntity>(WatchStreamFilter watchStreamFilter,
        CancellationToken cancellationToken = default)
        where TEntity : RtEntity, new()
    {
        RtCkId<CkTypeId> ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        return WatchRtEntitiesAsync<TEntity>(ckTypeId, watchStreamFilter, cancellationToken);
    }

    private async Task<IUpdateStream<TEntity>> WatchRtEntitiesAsync<TEntity>(RtCkId<CkTypeId> ckTypeId,
        WatchStreamFilter watchStreamFilter, CancellationToken cancellationToken = default)
        where TEntity : RtEntity, new()
    {
        var ckCacheService = await GetCkCacheServiceAsync();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId);

        if (watchStreamFilter.BeforeFieldFilterCriteria != null)
        {
            var rootCkTypeId = ckTypeGraph.DefiningCollectionRootCkTypeId ?? ckTypeGraph.CkTypeId;
            var rootGraph = ckCacheService.GetCkType(TenantId, rootCkTypeId);
            if (!rootGraph.EnableChangeStreamPreAndPostImages)
            {
                throw OperationFailedException.PreImageCaptureNotEnabled(rootCkTypeId);
            }
        }

        var subscription = new Subscription<TEntity>(ckCacheService, TenantId, ckTypeGraph,
            mongoDbRepositoryDataSource);

        if (watchStreamFilter.BeforeFieldFilterCriteria != null)
        {
            subscription.AddBeforeFieldFilterCriteria(watchStreamFilter.BeforeFieldFilterCriteria);
        }

        if (watchStreamFilter.FieldFilterCriteria != null)
        {
            subscription.AddFieldFilterCriteria(watchStreamFilter.FieldFilterCriteria);
        }

        if (watchStreamFilter.RtId.HasValue)
        {
            subscription.AddIdFilter(new List<OctoObjectId> { watchStreamFilter.RtId.Value });
        }

        var deleteEventMatch = ResolveDeleteEventMatch(ckCacheService, ckTypeGraph, watchStreamFilter);
        return subscription.WatchRtEntitiesAsync(watchStreamFilter.UpdateTypes, deleteEventMatch,
            watchStreamFilter.RtId, cancellationToken);
    }

    /// <summary>
    ///     How the opt-in delete events of a subscription are matched (<see cref="WatchStreamFilter.IncludeDeleteEvents" />).
    ///     The pre-image is exact for every type and filter and wins when the collection root captures it. Without it a
    ///     delete event carries only the document key: that is exact only when the subscription covers every document
    ///     of the collection (it watches the collection root, derived types included) and has no field filter. Any other
    ///     combination would deliver deletes of types or documents the subscriber did not ask for, so it is refused.
    /// </summary>
    private DeleteEventMatch ResolveDeleteEventMatch(ICkCacheService ckCacheService, CkTypeGraph ckTypeGraph,
        WatchStreamFilter watchStreamFilter)
    {
        if (!watchStreamFilter.IncludeDeleteEvents)
        {
            return DeleteEventMatch.None;
        }

        var rootCkTypeId = ckTypeGraph.DefiningCollectionRootCkTypeId ?? ckTypeGraph.CkTypeId;
        var rootGraph = ckCacheService.GetCkType(TenantId, rootCkTypeId);
        if (rootGraph.EnableChangeStreamPreAndPostImages)
        {
            return DeleteEventMatch.PreImage;
        }

        var watchesWholeCollection = Equals(ckTypeGraph.CkTypeId, rootCkTypeId);
        if (watchesWholeCollection && watchStreamFilter.FieldFilterCriteria == null &&
            watchStreamFilter.BeforeFieldFilterCriteria == null)
        {
            return DeleteEventMatch.DocumentKey;
        }

        throw OperationFailedException.DeleteEventsNeedPreImages(rootCkTypeId, ckTypeGraph.CkTypeId);
    }

    public IUpdateStream<RtAssociation> WatchToRtAssociationsAsync(RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkTypeId> targetCkTypeId,
        UpdateAssociationStreamFilter updateStreamFilter,
        CancellationToken cancellationToken = default)
    {
        return mongoDbRepositoryDataSource.RtMongoDbDataSourceAssociations.WatchAsync(updateStreamFilter.UpdateTypes,
            () =>
            {
                var filterList = new List<FilterDefinition<ChangeStreamDocument<RtAssociation>>>
                {
                    Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocument." + nameof(RtAssociation.OriginCkTypeId).ToCamelCase(), originCkTypeId),
                    Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocument." + nameof(RtAssociation.TargetCkTypeId).ToCamelCase(), targetCkTypeId)
                };

                if (!string.IsNullOrWhiteSpace(updateStreamFilter.RoleId))
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocument." + nameof(RtAssociation.AssociationRoleId).ToCamelCase(),
                        updateStreamFilter.RoleId));
                }

                if (updateStreamFilter.OriginRtId.HasValue)
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocument." + nameof(RtAssociation.OriginRtId).ToCamelCase(),
                        updateStreamFilter.OriginRtId));
                }

                if (updateStreamFilter.TargetRtId.HasValue)
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocument." + nameof(RtAssociation.TargetRtId).ToCamelCase(),
                        updateStreamFilter.TargetRtId));
                }

                return Builders<ChangeStreamDocument<RtAssociation>>.Filter.And(filterList);
            }, () =>
            {
                var filterList = new List<FilterDefinition<ChangeStreamDocument<RtAssociation>>>
                {
                    Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocumentBeforeChange." + nameof(RtAssociation.OriginCkTypeId).ToCamelCase(),
                        originCkTypeId),
                    Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocumentBeforeChange." + nameof(RtAssociation.TargetCkTypeId).ToCamelCase(),
                        targetCkTypeId)
                };

                if (!string.IsNullOrWhiteSpace(updateStreamFilter.RoleId))
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocumentBeforeChange." + nameof(RtAssociation.AssociationRoleId).ToCamelCase(),
                        updateStreamFilter.RoleId));
                }

                if (updateStreamFilter.OriginRtId.HasValue)
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocumentBeforeChange." + nameof(RtAssociation.OriginRtId).ToCamelCase(),
                        updateStreamFilter.OriginRtId));
                }

                if (updateStreamFilter.TargetRtId.HasValue)
                {
                    filterList.Add(Builders<ChangeStreamDocument<RtAssociation>>.Filter.Eq(
                        "fullDocumentBeforeChange." + nameof(RtAssociation.TargetRtId).ToCamelCase(),
                        updateStreamFilter.TargetRtId));
                }

                return Builders<ChangeStreamDocument<RtAssociation>>.Filter.And(filterList);
            }, cancellationToken);
    }

    public IUpdateStream<RtAssociation> WatchToRtAssociationsAsync<TOriginEntity, TTargetEntity>(
        UpdateAssociationStreamFilter updateStreamFilter,
        CancellationToken cancellationToken = default) where TOriginEntity : RtEntity, new()
        where TTargetEntity : RtEntity, new()
    {
        var originCkTypeId = RtEntityExtensions.GetRtCkTypeId<TOriginEntity>();
        var targetCkTypeId = RtEntityExtensions.GetRtCkTypeId<TTargetEntity>();

        return WatchToRtAssociationsAsync(originCkTypeId, targetCkTypeId, updateStreamFilter, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IUpdateStream<RtEntity>> WatchRtEntitiesAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, WatchStreamFilter watchStreamFilter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await EnsureSubscriptionReadableAsync(session, await GetCkTypeGraphAsync(ckTypeId)).ConfigureAwait(false);
        return await WatchRtEntitiesAsync<RtEntity>(ckTypeId, watchStreamFilter, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUpdateStream<RtAssociation>> WatchToRtAssociationsAsync(IOctoSession session,
        RtCkId<CkTypeId> originCkTypeId, RtCkId<CkTypeId> targetCkTypeId,
        UpdateAssociationStreamFilter updateStreamFilter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await EnsureSubscriptionReadableAsync(session, await GetCkTypeGraphAsync(originCkTypeId))
            .ConfigureAwait(false);
        await EnsureSubscriptionReadableAsync(session, await GetCkTypeGraphAsync(targetCkTypeId))
            .ConfigureAwait(false);
        return WatchToRtAssociationsAsync(originCkTypeId, targetCkTypeId, updateStreamFilter, cancellationToken);
    }

    /// <summary>
    ///     AB#10501: change events bypass the read filter, so a caller's subscription is judged once, at subscribe
    ///     time. The caller must fully read the watched type and every type derived from it (the events may be of any
    ///     of them): a type a data policy or the default reader rule (Enforce) denies, or grants owned-only, refuses
    ///     the subscription. AuditOnly policies and the default reader rule in AuditOnly refuse nothing; the read is
    ///     reported by <see cref="CreateSecurityFilterAsync(IOctoSession, CkTypeGraph, string)" />. System sessions
    ///     and tenants without enforcement pass.
    /// </summary>
    private async Task EnsureSubscriptionReadableAsync(IOctoSession session, CkTypeGraph watchedTypeGraph)
    {
        var securityFilter = await CreateSecurityFilterAsync(session, watchedTypeGraph).ConfigureAwait(false);
        if (securityFilter is not { HasEnforcement: true })
        {
            return;
        }

        var denied = SelfAndDerivedNames(watchedTypeGraph).FirstOrDefault(t => !securityFilter.IsFullyReadable(t));
        if (denied != null)
        {
            throw ReadAccessDeniedException.Subscription(
                watchedTypeGraph.CkTypeId.ToRtCkId().SemanticVersionedFullName, denied);
        }
    }

    #endregion Subscriptions

    #region Advanced functionality

    public async Task<IEnumerable<AutoCompleteText>> ExtractAutoCompleteValuesAsync(IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        string attributeName, string regexFilterValue, int takeCount)
    {
        ArgumentValidation.ValidateString(nameof(attributeName), attributeName);
        ArgumentValidation.ValidateString(nameof(regexFilterValue), regexFilterValue);

        var cacheService = await this.GetCkCacheServiceAsync().ConfigureAwait(false);
        if (!cacheService.TryGetRtCkType(TenantId, rtCkTypeId, out var ckTypeGraph))
        {
            throw InvalidCkTypeIdException.RtCkTypeIdNotFound(TenantId, rtCkTypeId);
        }

        if (ckTypeGraph.AllAttributes.All(x => x.Value.AttributeName != attributeName))
        {
            throw InvalidAttributeException.AttributeNotFoundAtRtCkIdType(rtCkTypeId, attributeName);
        }

        var match = new BsonDocument
        {
            {
                "$match",
                new BsonDocument
                {
                    {
                        $"attributes.{attributeName.ToCamelCase()}", new BsonDocument { { "$regex", regexFilterValue } }
                    }
                }
            }
        };

        var sortByCount = new BsonDocument { { "$sortByCount", $"$attributes.{attributeName.ToCamelCase()}" } };

        var limit = new BsonDocument { { "$limit", takeCount } };

        // AB#10501: the values are attribute values of the stored rows, so the caller's read filter applies first
        // (data policies and the default reader rule; each row is judged by its stored type). Null for system sessions
        // and callers the filter does not restrict: the pipeline is then the unfiltered one.
        var securityPredicate = DataSecurityFilterRenderer.Build<RtEntity>(
            await CreateSecurityFilterAsync(session, ckTypeGraph).ConfigureAwait(false));
        var stages = new List<IPipelineStageDefinition>();
        if (securityPredicate != null)
        {
            stages.Add(PipelineStageDefinitionBuilder.Match(securityPredicate));
        }

        stages.Add(new BsonDocumentPipelineStageDefinition<RtEntity, RtEntity>(match));
        stages.Add(new BsonDocumentPipelineStageDefinition<RtEntity, BsonDocument>(sortByCount));
        // The result shape is unchanged on purpose: $sortByCount's { _id, count } is not mapped onto AutoCompleteText
        // (Text stays null). Mapping it would turn the system-session attribute value aggregator job, which writes the
        // values into the CK type's AutoCompleteValues that every caller reads, into a read bypass; that job needs a
        // type-level read check first (known limitation).
        stages.Add(new BsonDocumentPipelineStageDefinition<BsonDocument, AutoCompleteText>(limit));

        var collection = mongoDbRepositoryDataSource.GetRtDatabaseCollection<RtEntity>(ckTypeGraph);
        var result = collection.Aggregate(session,
            new PipelineStagePipelineDefinition<RtEntity, AutoCompleteText>(stages));
        return await result.ToListAsync();
    }


    public async Task UpdateAutoCompleteTexts(IOctoSession session, CkId<CkTypeId> ckTypeId, string attributeName,
        IEnumerable<object> autoCompleteValues)
    {
        ArgumentValidation.ValidateString(nameof(attributeName), attributeName);

        var ckType =
            await mongoDbRepositoryDataSource.CkTypes.DocumentAsync(session, ckTypeId);
        if (ckType == null)
        {
            throw InvalidCkTypeIdException.CkTypeIdNotFound(TenantId, ckTypeId);
        }

        var attribute = ckType.Attributes.FirstOrDefault(x => x.AttributeName == attributeName);
        if (attribute == null)
        {
            throw InvalidAttributeException.AttributeNotFound(ckTypeId, attributeName);
        }

        attribute.AutoCompleteValues = autoCompleteValues.ToList();

        try
        {
            await mongoDbRepositoryDataSource.CkTypes.ReplaceByIdAsync(session, ckType.CkTypeId, ckType);
        }
        catch (Exception e)
        {
            throw OperationFailedException.UpdateAutoCompleteTextsFailed(ckTypeId, attributeName, e);
        }
    }

    /// <inheritdoc />
    public async Task<NumberRangeGapReport?> GetNumberRangeGapReportAsync(IOctoSession session, string numberRange,
        int? fiscalYear, CancellationToken cancellationToken = default)
    {
        var ckCacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var query = new NumberRangeGapReportQuery(TenantId, ckCacheService, mongoDbRepositoryDataSource,
            typeGraph => CreateSecurityFilterAsync(session, typeGraph));
        return await query.RunAsync(session, numberRange, fiscalYear, cancellationToken).ConfigureAwait(false);
    }

    #endregion Advanced functionality

    #region Migration support (CkCache-free)

    /// <inheritdoc />
    public override async Task<(IReadOnlyList<RtEntity> Entities, bool IsSharedCollection)> GetRtEntitiesByTypeForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId)
    {
        // First, try the type's own collection (for root types that have their own collection).
        // Filter to entities whose `ckTypeId` field matches exactly: a pre-migration collection
        // root that's about to be split may hold derived-type entities in the same physical
        // collection (e.g. before the StreamData 1.1.0 → 1.2.0 split, the concrete `CkArchive`
        // collection root also stored `CkRollupArchive` entities because the latter derived from
        // the former). A bare `GetAsync` would return both kinds → the ChangeCkType migration
        // would silently mass-relabel the derived entities to the source-type's renamed target,
        // corrupting them. Filtering here preserves the user's intent that
        // `target: ckTypeId: X` means "entities tagged X", not "everything in X's collection".
        var collection = GetRtCollectionForMigration<RtEntity>(rtCkTypeId);
        var allEntities = await collection.GetAsync(session).ConfigureAwait(false);
        var ckTypeIdValue = rtCkTypeId.SemanticVersionedFullName;
        var result = allEntities
            .Where(e => e.CkTypeId?.SemanticVersionedFullName == ckTypeIdValue)
            .ToList();

        if (result.Count > 0)
        {
            return (result, false);
        }

        // Fallback: For derived types, entities are stored in a parent type's collection
        // with the ckTypeId field set to the derived type. Search all RtEntity collections.
        // Note: The ckTypeId field in MongoDB uses the semantic versioned format "ModelId/TypeName"
        // (e.g. "System.Communication/Adapter"), which omits the version suffix for version 1.
        var (collectionName, foundEntities) = await mongoDbRepositoryDataSource
            .FindEntitiesInAllCollectionsByCkTypeIdAsync<RtEntity>(session, ckTypeIdValue)
            .ConfigureAwait(false);

        if (foundEntities.Count > 0)
        {
            // Store the collection name so operations know where these entities live
            _derivedTypeCollectionMap[rtCkTypeId.FullName] = collectionName;
        }

        return (foundEntities, foundEntities.Count > 0);
    }

    /// <summary>
    /// Tracks which collection derived type entities were found in, so delete operations
    /// can target the correct collection.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _derivedTypeCollectionMap = new();

    /// <inheritdoc />
    public override async Task DeleteOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, OctoObjectId rtId)
    {
        // If we previously found this type's entities in a parent collection, delete from there
        if (_derivedTypeCollectionMap.TryGetValue(rtCkTypeId.FullName, out var parentCollectionName))
        {
            var parentCollection = GetRtCollectionByName<RtEntity>(parentCollectionName);
            await parentCollection.DeleteOneAsync(session, rtId).ConfigureAwait(false);
            return;
        }

        // Default: delete from the type's own collection
        var collection = GetRtCollectionForMigration<RtEntity>(rtCkTypeId);
        await collection.DeleteOneAsync(session, rtId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task InsertOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, RtEntity rtEntity)
    {
        rtEntity.CkTypeId = rtCkTypeId;
        rtEntity.RtCreationDateTime ??= DateTime.UtcNow;
        rtEntity.RtChangedDateTime = DateTime.UtcNow;

        // Route to the target type's defining collection root if the CkCache has the target type
        // loaded. This matters when a ChangeCkType migration renames a former collection-root
        // type (e.g. `CkArchive`) to a derived subtype (`RawArchive`) under a newly-introduced
        // abstract base (`Archive`): the runtime collection-name convention now puts every
        // derived archive into `RtEntity_SystemStreamDataArchive`, not the per-concrete-type
        // collection that the legacy `GetRtCollectionForMigration` would target. Writing to the
        // wrong physical collection silently hides the migrated entities from the regular query
        // path (which goes through `DefiningCollectionRootCkTypeId`). If the cache is mid-import
        // and doesn't have the target type yet, fall back to the per-type collection — that's
        // the legacy behaviour and covers the common case where the target type IS its own
        // collection root.
        var ckCacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        if (ckCacheService.TryGetRtCkType(TenantId, rtCkTypeId, out var graph)
            && graph.DefiningCollectionRootCkTypeId is { } collectionRoot
            && collectionRoot.SemanticVersionedFullName != rtCkTypeId.SemanticVersionedFullName)
        {
            var rootCollection = mongoDbRepositoryDataSource
                .GetRtDatabaseCollectionByTypeId<RtEntity>(collectionRoot.ToRtCkId());
            await rootCollection.InsertOneAsync(session, rtEntity).ConfigureAwait(false);
            return;
        }

        var collection = GetRtCollectionForMigration<RtEntity>(rtCkTypeId);
        await collection.InsertOneAsync(session, rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task UpdateCkTypeIdForMigrationAsync(
        IOctoSession session, OctoObjectId rtId, RtCkId<CkTypeId> newCkTypeId)
    {
        // Find which collection actually contains this entity by searching all known
        // parent collections from the derived type map
        IMongoDbDataSourceCollection<OctoObjectId, RtEntity>? collection = null;
        var idFilter = Builders<RtEntity>.Filter.Eq("_id", rtId);
        var checkedCollectionNames = new HashSet<string>();

        foreach (var kvp in _derivedTypeCollectionMap)
        {
            if (!checkedCollectionNames.Add(kvp.Value))
            {
                continue;
            }

            var candidateCollection = GetRtCollectionByName<RtEntity>(kvp.Value);
            var existsInCollection = await candidateCollection.GetTotalCountAsync(session, idFilter)
                .ConfigureAwait(false);
            if (existsInCollection > 0)
            {
                collection = candidateCollection;
                break;
            }
        }

        collection ??= GetRtCollectionForMigration<RtEntity>(newCkTypeId);

        // Use semantic versioned format to match the MongoDB storage format
        var update = Builders<RtEntity>.Update.Set("ckTypeId", newCkTypeId.SemanticVersionedFullName);
        await collection.UpdateOneAsync(session, rtId, update).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<int> UpdateAssociationCkTypeIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> oldCkTypeId, RtCkId<CkTypeId> newCkTypeId)
    {
        var oldValue = oldCkTypeId.SemanticVersionedFullName;
        var newValue = newCkTypeId.SemanticVersionedFullName;
        var associations = mongoDbRepositoryDataSource.RtMongoDbDataSourceAssociations;
        int totalUpdated = 0;

        // The rewrite must not store an association twice: an active copy that already carries the new id would
        // collide on the unique association index, so the old-version copy of it goes first (logged).
        await RemoveActiveCopiesStoredUnderNewIdAsync(session, "originCkTypeId", oldValue, newValue)
            .ConfigureAwait(false);

        // Count matches before updating so the returned count reflects actually targeted rows
        var originFilter = Builders<RtAssociation>.Filter.Eq("originCkTypeId", oldValue);
        var originCount = await associations.GetTotalCountAsync(session, originFilter).ConfigureAwait(false);
        var originUpdate = Builders<RtAssociation>.Update.Set("originCkTypeId", newValue);
        await associations.UpdateManyAsync(session, originFilter, originUpdate).ConfigureAwait(false);

        await RemoveActiveCopiesStoredUnderNewIdAsync(session, "targetCkTypeId", oldValue, newValue)
            .ConfigureAwait(false);
        var targetFilter = Builders<RtAssociation>.Filter.Eq("targetCkTypeId", oldValue);
        var targetCount = await associations.GetTotalCountAsync(session, targetFilter).ConfigureAwait(false);
        var targetUpdate = Builders<RtAssociation>.Update.Set("targetCkTypeId", newValue);
        await associations.UpdateManyAsync(session, targetFilter, targetUpdate).ConfigureAwait(false);

        totalUpdated = (int)(originCount + targetCount);
        return totalUpdated;
    }

    /// <inheritdoc />
    public override async Task<int> UpdateAssociationRoleIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkAssociationRoleId> oldRoleId, RtCkId<CkAssociationRoleId> newRoleId)
    {
        // Associations live in ONE dedicated collection (MongoDbRepositoryDataSource
        // .RtMongoDbDataSourceAssociations); the "_associations" / "$associations" names seen in
        // the query pipelines are $lookup aliases, not a second copy of the data. A single
        // UpdateMany on associationRoleId is therefore a complete rewrite — there is no embedded
        // duplicate to keep in sync.
        var oldValue = oldRoleId.SemanticVersionedFullName;
        var newValue = newRoleId.SemanticVersionedFullName;
        var associations = mongoDbRepositoryDataSource.RtMongoDbDataSourceAssociations;

        // Count before updating so the returned count reflects actually targeted rows, matching
        // UpdateAssociationCkTypeIdsForMigrationAsync above.
        await RemoveActiveCopiesStoredUnderNewIdAsync(session, "associationRoleId", oldValue, newValue)
            .ConfigureAwait(false);
        var roleFilter = Builders<RtAssociation>.Filter.Eq("associationRoleId", oldValue);
        var roleCount = await associations.GetTotalCountAsync(session, roleFilter).ConfigureAwait(false);
        var roleUpdate = Builders<RtAssociation>.Update.Set("associationRoleId", newValue);
        await associations.UpdateManyAsync(session, roleFilter, roleUpdate).ConfigureAwait(false);

        return (int)roleCount;
    }

    /// <summary>
    ///     Before a migration rewrites <paramref name="field" /> of the associations from <paramref name="oldValue" /> to
    ///     <paramref name="newValue" />: deletes every active association document with the old value whose twin - the
    ///     same association with the new value in that field and the same values in the other key fields - is already
    ///     stored and active. After the rewrite the two would be one association stored twice, which the unique
    ///     association index refuses (the migration would fail) and which would keep a revoked edge alive. The twin
    ///     with the new id is kept. Logs the number per tenant and field; ids and counts only.
    /// </summary>
    private async Task RemoveActiveCopiesStoredUnderNewIdAsync(IOctoSession session, string field, string oldValue,
        string newValue)
    {
        // Both values are normalized (SemanticVersionedFullName, so "Model/Role-1" and "Model/Role" are equal). A rewrite
        // to the same id changes nothing; without this guard both queries below would select the same documents and
        // every active association with that id would be deleted.
        if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
        {
            return;
        }

        string[] keyFields = ["originRtId", "originCkTypeId", "associationRoleId", "targetRtId", "targetCkTypeId"];
        var otherFields = keyFields.Where(k => k != field).ToArray();
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
        var mongoCollection = mongoDbRepositoryDataSource.RtMongoDbDataSourceAssociations.GetMongoCollection();
        var collection = mongoCollection.Database.GetCollection<BsonDocument>(
            mongoCollection.CollectionNamespace.CollectionName);
        var active = new BsonDocument("rtState", new BsonDocument("$in", new BsonArray { BsonNull.Value, 0 }));
        var projection = Builders<BsonDocument>.Projection.Include("_id");
        projection = otherFields.Aggregate(projection, (current, name) => current.Include(name));

        string KeyOf(BsonDocument document) =>
            string.Join("|", otherFields.Select(name => document.GetValue(name, BsonNull.Value).ToString()));

        var withNewValue = await collection
            .Find(sessionHandle, new BsonDocument { { field, newValue } }.AddRange(active))
            .Project(projection).ToListAsync().ConfigureAwait(false);
        if (withNewValue.Count == 0)
        {
            return;
        }

        var newKeys = withNewValue.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        var withOldValue = await collection
            .Find(sessionHandle, new BsonDocument { { field, oldValue } }.AddRange(active))
            .Project(projection).ToListAsync().ConfigureAwait(false);
        var surplus = withOldValue.Where(d => newKeys.Contains(KeyOf(d))).Select(d => d["_id"]).ToList();
        if (surplus.Count == 0)
        {
            return;
        }

        long removed = 0;
        foreach (var chunk in surplus.Chunk(1000))
        {
            var result = await collection.DeleteManyAsync(sessionHandle,
                Builders<BsonDocument>.Filter.In("_id", chunk)).ConfigureAwait(false);
            removed += result.DeletedCount;
        }

        _logger?.LogWarning(
            "CK migration of tenant '{TenantId}': {RemovedCount} association(s) were also stored with the new " +
            "{Field} '{NewValue}'; their copies with '{OldValue}' were removed so the rewrite stores each association once",
            TenantId, removed, field, newValue, oldValue);
    }

    /// <inheritdoc />
    public override async Task<bool> DropCollectionIfEmptyForMigrationAsync(RtCkId<CkTypeId> rtCkTypeId)
    {
        var collection = GetRtCollectionForMigration<RtEntity>(rtCkTypeId);
        using var session = await mongoDbRepositoryDataSource.GetSessionAsync().ConfigureAwait(false);
        var count = await collection.GetTotalCountAsync(session).ConfigureAwait(false);

        if (count > 0)
        {
            return false;
        }

        await mongoDbRepositoryDataSource.DropRtDatabaseCollectionByTypeIdAsync(rtCkTypeId).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public override async Task RewriteAttributeValueForMigrationAsync(
        IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        OctoObjectId rtId,
        string attributeId,
        object? newValue)
    {
        var collection = await LocateAttributeRewriteCollectionAsync(session, rtCkTypeId, rtId).ConfigureAwait(false);

        // Attribute storage uses the same convention as MongoDataSourceMapper.ApplyUpdate:
        // `attributes.<key.ToCamelCase()>`. The CK migration step's attribute id is the
        // dictionary key on the in-memory RtEntity; the camelCase transform produces the BSON
        // field path. rtVersion is bumped and rtChangedDateTime updated to match the regular
        // mutation path's change-tracking semantics — otherwise downstream change-stream
        // consumers would miss the rewrite.
        var fieldPath = "attributes." + attributeId.ToCamelCase();
        var updateDef = Builders<RtEntity>.Update.Combine(
            Builders<RtEntity>.Update.Set(fieldPath, newValue),
            Builders<RtEntity>.Update.Set("rtChangedDateTime", DateTime.UtcNow),
            Builders<RtEntity>.Update.Inc("rtVersion", 1));

        await collection.UpdateOneAsync(session, rtId, updateDef).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     AB#5533: compare-and-swap in two steps. The stored attribute is read raw, deserialized with the
    ///     attribute serializer and compared with <paramref name="expectedValue" /> by
    ///     <see cref="StoredAttributeValueComparer" /> (so the CLR shape of a read does not matter); the
    ///     update then filters on the exact raw BSON just read, so a write that lands between the read
    ///     and the update makes the update match nothing instead of being overwritten.
    /// </remarks>
    public override async Task<bool> RewriteAttributeValueIfUnchangedForMigrationAsync(
        IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        OctoObjectId rtId,
        string attributeId,
        object? expectedValue,
        object? newValue)
    {
        var mongoCollection = (await LocateAttributeRewriteCollectionAsync(session, rtCkTypeId, rtId)
            .ConfigureAwait(false)).GetMongoCollection();
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
        var fieldName = attributeId.ToCamelCase();
        var fieldPath = "attributes." + fieldName;
        var id = rtId.ToObjectId();

        var rawCollection = mongoCollection.Database.GetCollection<BsonDocument>(
            mongoCollection.CollectionNamespace.CollectionName);
        var stored = await rawCollection.Find(sessionHandle, new BsonDocument("_id", id))
            .Project(Builders<BsonDocument>.Projection.Include(fieldPath))
            .FirstOrDefaultAsync().ConfigureAwait(false);
        if (stored == null)
        {
            return false;
        }

        var storedRaw = stored.TryGetValue("attributes", out var attributes) && attributes is BsonDocument attributeDocument &&
                        attributeDocument.TryGetValue(fieldName, out var rawValue)
            ? rawValue
            : BsonNull.Value;
        if (!StoredAttributeValueComparer.AreEqual(DeserializeAttributeValue(fieldName, storedRaw), expectedValue))
        {
            return false;
        }

        // {field: null} matches a null and a missing field alike; any other value matches exactly.
        var filter = new BsonDocumentFilterDefinition<RtEntity>(new BsonDocument
        {
            { "_id", id },
            { fieldPath, storedRaw }
        });
        var updateDef = Builders<RtEntity>.Update.Combine(
            Builders<RtEntity>.Update.Set(fieldPath, newValue),
            Builders<RtEntity>.Update.Set("rtChangedDateTime", DateTime.UtcNow),
            Builders<RtEntity>.Update.Inc("rtVersion", 1));

        var result = await mongoCollection.UpdateOneAsync(sessionHandle, filter, updateDef).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <summary>
    ///     Deserializes one stored attribute value the way an entity read does (the attribute dictionary
    ///     serializer: discriminated records and secrets, ObjectIds, points, decimals).
    /// </summary>
    private static object? DeserializeAttributeValue(string fieldName, BsonValue storedRaw)
    {
        if (storedRaw.IsBsonNull)
        {
            return null;
        }

        var document = new BsonDocument(fieldName, storedRaw);
        using var reader = new MongoDB.Bson.IO.BsonDocumentReader(document);
        var values = new RtAttributeDictionarySerializer().Deserialize(BsonDeserializationContext.CreateRoot(reader));
        return values.Values.SingleOrDefault();
    }

    /// <summary>
    ///     Finds the collection that stores the entity of a CK-cache-free attribute rewrite (AB#5533). An
    ///     entity of a derived type lives in its collection root's collection (every
    ///     <c>System.Communication/*Configuration</c> in <c>RtEntity_SystemConfiguration</c>), not in the
    ///     collection named after its own type - which usually does not even exist. Looking only there made
    ///     every rewrite of the secret sweep match nothing (reported as "modified concurrently").
    ///     Order: the collection a migration read found the type in; the collection root known to the CK
    ///     cache; the type's own collection; finally a search of all RtEntity collections by id. A candidate
    ///     is used only when it holds the id.
    /// </summary>
    private async Task<IMongoDbDataSourceCollection<OctoObjectId, RtEntity>> LocateAttributeRewriteCollectionAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, OctoObjectId rtId)
    {
        var idFilter = Builders<RtEntity>.Filter.Eq("_id", rtId);
        var checkedCollections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in await GetAttributeRewriteCandidatesAsync(rtCkTypeId).ConfigureAwait(false))
        {
            if (!checkedCollections.Add(candidate.GetMongoCollection().CollectionNamespace.CollectionName))
            {
                continue;
            }

            if (await candidate.GetTotalCountAsync(session, idFilter, 1).ConfigureAwait(false) > 0)
            {
                return candidate;
            }
        }

        var collectionName = await mongoDbRepositoryDataSource.FindRtCollectionNameByRtIdAsync(session, rtId)
            .ConfigureAwait(false);
        if (collectionName == null)
        {
            // The entity does not exist (any more): the rewrite matches nothing.
            return GetRtCollectionForMigration<RtEntity>(rtCkTypeId);
        }

        _derivedTypeCollectionMap[rtCkTypeId.FullName] = collectionName;
        return GetRtCollectionByName<RtEntity>(collectionName);
    }

    private async Task<List<IMongoDbDataSourceCollection<OctoObjectId, RtEntity>>> GetAttributeRewriteCandidatesAsync(
        RtCkId<CkTypeId> rtCkTypeId)
    {
        var candidates = new List<IMongoDbDataSourceCollection<OctoObjectId, RtEntity>>();
        if (_derivedTypeCollectionMap.TryGetValue(rtCkTypeId.FullName, out var parentCollectionName))
        {
            candidates.Add(GetRtCollectionByName<RtEntity>(parentCollectionName));
        }

        var ckCacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        if (ckCacheService.TryGetRtCkType(TenantId, rtCkTypeId, out var graph)
            && graph.DefiningCollectionRootCkTypeId is { } collectionRoot)
        {
            candidates.Add(mongoDbRepositoryDataSource.GetRtDatabaseCollectionByTypeId<RtEntity>(
                collectionRoot.ToRtCkId()));
        }

        candidates.Add(GetRtCollectionForMigration<RtEntity>(rtCkTypeId));
        return candidates;
    }

    /// <summary>
    /// Gets a MongoDB collection for a CK type by directly constructing the collection name
    /// from the type ID, without requiring a CkTypeGraph from the CK cache.
    /// This assumes the type is a root collection type (not a derived type stored in a parent's collection).
    /// </summary>
    private IMongoDbDataSourceCollection<OctoObjectId, TEntity> GetRtCollectionForMigration<TEntity>(
        RtCkId<CkTypeId> rtCkTypeId) where TEntity : RtEntity, new()
    {
        return mongoDbRepositoryDataSource.GetRtDatabaseCollectionByTypeId<TEntity>(rtCkTypeId);
    }

    /// <summary>
    /// Gets a MongoDB collection by its full collection name (e.g. "RtEntity_SystemCommunicationDeployableEntity").
    /// </summary>
    private IMongoDbDataSourceCollection<OctoObjectId, TEntity> GetRtCollectionByName<TEntity>(
        string collectionName) where TEntity : RtEntity, new()
    {
        var suffix = collectionName.StartsWith("RtEntity_")
            ? collectionName.Substring("RtEntity_".Length)
            : collectionName;
        return mongoDbRepositoryDataSource.GetRtDatabaseCollectionByCollectionSuffix<TEntity>(suffix);
    }

    #endregion Migration support (CkCache-free)
}
