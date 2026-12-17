using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

public interface ITenantRepository : IRuntimeRepository
{
    /// <summary>
    /// Gets the session for the tenant.
    /// </summary>
    /// <returns></returns>
    IOctoSession GetSession();

    #region Data query

    /// <summary>
    /// Gets the construction kit models.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkModel>> GetCkModelsAsync(IOctoSession session, List<CkModelId>? ckModelIds,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit attributes.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit attributes.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckAttributeIds">List of construction kit attribute ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session,
        IReadOnlyList<CkId<CkAttributeId>> ckAttributeIds,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit attributes.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="rtCkAttributeIds">List of runtime construction kit attribute ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAttribute>> GetCkAttributesAsync(IOctoSession session,
        IReadOnlyList<RtCkId<CkAttributeId>> rtCkAttributeIds,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit types.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit types.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckTypeIds">List of construction kit type ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session, IReadOnlyList<CkId<CkTypeId>> ckTypeIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit types.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="rtCkTypeIds">List of runtime construction kit type ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkType>> GetCkTypeAsync(IOctoSession session, IReadOnlyList<RtCkId<CkTypeId>> rtCkTypeIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit records.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit records.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckRecordIds">List of construction kit record ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session, List<CkId<CkRecordId>> ckRecordIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit records.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="rtCkRecordIds">List of runtime construction kit record ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkRecord>> GetCkRecordAsync(IOctoSession session, List<RtCkId<CkRecordId>> rtCkRecordIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

        /// <summary>
    /// Gets the construction kit association roles.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit association roles.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckAssociationRoleIds">List of construction kit association role ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session, List<CkId<CkAssociationRoleId>> ckAssociationRoleIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit association roles.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckAssociationRoleIds">List of runtime construction kit association role ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkAssociationRole>> GetCkAssociationRoleAsync(IOctoSession session, List<RtCkId<CkAssociationRoleId>> ckAssociationRoleIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit enums.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckModelIds">List of construction kit model ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, IReadOnlyList<CkModelId> ckModelIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit enums.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="ckEnumIds">List of construction kit enum ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, List<CkId<CkEnumId>> ckEnumIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// Gets the construction kit enums.
    /// </summary>
    /// <param name="session">Octo session</param>
    /// <param name="rtCkEnumIds">List of runtime construction kit enum ids, when null all is returned, based on the further filter options</param>
    /// <param name="queryOptions">Data query filter and sorting options</param>
    /// <param name="skip">Skips the defined amount of items, when null no items are skipped</param>
    /// <param name="take">Takes the defined amount of items, when null all items are taken</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<CkEnum>> GetCkEnumAsync(IOctoSession session, List<RtCkId<CkEnumId>> rtCkEnumIds,
        RtEntityQueryOptions queryOptions,
        int? skip = null, int? take = null);

    Task<IResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session, OctoObjectId originRtId,
        RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId,
        RtCkId<CkTypeId> targetCkTypeId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null);

    Task<IResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session,
        OctoObjectId originRtId,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TOriginEntity : RtEntity
        where TTargetEntity : RtEntity, new();

    Task<IResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TTargetEntity>(
        IOctoSession session,
        OctoObjectId originRtId,
        RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TTargetEntity : RtEntity, new();

    Task<IMultipleOriginResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        RtCkId<CkTypeId> targetCkTypeId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null);

