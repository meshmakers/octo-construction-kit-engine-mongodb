using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>
///     Which bound of an aggregation was exceeded (AB#8917).
/// </summary>
public enum RuntimeAggregationLimitKind
{
    /// <summary>The aggregation matched more entities than <see cref="RuntimeAggregationLimits.MaxEntities" />.</summary>
    Entities,

    /// <summary>The grouping yields more groups than <see cref="RuntimeAggregationLimits.MaxGroups" />.</summary>
    Groups
}

/// <summary>
///     An aggregation above a bound of <see cref="RuntimeAggregationLimits" />, handed to
///     <see cref="RuntimeAggregationLimits.OnExceeded" /> (AB#8917).
/// </summary>
/// <param name="CkTypeId">The CK type the aggregation reads.</param>
/// <param name="Kind">Which bound was exceeded.</param>
/// <param name="Limit">The bound.</param>
/// <param name="Found">
///     How many entities or groups were found. When the aggregation was refused it is a lower bound: the engine stops
///     at <paramref name="Limit" /> + 1.
/// </param>
/// <param name="Refused">True when the aggregation is refused (<see cref="RuntimeAggregationLimits.Enforce" />).</param>
public sealed record RuntimeAggregationLimitExceeded(
    string CkTypeId,
    RuntimeAggregationLimitKind Kind,
    int Limit,
    long Found,
    bool Refused);

/// <summary>
///     The bounds of a runtime-entity aggregation (<c>aggregations</c>/<c>aggregation</c> and the grouping
///     <c>fieldAggregations</c>/<c>groupBy</c>) that the engine computes from the loaded entities (AB#8917). Set by the
///     caller with <see cref="RuntimeAggregationBound.Use" />: the asset repository per GraphQL request from its
///     <c>RuntimeQueryGuard</c> section, a host with <c>AddRuntimeReadGuard</c> (mesh adapter) from its
///     <c>RuntimeReadGuard</c> section. Without bounds (no scope and no read guard) an aggregation is not bounded,
///     as before.
/// </summary>
/// <param name="MaxEntities">
///     The largest number of entities one aggregation may load, or null for no bound. With
///     <paramref name="Enforce" /> the unpaged load of an aggregation (single origin, and per origin of an association
///     navigation) reads at most this value + 1 documents.
/// </param>
/// <param name="MaxGroups">The largest number of groups a grouping aggregation may return, or null for no bound.</param>
/// <param name="Enforce">
///     True: an aggregation above a bound is refused with <see cref="RuntimeAggregationLimitExceededException" /> before
///     its groups or values are computed. False: it runs unchanged and is only reported to
///     <see cref="OnExceeded" />.
/// </param>
public sealed record RuntimeAggregationLimits(int? MaxEntities, int? MaxGroups, bool Enforce)
{
    /// <summary>
    ///     Called once per aggregation above a bound (refused or not), e.g. to log and meter it. Exceptions it throws
    ///     propagate.
    /// </summary>
    public Action<RuntimeAggregationLimitExceeded>? OnExceeded { get; init; }

    /// <summary>The unpaged load limit with <see cref="Enforce" />: <see cref="MaxEntities" /> + 1, else null.</summary>
    internal int? LoadLimit => Enforce && MaxEntities is { } max ? max + 1 : null;
}

/// <summary>
///     Thrown when an aggregation exceeds a bound of <see cref="RuntimeAggregationLimits" /> with
///     <see cref="RuntimeAggregationLimits.Enforce" /> (AB#8917). The asset repository answers it with the GraphQL code
///     <c>ASSET1009</c>.
/// </summary>
public sealed class RuntimeAggregationLimitExceededException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RuntimeAggregationLimitExceededException(string ckTypeId, RuntimeAggregationLimitKind kind, int limit)
        : base(CreateMessage(ckTypeId, kind, limit))
    {
        CkTypeId = ckTypeId;
        Kind = kind;
        Limit = limit;
    }

    /// <summary>The CK type the aggregation reads.</summary>
    public string CkTypeId { get; }

    /// <summary>Which bound was exceeded.</summary>
    public RuntimeAggregationLimitKind Kind { get; }

    /// <summary>The bound.</summary>
    public int Limit { get; }

    private static string CreateMessage(string ckTypeId, RuntimeAggregationLimitKind kind, int limit) => kind switch
    {
        RuntimeAggregationLimitKind.Groups =>
            $"The grouping aggregation on CK type '{ckTypeId}' yields more than {limit} groups and was refused. " +
            "Group by attributes with fewer distinct values or narrow the filter.",
        _ =>
            $"The aggregation on CK type '{ckTypeId}' matches more than {limit} entities and was refused. " +
            $"Narrow the filter so that at most {limit} entities match."
    };
}

