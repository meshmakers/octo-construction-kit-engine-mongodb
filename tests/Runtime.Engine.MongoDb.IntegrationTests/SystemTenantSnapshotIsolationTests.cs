using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The snapshot reset of <see cref="ImportTestCkModelFixture.ClearCollectionAsync" /> leaves nothing of the previous
///     test behind: no document, no collection, no index it added, and no baseline collection or document it dropped or
///     changed. A change the snapshot cannot undo cheaply (a CK model collection) falls back to the full re-create.
///     The class has its own fixture instance, so its counters are its own.
/// </summary>
public class SystemTenantSnapshotIsolationTests(ImportTestCkModelFixture fixture)
    : IClassFixture<ImportTestCkModelFixture>
{
    private const string LeftoverCollection = "LeftoverProbe";
    private const string LeftoverIndex = "leftover_probe_1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reset_LeavesNoDocumentCollectionOrIndexOfThePreviousTest()
    {
        await fixture.ClearCollectionAsync();
        var database = fixture.OpenRawSystemDatabase();
        var baseline = await ReadStateAsync(database);
        var restoresBefore = fixture.SnapshotRestoreCount;
        var fallbacksBefore = fixture.SnapshotFallbackCount;

        // The "previous test": a runtime entity through the repository, a collection of its own, an index on the
        // entity's collection, a changed and a dropped baseline collection.
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var rtId = OctoObjectId.GenerateNewId();
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var entity = await repository.CreateTransientRtEntityAsync<RtSeedGuardEntity>();
            entity.RtId = rtId;
            entity.GuardText = "leftover";
            await repository.InsertOneRtEntityAsync(session, entity);
            await session.CommitTransactionAsync();
        }

        var afterInsert = await ReadStateAsync(database);
        var entityCollection = Assert.Single(afterInsert.Counts, c => c.Value != baseline.Counts.GetValueOrDefault(c.Key)).Key;

        await database.GetCollection<BsonDocument>(LeftoverCollection)
            .InsertOneAsync(new BsonDocument("probe", 1), cancellationToken: Ct);
        await database.GetCollection<BsonDocument>(entityCollection).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("leftover_probe", 1),
                new CreateIndexOptions { Name = LeftoverIndex }), cancellationToken: Ct);
        var droppedCollection = baseline.Indexes
            .Where(c => !c.Key.StartsWith("Ck", StringComparison.Ordinal) && c.Key != entityCollection)
            .OrderByDescending(c => c.Value.Count)
            .First().Key;
        await database.DropCollectionAsync(droppedCollection, Ct);

        var dirty = await ReadStateAsync(database);
        Assert.Contains(LeftoverCollection, dirty.Counts.Keys);
        Assert.Contains(LeftoverIndex, dirty.Indexes[entityCollection]);
        Assert.DoesNotContain(droppedCollection, dirty.Counts.Keys);
        // The process caches index lists for sort hints; the cached list now names the leftover index.
        var entityMongoCollection = database.GetCollection<BsonDocument>(entityCollection);
        Assert.Contains(await CollectionIndexCache.GetAsync(entityMongoCollection, Ct) ?? [],
            i => i["name"].AsString == LeftoverIndex);

        await fixture.ClearCollectionAsync();

        // ... and no longer after the reset: a stale list would hint an index that is gone.
        Assert.DoesNotContain(await CollectionIndexCache.GetAsync(entityMongoCollection, Ct) ?? [],
            i => i["name"].AsString == LeftoverIndex);

        Assert.Equal(restoresBefore + 1, fixture.SnapshotRestoreCount);
        Assert.Equal(fallbacksBefore, fixture.SnapshotFallbackCount);
        var restored = await ReadStateAsync(database);
        Assert.Equal(baseline.Counts, restored.Counts);
        Assert.Equal(baseline.Indexes.Keys.Order(), restored.Indexes.Keys.Order());
        foreach (var (collection, indexes) in baseline.Indexes)
        {
            Assert.Equal(indexes, restored.Indexes[collection]);
        }

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            Assert.Null(await repository.GetRtEntityByRtIdAsync<RtSeedGuardEntity>(session, rtId));
            await session.CommitTransactionAsync();
        }
    }

    [Fact]
    public async Task Reset_AfterACkModelCollectionChanged_FallsBackToTheFullReCreate()
    {
        await fixture.ClearCollectionAsync();
        var database = fixture.OpenRawSystemDatabase();
        var baseline = await ReadStateAsync(database);
        var ckCollection = baseline.Counts.Keys.First(c => c.StartsWith("Ck", StringComparison.Ordinal));
        var fallbacksBefore = fixture.SnapshotFallbackCount;

        await database.GetCollection<BsonDocument>(ckCollection)
            .InsertOneAsync(new BsonDocument("_id", "planted-by-test"), cancellationToken: Ct);
        await fixture.ClearCollectionAsync();

        Assert.Equal(fallbacksBefore + 1, fixture.SnapshotFallbackCount);
        Assert.Contains(ckCollection, fixture.LastSnapshotFallbackReason);
        Assert.Equal(0, await database.GetCollection<BsonDocument>(ckCollection)
            .CountDocumentsAsync(new BsonDocument("_id", "planted-by-test"), cancellationToken: Ct));
        Assert.Equal(baseline.Counts, (await ReadStateAsync(database)).Counts);

        // The snapshot was captured again after the fallback, so the next reset is the cheap one.
        var restoresBefore = fixture.SnapshotRestoreCount;
        await fixture.ClearCollectionAsync();
        Assert.Equal(restoresBefore + 1, fixture.SnapshotRestoreCount);
        Assert.Equal(fallbacksBefore + 1, fixture.SnapshotFallbackCount);
    }

    [Fact]
    public async Task Reset_DoesNotWaitForATransactionAnotherTestLeftOpen()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        // A transaction that has read and is neither committed nor aborted, like the one of an undisposed query
        // session. A database-wide lock (dbHash) would wait until mongod aborts it after its lifetime limit.
        using var openSession = await repository.GetSessionAsync();
        openSession.StartTransaction();
        await repository.GetRtEntitiesByTypeAsync(openSession, new RtCkId<CkTypeId>("Test/Continent"),
            RtEntityQueryOptions.Create());

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var restoresBefore = fixture.SnapshotRestoreCount;
        await fixture.ClearCollectionAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"the reset took {watch.Elapsed}");
        Assert.Equal(restoresBefore + 1, fixture.SnapshotRestoreCount);
    }

    /// <summary>Document count and index names of every collection (system collections left out).</summary>
    private static async Task<(Dictionary<string, long> Counts, Dictionary<string, List<string>> Indexes)>
        ReadStateAsync(IMongoDatabase database)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            if (name.StartsWith("system.", StringComparison.Ordinal))
            {
                continue;
            }

            var collection = database.GetCollection<BsonDocument>(name);
            counts[name] = await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: Ct);
            var specs = await (await collection.Indexes.ListAsync(Ct)).ToListAsync(Ct);
            indexes[name] = specs.Select(s => s["name"].AsString).Order(StringComparer.Ordinal).ToList();
        }

        return (counts, indexes);
    }
}
