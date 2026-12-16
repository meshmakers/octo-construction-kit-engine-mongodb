using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

using MongoDB.Bson;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

/// <summary>
///     The <c>$project</c> of an attribute selection (AB#8902, <see cref="RtEntityQueryOptions.SelectedAttributes" />).
/// </summary>
/// <remarks>
///     <para>
///         The projection excludes the CK attributes the caller did not select - <c>{ "attributes.big": 0, ... }</c> -
///         instead of including the selected ones. An exclusion cannot lose a top-level field (system fields, the
///         stored display values, top-level data-permission fields, <c>_associations</c>, fields a later engine version
///         adds) or a field of a derived CK class: only the attributes it names are dropped. A CK owner attribute
///         (AB#4978) is a CK attribute and is dropped unless selected; the data-permission <c>$match</c> that compares it
///         always runs before the stage. The attributes it names are those of
///         the CK model of the queried types (the type and its derived types, or an explicit type list), so an attribute
///         stored outside the model is still read - more data, never a missing value.
///     </para>
///     <para>
///         Kept are the selected attributes and every attribute the query itself names: field filters (with their
///         nested filters), the attribute search, sort orders, geospatial filters and the paths of the field and result
///         aggregations, which the engine computes in memory on the returned entities. A path keeps its root attribute
///         as a whole (<c>TimeRange.From</c> keeps <c>TimeRange</c>). A path whose root is not an attribute of the
///         queried types (a navigation path, a system field) keeps nothing and drops nothing.
///     </para>
///     <para>
///         The stage is always appended after every <c>$match</c> (the data-permission filter included), <c>$sort</c>,
///         <c>$skip</c> and <c>$limit</c> of a
///         pipeline, so it changes neither which entities are read nor their order (AC7 of AB#8902). Without a
///         selection there is no stage and every pipeline stays as before.
///     </para>
/// </remarks>
internal static class AttributeProjection
{
    /// <summary>The characters that end the root attribute of a path (record hop, index, navigation).</summary>
    private static readonly char[] PathRootTerminators = ['.', '[', '-', '/', ':'];

    /// <summary>
    ///     The exclusion document of <paramref name="queryOptions" /> for entities of <paramref name="ckTypeGraphs" />,
    ///     or null when the options select nothing (every attribute is read) or every attribute of the types is kept.
    /// </summary>
    internal static BsonDocument? Create(RtEntityQueryOptions queryOptions, IEnumerable<CkTypeGraph> ckTypeGraphs)
    {
        ArgumentNullException.ThrowIfNull(queryOptions);

        if (queryOptions.SelectedAttributes == null)
        {
            return null;
        }

        var keptRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in ReferencedAttributePaths(queryOptions))
        {
            keptRoots.Add(RootOf(path));
        }

