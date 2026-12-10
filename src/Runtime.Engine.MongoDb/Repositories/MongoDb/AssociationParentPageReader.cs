using System.Collections.Concurrent;
using System.Linq.Expressions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     Reads the association records of several parents for one CK type and one direction in one aggregate: per parent
///     the total and at most its limit of records. The server holds no more than the limit of records per parent
///     (<c>$firstN</c>, MongoDB 5.2 or later) instead of every matching record.
/// </summary>
/// <remarks>
///     <para>
///         Pipeline: <c>$match</c> (the filter of the call) → <c>$sort</c> by the parent index keys → <c>$group</c> by
///         parent with <c>count: { $sum: 1 }</c> and <c>items: { $firstN }</c> → <c>$unwind</c> of the items. The result
///         has one document per returned record, plus one without a record for a parent whose limit is 0.
///         The server still examines every matching record of the parents (as the count does); only the records it
///         holds and returns are bounded.
///     </para>
///     <para>
///         Order: outside a transaction the aggregate is hinted to the parent index (<c>targetCkTypeId, targetRtId</c>
///         inbound, <c>originCkTypeId, originRtId</c> outbound; created by the full index update of every tenant), so
///         the records of a parent reach <c>$group</c> in the order of that index (the store order of the parent's
///         records) and the <c>$sort</c> needs no blocking sort.
///     </para>
///     <para>
///         Without the hint there is no <c>$sort</c> either, so no blocking sort can run over the records of a large
///         parent: when the server refuses the hint (the index is missing on a tenant whose index update never ran) the
///         aggregate runs once more without hint and sort and logs a warning (once per process for each tenant
///         collection and index, so a busy tenant does not repeat it per request); inside a transaction no hint is
///         given (a refused command would abort the transaction). The records then keep the order the planner reads
///         them in, as a find without sort does. <c>allowDiskUse</c> is set, so a large <c>$group</c> spills instead of failing.
///     </para>
/// </remarks>
internal static class AssociationParentPageReader
{
    internal const string TargetCkTypeIdField = "targetCkTypeId";
    internal const string TargetRtIdField = "targetRtId";
    internal const string OriginCkTypeIdField = "originCkTypeId";
    internal const string OriginRtIdField = "originRtId";

    private const string CountField = "count";

    // The tenant collections and parent indexes whose missing index was already reported by this process.
    private static readonly ConcurrentDictionary<string, byte> ReportedMissingIndexes = new();
    private const string ItemsField = "items";

    /// <summary>Reads the pages; see the class remarks.</summary>
    internal static async Task<IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage>> ReadAsync(
        IMongoCollection<RtAssociation> collection, IOctoSession session, Expression<Func<RtAssociation, bool>> filter,
        RtAssociationParentKey parentKey, IReadOnlyDictionary<OctoObjectId, int> limits, string tenantId,
        ILogger logger)
    {
        if (limits.Count == 0)
        {
            return new Dictionary<OctoObjectId, RtAssociationParentPage>();
        }

        var (ckTypeIdField, rtIdField) = ParentFields(parentKey);
        var internalSession = (IOctoSessionInternal)session;
        var batchSize = (int)Math.Min(int.MaxValue, limits.Values.Sum(limit => (long)Math.Max(1, limit)));

        List<BsonDocument> documents;
        if (internalSession.IsTransactionActive)
        {
            documents = await AggregateAsync(collection, internalSession, filter,
                BuildStages(ckTypeIdField, rtIdField, limits, sortByParent: false), batchSize, null);
        }
        else
        {
            try
            {
                documents = await AggregateAsync(collection, internalSession, filter,
                    BuildStages(ckTypeIdField, rtIdField, limits, sortByParent: true), batchSize,
                    new BsonDocument { { ckTypeIdField, 1 }, { rtIdField, 1 } });
            }
            catch (MongoCommandException exception) when (IsUnusableHint(exception))
            {
                if (ReportedMissingIndexes.TryAdd(
                        $"{collection.CollectionNamespace.FullName}|{ckTypeIdField},{rtIdField}", 0))
                {
                    logger.LogWarning(
                        "Tenant '{TenantId}': the association collection '{Collection}' has no index on " +
                        "({CkTypeIdField}, {RtIdField}); the association records of several origins are read without " +
                        "it, in the order of the planner. Run the index update of the tenant. Logged once per process.",
                        tenantId, collection.CollectionNamespace.FullName, ckTypeIdField, rtIdField);
                }

                documents = await AggregateAsync(collection, internalSession, filter,
                    BuildStages(ckTypeIdField, rtIdField, limits, sortByParent: false), batchSize, null);
            }
        }

        return ToPages(documents, collection.DocumentSerializer);
    }

    /// <summary>Forgets the reported missing indexes (tests).</summary>
    internal static void ForgetReportedMissingIndexes() => ReportedMissingIndexes.Clear();

