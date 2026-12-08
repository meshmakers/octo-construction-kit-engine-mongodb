using System.Security.Cryptography;

using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     What a freshly bootstrapped system database holds, captured once per fixture, and the cheap way back to it.
/// </summary>
/// <remarks>
///     <para>
///         A test that needs a clean system tenant used to drop the database and bootstrap it again (create, System CK
///         model import, test CK model import): about one second per test, several hundred times per run, all of it in
///         one serial collection. The snapshot holds every collection of the bootstrapped database with its options,
///         its indexes and all of its documents, plus a type-exact checksum per collection (<see cref="ChecksumAsync" />). A
///         restore lists the collections, reads the checksums and the indexes, and touches only what differs: it drops
///         collections a test created, re-creates collections a test dropped, replaces the documents of every
///         collection whose checksum changed, and drops or re-creates indexes that differ. At the end it verifies what
///         it wrote (see <see cref="TryRestoreAsync" />).
///     </para>
///     <para>
///         The restore refuses (and the caller re-creates the system tenant the old way) whenever the cheap path could
///         leave something a fresh bootstrap would not: a change to a CK model collection (<c>Ck*</c>, which the
///         process also holds in its CK cache), a view or time-series collection, collection options (validator,
///         collation, capped size) that differ, or a final hash that does not match. The refusal names its reason.
///     </para>
///     <para>
///         The database user, the tenant registry entry and the repository clients stay as they are: the database is
///         never dropped, so nothing outside it needs to change.
///     </para>
/// </remarks>
internal sealed class SystemTenantSnapshot
{
    private readonly Dictionary<string, CollectionState> _collections;

    private SystemTenantSnapshot(Dictionary<string, CollectionState> collections)
    {
        _collections = collections;
    }

    /// <summary>The names of the captured collections.</summary>
    internal IReadOnlyCollection<string> CollectionNames => _collections.Keys;

    /// <summary>Captures every collection of <paramref name="database" /> with options, indexes and documents.</summary>
    internal static async Task<SystemTenantSnapshot> CaptureAsync(IMongoDatabase database,
        CancellationToken cancellationToken = default)
    {
        await WaitUntilNoLockIsHeldAsync(database, cancellationToken);
        var listed = await ListCollectionsAsync(database, cancellationToken);
        var foreign = listed.Values.FirstOrDefault(c => c.Type != "collection");
        if (foreign is not null)
        {
            throw new InvalidOperationException(
                $"The system database holds '{foreign.Name}' of type '{foreign.Type}'; the snapshot supports collections only.");
        }

        var hash = await ChecksumAsync(database, listed.Keys, cancellationToken);
        var collections = new Dictionary<string, CollectionState>(StringComparer.Ordinal);
        foreach (var (name, listing) in listed)
        {
            var collection = database.GetCollection<BsonDocument>(name);
            var documents = await collection.Find(FilterDefinition<BsonDocument>.Empty)
                .Sort(new BsonDocument("_id", 1))
                .ToListAsync(cancellationToken);
            collections[name] = new CollectionState(listing.Options, await ListIndexesAsync(collection, cancellationToken),
                documents, hash.Collections.GetValueOrDefault(name));
        }

        return new SystemTenantSnapshot(collections);
    }

    /// <summary>
    ///     The collections the last <see cref="TryRestoreAsync" /> call read again after its writes (empty when it wrote
    ///     nothing, or refused before it wrote).
    /// </summary>
    internal IReadOnlyCollection<string> LastVerifiedCollections { get; private set; } = [];

