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
        Builders<RtAssociation>.Filter.In(RtStateField, new int?[] { null, (int)RtState.Active });

    /// <summary>Whether the association collection has the index.</summary>
    internal static async Task<bool> ExistsAsync(IMongoCollection<RtAssociation> collection,
        CancellationToken cancellationToken)
    {
        using var cursor = await collection.Indexes.ListAsync(cancellationToken);
        var indexes = await cursor.ToListAsync(cancellationToken);
        return indexes.Any(i => string.Equals(i["name"].AsString, IndexName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Builds the index when it is missing and the tenant holds no duplicate active association. With duplicates
    ///     the index is not built and a warning names the tenant and the counts; nothing is deleted.
    /// </summary>
    internal static async Task<RtAssociationUniqueIndexState> EnsureAsync(IMongoCollection<RtAssociation> collection,
        string tenantId, ILogger logger, CancellationToken cancellationToken)
    {
        if (await ExistsAsync(collection, cancellationToken))
        {
            return RtAssociationUniqueIndexState.Present;
        }

        var groups = await FindDuplicateGroupsAsync(collection, cancellationToken);
        if (groups.Count > 0)
        {
            LogSkipped(logger, tenantId, groups);
            return RtAssociationUniqueIndexState.SkippedDuplicates;
        }

        return await CreateAsync(collection, tenantId, logger, cancellationToken);
    }

    /// <summary>
    ///     Removes the surplus copies of every association stored more than once (keeps the oldest document, the
    ///     smallest <c>_id</c>), logs the counts per role, then builds the index. With <paramref name="dryRun" /> it only
    ///     counts. Running it again finds nothing to remove.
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
        var keys = Builders<RtAssociation>.IndexKeys.Combine(
            Builders<RtAssociation>.IndexKeys.Ascending(OriginRtId),
            Builders<RtAssociation>.IndexKeys.Ascending(OriginCkTypeId),
            Builders<RtAssociation>.IndexKeys.Ascending(AssociationRoleId),
            Builders<RtAssociation>.IndexKeys.Ascending(TargetRtId),
            Builders<RtAssociation>.IndexKeys.Ascending(TargetCkTypeId));
        var options = new CreateIndexOptions<RtAssociation>
        {
            Name = IndexName, Unique = true, PartialFilterExpression = ActiveFilter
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

    private static void LogSkipped(ILogger logger, string tenantId, IReadOnlyList<DuplicateGroup> groups)
    {
        logger.LogWarning(
            "Unique association index '{IndexName}' not built in tenant '{TenantId}': {GroupCount} association(s) are " +
            "stored more than once ({SurplusCount} surplus document(s)); a delete removes every copy, run the " +
            "association deduplication of the tenant to build the index",
            IndexName, tenantId, groups.Count, groups.Sum(g => g.SurplusIds.Count));
    }

    private static async Task<IReadOnlyList<DuplicateGroup>> FindDuplicateGroupsAsync(
        IMongoCollection<RtAssociation> collection, CancellationToken cancellationToken)
    {
        var match = new BsonDocument("$match",
            new BsonDocument(RtStateField, new BsonDocument("$in", new BsonArray { BsonNull.Value, 0 })));
        var sort = new BsonDocument("$sort", new BsonDocument("_id", 1));
        var group = new BsonDocument("$group", new BsonDocument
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
            { "ids", new BsonDocument("$push", "$_id") },
            { "count", new BsonDocument("$sum", 1) }
        });
        var onlyDuplicates = new BsonDocument("$match", new BsonDocument("count", new BsonDocument("$gt", 1)));

        var pipeline = PipelineDefinition<RtAssociation, BsonDocument>.Create(match, sort, group, onlyDuplicates);
        var cursor = await collection.AggregateAsync(pipeline, new AggregateOptions { AllowDiskUse = true },
            cancellationToken);
        var result = new List<DuplicateGroup>();
        foreach (var document in await cursor.ToListAsync(cancellationToken))
        {
            var ids = document["ids"].AsBsonArray;
            var roleValue = document["_id"].AsBsonDocument.GetValue(AssociationRoleId, BsonNull.Value);
            result.Add(new DuplicateGroup(roleValue.IsBsonNull ? "(none)" : roleValue.ToString()!,
                ids.Skip(1).ToList()));
        }

        return result;
    }

    private sealed record DuplicateGroup(string RoleId, IReadOnlyList<BsonValue> SurplusIds);
}
