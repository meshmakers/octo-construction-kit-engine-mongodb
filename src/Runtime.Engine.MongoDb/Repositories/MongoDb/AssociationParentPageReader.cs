using System.Linq.Expressions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     Reads the association records of several parents for one CK type and one direction in one aggregate: per parent
///     the total and at most its limit of records. The server holds no more than n records per parent, n being the
///     largest limit of the parents (<c>$firstN</c>, MongoDB 5.2 or later), instead of every matching record; each parent
///     is cut to its own limit when the result is read.
/// </summary>
/// <remarks>
///     <para>
///         Pipeline: <c>$match</c> (the filter of the call) → <c>$group</c> by parent with <c>count: { $sum: 1 }</c> and
///         <c>items: { $firstN }</c> → <c>$unwind</c> of the items. The result has one document per returned record (up
///         to the largest limit per parent, each parent cut to its own limit when read; a parent with limit 0 returns
///         documents without a record, which carry its count). The server still examines every matching record of the
///         parents (as the count does); only the records it holds and returns are bounded. <c>allowDiskUse</c> is set, so
///         a large <c>$group</c> spills instead of failing.
///     </para>
///     <para>
///         Order: no hint and no <c>$sort</c>. The <c>$match</c> has the filter of the read of the form without take, so
///         the planner reads the records in the same order as that read, and <c>$firstN</c> keeps the first ones of each
///         parent in that order: the store order the planner gives, as before, not a defined sort. A hint to the parent
///         index would change the order wherever the planner picks another index for the filter (for example the unique
///         index for a filter on the related type or entity). No blocking sort runs over the records of a large parent.
///     </para>
/// </remarks>
internal static class AssociationParentPageReader
{
    internal const string TargetRtIdField = "targetRtId";
    internal const string OriginRtIdField = "originRtId";

    private const string CountField = "count";
    private const string ItemsField = "items";

    /// <summary>Reads the pages; see the class remarks.</summary>
    internal static async Task<IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage>> ReadAsync(
        IMongoCollection<RtAssociation> collection, IOctoSession session, Expression<Func<RtAssociation, bool>> filter,
        RtAssociationParentKey parentKey, IReadOnlyDictionary<OctoObjectId, int> limits)
    {
        if (limits.Count == 0)
        {
            return new Dictionary<OctoObjectId, RtAssociationParentPage>();
        }

        var internalSession = (IOctoSessionInternal)session;
        // The server returns up to n documents per parent (n is the largest limit, see BuildStages; a parent with a
        // smaller limit or limit 0 returns them too and is cut here), so the first batch takes them all and the cursor
        // closes with it: no getMore.
        var batchSize = (int)Math.Min(int.MaxValue, limits.Count * (long)MaxLimit(limits) + 1);
        var options = new AggregateOptions { BatchSize = batchSize, AllowDiskUse = true };
        IAggregateFluent<BsonDocument> aggregate = collection.Aggregate(internalSession.SessionHandle, options)
            .Match(filter)
            .As<BsonDocument>();
        foreach (var stage in BuildStages(ParentRtIdField(parentKey), limits))
        {
            aggregate = aggregate.AppendStage<BsonDocument>(stage);
        }

        return ToPages(await aggregate.ToListAsync(), collection.DocumentSerializer, limits);
    }

    /// <summary>
    ///     The stages after the <c>$match</c> of the filter: group by parent with the total and the first records, one
    ///     document per record.
    /// </summary>
    internal static IReadOnlyList<BsonDocument> BuildStages(string rtIdField, IReadOnlyDictionary<OctoObjectId, int> limits)
    {
        var parentField = "$" + rtIdField;
        // n of $firstN is one constant for the whole aggregate: the largest limit of the parents (at least 1). Inside
        // $group, n may only be a constant or an expression of the group key; a per-parent n (a $switch over the parents,
        // on "$_id" as well as on the parent field) did not take effect per group against MongoDB 8.0 - every parent got
        // the default of the $switch - so the parents with a smaller limit (the outbound records of GraphDirections.Any, where each origin keeps what its
        // inbound records left) are cut to their own limit when the result is read. No parent returns more than the
        // largest limit, which is at most skip + take. A parent with limit 0 gets a null input instead of its records, so
        // it returns up to n documents with its count and without a record.
        var n = MaxLimit(limits);
        var zeroLimitIds = new BsonArray(limits.Where(kvp => kvp.Value <= 0).Select(kvp => kvp.Key.ToObjectId()));
        BsonValue input = zeroLimitIds.Count == 0
            ? "$$ROOT"
            : new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$in", new BsonArray { parentField, zeroLimitIds }),
                BsonNull.Value,
                "$$ROOT"
            });

        return
        [
            new BsonDocument("$group", new BsonDocument
            {
                { "_id", parentField },
                { CountField, new BsonDocument("$sum", 1) },
                { ItemsField, new BsonDocument("$firstN", new BsonDocument { { "input", input }, { "n", n } }) }
            }),
            new BsonDocument("$unwind", "$" + ItemsField)
        ];
    }

    /// <summary>The n of <c>$firstN</c>: the largest limit of the parents, at least 1.</summary>
    private static int MaxLimit(IReadOnlyDictionary<OctoObjectId, int> limits) => Math.Max(1, limits.Values.Max());

    /// <summary>The parent field of the direction: <c>targetRtId</c> inbound, <c>originRtId</c> outbound.</summary>
    internal static string ParentRtIdField(RtAssociationParentKey parentKey) =>
        parentKey == RtAssociationParentKey.Target ? TargetRtIdField : OriginRtIdField;

    private static IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> ToPages(List<BsonDocument> documents,
        IBsonSerializer<RtAssociation> serializer, IReadOnlyDictionary<OctoObjectId, int> limits)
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

            if (document.TryGetValue(ItemsField, out var item) && item.IsBsonDocument &&
                list.Count < limits.GetValueOrDefault(parent))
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
}
