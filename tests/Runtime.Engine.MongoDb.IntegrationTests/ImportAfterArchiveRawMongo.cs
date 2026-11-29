using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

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

    private static IMongoDatabase TenantDatabase(ImportTestCkModelFixture fixture, string tenantId)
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