    /// <summary>
    /// Gets association targets for multiple origin entities with multiple target types.
    /// </summary>
    /// <param name="session">The session</param>
    /// <param name="originRtIds">The origin entity IDs</param>
    /// <param name="originCkTypeId">The origin CK type ID</param>
    /// <param name="roleId">The association role ID</param>
    /// <param name="targetCkTypeIds">The target CK type IDs to filter by</param>
    /// <param name="graphDirection">The graph direction (Inbound/Outbound)</param>
    /// <param name="rtIds">Optional filter for specific target RtIds</param>
    /// <param name="queryOptions">Query options including filters, sorting, etc.</param>
    /// <param name="skip">Number of items to skip (pagination)</param>
    /// <param name="take">Number of items to take (pagination)</param>
    /// <returns>Result set grouped by origin entity</returns>
    Task<IMultipleOriginResultSet<RtEntity>> GetRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        IEnumerable<RtCkId<CkTypeId>> targetCkTypeIds,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null);

    Task<IMultipleOriginResultSet<TTargetEntity>> GetRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null)
        where TOriginEntity : RtEntity
        where TTargetEntity : RtEntity, new();

    Task<IResultSet<TTargetEntity>> GetIndirectRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session, OctoObjectId originRtId, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection)
        where TOriginEntity : RtEntity
        where TTargetEntity : RtEntity, new();

    Task<IResultSet<RtEntity>> GetIndirectRtAssociationTargetsAsync(
        IOctoSession session, RtEntityId originRtEntityId, RtCkId<CkAssociationRoleId> roleId,
        RtCkId<CkTypeId> targetCkTypeId, GraphDirections graphDirection);

    Task<IMultipleOriginResultSet<TTargetEntity>> GetIndirectRtAssociationTargetsAsync<TOriginEntity, TTargetEntity>(
        IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? rtIds, RtEntityQueryOptions queryOptions,
        int? skip = null,
        int? take = null) where TOriginEntity : RtEntity where TTargetEntity : RtEntity, new();

    Task<IMultipleOriginResultSet<RtEntity>> GetIndirectRtAssociationTargetsAsync(IOctoSession session,
        IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, IReadOnlyList<OctoObjectId>? targetRtIds, RtCkId<CkTypeId> targetCkTypeId,
        RtEntityQueryOptions queryOptions, int? skip = null,
        int? take = null);

    /// <summary>
    ///     Gets the rt entity graph that is connected using System-1.0.1/ParentChild association
    /// </summary>
    /// <remarks>
    ///     Associations are included whose origin and target is within the graph
    /// </remarks>
    /// <param name="session">Session object</param>
    /// <param name="originRtIds">Origin runtime entity ids</param>
    /// <param name="originCkTypeId">Origin construction kit type id</param>
    /// <param name="queryOptions">Query operation object that defines further filter options</param>
    /// <param name="skip">Amount of items to skip</param>
    /// <param name="take">Amount of items to take</param>
    /// <returns>Result set object that contains the results based on filter options</returns>
    Task<IResultSet<RtDeepGraphQueryResult>> GetRtDeepGraphAsync(IOctoSession session, IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId,
        RtEntityQueryOptions queryOptions, int? skip = null, int? take = null);

    /// <summary>
    ///     Gets the rt entity graph connected through a set of directed follow rules (AB#5003). Each
    ///     rule walks one association role in one direction, so hub types are dead-ends and the closure
    ///     stays within the intended sub-graph. Null or an empty rule set falls back to the ParentChild
    ///     traversal of the parameterless overload.
    /// </summary>
    /// <remarks>Associations of any role are included when origin and target are within the graph.</remarks>
    /// <param name="session">Session object</param>
    /// <param name="originRtIds">Origin runtime entity ids</param>
    /// <param name="originCkTypeId">Origin construction kit type id</param>
    /// <param name="queryOptions">Query operation object; the archived-entities global filter is honored</param>
    /// <param name="followSpecs">Directed follow rules the traversal applies</param>
    /// <param name="skip">Amount of items to skip</param>
    /// <param name="take">Amount of items to take</param>
    /// <returns>Result set with one row per collected entity carrying its outbound edges</returns>
    Task<IResultSet<RtDeepGraphQueryResult>> GetRtDeepGraphAsync(IOctoSession session, IEnumerable<OctoObjectId> originRtIds, RtCkId<CkTypeId> originCkTypeId,
        RtEntityQueryOptions queryOptions, IReadOnlyCollection<RtDeepGraphFollowSpec>? followSpecs, int? skip = null, int? take = null);

    /// <summary>
    ///     Gets the entities of every type that implements a CK interface (CK v2, AB#7019, decision of spike AB#6930):
    ///     filtered, sorted and paged in one global order over all collections, so that GraphQL, pipeline nodes and
    ///     other consumers never re-implement the fan-out and the merge.
    ///     <para>
    ///         <b>How it works.</b> The implementing types (derived types included) come from the CK cache
    ///         (<c>CkInterfaceGraph.ImplementingTypes</c>), are grouped by the collection of their collection root,
    ///         and every collection is queried on its own with the interface-member filter, the data-permission
    ///         filter, the rtState pre-filter and the sort; each returns its first <c>skip + take</c> rows. The rows
    ///         are merged in the application (k-way merge on the sort keys, the rtId as final tie-break) and the
    ///         requested window is returned. No index is created or changed; a sort on an indexed member is served
    ///         by the index of every collection, a sort on a member without an index costs
    ///         O(matching rows) per collection.
    ///     </para>
    ///     <para>
    ///         <b>Supported (v1):</b> field filters and sort orders on the members of the interface (and the system
    ///         fields rtId, ckTypeId, rtCreationDateTime, rtChangedDateTime, rtVersion, rtWellKnownName, rtCreatedBy),
    ///         paging, optional total count, <c>GlobalFilter.IncludeArchived</c>. Without a sort order the entities
    ///         come in ascending rtId order. <b>Refused with an <see cref="InterfaceQueryException" /></b> (stable code
    ///         and parameters, see <see cref="InterfaceQueryReasons" />): unknown interface, text and attribute
    ///         search, field and result aggregation, navigation paths and geospatial filters, filter or sort on
    ///         something that is no member of the interface, more than
    ///         <see cref="RtInterfaceQueryLimits.MaxCollectionRoots" /> collection roots, and
    ///         <c>skip + take</c> above <see cref="RtInterfaceQueryLimits.MaxSkipPlusTake" />. An interface without
    ///         implementers (or none the caller may see) returns an empty page with count 0.
    ///     </para>
    ///     <para>
    ///         <b>Session.</b> In a session with an active transaction the collections are queried one after the
    ///         other (MongoDB runs one operation at a time in a transaction). Without a transaction the queries
    ///         and the counts run in parallel.
    ///     </para>
    /// </summary>
    /// <param name="session">The session; its security context decides what the caller may see.</param>
    /// <param name="ckInterfaceId">The runtime id of the interface, e.g. <c>System.Identity/Named-1</c>.</param>
    /// <param name="queryOptions">Field filters, sort orders and the global filter.</param>
    /// <param name="skip">Number of entities to skip in the global order, at least 0.</param>
    /// <param name="take">Number of entities to return, at least 0.</param>
    /// <param name="includeTotalCount">When true the number of matching entities is counted (one count query per
    /// collection, in parallel); when false no count query is issued and <see cref="RtInterfaceQueryResult.TotalCount" />
    /// is null.</param>
    /// <exception cref="InterfaceQueryException">The request is not supported or exceeds a limit.</exception>
    Task<RtInterfaceQueryResult> GetRtEntitiesByInterfaceAsync(IOctoSession session,
        RtCkId<CkInterfaceId> ckInterfaceId, RtEntityQueryOptions queryOptions, int skip, int take,
        bool includeTotalCount = false);

    /// <summary>
    ///     Counts the runtime entities of a CK type (derived types included) that match the query options, on the
    ///     server and without loading any document (AB#8895): <c>$match</c> plus the stages the filters need, then
    ///     <c>$count</c>. Use it when only the total count is asked for (e.g. a GraphQL selection of
    ///     <c>totalCount</c> alone) instead of an unpaged <see cref="IRuntimeRepository.GetRtEntitiesByTypeAsync" />,
    ///     which materialises every matching entity.
    ///     <para>
    ///         The count equals <see cref="IResultSet{TEntity}.TotalCount" /> of
    ///         <see cref="IRuntimeRepository.GetRtEntitiesByTypeAsync" /> with the same options: the same data
    ///         permissions of the session's caller, type, field, attribute-search and geospatial filters and the
    ///         archived flag apply. Sort orders and aggregations of the options are validated but do not change the
    ///         count.
    ///     </para>
    /// </summary>
    /// <param name="session">The session; its security context decides which entities the caller may see.</param>
    /// <param name="ckTypeId">The runtime id of the CK type.</param>
    /// <param name="queryOptions">The filters of the query.</param>
    /// <returns>The number of matching entities.</returns>
    Task<long> CountRtEntitiesByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions);

    /// <summary>
    ///     Counts the runtime entities of a graph query (a CK type with navigation pairs, as a persistent query uses)
    ///     without loading any document (AB#8895). Navigation pairs that filter (filter mode, association count
    ///     filters, navigation field filters) narrow the count as in
    ///     <see cref="IRuntimeRepository.GetRtEntitiesGraphByTypeAsync" />; pairs that only enrich the result (include
    ///     mode) are not evaluated. The count equals the <see cref="IResultSet{TEntity}.TotalCount" /> of that method
    ///     with the same arguments.
    /// </summary>
    /// <param name="session">The session; its security context decides which entities the caller may see.</param>
    /// <param name="ckTypeId">The runtime id of the CK type.</param>
    /// <param name="queryOptions">The filters of the query, including the navigation filter mode.</param>
    /// <param name="navigationPairs">The navigation pairs of the query; navigation field filters are merged into
    /// them.</param>
    /// <returns>The number of matching entities.</returns>
    Task<long> CountRtEntitiesGraphByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs);

    /// <summary>
    ///     <see cref="IRuntimeRepository.GetRtEntitiesByTypeAsync" /> with control over the total count (AB#8896). The
    ///     overload without <paramref name="includeTotalCount" /> always counts and is unchanged.
    ///     <para>
    ///         A paged query (<paramref name="skip" /> or <paramref name="take" /> set) reads one page - at most
    ///         <paramref name="take" /> documents - and, when <paramref name="includeTotalCount" /> is true, counts the
    ///         matching entities with a separate server-side count that returns no document. Page and count are two
    ///         reads, not one snapshot: outside a transaction a write in between can make them disagree.
    ///     </para>
    /// </summary>
    /// <param name="session">The session; its security context decides which entities the caller may see.</param>
    /// <param name="ckTypeId">The runtime id of the CK type.</param>
    /// <param name="queryOptions">Filters, sort orders, aggregations of the query.</param>
    /// <param name="skip">Number of entities to skip, or null.</param>
    /// <param name="take">Maximum number of entities to return, or null.</param>
    /// <param name="includeTotalCount">
    ///     When false a paged query runs no count, and <see cref="IResultSet{TEntity}.TotalCount" /> is only a lower
    ///     bound: <paramref name="skip" /> plus the number of returned entities, or 0 for an empty page. Use it when
    ///     the caller does not need the total (e.g. a GraphQL connection without <c>totalCount</c> and
    ///     <c>pageInfo</c>). An unpaged query returns every matching entity and its number in either case.
    /// </param>
    Task<IResultSet<RtEntity>> GetRtEntitiesByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions, int? skip, int? take, bool includeTotalCount);

    /// <summary>
    ///     <see cref="IRuntimeRepository.GetRtEntitiesGraphByTypeAsync" /> with control over the total count
    ///     (AB#8896); the semantics of <paramref name="includeTotalCount" /> are those of
    ///     <see cref="GetRtEntitiesByTypeAsync(IOctoSession, RtCkId{CkTypeId}, RtEntityQueryOptions, int?, int?, bool)" />.
    ///     A page served from the query result cache keeps the cached total count, which costs no read. The overload
    ///     without <paramref name="includeTotalCount" /> always counts and is unchanged.
    /// </summary>
    /// <param name="session">The session; its security context decides which entities the caller may see.</param>
    /// <param name="ckTypeId">The runtime id of the CK type.</param>
    /// <param name="queryOptions">Filters, sort orders, aggregations and the navigation filter mode.</param>
    /// <param name="navigationPairs">The navigation pairs of the query; navigation field filters are merged into
    /// them.</param>
    /// <param name="skip">Number of entities to skip, or null.</param>
    /// <param name="take">Maximum number of entities to return, or null.</param>
    /// <param name="includeTotalCount">When false a paged query runs no count (see above).</param>
    Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByTypeAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs,
        int? skip, int? take, bool includeTotalCount);

    #endregion Data query
    
    #region Subscriptions / Watch
    
    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit type.
    /// </summary>
    /// <param name="ckTypeId">Construction kit type identifier</param>
    /// <param name="watchStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <returns>Update stream object that can be used to receive updates</returns>
    Task<IUpdateStream<RtEntity>> WatchRtEntitiesAsync(RtCkId<CkTypeId> ckTypeId, WatchStreamFilter watchStreamFilter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit type.
    /// </summary>
    /// <param name="watchStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <typeparam name="TEntity">Type of the runtime entity</typeparam>
    /// <returns>Update stream object that can be used to receive updates</returns>
    Task<IUpdateStream<TEntity>> WatchRtEntitiesAsync<TEntity>(WatchStreamFilter watchStreamFilter,
        CancellationToken cancellationToken = default)
        where TEntity : RtEntity, new();

    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit association.
    /// </summary>
    /// <param name="originCkTypeId">Construction kit type identifier of the origin</param>
    /// <param name="targetCkTypeId">Construction kit type identifier of the target</param>
    /// <param name="updateStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <returns>Update stream object that can be used to receive updates</returns>
    IUpdateStream<RtAssociation> WatchToRtAssociationsAsync(RtCkId<CkTypeId> originCkTypeId, RtCkId<CkTypeId> targetCkTypeId,
        UpdateAssociationStreamFilter updateStreamFilter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit association.
    /// </summary>
    /// <param name="updateStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <typeparam name="TOriginEntity">Type of the origin runtime entity</typeparam>
    /// <typeparam name="TTargetEntity">Type of the target runtime entity</typeparam>
    /// <returns>Update stream object that can be used to receive updates</returns>
    IUpdateStream<RtAssociation> WatchToRtAssociationsAsync<TOriginEntity, TTargetEntity>(
        UpdateAssociationStreamFilter updateStreamFilter,
        CancellationToken cancellationToken = default)
        where TOriginEntity : RtEntity, new() where TTargetEntity : RtEntity, new();

    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit type on behalf of the caller of
    /// <paramref name="session" /> (AB#10501). Change events bypass the read filter, so the caller's read rule is
    /// judged once, at subscribe time: the caller must fully read the type and every type derived from it (data
    /// policies and the default reader rule). Otherwise the subscription is refused with a
    /// <see cref="ReadAccessDeniedException" />. In AuditOnly the would-deny read is reported and the subscription
    /// starts. System sessions are not judged. Use this overload for every subscription a caller requests; the
    /// overloads without a session are for system-owned watches only.
    /// </summary>
    /// <param name="session">Session of the caller; its security context is judged</param>
    /// <param name="ckTypeId">Construction kit type identifier</param>
    /// <param name="watchStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <returns>Update stream object that can be used to receive updates</returns>
    Task<IUpdateStream<RtEntity>> WatchRtEntitiesAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        WatchStreamFilter watchStreamFilter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription to the update stream for the given construction kit association on behalf of the caller
    /// of <paramref name="session" /> (AB#10501). An association event names the ids of both ends, so the caller must
    /// fully read the origin type and the target type (and the types derived from them); otherwise the subscription is
    /// refused with a <see cref="ReadAccessDeniedException" />. System sessions are not judged.
    /// </summary>
    /// <param name="session">Session of the caller; its security context is judged</param>
    /// <param name="originCkTypeId">Construction kit type identifier of the origin</param>
    /// <param name="targetCkTypeId">Construction kit type identifier of the target</param>
    /// <param name="updateStreamFilter">Filter for the update stream</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation</param>
    /// <returns>Update stream object that can be used to receive updates</returns>
    Task<IUpdateStream<RtAssociation>> WatchToRtAssociationsAsync(IOctoSession session,
        RtCkId<CkTypeId> originCkTypeId, RtCkId<CkTypeId> targetCkTypeId,
        UpdateAssociationStreamFilter updateStreamFilter, CancellationToken cancellationToken = default);

    #endregion Subscriptions

    #region Advanced functionality

    Task<IEnumerable<AutoCompleteText>> ExtractAutoCompleteValuesAsync(IOctoSession session, RtCkId<CkTypeId> rtCkTypeId,
        string attributeName,
        string regexFilterValue, int takeCount);

    Task UpdateAutoCompleteTexts(IOctoSession session, CkId<CkTypeId> ckTypeId, string attributeName,
        IEnumerable<object> autoCompleteValues);

    /// <summary>
    ///     The gap report of the number range <paramref name="numberRange" /> (the well-known name of a
    ///     <c>System/AutoIncrement</c>) for <paramref name="fiscalYear" />: the counter values from the range's start
    ///     value to the current value of that fiscal year's period (of the range, for a range without periods) that no
    ///     released document carries, and those more than one document carries. Read-only. The documents of every CK
    ///     type whose attribute names the range are read with the caller's data-permission read filter (the session's
    ///     security context), through an index on the number attribute that the document model declares; a document the
    ///     caller may not read is not counted, so its number shows as missing.
    /// </summary>
    /// <param name="session">Octo session of the caller</param>
    /// <param name="numberRange">Well-known name of the range</param>
    /// <param name="fiscalYear">The fiscal year; required for a range with fiscal-year periods, refused for one without</param>
    /// <param name="cancellationToken">Cancels the read</param>
    /// <returns>The report, or null when there is no such range or the caller may not read it</returns>
    Task<NumberRangeGapReport?> GetNumberRangeGapReportAsync(IOctoSession session, string numberRange,
        int? fiscalYear, CancellationToken cancellationToken = default);

    #endregion Advanced functionality
}
