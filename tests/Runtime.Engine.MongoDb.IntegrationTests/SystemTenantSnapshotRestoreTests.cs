using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     <see cref="SystemTenantSnapshot" /> on a scratch database of plain collections (no CK model collection, so the
///     restore never refuses for a CK change): a non-CK document whose number changed only its BSON type, its fraction or
///     its decimal scale comes back byte for byte, changed indexes come back as captured, and after the restore only the
///     collections it touched are read again.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SystemTenantSnapshotRestoreTests(DatabaseFixture fixture)
{
    private const string Changed = "Probe";
    private const string Untouched = "Bystander";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> NumberChanges => ["int64", "double", "fraction", "decimalScale"];

    [Theory]
    [MemberData(nameof(NumberChanges))]
    public async Task Restore_AfterANonCkNumberChangedOnlyItsTypeOrFraction_BringsBackTheOriginalBytes(string change)
    {
        await WithScratchDatabaseAsync(async database =>
        {
            var snapshot = await SystemTenantSnapshot.CaptureAsync(database, Ct);
            var before = await ReadBytesAsync(database);
            BsonValue changed = change switch
            {
                "int64" => new BsonInt64(7),
                "double" => new BsonDouble(7),
                "fraction" => new BsonDouble(2.5000001),
                _ => new BsonDecimal128(Decimal128.Parse("1.50"))
            };
            var field = change is "fraction" ? "ratio" : change is "decimalScale" ? "amount" : "count";
            await database.GetCollection<BsonDocument>(Changed).UpdateOneAsync(new BsonDocument("_id", 1),
                new BsonDocument("$set", new BsonDocument(field, changed)), cancellationToken: Ct);
            Assert.NotEqual(before[Changed], (await ReadBytesAsync(database))[Changed]);

            Assert.Null(await snapshot.TryRestoreAsync(database, Ct));

            Assert.Equal(before, await ReadBytesAsync(database));
            Assert.Equal([Changed], snapshot.LastVerifiedCollections);
        });
    }

    [Fact]
    public async Task Restore_AfterIndexesChanged_BringsBackTheCapturedIndexSpecsAndVerifiesOnlyThatCollection()
    {
        await WithScratchDatabaseAsync(async database =>
        {
            var snapshot = await SystemTenantSnapshot.CaptureAsync(database, Ct);
            var indexesBefore = await ReadIndexSpecsAsync(database);
            var probe = database.GetCollection<BsonDocument>(Changed);
            await probe.Indexes.DropOneAsync("count_1", Ct);
            await probe.Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(new BsonDocument("ratio", 1), new CreateIndexOptions { Name = "ratio_1" }),
                cancellationToken: Ct);
            Assert.NotEqual(indexesBefore, await ReadIndexSpecsAsync(database));

            Assert.Null(await snapshot.TryRestoreAsync(database, Ct));

            Assert.Equal(indexesBefore, await ReadIndexSpecsAsync(database));
            Assert.Equal([Changed], snapshot.LastVerifiedCollections);
        });
    }

    [Fact]
    public async Task Restore_WhenNothingChanged_ReadsNoCollectionAgain()
    {
        await WithScratchDatabaseAsync(async database =>
        {
            var snapshot = await SystemTenantSnapshot.CaptureAsync(database, Ct);
            var before = await ReadBytesAsync(database);

            Assert.Null(await snapshot.TryRestoreAsync(database, Ct));

            Assert.Empty(snapshot.LastVerifiedCollections);
            Assert.Equal(before, await ReadBytesAsync(database));
        });
    }

    [Fact]
    public async Task Restore_AfterACollectionWasCreatedAndAnotherDropped_RestoresTheCollectionSet()
    {
        await WithScratchDatabaseAsync(async database =>
        {
            var snapshot = await SystemTenantSnapshot.CaptureAsync(database, Ct);
            var before = await ReadBytesAsync(database);
            var indexesBefore = await ReadIndexSpecsAsync(database);
            await database.GetCollection<BsonDocument>("Leftover")
                .InsertOneAsync(new BsonDocument("probe", 1), cancellationToken: Ct);
            await database.DropCollectionAsync(Changed, Ct);

            Assert.Null(await snapshot.TryRestoreAsync(database, Ct));

            Assert.Equal(before, await ReadBytesAsync(database));
            Assert.Equal(indexesBefore, await ReadIndexSpecsAsync(database));
            Assert.Equal([Changed], snapshot.LastVerifiedCollections);
        });
    }

    private async Task WithScratchDatabaseAsync(Func<IMongoDatabase, Task> test)
    {
        using var client = SystemFixture.CreateRawClient(fixture.GetService<IOptions<OctoSystemConfiguration>>().Value);
        var name = $"snapshotprobe{Guid.NewGuid():N}";
        var database = client.GetDatabase(name,
            new MongoDatabaseSettings { WriteConcern = WriteConcern.WMajority, ReadConcern = ReadConcern.Majority });
        try
        {
            var probe = database.GetCollection<BsonDocument>(Changed);
            await probe.InsertManyAsync(
            [
                new BsonDocument
                {
                    { "_id", 1 }, { "count", 7 }, { "ratio", 2.5 }, { "amount", new BsonDecimal128(Decimal128.Parse("1.5")) }
                },
                new BsonDocument { { "_id", 2 }, { "count", 8 }, { "ratio", 0.25 } }
            ], cancellationToken: Ct);
            await probe.Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(new BsonDocument("count", 1), new CreateIndexOptions { Name = "count_1" }),
                cancellationToken: Ct);
            await database.GetCollection<BsonDocument>(Untouched)
                .InsertOneAsync(new BsonDocument { { "_id", 1 }, { "name", "bystander" } }, cancellationToken: Ct);

            await test(database);
        }
        finally
        {
            await client.DropDatabaseAsync(name, CancellationToken.None);
        }
    }

    /// <summary>Every document of every collection as base64 of its BSON bytes, in <c>_id</c> order.</summary>
    private static async Task<Dictionary<string, string>> ReadBytesAsync(IMongoDatabase database)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            var documents = await database.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty)
                .Sort(new BsonDocument("_id", 1)).ToListAsync(Ct);
            result[name] = string.Join(",", documents.Select(d => Convert.ToBase64String(d.ToBson())));
        }

        return result;
    }

    /// <summary>Every index spec of every collection (without the version field), by collection and index name.</summary>
    private static async Task<Dictionary<string, string>> ReadIndexSpecsAsync(IMongoDatabase database)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            var indexes = await (await database.GetCollection<BsonDocument>(name).Indexes.ListAsync(Ct)).ToListAsync(Ct);
            foreach (var index in indexes)
            {
                index.Remove("v");
                result[name + "/" + index["name"].AsString] = index.ToJson();
            }
        }

        return result;
    }
}
