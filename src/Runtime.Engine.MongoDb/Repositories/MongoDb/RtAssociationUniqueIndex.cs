using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     The unique index of the association collection: one active document per (origin, role, target), so an
///     association can no longer be stored twice by any writer (import, concurrent writers, a raw tool) and a revoke
///     never leaves a copy behind. Archived documents (<c>rtState</c> 1) are left out by the partial filter, which is
///     built with the same operator as the CK <c>UniqueNotDeleted</c> index (<c>{rtState: {$in: [null, 0]}}</c>).
///     <para>
///         The full index update of a tenant (<c>UpdateIndexesAsync</c>, like the other association indexes; a CK
///         model import does not build them) builds it only in a tenant without duplicates
///         (<see cref="EnsureAsync" />); a tenant that still holds duplicates keeps working without it and is named in
///         a warning. The duplicates are removed only by the explicit deduplication (<see cref="DeduplicateAsync" />),
///         never by an index update.
///     </para>
/// </summary>
internal static class RtAssociationUniqueIndex
{
    /// <summary>The name of the index; a changed definition gets a new name.</summary>
    internal const string IndexName = "RtAssociation_uniqueActiveEdge_1";

    private const string OriginRtId = "originRtId";
    private const string OriginCkTypeId = "originCkTypeId";
    private const string AssociationRoleId = "associationRoleId";
    private const string TargetRtId = "targetRtId";
    private const string TargetCkTypeId = "targetCkTypeId";
    private const string RtStateField = "rtState";
    private const int DuplicateKeyCode = 11000;

    /// <summary>The documents the index holds: active ones (no state or state 0).</summary>
    internal static FilterDefinition<RtAssociation> ActiveFilter =>
        new BsonDocumentFilterDefinition<RtAssociation>(PartialFilterDocument);

    /// <summary>The keys of the index, in order.</summary>
    internal static BsonDocument KeyDocument => new()
    {
        { OriginRtId, 1 }, { OriginCkTypeId, 1 }, { AssociationRoleId, 1 }, { TargetRtId, 1 }, { TargetCkTypeId, 1 }
    };

    /// <summary>The partial filter of the index as the server stores it.</summary>
    internal static BsonDocument PartialFilterDocument =>
        new(RtStateField, new BsonDocument("$in", new BsonArray { BsonNull.Value, (int)RtState.Active }));

    /// <summary>Whether the association collection has the index, and with this definition.</summary>
    internal static async Task<IndexPresence> FindAsync(IMongoCollection<RtAssociation> collection,
        CancellationToken cancellationToken)
    {
        using var cursor = await collection.Indexes.ListAsync(cancellationToken);
        var indexes = await cursor.ToListAsync(cancellationToken);
        var index = indexes.FirstOrDefault(i =>
            string.Equals(i["name"].AsString, IndexName, StringComparison.OrdinalIgnoreCase));
        if (index == null)
        {
            return IndexPresence.Missing;
        }

        var sameDefinition = index.TryGetValue("unique", out var unique) && unique.ToBoolean() &&
                             index.TryGetValue("key", out var key) && SameKeys(key) &&
                             index.TryGetValue("partialFilterExpression", out var filter) &&
                             filter == PartialFilterDocument;
        return sameDefinition ? IndexPresence.Matching : IndexPresence.OtherDefinition;
    }

    /// <summary>Whether the association collection has the index with this definition.</summary>
    internal static async Task<bool> ExistsAsync(IMongoCollection<RtAssociation> collection,
        CancellationToken cancellationToken) =>
        await FindAsync(collection, cancellationToken) == IndexPresence.Matching;

    private static bool SameKeys(BsonValue key) =>
        key is BsonDocument document && document.Names.SequenceEqual(KeyDocument.Names) &&
        document.Values.All(v => v.IsNumeric && v.ToDouble() == 1);