    /// <summary>
    ///     The stages after the <c>$match</c> of the filter: sort by the parent keys (only together with the hint to their
    ///     index), group by parent with the total and the first records, one document per record.
    /// </summary>
    internal static IReadOnlyList<BsonDocument> BuildStages(string ckTypeIdField, string rtIdField,
        IReadOnlyDictionary<OctoObjectId, int> limits, bool sortByParent)
    {
        var parentField = "$" + rtIdField;
        var byLimit = limits.GroupBy(kvp => Math.Max(0, kvp.Value))
            .OrderBy(g => g.Key)
            .Select(g => (Limit: g.Key, Ids: new BsonArray(g.Select(kvp => kvp.Key.ToObjectId()))))
            .ToList();

        // n of $firstN depends only on the group key (MongoDB requires a constant or an expression of _id) and must be at
        // least 1; a parent with limit 0 gets n = 1 and a null input instead of its record, so none of its records is
        // returned.
        BsonValue n = byLimit.Count == 1
            ? Math.Max(1, byLimit[0].Limit)
            : new BsonDocument("$switch", new BsonDocument
            {
                {
                    "branches", new BsonArray(byLimit.Select(g => new BsonDocument
                    {
                        { "case", new BsonDocument("$in", new BsonArray { "$_id", g.Ids }) },
                        { "then", Math.Max(1, g.Limit) }
                    }))
                },
                { "default", 1 }
            });
        var zeroLimit = byLimit.FirstOrDefault(g => g.Limit == 0);
        BsonValue input = zeroLimit.Ids == null
            ? "$$ROOT"
            : new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$in", new BsonArray { parentField, zeroLimit.Ids }),
                BsonNull.Value,
                "$$ROOT"
            });

        var stages = new List<BsonDocument>();
        if (sortByParent)
        {
            stages.Add(new BsonDocument("$sort", new BsonDocument { { ckTypeIdField, 1 }, { rtIdField, 1 } }));
        }

        stages.Add(new BsonDocument("$group", new BsonDocument
            {
                { "_id", parentField },
                { CountField, new BsonDocument("$sum", 1) },
                { ItemsField, new BsonDocument("$firstN", new BsonDocument { { "input", input }, { "n", n } }) }
            }));
        stages.Add(new BsonDocument("$unwind", "$" + ItemsField));
        return stages;
    }

    private static (string CkTypeIdField, string RtIdField) ParentFields(RtAssociationParentKey parentKey) =>
        parentKey == RtAssociationParentKey.Target
            ? (TargetCkTypeIdField, TargetRtIdField)
            : (OriginCkTypeIdField, OriginRtIdField);

    private static async Task<List<BsonDocument>> AggregateAsync(IMongoCollection<RtAssociation> collection,
        IOctoSessionInternal session, Expression<Func<RtAssociation, bool>> filter, IReadOnlyList<BsonDocument> stages,
        int batchSize, BsonDocument? hint)
    {
        var options = new AggregateOptions { BatchSize = batchSize, Hint = hint, AllowDiskUse = true };
        IAggregateFluent<BsonDocument> aggregate = collection.Aggregate(session.SessionHandle, options)
            .Match(filter)
            .As<BsonDocument>();
        foreach (var stage in stages)
        {
            aggregate = aggregate.AppendStage<BsonDocument>(stage);
        }

        return await aggregate.ToListAsync();
    }

    private static IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> ToPages(List<BsonDocument> documents,
        IBsonSerializer<RtAssociation> serializer)
    {
        var counts = new Dictionary<OctoObjectId, long>();
        var items = new Dictionary<OctoObjectId, List<RtAssociation>>();
        foreach (var document in documents)
        {
            var parent = ToOctoObjectId(document["_id"]);
            counts[parent] = document[CountField].ToInt64();
            if (!items.TryGetValue(parent, out var list))
            {
                list = [];
                items.Add(parent, list);
            }

            if (document.TryGetValue(ItemsField, out var item) && item.IsBsonDocument)
            {
                using var reader = new BsonDocumentReader(item.AsBsonDocument);
                list.Add(serializer.Deserialize(BsonDeserializationContext.CreateRoot(reader)));
            }
        }

        return counts.ToDictionary(kvp => kvp.Key,
            kvp => new RtAssociationParentPage(kvp.Value, items[kvp.Key]));
    }

    private static OctoObjectId ToOctoObjectId(BsonValue value) =>
        value.IsObjectId ? value.AsObjectId.ToOctoObjectId() : OctoObjectId.Parse(value.ToString()!);

    /// <summary>The server refused the hint: no index with its key pattern exists (any more).</summary>
    private static bool IsUnusableHint(MongoCommandException exception) =>
        exception.Code is 2 or 27 &&
        exception.ErrorMessage?.Contains("hint", StringComparison.OrdinalIgnoreCase) == true;
}