    /// <summary>
    ///     Brings <paramref name="database" /> back to the captured state. Returns null when it did, otherwise the reason
    ///     why the cheap path cannot (the database may then be partly restored; the caller re-creates it).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Which collections are verified after the restore, and why that keeps the isolation.</b> Before it
    ///         writes, the restore reads the type-exact checksum of every collection and the index specs of every
    ///         collection and compares them with the snapshot. A collection whose checksum and index specs equal the
    ///         captured ones is proven unchanged at that moment, and the restore never writes to it, so it is not read
    ///         again. After the writes the restore verifies exactly the collections it touched: the set of collections
    ///         must equal the captured set (so a created collection is gone and a dropped one is back), and every
    ///         collection it re-created, refilled or changed an index of must hash as captured and list the captured
    ///         index specs. A restore that wrote nothing verifies nothing further. Compared with a second checksum of
    ///         the whole database this drops most of the documents read after the writes (a reset touches about one
    ///         collection), and it adds the index check the whole-database checksum did not have.
    ///     </para>
    ///     <para>
    ///         What it does not see, as the whole-database checksum did not either: a write by another client into an
    ///         untouched collection after the pre-restore checksum. The snapshot is restored between two tests of the
    ///         same fixture, when no test of that fixture runs, and the database belongs to that fixture alone.
    ///     </para>
    /// </remarks>
    internal async Task<string?> TryRestoreAsync(IMongoDatabase database, CancellationToken cancellationToken = default)
    {
        var phases = new PhaseClock();
        LastVerifiedCollections = [];
        try
        {
            return await TryRestoreAsync(database, phases, cancellationToken);
        }
        finally
        {
            SystemTenantResetCounters.AddRestorePhases(phases.Result);
        }
    }

    private async Task<string?> TryRestoreAsync(IMongoDatabase database, PhaseClock phases,
        CancellationToken cancellationToken)
    {
        var current = await ListCollectionsAsync(database, cancellationToken);

        // 1. Plan: everything that forces the full re-create is decided before anything is written.
        var foreign = current.Values.FirstOrDefault(c => c.Type != "collection");
        if (foreign is not null)
        {
            return $"'{foreign.Name}' is a {foreign.Type}";
        }

        var created = current.Keys.Where(name => !_collections.ContainsKey(name)).ToList();
        var dropped = _collections.Keys.Where(name => !current.ContainsKey(name)).ToList();
        if (created.Concat(dropped).FirstOrDefault(IsCkCollection) is { } ckCollection)
        {
            return $"CK collection '{ckCollection}' was {(created.Contains(ckCollection) ? "created" : "dropped")}";
        }

        foreach (var (name, listing) in current)
        {
            if (_collections.TryGetValue(name, out var state) && !state.Options.Equals(listing.Options))
            {
                return $"the options of '{name}' changed";
            }
        }

        var hash = await ChecksumAsync(database, current.Keys, cancellationToken);
        phases.PreCheckDone(hash.Documents);
        var dirty = _collections
            .Where(c => current.ContainsKey(c.Key) && hash.Collections.GetValueOrDefault(c.Key) != c.Value.Hash)
            .Select(c => c.Key)
            .ToList();
        if (dirty.FirstOrDefault(IsCkCollection) is { } changedCk)
        {
            return $"the documents of CK collection '{changedCk}' changed";
        }

        var indexChanges = new List<(string Collection, List<string> Drop, List<BsonDocument> Create)>();
        foreach (var (name, state) in _collections)
        {
            if (!current.ContainsKey(name))
            {
                continue;
            }

            var indexes = await ListIndexesAsync(database.GetCollection<BsonDocument>(name), cancellationToken);
            var drop = indexes.Where(i => !state.Indexes.TryGetValue(i.Key, out var spec) || !spec.Equals(i.Value))
                .Select(i => i.Key).ToList();
            var create = state.Indexes.Where(i => !indexes.TryGetValue(i.Key, out var spec) || !spec.Equals(i.Value))
                .Select(i => i.Value).ToList();
            if (drop.Count == 0 && create.Count == 0)
            {
                continue;
            }

            if (IsCkCollection(name) || drop.Contains("_id_"))
            {
                return $"the indexes of '{name}' changed";
            }

            indexChanges.Add((name, drop, create));
        }

        phases.IndexScanDone();

        // 2. Act.
        foreach (var name in created)
        {
            await database.DropCollectionAsync(name, cancellationToken);
        }

        foreach (var name in dropped)
        {
            var state = _collections[name];
            var create = new BsonDocument("create", name);
            create.Merge(state.Options);
            await database.RunCommandAsync<BsonDocument>(create, cancellationToken: cancellationToken);
            await ReplaceDocumentsAsync(database.GetCollection<BsonDocument>(name), state.Documents, cancellationToken);
            await CreateIndexesAsync(database, name,
                state.Indexes.Where(i => i.Key != "_id_").Select(i => i.Value).ToList(), cancellationToken);
        }

        foreach (var name in dirty)
        {
            await ReplaceDocumentsAsync(database.GetCollection<BsonDocument>(name), _collections[name].Documents,
                cancellationToken);
        }

        foreach (var (name, drop, create) in indexChanges)
        {
            var collection = database.GetCollection<BsonDocument>(name);
            foreach (var index in drop)
            {
                await collection.Indexes.DropOneAsync(index, cancellationToken);
            }

            await CreateIndexesAsync(database, name, create, cancellationToken);
        }

        // The process caches the index list of every collection it paged (sort index hints). A full re-create
        // invalidates it as the bootstrap creates its indexes; the restore writes around the repository layer, so it
        // invalidates every collection itself - a stale list would hint an index the restore dropped or changed.
        foreach (var name in current.Keys.Union(_collections.Keys))
        {
            CollectionIndexCache.Invalidate(database.GetCollection<BsonDocument>(name));
        }

        // 3. Verify what the restore wrote (see the remarks): the collection set, and the documents and index specs of
        // every collection it re-created, refilled or changed an index of. The others were proven unchanged above.
        var touched = dropped.Concat(dirty).Concat(indexChanges.Select(c => c.Collection))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        phases.ActDone(created.Count + touched.Count);
        if (created.Count + touched.Count == 0)
        {
            phases.VerifyDone(0, 0);
            return null;
        }

        LastVerifiedCollections = touched;
        var refusal = await VerifyAsync(database, touched, phases, cancellationToken);
        return refusal;
    }