/// <summary>
///     The ambient <see cref="RuntimeAggregationLimits" /> of the current asynchronous flow (AB#8917). A query captures
///     the bounds when it is built, so a scope set around a GraphQL request also covers its data loaders and nested
///     connections, and never reaches another request.
/// </summary>
public static class RuntimeAggregationBound
{
    private static readonly AsyncLocal<RuntimeAggregationLimits?> CurrentLimits = new();

    /// <summary>The bounds of the current flow, or null when none are set.</summary>
    public static RuntimeAggregationLimits? Current => CurrentLimits.Value;

    /// <summary>
    ///     Sets <paramref name="limits" /> for the current flow until the returned scope is disposed; the previous value
    ///     is restored then. Null sets no bounds of its own: within the scope the host's read guard applies as the fallback,
    ///     as without a scope (TenantRepository).
    /// </summary>
    public static IDisposable Use(RuntimeAggregationLimits? limits)
    {
        var previous = CurrentLimits.Value;
        CurrentLimits.Value = limits;
        return new Scope(previous);
    }

    /// <summary>
    ///     Checks <paramref name="entities" /> against <paramref name="limits" /> before an aggregation is computed: the
    ///     entity count, and for a grouping the number of distinct group keys (counted with the equality of the
    ///     grouping; with Enforce it stops at the bound + 1, so no more than that many keys are held, in Warn it counts every
    ///     key so that the report names the number found). Reports to
    ///     <see cref="RuntimeAggregationLimits.OnExceeded" />; throws <see cref="RuntimeAggregationLimitExceededException" />
    ///     with <see cref="RuntimeAggregationLimits.Enforce" />.
    /// </summary>
    /// <returns>
    ///     True when an entity bound applies and the aggregation is within all its bounds; false without an entity bound
    ///     and above a bound that is only reported.
    /// </returns>
    internal static bool Check<TEntity>(RuntimeAggregationLimits? limits, string ckTypeId,
        IReadOnlyCollection<TEntity> entities, FieldAggregationInput? fieldAggregation, ICkCacheService ckCacheService,
        string tenantId) where TEntity : RtEntity
    {
        if (limits == null)
        {
            return false;
        }

        if (limits.MaxEntities is { } maxEntities && entities.Count > maxEntities)
        {
            Exceeded(limits, ckTypeId, RuntimeAggregationLimitKind.Entities, maxEntities, entities.Count);
            return false;
        }

        if (fieldAggregation == null || limits.MaxGroups is not { } maxGroups)
        {
            return limits.MaxEntities is not null;
        }

        var groups = CountGroups(entities, fieldAggregation, ckCacheService, tenantId,
            limits.Enforce ? maxGroups + 1 : int.MaxValue);
        if (groups > maxGroups)
        {
            Exceeded(limits, ckTypeId, RuntimeAggregationLimitKind.Groups, maxGroups, groups);
            return false;
        }

        return limits.MaxEntities is not null;
    }

    // The same key and equality as RtStatisticFunctions.CalculateFieldAggregation (group-by values in order,
    // element-wise Equals, enums resolved as configured).
    internal static int CountGroups<TEntity>(IEnumerable<TEntity> entities, FieldAggregationInput fieldAggregation,
        ICkCacheService ckCacheService, string tenantId, int stopAt) where TEntity : RtEntity
    {
        var resolveFlags = fieldAggregation.ResolveEnumValuesToNames
            ? AttributeValueResolveFlags.ResolveEnumsToNames
            : AttributeValueResolveFlags.Default;
        var paths = fieldAggregation.GroupByAttributePathList.ToArray();
        var keys = new HashSet<object?[]>(GroupKeyComparer.Instance);
        foreach (var entity in entities)
        {
            var key = new object?[paths.Length];
            for (var i = 0; i < paths.Length; i++)
            {
                key[i] = entity.GetAttributeValueByAccessPath(ckCacheService, tenantId, paths[i], resolveFlags);
            }

            if (keys.Add(key) && keys.Count >= stopAt)
            {
                break;
            }
        }

        return keys.Count;
    }

    private static void Exceeded(RuntimeAggregationLimits limits, string ckTypeId, RuntimeAggregationLimitKind kind,
        int limit, long found)
    {
        limits.OnExceeded?.Invoke(new RuntimeAggregationLimitExceeded(ckTypeId, kind, limit, found, limits.Enforce));
        if (limits.Enforce)
        {
            throw new RuntimeAggregationLimitExceededException(ckTypeId, kind, limit);
        }
    }

    private sealed class Scope(RuntimeAggregationLimits? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentLimits.Value = previous;
        }
    }

    private sealed class GroupKeyComparer : IEqualityComparer<object?[]>
    {
        public static readonly GroupKeyComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y) =>
            ReferenceEquals(x, y) || (x != null && y != null && x.SequenceEqual(y));

        public int GetHashCode(object?[] obj) => obj.Aggregate(0, (current, key) => current ^ (key?.GetHashCode() ?? 0));
    }
}