        var excluded = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var ckTypeGraph in ckTypeGraphs)
        {
            foreach (var attributeName in ckTypeGraph.AllAttributesByName.Keys)
            {
                if (!keptRoots.Contains(attributeName) && !keptRoots.Contains(attributeName.ToCamelCase()))
                {
                    excluded.Add(attributeName.ToCamelCase());
                }
            }
        }

        if (excluded.Count == 0)
        {
            return null;
        }

        var projection = new BsonDocument();
        foreach (var storedName in excluded)
        {
            projection.Add(Constants.AttributesName + Constants.PathSeparator + storedName, 0);
        }

        return projection;
    }

    /// <summary>
    ///     The exclusion document for entities of <paramref name="ckTypeGraph" /> and its derived types, or of
    ///     <paramref name="ckTypeIdScope" /> when given (the interface query, AB#7019).
    /// </summary>
    internal static BsonDocument? Create(RtEntityQueryOptions queryOptions, ICkCacheService ckCacheService,
        string tenantId, CkTypeGraph ckTypeGraph, IEnumerable<RtCkId<CkTypeId>>? ckTypeIdScope = null)
    {
        if (queryOptions.SelectedAttributes == null)
        {
            return null;
        }

        var ckTypeGraphs = ckTypeIdScope != null
            ? ckTypeIdScope.Select(ckTypeId => ckCacheService.GetRtCkType(tenantId, ckTypeId))
            : ckTypeGraph.GetAllDerivedTypes(true).Select(ckTypeId => ckCacheService.GetCkType(tenantId, ckTypeId));
        return Create(queryOptions, ckTypeGraphs);
    }

    /// <summary>
    ///     The exclusion document for entities of <paramref name="declaredCkTypeGraphs" /> and their derived types -
    ///     the target types of an association navigation.
    /// </summary>
    internal static BsonDocument? Create(RtEntityQueryOptions queryOptions, ICkCacheService ckCacheService,
        string tenantId, IEnumerable<CkTypeGraph> declaredCkTypeGraphs)
    {
        if (queryOptions.SelectedAttributes == null)
        {
            return null;
        }

        var ckTypeGraphs = declaredCkTypeGraphs
            .SelectMany(ckTypeGraph => ckTypeGraph.GetAllDerivedTypes(true))
            .Distinct()
            .Select(ckTypeId => ckCacheService.GetCkType(tenantId, ckTypeId));
        return Create(queryOptions, ckTypeGraphs);
    }

    /// <summary>
    ///     The <c>$project</c> stage of <paramref name="projection" />, or null for none.
    /// </summary>
    internal static BsonDocument? CreateStage(BsonDocument? projection) =>
        projection == null ? null : new BsonDocument("$project", projection.DeepClone());

    /// <summary>
    ///     Marks the entities read with <paramref name="projection" /> as attribute projections
    ///     (<see cref="RtEntity.IsAttributeProjection" />), so that the engine refuses a replace or insert of them
    ///     before anything is written: they hold only part of their attributes. Without a projection nothing is left
    ///     out and nothing is marked.
    /// </summary>
    internal static void MarkProjected<TEntity>(BsonDocument? projection, IEnumerable<TEntity> entities)
        where TEntity : RtEntity
    {
        if (projection == null)
        {
            return;
        }

        foreach (var entity in entities)
        {
            entity.IsAttributeProjection = true;
        }
    }

    /// <summary>
    ///     Every attribute path the options name: the selection and the paths the query needs itself.
    /// </summary>
    internal static IEnumerable<string> ReferencedAttributePaths(RtEntityQueryOptions queryOptions)
    {
        foreach (var path in queryOptions.SelectedAttributes ?? [])
        {
            yield return path;
        }

        foreach (var path in FieldFilterPaths(queryOptions))
        {
            yield return path;
        }

        foreach (var path in queryOptions.AttributeSearchFilter?.AttributePaths ?? [])
        {
            yield return path;
        }

        foreach (var sortOrder in queryOptions.SortOrders ?? [])
        {
            yield return sortOrder.AttributePath;
        }

        foreach (var geospatialFilter in queryOptions.GeospatialFilters ?? [])
        {
            yield return geospatialFilter.AttributeName;
        }

        foreach (var path in AggregationPaths(queryOptions.FieldAggregation))
        {
            yield return path;
        }

        foreach (var path in queryOptions.FieldAggregation?.GroupByAttributePathList ?? [])
        {
            yield return path;
        }

        foreach (var path in AggregationPaths(queryOptions.ResultAggregation))
        {
            yield return path;
        }
    }

    private static IEnumerable<string> FieldFilterPaths(FieldFilterCriteria criteria)
    {
        foreach (var fieldFilter in criteria.FieldFilters ?? [])
        {
            yield return fieldFilter.AttributePath;
        }

        foreach (var nested in criteria.NestedFilters ?? [])
        {
            foreach (var path in FieldFilterPaths(nested))
            {
                yield return path;
            }
        }
    }

    private static IEnumerable<string> AggregationPaths(AggregationInput? aggregationInput) =>
        aggregationInput == null
            ? []
            : aggregationInput.CountAttributePathList
                .Concat(aggregationInput.MinValueAttributePathList)
                .Concat(aggregationInput.MaxValueAttributePathList)
                .Concat(aggregationInput.AvgAttributePathList)
                .Concat(aggregationInput.SumAttributePathList);

    /// <summary>The root attribute of <paramref name="attributePath" /> (<c>TimeRange.From</c> is <c>TimeRange</c>).</summary>
    internal static string RootOf(string attributePath)
    {
        var trimmed = attributePath.Trim();
        var end = trimmed.IndexOfAny(PathRootTerminators);
        return end < 0 ? trimmed : trimmed[..end];
    }
}
