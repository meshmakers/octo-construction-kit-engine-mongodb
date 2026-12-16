using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic.Builders;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.GeoJsonObjectModel;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

// ReSharper disable once UnusedType.Global
internal class MultipleOriginIndirectAssociationsRtQuery : MultipleOriginIndirectAssociationsRtQuery<RtEntity>
{
    internal MultipleOriginIndirectAssociationsRtQuery(ICkCacheService ckCacheService, string tenantId,
        IMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        string language, bool includeArchivedEntities, IEnumerable<OctoObjectId> rtIds, CkTypeGraph originCkTypeGraph,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, CkTypeGraph targetCkTypeGraph)
        : base(ckCacheService, tenantId, mongoDbRepositoryDataSource, language, includeArchivedEntities, rtIds,
            originCkTypeGraph, roleId,
            graphDirection,
            targetCkTypeGraph)
    {
    }
}

internal class MultipleOriginIndirectAssociationsRtQuery<TTargetEntity> : Query<TTargetEntity>
    where TTargetEntity : RtEntity, new()
{
    private readonly GraphDirections _graphDirection;
    private readonly ICkCacheService _ckCacheService;
    private readonly string _tenantId;
    private readonly IMongoDbRepositoryDataSource _mongoDbRepositoryDataSource;
    private readonly bool _includeArchivedEntities;
    private readonly CkTypeGraph _originCkTypeGraph;
    private readonly RtCkId<CkAssociationRoleId> _roleId;
    private readonly IEnumerable<OctoObjectId> _rtIds;
    private readonly CkTypeGraph _targetCkTypeGraph;
    private readonly List<IPipelineStageDefinition> _geospatialFilters;

    internal MultipleOriginIndirectAssociationsRtQuery(ICkCacheService ckCacheService, string tenantId,
        IMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        string language, bool includeArchivedEntities, IEnumerable<OctoObjectId> rtIds, CkTypeGraph originCkTypeGraph,
        RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection, CkTypeGraph targetCkTypeGraph)
        : base(new RtEntityFieldFilterResolver<TTargetEntity>(ckCacheService, tenantId, targetCkTypeGraph), language)
    {
        _ckCacheService = ckCacheService;
        _tenantId = tenantId;
        _mongoDbRepositoryDataSource = mongoDbRepositoryDataSource;
        _includeArchivedEntities = includeArchivedEntities;
        _rtIds = rtIds;
        _originCkTypeGraph = originCkTypeGraph;
        _roleId = roleId;
        _graphDirection = graphDirection;
        _targetCkTypeGraph = targetCkTypeGraph;
        _geospatialFilters = new List<IPipelineStageDefinition>();
    }

    protected override void AddPreStagesToPipelines(IList<IPipelineStageDefinition> pipelineStageDefinitions)
    {
        _geospatialFilters.ForEach(pipelineStageDefinitions.Add);

        // Ensure that deleted entities are not added to the result if defined.
        if (!_includeArchivedEntities)
        {
            pipelineStageDefinitions.Add(PipelineStageDefinitionBuilder.Match(
                Builders<TTargetEntity>.Filter.Ne(ckType => ckType.RtState, RtState.Archived)
            ));
        }

        base.AddPostStagesToPipeline(pipelineStageDefinitions);
    }

    /// <summary>
    /// Add a geospatial filters to the query
    /// </summary>
    /// <param name="geospatialFilters">Filters to add</param>
    public void AddGeospatialFilters(ICollection<GeospatialFilter>? geospatialFilters)
    {
        if (geospatialFilters == null)
        {
            return;
        }

        foreach (var geospatialFilter in geospatialFilters)
        {
            var resolvedAttributeName = _fieldFilterResolver.ResolveAttributePath(geospatialFilter.AttributeName);
            if (string.IsNullOrWhiteSpace(resolvedAttributeName))
            {
                throw OperationFailedException.AttributePathResolutionFailed(geospatialFilter.AttributeName);
            }

            if (geospatialFilter is NearGeospatialFilter nearGeospatialFilter)
            {
                GeoJsonPoint<GeoJsonCoordinates> point = nearGeospatialFilter.Point.ToGeoJsonPoint();

                _geospatialFilters.Add(OctoPipelineStageBuilder.GeoNear<RtEntity, GeoJsonCoordinates>(
                    resolvedAttributeName, point, nearGeospatialFilter.MinDistance, nearGeospatialFilter.MaxDistance));
            }
        }
    }

    /// <summary>
    ///     The exclusion document of the caller's attribute selection (AB#8902, <see cref="AttributeProjection" />)
    ///     over the target type and its derived types, or null to read every attribute.
    /// </summary>
    internal BsonDocument? AttributeExclusion { get; private set; }

    /// <summary>
    ///     Applies the caller's attribute selection (AB#8902, <see cref="RtEntityQueryOptions.SelectedAttributes" />):
    ///     the lookup sub-pipeline over the target collection ends with its <c>$project</c>, after every
    ///     <c>$geoNear</c>, <c>$match</c> and <c>$sort</c>. The count-only form reduces the targets to their
    ///     <c>_id</c> anyway and stays unchanged. Without a selection nothing changes.
    /// </summary>
    internal void AddAttributeSelection(RtEntityQueryOptions queryOptions)
    {
        AttributeExclusion = AttributeProjection.Create(queryOptions, _ckCacheService, _tenantId,
            [_targetCkTypeGraph]);
    }

    internal async Task<MultipleOriginResultSet<TTargetEntity>> ExecuteQuery(IOctoSession session, int? skip,
        int? take)
    {
        if (skip.HasValue && !take.HasValue)
        {
            throw OperationFailedException.PagingNeeded();
        }

        var connectFromRtIdField = "targetRtId";
        var connectToRtIdField = "originRtId";
        var connectToCkTypeIdField = "targetCkTypeId";
        var @as = "_associations";

        switch (_graphDirection)
        {
            case GraphDirections.Inbound:
                connectFromRtIdField = "originRtId";
                connectToRtIdField = "targetRtId";
                connectToCkTypeIdField = "originCkTypeId";
                break;
            case GraphDirections.Outbound:
                break;
            default:
                throw OperationFailedException.GraphDirectionUnsupported(_graphDirection);
        }


        var pipelineStageDefinitions = new List<IPipelineStageDefinition>();

        var associationFilter = new FilterDefinitionBuilder<RtAssociation>().Eq(x => x.AssociationRoleId, _roleId);

        var startWith =
            (AggregateExpressionDefinition<RtEntity, BsonValue>)"$_id";

        AddPreStagesToPipelines(pipelineStageDefinitions);
        var filterDefinitions = CreateFilterDefinitions();
        if (filterDefinitions != null)
        {
            pipelineStageDefinitions.Add(PipelineStageDefinitionBuilder.Match(filterDefinitions));
        }

        AddPostStagesToPipeline(pipelineStageDefinitions);

        // Take 0 is the count-only form (a selection of totalCount and/or pageInfo alone, first: 0). The
        // targets are still matched in the lookup (security, id, field and geospatial filters decide the total), but
        // each one is reduced to its _id there, so no target document is carried through the group or returned.
        var countOnly = take == 0;
        if (countOnly)
        {
            pipelineStageDefinitions.Add(PipelineStageDefinitionBuilder.Project<TTargetEntity, TTargetEntity>(
                new BsonDocument("_id", 1)));
        }
        else if (AttributeExclusion != null)
        {
            // AB#8902: the attribute selection, after every stage that chooses and orders the targets.
            pipelineStageDefinitions.Add(PipelineStageDefinitionBuilder.Project<TTargetEntity, TTargetEntity>(
                (BsonDocument)AttributeExclusion.DeepClone()));
        }

        LookupPipelineObserver?.Invoke(RenderLookupStages(pipelineStageDefinitions));

        var projectDefinition = (ProjectionDefinition<BsonDocument, BsonDocument>)
            new BsonDocument
            {
                { "ckTypeId", 1 },
                {
                    @as, new BsonDocument("$sortArray",
                        new BsonDocument
                        {
                            {
                                "input", new BsonDocument("$filter",
                                    new BsonDocument
                                    {
                                        { "input", "$" + @as },
                                        {
                                            "cond", new BsonDocument("$eq",
                                                new BsonArray
                                                {
                                                    "$$this." + connectToCkTypeIdField,
                                                    // Associations store the type id without the model
                                                    // version (RtCkId); a CkId above major version 1 carries it.
                                                    _targetCkTypeGraph.CkTypeId.ToRtCkId().SemanticVersionedFullName
                                                })
                                        }
                                    })
                            },
                            { "sortBy", new BsonDocument("depth", 1) }
                        })
                }
            };

        var aggregate = _mongoDbRepositoryDataSource.GetRtDatabaseCollection<RtEntity>(_originCkTypeGraph)
            .Aggregate(session)
            .Match(
                Builders<RtEntity>.Filter.And(Builders<RtEntity>.Filter.In(x => x.RtId, _rtIds)))
            .GraphLookup<RtAssociation, BsonValue, BsonValue, BsonValue, TTargetEntity, TTargetEntity[], BsonDocument>(
                _mongoDbRepositoryDataSource.RtMongoDbDataSourceAssociations.GetMongoCollection(),
                connectFromRtIdField,
                connectToRtIdField,
                startWith,
                depthField: "depth",
                @as: @as,
                options: new AggregateGraphLookupOptions<RtAssociation, TTargetEntity, BsonDocument>
                {
                    RestrictSearchWithMatch = associationFilter
                }
            )
            .Project(projectDefinition)
            .Unwind(@as, new AggregateUnwindOptions<BsonDocument> { PreserveNullAndEmptyArrays = true })
            .Lookup<BsonDocument, TTargetEntity, TTargetEntity, IEnumerable<TTargetEntity>, BsonDocument>(
                _mongoDbRepositoryDataSource.GetRtDatabaseCollection<TTargetEntity>(_targetCkTypeGraph)
                    .GetMongoCollection(),
                @as + "." + connectFromRtIdField,
                "_id",
                pipelineStageDefinitions.Any()
                    ? PipelineDefinition<TTargetEntity, TTargetEntity>.Create(pipelineStageDefinitions)
                    : null,
                @as)
            .Unwind(@as, new AggregateUnwindOptions<BsonDocument> { PreserveNullAndEmptyArrays = true })
            .Group<BsonDocument>(new BsonDocument
            {
                { "_id", new BsonDocument { { "rtId", "$_id" }, { "ckTypeId", "$ckTypeId" } } },
                { @as, new BsonDocument("$addToSet", "$" + @as) }
            });

        // $addToSet keeps no order, and the caller's sort inside the lookup orders one target per association only.
        // So the targets of each origin are sorted here, before $slice cuts the page: by the caller's keys and then by
        // _id, or by _id ascending without a sort. Only a total order gives the same page for the same query and lets
        // the pages together return every target exactly once. The count-only form returns no target and skips it.
        if (!countOnly)
        {
            aggregate = aggregate.AppendStage(
                new BsonDocumentPipelineStageDefinition<BsonDocument, BsonDocument>(new BsonDocument("$set",
                    new BsonDocument(@as, new BsonDocument("$sortArray", new BsonDocument
                    {
                        { "input", "$" + @as },
                        { "sortBy", CreateTargetSortBy() }
                    })))));
        }

        var aggregate2 = aggregate.ReplaceWith(
            (AggregateExpressionDefinition<BsonDocument, QueryMultipleResult<TTargetEntity>>)
            "{ _id: '$_id', totalCount: {$size: '$_associations' }, 'targets': '$_associations'}");

        if (countOnly)
        {
            // Mongo rejects "$slice: [x, skip, 0]"; the count-only form returns the total and no target.
            aggregate2 = aggregate.ReplaceWith(
                (AggregateExpressionDefinition<BsonDocument, QueryMultipleResult<TTargetEntity>>)
                "{ _id: '$_id', totalCount: {$size: '$_associations' }, 'targets': []}");
        }
        else if (skip.HasValue)
        {
            var query =
                "{ _id: '$_id', totalCount: {$size: '$_associations' }, 'targets': {'$slice': ['$_associations', " +
                skip + "," + take + "]}}";
            aggregate2 = aggregate.ReplaceWith(
                (AggregateExpressionDefinition<BsonDocument, QueryMultipleResult<TTargetEntity>>)query);
        }
        else if (take.HasValue)
        {
            var query =
                "{ _id: '$_id', totalCount: {$size: '$_associations' }, 'targets': {'$slice': ['$_associations', 0," +
                take + "]}}";
            aggregate2 = aggregate.ReplaceWith(
                (AggregateExpressionDefinition<BsonDocument, QueryMultipleResult<TTargetEntity>>)query);
        }

        var result = await aggregate2.ToListAsync();

        foreach (var multipleResult in result)
        {
            var aggregations = FinalizeResults(multipleResult.Targets);
            multipleResult.AggregationResult = aggregations.Item1;
            multipleResult.FieldAggregationResults = aggregations.Item2;
        }

        return new MultipleOriginResultSet<TTargetEntity>(result);
    }

    /// <summary>
    ///     The <c>sortBy</c> of the targets of one origin: the page sort keys with the <c>_id</c> tiebreak in the
    ///     direction of the last caller key (<see cref="Query{TEntity}.PageSortKeys" />), or <c>_id</c> ascending
    ///     without a caller sort. A key the caller names twice counts once, at its first position.
    /// </summary>
    internal BsonDocument CreateTargetSortBy()
    {
        var keys = PageSortKeys(idTiebreak: true);
        var sortBy = new BsonDocument();
        foreach (var (path, descending) in keys)
        {
            if (!sortBy.Contains(path))
            {
                sortBy.Add(path, descending ? -1 : 1);
            }
        }

        if (sortBy.ElementCount == 0)
        {
            sortBy.Add(Constants.IdField, 1);
        }

        return sortBy;
    }

    /// <summary>
    ///     Test hook: receives the rendered stages of the lookup sub-pipeline over the target collection, once per
    ///     <see cref="ExecuteQuery" />.
    /// </summary>
    internal Action<IReadOnlyList<BsonDocument>>? LookupPipelineObserver { get; set; }

    private IReadOnlyList<BsonDocument> RenderLookupStages(IList<IPipelineStageDefinition> stages)
    {
        if (LookupPipelineObserver == null || stages.Count == 0)
        {
            return [];
        }

        var renderArgs = new RenderArgs<TTargetEntity>(
            BsonSerializer.SerializerRegistry.GetSerializer<TTargetEntity>(), BsonSerializer.SerializerRegistry);
        return PipelineDefinition<TTargetEntity, TTargetEntity>.Create(stages).Render(renderArgs).Documents.ToList();
    }

    private SecretAttributeReadNormalizer? _secretAttributeReadNormalizer;

    protected override void OnResultsMaterialized(IEnumerable<TTargetEntity> resultList)
    {
        // AB#5533: legacy strings in Secret slots are handed out as RtSecretValue.LegacyPlaintext.
        // One normaliser per query: a multiple-origin result calls this once per origin, and the
        // per-type Secret shape is then computed once instead of once per origin.
        _secretAttributeReadNormalizer ??= new SecretAttributeReadNormalizer(_ckCacheService, _tenantId);
        _secretAttributeReadNormalizer.Normalize(resultList);
        // AB#8902: entities read with an attribute selection refuse a replace or insert.
        AttributeProjection.MarkProjected(AttributeExclusion, resultList);
    }
}