    /// <summary>
    ///     The self-check after a restore: the collection set equals the captured one, and every collection in
    ///     <paramref name="touched" /> hashes as captured and lists exactly the captured index specs.
    /// </summary>
    private async Task<string?> VerifyAsync(IMongoDatabase database, IReadOnlyList<string> touched, PhaseClock phases,
        CancellationToken cancellationToken)
    {
        var names = (await ListCollectionsAsync(database, cancellationToken)).Keys.ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(_collections.Keys))
        {
            phases.VerifyDone(0, 0);
            return "the collections differ after the restore";
        }

        var after = await ChecksumAsync(database, touched, cancellationToken);
        phases.VerifyDone(after.Documents, touched.Count);
        if (touched.FirstOrDefault(name => after.Collections[name] != _collections[name].Hash) is { } changed)
        {
            return $"the documents of '{changed}' differ after the restore";
        }

        foreach (var name in touched)
        {
            var indexes = await ListIndexesAsync(database.GetCollection<BsonDocument>(name), cancellationToken);
            var expected = _collections[name].Indexes;
            if (indexes.Count != expected.Count
                || indexes.Any(i => !expected.TryGetValue(i.Key, out var spec) || !spec.Equals(i.Value)))
            {
                return $"the indexes of '{name}' differ after the restore";
            }
        }

