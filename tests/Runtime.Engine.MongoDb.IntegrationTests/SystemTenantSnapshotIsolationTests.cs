using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The snapshot reset of <see cref="ImportTestCkModelFixture.ClearCollectionAsync" /> leaves nothing of the previous
///     test behind: no document, no collection, no index it added, and no baseline collection, document or index it
///     dropped or changed - compared byte for byte, so a value that only changed its numeric type or its fraction counts
///     too. A change the snapshot cannot undo cheaply (a CK model collection) falls back to the full re-create.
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

        // An index keeps its name and keys but changes an option.
        var (hiddenCollection, hiddenIndex) = baseline.IndexSpecs
            .Where(c => !c.Key.StartsWith("Ck", StringComparison.Ordinal) && c.Key != entityCollection &&
                        c.Key != droppedCollection)
            .SelectMany(c => c.Value.Where(i => i.Key != "_id_").Select(i => (Collection: c.Key, Index: i.Key)))
            .First();
        await database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "collMod", hiddenCollection },
            { "index", new BsonDocument { { "name", hiddenIndex }, { "hidden", true } } }
        }, cancellationToken: Ct);

        var dirty = await ReadStateAsync(database);
        Assert.NotEqual(baseline.IndexSpecs[hiddenCollection][hiddenIndex], dirty.IndexSpecs[hiddenCollection][hiddenIndex]);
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
            Assert.Equal(baseline.IndexSpecs[collection], restored.IndexSpecs[collection]);
            Assert.Equal(baseline.Documents[collection], restored.Documents[collection]);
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

    /// <summary>
    ///     A baseline document whose number changes only its BSON type, or gains a fraction, is seen as changed. The
    ///     bootstrapped system database holds its baseline documents in the CK model collections, so the change falls
    ///     back to the full re-create, which brings the value back with its original type.
    /// </summary>
    [Theory]
    [InlineData("type")]
    [InlineData("fraction")]
    public async Task Reset_AfterANumberChangedOnlyItsTypeOrFraction_SeesTheChange(string change)
    {
        await fixture.ClearCollectionAsync();
        var database = fixture.OpenRawSystemDatabase();
        var baseline = await ReadStateAsync(database);
        var fallbacksBefore = fixture.SnapshotFallbackCount;

        var (collection, id, field, value) = Assert.Single(await FindBaselineNumbersAsync(database, 1));
        BsonValue changed = change == "type" ? OtherNumericType(value) : new BsonDouble(value.ToDouble() + 0.0000001);
        await database.GetCollection<BsonDocument>(collection).UpdateOneAsync(new BsonDocument("_id", id),
            new BsonDocument("$set", new BsonDocument(field, changed)), cancellationToken: Ct);
        Assert.NotEqual(baseline.Documents[collection], (await ReadStateAsync(database)).Documents[collection]);

        await fixture.ClearCollectionAsync();

        Assert.Equal(fallbacksBefore + 1, fixture.SnapshotFallbackCount);
        Assert.Contains(collection, fixture.LastSnapshotFallbackReason);
        // The full re-create imports the CK model again: the value is back with its original BSON type, and every
        // collection holds as many documents as the baseline.
        var document = await database.GetCollection<BsonDocument>(collection)
            .Find(new BsonDocument("_id", id)).SingleAsync(Ct);
        var restoredValue = ValueAt(document, field);
        Assert.Equal(value.BsonType, restoredValue.BsonType);
        Assert.Equal(value, restoredValue);
        Assert.Equal(baseline.Counts, (await ReadStateAsync(database)).Counts);
    }

    private static BsonValue ValueAt(BsonValue value, string path)
    {
        foreach (var part in path.Split('.'))
        {
            value = value is BsonArray array
                ? array[int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)]
                : value.AsBsonDocument[part];
        }

        return value;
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

    /// <summary>
    ///     Per collection (system collections left out): document count, index names, every index spec (without the
    ///     version fields) as canonical JSON and every document, in <c>_id</c> order, as its BSON bytes - so equal values
    ///     of another numeric type do not compare equal.
    /// </summary>
    private static async Task<CollectionStates> ReadStateAsync(IMongoDatabase database)
    {
        var state = new CollectionStates();
        foreach (var name in await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            if (name.StartsWith("system.", StringComparison.Ordinal))
            {
                continue;
            }

            var collection = database.GetCollection<BsonDocument>(name);
            var documents = await collection.Find(FilterDefinition<BsonDocument>.Empty)
                .Sort(new BsonDocument("_id", 1))
                .ToListAsync(Ct);
            state.Counts[name] = documents.Count;
            state.Documents[name] = documents.Select(d => Convert.ToBase64String(d.ToBson())).ToList();
            var specs = await (await collection.Indexes.ListAsync(Ct)).ToListAsync(Ct);
            state.Indexes[name] = specs.Select(s => s["name"].AsString).Order(StringComparer.Ordinal).ToList();
            state.IndexSpecs[name] = specs.ToDictionary(s => s["name"].AsString, s =>
            {
                s.Remove("v");
                s.Remove("ns");
                return s.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.CanonicalExtendedJson });
            }, StringComparer.Ordinal);
        }

        return state;
    }

    /// <summary>
    ///     Whole-number fields (Int32, Int64, Double; at any depth of embedded documents and arrays, not <c>_id</c>) of
    ///     the baseline documents of the CK model collections, as dotted paths: they hold the documents of a freshly
    ///     bootstrapped system database (the runtime collections start empty).
    /// </summary>
    private static async Task<List<(string Collection, BsonValue Id, string Field, BsonValue Value)>> FindBaselineNumbersAsync(
        IMongoDatabase database, int count)
    {
        var result = new List<(string, BsonValue, string, BsonValue)>();
        var names = (await (await database.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
            .Where(n => n.StartsWith("Ck", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        foreach (var name in names)
        {
            foreach (var document in await database.GetCollection<BsonDocument>(name)
                         .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(Ct))
            {
                foreach (var (path, value) in WholeNumbers(document, ""))
                {
                    result.Add((name, document["_id"], path, value));
                    if (result.Count == count)
                    {
                        return result;
                    }
                }
            }
        }

        return result;
    }

    private static IEnumerable<(string Path, BsonValue Value)> WholeNumbers(BsonDocument document, string prefix)
    {
        foreach (var element in document.Elements)
        {
            var path = prefix + element.Name;
            if (path == "_id" || element.Name.Contains('.') || element.Name.StartsWith('$'))
            {
                continue;
            }

            foreach (var found in WholeNumbers(element.Value, path))
            {
                yield return found;
            }
        }
    }

    private static IEnumerable<(string Path, BsonValue Value)> WholeNumbers(BsonValue value, string path)
    {
        switch (value)
        {
            case BsonDocument nested:
                foreach (var inner in WholeNumbers(nested, path + "."))
                {
                    yield return inner;
                }

                break;
            case BsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    foreach (var inner in WholeNumbers(array[i], path + "." + i))
                    {
                        yield return inner;
                    }
                }

                break;
            default:
                if (value.BsonType is BsonType.Int32 or BsonType.Int64 or BsonType.Double &&
                    Math.Abs(value.ToDouble()) < 1e9 && value.ToDouble() == Math.Floor(value.ToDouble()))
                {
                    yield return (path, value);
                }

                break;
        }
    }

    /// <summary>The same whole number in another BSON type.</summary>
    private static BsonValue OtherNumericType(BsonValue value) => value.BsonType switch
    {
        BsonType.Int32 => new BsonInt64(value.AsInt32),
        BsonType.Int64 => new BsonDouble(value.AsInt64),
        _ => new BsonInt64((long)value.AsDouble)
    };

    private sealed class CollectionStates
    {
        public Dictionary<string, long> Counts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Indexes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> IndexSpecs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Documents { get; } = new(StringComparer.Ordinal);
    }
}