    /// <summary>
    ///     Builds the index when it is missing and the tenant holds no duplicate active association. With duplicates
    ///     the index is not built and a warning names the tenant and the counts; nothing is deleted.
    /// </summary>
    internal static async Task<RtAssociationUniqueIndexState> EnsureAsync(IMongoCollection<RtAssociation> collection,
        string tenantId, ILogger logger, CancellationToken cancellationToken)
    {
        var presence = await FindAsync(collection, cancellationToken);
        if (presence == IndexPresence.Matching)
        {
            return RtAssociationUniqueIndexState.Present;
        }

        // Count-only scan: it runs under the tenant's index update lock, so it pushes no document ids.
        var (groupCount, surplusCount) = await CountDuplicatesAsync(collection, cancellationToken);
        if (groupCount > 0)
        {
            LogSkipped(logger, tenantId, groupCount, surplusCount);
            return RtAssociationUniqueIndexState.SkippedDuplicates;
        }

        if (presence == IndexPresence.OtherDefinition)
        {
            // Only this code builds an index under this name; another definition is left from an earlier build of it.
            logger.LogWarning(
                "Unique association index '{IndexName}' of tenant '{TenantId}' has another definition; rebuilding it",
                IndexName, tenantId);
            await collection.Indexes.DropOneAsync(IndexName, cancellationToken);
        }

        return await CreateAsync(collection, tenantId, logger, cancellationToken);
    }

    /// <summary>
    ///     Removes the surplus copies of every association stored more than once (keeps the document with the smallest
    ///     <c>_id</c>, the oldest to the second), logs the counts per role, then builds the index. With
    ///     <paramref name="dryRun" /> it only counts. Running it again finds nothing to remove.
    /// </summary>
    internal static async Task<RtAssociationDeduplicationResult> DeduplicateAsync(
        IMongoCollection<RtAssociation> collection, string tenantId, bool dryRun, ILogger logger,
        CancellationToken cancellationToken)
    {
        var groups = await FindDuplicateGroupsAsync(collection, cancellationToken);
        var surplusPerRole = groups
            .GroupBy(g => g.RoleId)
            .ToDictionary(g => g.Key, g => (long)g.Sum(x => x.SurplusIds.Count), StringComparer.Ordinal);
        var surplus = surplusPerRole.Values.Sum();

        foreach (var (roleId, count) in surplusPerRole.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            logger.LogInformation(
                "Association deduplication of tenant '{TenantId}': role '{RoleId}' has {SurplusCount} surplus " +
                "cop(ies){DryRun}", tenantId, roleId, count, dryRun ? " (dry run, nothing removed)" : "");
        }

        if (dryRun)
        {
            logger.LogInformation(
                "Association deduplication of tenant '{TenantId}' (dry run): {GroupCount} association(s) stored more " +
                "than once, {SurplusCount} surplus document(s) would be removed", tenantId, groups.Count, surplus);
            return new RtAssociationDeduplicationResult(tenantId, true, groups.Count, 0, surplusPerRole,
                await ExistsAsync(collection, cancellationToken)
                    ? RtAssociationUniqueIndexState.Present
                    : groups.Count > 0
                        ? RtAssociationUniqueIndexState.SkippedDuplicates
                        : RtAssociationUniqueIndexState.Missing);
        }

        long removed = 0;
        foreach (var chunk in groups.SelectMany(g => g.SurplusIds).Chunk(1000))
        {
            // Only the surplus documents by _id, and only while they are still active copies: a document archived or
            // changed in the meantime is left alone.
            var filter = Builders<RtAssociation>.Filter.And(
                Builders<RtAssociation>.Filter.In("_id", chunk),
                ActiveFilter);
            var result = await collection.DeleteManyAsync(filter, cancellationToken);
            removed += result.DeletedCount;
        }

        logger.LogInformation(
            "Association deduplication of tenant '{TenantId}': {GroupCount} association(s) stored more than once, " +
            "{RemovedCount} surplus document(s) removed", tenantId, groups.Count, removed);

        var state = await EnsureAsync(collection, tenantId, logger, cancellationToken);
        return new RtAssociationDeduplicationResult(tenantId, false, groups.Count, removed, surplusPerRole, state);
    }

    private static async Task<RtAssociationUniqueIndexState> CreateAsync(IMongoCollection<RtAssociation> collection,
        string tenantId, ILogger logger, CancellationToken cancellationToken)
    {
        var keys = new BsonDocumentIndexKeysDefinition<RtAssociation>(KeyDocument);
        var options = new CreateIndexOptions<RtAssociation>
        {
            Name = IndexName,
            Unique = true,
            PartialFilterExpression = new BsonDocumentFilterDefinition<RtAssociation>(PartialFilterDocument)
        };

        try
        {
            await collection.Indexes.CreateOneAsync(new CreateIndexModel<RtAssociation>(keys, options),
                cancellationToken: cancellationToken);
        }
        catch (MongoCommandException e) when (e.Code == DuplicateKeyCode)
        {
            // A writer stored a copy between the check and the build: the index stays missing, the next index update
            // or deduplication tries again.
            logger.LogWarning(
                "Unique association index '{IndexName}' not built in tenant '{TenantId}': an association was stored a " +
                "second time while the index was built; run the association deduplication of the tenant",
                IndexName, tenantId);
            return RtAssociationUniqueIndexState.SkippedDuplicates;
        }

        logger.LogInformation("Unique association index '{IndexName}' built in tenant '{TenantId}'", IndexName,
            tenantId);
        return RtAssociationUniqueIndexState.Created;
    }

