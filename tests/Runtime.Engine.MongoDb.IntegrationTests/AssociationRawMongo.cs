using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Raw MongoDB access to the association collection of the system tenant (system database): counts the stored copies of an
///     association and plants copies the repository API cannot write (state before the unique index existed). Kept
///     apart because <c>MongoDB.Driver</c> and the repository contracts share type names.
/// </summary>
internal static class AssociationRawMongo
{
    /// <summary>The number of stored association documents from <paramref name="origin" /> to <paramref name="target" /> in the role.</summary>
    internal static async Task<long> CountAsync(SystemFixture fixture, RtEntityId origin, RtEntityId target,
        RtCkId<CkAssociationRoleId> roleId)
    {
        var collection = await OpenAsync(fixture);
        var documents = await collection.Find(EdgeFilter(origin, target))
            .ToListAsync(TestContext.Current.CancellationToken);
        return documents.Count(d => IsRole(d, roleId));
    }

    /// <summary>All stored association documents of the collection.</summary>
    internal static async Task<long> CountAllAsync(SystemFixture fixture)
    {
        var collection = await OpenAsync(fixture);
        return await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty,
            cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Drops every unique index of the association collection (as before the fix) and inserts
    ///     <paramref name="copies" /> copies of the stored association, each with a new <c>_id</c>.
    /// </summary>
    internal static async Task PlantCopiesAsync(SystemFixture fixture, RtEntityId origin, RtEntityId target,
        RtCkId<CkAssociationRoleId> roleId, int copies)
    {
        var collection = await OpenAsync(fixture);
        await DropUniqueIndexesAsync(collection);

        var source = (await collection.Find(EdgeFilter(origin, target))
                .ToListAsync(TestContext.Current.CancellationToken))
            .First(d => IsRole(d, roleId));
        for (var i = 0; i < copies; i++)
        {
            var copy = source.DeepClone().AsBsonDocument;
            copy["_id"] = ObjectId.GenerateNewId();
            await collection.InsertOneAsync(copy, cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Drops every unique index of the association collection (the state of a tenant before the fix).</summary>
    internal static async Task DropUniqueIndexesAsync(SystemFixture fixture)
    {
        await DropUniqueIndexesAsync(await OpenAsync(fixture));
    }

    /// <summary>The names of the unique indexes of the association collection, without <c>_id_</c>.</summary>
    internal static async Task<IReadOnlyList<BsonDocument>> UniqueIndexesAsync(SystemFixture fixture)
    {
        return await UniqueIndexesAsync(await OpenAsync(fixture));
    }

    /// <summary>The association collection, typed like the repository reads it.</summary>
    internal static async Task<IMongoCollection<RtAssociation>> OpenTypedAsync(SystemFixture fixture)
    {
        var collection = await OpenAsync(fixture);
        return collection.Database.GetCollection<RtAssociation>(collection.CollectionNamespace.CollectionName);
    }

    /// <summary>Inserts a raw copy of the stored association with the given raw <c>rtState</c>.</summary>
    internal static async Task<MongoWriteException?> TryInsertCopyWithStateAsync(SystemFixture fixture,
        RtEntityId origin, RtEntityId target, RtCkId<CkAssociationRoleId> roleId, int rtState)
    {
        var collection = await OpenAsync(fixture);
        var source = (await collection.Find(EdgeFilter(origin, target))
                .ToListAsync(TestContext.Current.CancellationToken))
            .First(d => IsRole(d, roleId));
        var copy = source.DeepClone().AsBsonDocument;
        copy["_id"] = ObjectId.GenerateNewId();
        copy["rtState"] = rtState;
        try
        {
            await collection.InsertOneAsync(copy, cancellationToken: TestContext.Current.CancellationToken);
            return null;
        }
        catch (MongoWriteException e)
        {
            return e;
        }
    }

    private static async Task DropUniqueIndexesAsync(IMongoCollection<BsonDocument> collection)
    {
        foreach (var index in await UniqueIndexesAsync(collection))
        {
            await collection.Indexes.DropOneAsync(index["name"].AsString, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<IReadOnlyList<BsonDocument>> UniqueIndexesAsync(IMongoCollection<BsonDocument> collection)
    {
        using var cursor = await collection.Indexes.ListAsync(TestContext.Current.CancellationToken);
        return (await cursor.ToListAsync(TestContext.Current.CancellationToken))
            .Where(i => i["name"].AsString != "_id_" && i.TryGetValue("unique", out var unique) && unique.ToBoolean())
            .ToList();
    }

    private static bool IsRole(BsonDocument document, RtCkId<CkAssociationRoleId> roleId) =>
        document.TryGetValue("associationRoleId", out var stored) &&
        stored.ToString()!.Contains(roleId.ToString().Split('/').Last(), StringComparison.Ordinal);

    private static FilterDefinition<BsonDocument> EdgeFilter(RtEntityId origin, RtEntityId target) =>
        Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.In("originRtId", IdValues(origin.RtId)),
            Builders<BsonDocument>.Filter.In("targetRtId", IdValues(target.RtId)));

    private static BsonValue[] IdValues(OctoObjectId id) =>
        [new ObjectId(id.ToString()), new BsonString(id.ToString())];

    private static async Task<IMongoCollection<BsonDocument>> OpenAsync(SystemFixture fixture)
    {
        var database = SystemDatabase(fixture);
        var filter = new BsonDocument("name", new BsonDocument("$regex", "^RtAssociation"));
        using var cursor = await database.ListCollectionsAsync(new ListCollectionsOptions { Filter = filter },
            TestContext.Current.CancellationToken);
        var name = (await cursor.ToListAsync(TestContext.Current.CancellationToken)).Single()["name"].AsString;
        return database.GetCollection<BsonDocument>(name);
    }

    private static IMongoDatabase SystemDatabase(SystemFixture fixture)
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

        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(config.SystemDatabaseName);
    }
}
