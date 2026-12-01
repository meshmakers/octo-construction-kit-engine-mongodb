using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Raw MongoDB access for <see cref="ImportAfterArchiveTests" />: reads the entity collection of a child tenant the
///     way the duplicate-key diagnosis sees it, and plants documents the repository API cannot write. Kept apart
///     because <c>MongoDB.Driver</c> and the repository contracts share type names (<c>DeleteOptions</c>).
/// </summary>
internal static class ImportAfterArchiveRawMongo
{
    /// <summary>
    ///     The <c>_id</c> of the first document an unsorted find on the business key returns, which is what a lookup
    ///     without a state or index filter meets first.
    /// </summary>
    internal static async Task<OctoObjectId?> FirstUnfilteredOnKeyAsync(ImportTestCkModelFixture fixture,
        string tenantId, OctoObjectId rtIdInCollection, string keyValue)
    {
        var (collection, keyPath) = await OpenKeyedCollectionAsync(fixture, tenantId, rtIdInCollection);
        var first = await collection.Find(new BsonDocument(keyPath, keyValue))
            .FirstOrDefaultAsync(TestContext.Current.CancellationToken);
        return first == null ? null : new OctoObjectId(first["_id"].AsObjectId.ToString());
    }

    /// <summary>
    ///     Inserts an active copy of <paramref name="sourceRtId" /> under another CK type into the same collection: it
    ///     shares the business key value, but the type filter of the CK index leaves it out of the index.
    /// </summary>
    internal static async Task<OctoObjectId> InsertActiveCopyOfOtherTypeAsync(ImportTestCkModelFixture fixture,
        string tenantId, OctoObjectId sourceRtId, string otherCkTypeId)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, sourceRtId);
        var source = await collection.Find(new BsonDocument("_id", new ObjectId(sourceRtId.ToString())))
            .FirstAsync(TestContext.Current.CancellationToken);
        Assert.True(source["ckTypeId"].IsString, "ckTypeId is expected to be stored as a string");

        var copy = source.DeepClone().AsBsonDocument;
        var id = ObjectId.GenerateNewId();
        copy["_id"] = id;
        copy["ckTypeId"] = otherCkTypeId;
        copy["rtState"] = 0;
        await collection.InsertOneAsync(copy, cancellationToken: TestContext.Current.CancellationToken);
        return new OctoObjectId(id.ToString());
    }

    /// <summary>
    ///     Stores <paramref name="rtState" /> as a 64-bit number (<c>NumberLong</c>) in the raw <c>rtState</c> of
    ///     <paramref name="rtId" />, as a restore or an external tool can leave it behind.
    /// </summary>
    internal static async Task SetRawRtStateAsNumberLongAsync(ImportTestCkModelFixture fixture, string tenantId,
        OctoObjectId rtId, long rtState)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, rtId);
        var result = await collection.UpdateOneAsync(new BsonDocument("_id", new ObjectId(rtId.ToString())),
            new BsonDocument("$set", new BsonDocument("rtState", new BsonInt64(rtState))),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.MatchedCount);
    }

    /// <summary>
    ///     Stores <paramref name="rtState" /> as a double in the raw <c>rtState</c> of <paramref name="rtId" />, also a
    ///     value no <c>RtState</c> has (e.g. 1.5).
    /// </summary>
    internal static async Task SetRawRtStateAsDoubleAsync(ImportTestCkModelFixture fixture, string tenantId,
        OctoObjectId rtId, double rtState)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, rtId);
        var result = await collection.UpdateOneAsync(new BsonDocument("_id", new ObjectId(rtId.ToString())),
            new BsonDocument("$set", new BsonDocument("rtState", new BsonDouble(rtState))),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.MatchedCount);
    }

    /// <summary>
    ///     Stores <paramref name="rtState" /> as a Decimal128 in the raw <c>rtState</c> of <paramref name="rtId" />,
    ///     also a value a double cannot hold (e.g. 1.0000000000000001).
    /// </summary>
    internal static async Task SetRawRtStateAsDecimal128Async(ImportTestCkModelFixture fixture, string tenantId,
        OctoObjectId rtId, string rtState)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, rtId);
        var result = await collection.UpdateOneAsync(new BsonDocument("_id", new ObjectId(rtId.ToString())),
            new BsonDocument("$set", new BsonDocument("rtState", new BsonDecimal128(Decimal128.Parse(rtState)))),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.MatchedCount);
    }

    /// <summary>
    ///     Reads the indexes of the keyed collection into the process-wide <see cref="CollectionIndexCache" /> (same
    ///     database and collection name, so the same entry the repository's page hints read), then rebuilds the unique
    ///     CK index under its alternate name (<c>&lt;name&gt;_&lt;hash&gt;</c>) behind the cache's back, as another
    ///     process or replica would. The cached list then lacks the index the next duplicate key names, so only a
    ///     fresh read of the indexes finds it. Returns the new name.
    /// </summary>
    internal static async Task<string> CacheIndexesThenRenameUniqueIndexAsync(ImportTestCkModelFixture fixture,
        string tenantId, OctoObjectId rtIdInCollection)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, rtIdInCollection);
        var cached = await CollectionIndexCache.GetAsync(collection, TestContext.Current.CancellationToken);
        Assert.NotNull(cached);

        using var indexCursor = await collection.Indexes.ListAsync(TestContext.Current.CancellationToken);
        var uniqueIndex = (await indexCursor.ToListAsync(TestContext.Current.CancellationToken))
            .Single(i => i.TryGetValue("unique", out var unique) && unique.ToBoolean() &&
                         i.Contains("partialFilterExpression"));
        var oldName = uniqueIndex["name"].AsString;
        var newName = oldName + "_abc123";

        await collection.Indexes.DropOneAsync(oldName, TestContext.Current.CancellationToken);
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                uniqueIndex["key"].AsBsonDocument,
                new CreateIndexOptions<BsonDocument>
                {
                    Name = newName, Unique = true,
                    PartialFilterExpression = new BsonDocumentFilterDefinition<BsonDocument>(
                        uniqueIndex["partialFilterExpression"].AsBsonDocument)
                }),
            cancellationToken: TestContext.Current.CancellationToken);

        // What the cache hands out after the rename: still the list from before it.
        var stale = await CollectionIndexCache.GetAsync(collection, TestContext.Current.CancellationToken);
        Assert.NotNull(stale);
        Assert.Contains(stale, i => i["name"].AsString == oldName);
        Assert.DoesNotContain(stale, i => i["name"].AsString == newName);
        return newName;
    }

    /// <summary>
    ///     Removes the entry of the keyed collection from the process-wide <see cref="CollectionIndexCache" />, so the
    ///     stale list <see cref="CacheIndexesThenRenameUniqueIndexAsync" /> left there does not outlive the test.
    /// </summary>
    internal static async Task ForgetCachedIndexesAsync(ImportTestCkModelFixture fixture, string tenantId,
        OctoObjectId rtIdInCollection)
    {
        var (collection, _) = await OpenKeyedCollectionAsync(fixture, tenantId, rtIdInCollection);
        CollectionIndexCache.Invalidate(collection);
    }

    private static async Task<(IMongoCollection<BsonDocument> Collection, string KeyPath)> OpenKeyedCollectionAsync(
        ImportTestCkModelFixture fixture, string tenantId, OctoObjectId rtIdInCollection)
    {
        var database = TenantDatabase(fixture, tenantId);
        var id = new ObjectId(rtIdInCollection.ToString());
        var filter = new BsonDocument("name", new BsonDocument("$regex", "^RtEntity_"));
        using var cursor = await database.ListCollectionsAsync(new ListCollectionsOptions { Filter = filter },
            TestContext.Current.CancellationToken);
        foreach (var info in await cursor.ToListAsync(TestContext.Current.CancellationToken))
        {
            var collection = database.GetCollection<BsonDocument>(info["name"].AsString);
            if (await collection.CountDocumentsAsync(new BsonDocument("_id", id),
                    cancellationToken: TestContext.Current.CancellationToken) == 0)
            {
                continue;
            }

            // The key of the CK index: the attribute field of the one unique index with a partial filter.
            using var indexCursor = await collection.Indexes.ListAsync(TestContext.Current.CancellationToken);
            var uniqueIndex = (await indexCursor.ToListAsync(TestContext.Current.CancellationToken))
                .Single(i => i.TryGetValue("unique", out var unique) && unique.ToBoolean() &&
                             i.Contains("partialFilterExpression"));
            var keyPath = uniqueIndex["key"].AsBsonDocument.Names.Single(n => n.StartsWith("attributes."));
            return (collection, keyPath);
        }

        throw new InvalidOperationException($"No entity collection holds '{rtIdInCollection}'.");
    }

    internal static IMongoDatabase TenantDatabase(ImportTestCkModelFixture fixture, string tenantId)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var urlBuilder = new MongoUrlBuilder
        {
            // Parse, not the string ctor: DatabaseHost is "host:port" (same as the other raw-access tests).
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };

        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(tenantId.ToLowerInvariant());
    }
}