    private static void LogSkipped(ILogger logger, string tenantId, long groupCount, long surplusCount)
    {
        logger.LogWarning(
            "Unique association index '{IndexName}' not built in tenant '{TenantId}': {GroupCount} association(s) are " +
            "stored more than once ({SurplusCount} surplus document(s)); a delete removes every copy, run the " +
            "association deduplication of the tenant to build the index",
            IndexName, tenantId, groupCount, surplusCount);
    }

    /// <summary>
    ///     The number of associations stored more than once and of their surplus documents, without loading any
    ///     document id (the index update runs this under its lock; the deduplication loads the ids).
    /// </summary>
    private static async Task<(long GroupCount, long SurplusCount)> CountDuplicatesAsync(
        IMongoCollection<RtAssociation> collection, CancellationToken cancellationToken)
    {
        var pipeline = PipelineDefinition<RtAssociation, BsonDocument>.Create(
            ActiveMatch(), KeyGroup(new BsonDocument()), OnlyDuplicates(),
            new BsonDocument("$group", new BsonDocument
            {
                { "_id", BsonNull.Value },
                { "groups", new BsonDocument("$sum", 1) },
                { "surplus", new BsonDocument("$sum", new BsonDocument("$subtract", new BsonArray { "$count", 1 })) }
            }));
        var cursor = await collection.AggregateAsync(pipeline, new AggregateOptions { AllowDiskUse = true },
            cancellationToken);
        var totals = await cursor.FirstOrDefaultAsync(cancellationToken);
        return totals == null ? (0, 0) : (totals["groups"].ToInt64(), totals["surplus"].ToInt64());
    }

    private static BsonDocument ActiveMatch() => new("$match",
        new BsonDocument(RtStateField, new BsonDocument("$in", new BsonArray { BsonNull.Value, 0 })));

    private static BsonDocument OnlyDuplicates() =>
        new("$match", new BsonDocument("count", new BsonDocument("$gt", 1)));

    /// <summary>A $group by the association key that counts the documents, plus <paramref name="accumulators" />.</summary>
    private static BsonDocument KeyGroup(BsonDocument accumulators)
    {
        var group = new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { OriginRtId, "$" + OriginRtId },
                    { OriginCkTypeId, "$" + OriginCkTypeId },
                    { AssociationRoleId, "$" + AssociationRoleId },
                    { TargetRtId, "$" + TargetRtId },
                    { TargetCkTypeId, "$" + TargetCkTypeId }
                }
            },
            { "count", new BsonDocument("$sum", 1) }
        };
        group.AddRange(accumulators);
        return new BsonDocument("$group", group);
    }

    private static async Task<IReadOnlyList<DuplicateGroup>> FindDuplicateGroupsAsync(
        IMongoCollection<RtAssociation> collection, CancellationToken cancellationToken)
    {
        var pipeline = PipelineDefinition<RtAssociation, BsonDocument>.Create(ActiveMatch(),
            KeyGroup(new BsonDocument
            {
                { "ids", new BsonDocument("$push", "$_id") },
                { "keep", new BsonDocument("$min", "$_id") }
            }),
            OnlyDuplicates());
        var cursor = await collection.AggregateAsync(pipeline, new AggregateOptions { AllowDiskUse = true },
            cancellationToken);
        var result = new List<DuplicateGroup>();
        foreach (var document in await cursor.ToListAsync(cancellationToken))
        {
            // The document with the smallest _id - the oldest, to the second of its ObjectId - is kept; every other
            // copy is surplus.
            var keep = document["keep"];
            var surplus = document["ids"].AsBsonArray.Where(id => id != keep).ToList();
            var roleValue = document["_id"].AsBsonDocument.GetValue(AssociationRoleId, BsonNull.Value);
            result.Add(new DuplicateGroup(roleValue.IsBsonNull ? "(none)" : roleValue.ToString()!, surplus));
        }

        return result;
    }

    private sealed record DuplicateGroup(string RoleId, IReadOnlyList<BsonValue> SurplusIds);

    /// <summary>Whether the index exists, and with this definition.</summary>
    internal enum IndexPresence
    {
        Missing,
        Matching,
        OtherDefinition
    }
}