        return null;
    }

    private static bool IsCkCollection(string name) => name.StartsWith("Ck", StringComparison.Ordinal);

    /// <summary>
    ///     Waits until no distributed lock of the engine is held in the database (<c>SysLock</c>, waiter markers aside).
    /// </summary>
    /// <remarks>
    ///     A bootstrap can leave work running in the background that holds a lock for a while (the index update after a
    ///     CK import). A snapshot taken meanwhile would hold that lock document, and every restore would put it back:
    ///     the next writer would wait for the lock until it is stale (60 s). Locks are deleted
    ///     on release, so an empty <c>SysLock</c> means the background work is done. After two minutes the snapshot is
    ///     taken anyway and the lock ids are reported.
    /// </remarks>
    private static async Task WaitUntilNoLockIsHeldAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        var locks = database.GetCollection<BsonDocument>(LockCollection);
        var held = new BsonDocument("_id", new BsonDocument("$not", new BsonRegularExpression("^waiter:")));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var ids = (await locks.Find(held).Project(new BsonDocument("_id", 1)).ToListAsync(cancellationToken))
                .Select(d => d["_id"].ToString())
                .ToList();
            if (ids.Count == 0)
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(1))
                {
                    RunProgress.Report(
                        $"snapshot of '{database.DatabaseNamespace.DatabaseName}' waited {RunProgress.Seconds(watch.Elapsed)}s for its locks to be released");
                }

                return;
            }

            if (watch.Elapsed > LockWaitTimeout)
            {
                RunProgress.Report(
                    $"snapshot of '{database.DatabaseNamespace.DatabaseName}' taken while locks are still held after {RunProgress.Seconds(watch.Elapsed)}s: {string.Join(", ", ids)}");
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    /// <summary>The engine's distributed lock collection.</summary>
    private const string LockCollection = "SysLock";

    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromMinutes(2);

    private static async Task ReplaceDocumentsAsync(IMongoCollection<BsonDocument> collection,
        IReadOnlyList<BsonDocument> documents, CancellationToken cancellationToken)
    {
        await collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken);
        if (documents.Count > 0)
        {
            await collection.InsertManyAsync(documents.Select(d => d.DeepClone().AsBsonDocument),
                cancellationToken: cancellationToken);
        }
    }

    private static async Task CreateIndexesAsync(IMongoDatabase database, string collection,
        IReadOnlyList<BsonDocument> specs, CancellationToken cancellationToken)
    {
        if (specs.Count == 0)
        {
            return;
        }

        var command = new BsonDocument
        {
            { "createIndexes", collection },
            { "indexes", new BsonArray(specs.Select(s => s.DeepClone())) }
        };
        await database.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken);
    }

    private static async Task<Dictionary<string, CollectionListing>> ListCollectionsAsync(IMongoDatabase database,
        CancellationToken cancellationToken)
    {
        using var cursor = await database.ListCollectionsAsync(cancellationToken: cancellationToken);
        var result = new Dictionary<string, CollectionListing>(StringComparer.Ordinal);
        foreach (var document in await cursor.ToListAsync(cancellationToken))
        {
            var name = document["name"].AsString;
            if (name.StartsWith("system.", StringComparison.Ordinal))
            {
                continue;
            }

            var options = document.TryGetValue("options", out var o) ? o.AsBsonDocument : new BsonDocument();
            result[name] = new CollectionListing(name, document.GetValue("type", "collection").AsString, options);
        }

        return result;
    }

    /// <summary>The indexes of a collection by name, without the fields that are not part of the definition.</summary>
    private static async Task<Dictionary<string, BsonDocument>> ListIndexesAsync(IMongoCollection<BsonDocument> collection,
        CancellationToken cancellationToken)
    {
        using var cursor = await collection.Indexes.ListAsync(cancellationToken);
        var result = new Dictionary<string, BsonDocument>(StringComparer.Ordinal);
        foreach (var index in await cursor.ToListAsync(cancellationToken))
        {
            index.Remove("v");
            index.Remove("ns");
            result[index["name"].AsString] = index;
        }

        return result;
    }

    /// <summary>
    ///     A type-exact checksum of the documents of each of <paramref name="collectionNames" />: count and a SHA-256
    ///     over the BSON bytes of every document in <c>_id</c> order, read in one aggregation over those collections
    ///     (<c>$unionWith</c>). A name without a collection hashes as an empty collection.
    /// </summary>
    /// <remarks>
    ///     The bytes carry every value with its BSON type, so a change of the numeric type alone (an Int32 that becomes
    ///     the equal Int64 or Double) or of the fraction of a double changes the checksum. A server-side sum of
    ///     <c>$toHashedIndexKey</c> would not: that hash treats equal numbers of different types as one and cuts doubles
    ///     down to whole numbers. Not <c>dbHash</c> either: it takes a shared lock on the whole database and waits behind
    ///     every open transaction in it - a test that leaves a transaction open (an undisposed session) stalled the next
    ///     reset until mongod aborted the transaction after its lifetime limit (measured: 87 s). An aggregation reads from
    ///     a snapshot and waits for nothing. A document whose fields were only reordered counts as changed and is
    ///     restored, which is safe.
    /// </remarks>
    private static async Task<(Dictionary<string, string> Collections, long Documents)> ChecksumAsync(
        IMongoDatabase database, IEnumerable<string> collectionNames, CancellationToken cancellationToken)
    {
        var names = collectionNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var collections = names.ToDictionary(n => n, _ => "0:", StringComparer.Ordinal);
        Dictionary<string, (long Count, IncrementalHash Hash)>? hashes = null;
        if (names.Count > 0)
        {
            static BsonDocument[] Stages(string name) =>
            [
                new("$sort", new BsonDocument("_id", 1)),
                new("$replaceWith", new BsonDocument { { "c", new BsonDocument("$literal", name) }, { "d", "$$ROOT" } })
            ];

            var pipeline = new List<BsonDocument>(Stages(names[0]));
            pipeline.AddRange(names.Skip(1).Select(name => new BsonDocument("$unionWith", new BsonDocument
            {
                { "coll", name },
                { "pipeline", new BsonArray(Stages(name)) }
            })));

            hashes = new Dictionary<string, (long Count, IncrementalHash Hash)>(StringComparer.Ordinal);
            try
            {
                using var cursor = await database.GetCollection<BsonDocument>(names[0])
                    .AggregateAsync<BsonDocument>(pipeline, cancellationToken: cancellationToken);
                while (await cursor.MoveNextAsync(cancellationToken))
                {
                    foreach (var row in cursor.Current)
                    {
                        var name = row["c"].AsString;
                        if (!hashes.TryGetValue(name, out var entry))
                        {
                            entry = (0, IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
                        }

                        entry.Hash.AppendData(row["d"].AsBsonDocument.ToBson());
                        hashes[name] = (entry.Count + 1, entry.Hash);
                    }
                }

                foreach (var (name, (count, hash)) in hashes)
                {
                    collections[name] = count + ":" + Convert.ToHexString(hash.GetHashAndReset());
                }
            }
            finally
            {
                foreach (var (_, hash) in hashes.Values)
                {
                    hash.Dispose();
                }
            }
        }

        return (collections, hashes?.Values.Sum(h => h.Count) ?? 0);
    }

    /// <summary>Measures the phases of one restore for <see cref="SystemTenantResetCounters" />.</summary>
    private sealed class PhaseClock
    {
        private long _mark = System.Diagnostics.Stopwatch.GetTimestamp();

        internal SystemTenantResetCounters.RestorePhases Result { get; private set; } = new() { Calls = 1 };

        internal void PreCheckDone(long documents) =>
            Result = Result with { PreCheckTicks = Lap(), PreCheckDocuments = documents };

        internal void IndexScanDone() => Result = Result with { IndexScanTicks = Lap() };

        internal void ActDone(int touchedCollections) =>
            Result = Result with { ActTicks = Lap(), TouchedCollections = touchedCollections };

        internal void VerifyDone(long documents, int collections) => Result = Result with
        {
            VerifyTicks = Lap(), VerifyDocuments = documents, VerifiedCollections = collections
        };

        private long Lap()
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var elapsed = now - _mark;
            _mark = now;
            return elapsed;
        }
    }

    private sealed record CollectionListing(string Name, string Type, BsonDocument Options);

    private sealed record CollectionState(
        BsonDocument Options,
        Dictionary<string, BsonDocument> Indexes,
        IReadOnlyList<BsonDocument> Documents,
        string? Hash);
}
