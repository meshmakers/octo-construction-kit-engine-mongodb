using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.Repositories;

using Microsoft.Extensions.Options;

using MongoDB.Bson;

using TestCkModel.Generated.Test.v1;

using Xunit;

using Driver = MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The association records of several origins against MongoDB, read back from the database profiler.
///     <list type="bullet">
///         <item>
///             Count only (take 0): the records are counted on the server - every association read is an aggregate
///             with a <c>$group</c> that counts and collects nothing, and it returns one document per origin with records,
///             not the records; the totals are those of the form without take.
///         </item>
///         <item>
///             A page (take &gt; 0): one aggregate per CK type and direction (as many commands as the form without take
///             runs reads) that returns at most skip + take records per origin, and items, order and totals of the form
///             without take paged in memory - for every direction and every filter (role, related CK type, related
///             entity, archived records).
///         </item>
///     </list>
/// </summary>
[Collection(ImportTestCkModelQueryCollection.Name)]
public class AssociationPagingIntegrationTests(ImportTestCkModelFixture fixture)
{
    // The first country has many states: far more records than any page below asks for.
    private const int ManyStates = 30;

    private static readonly RtCkId<CkAssociationRoleId> UnusedRoleId = new("Test/References");

    private static readonly RtCkId<CkAssociationRoleId> RelatedRoleId = new("System/Related");

    private static readonly GraphDirections[] Directions =
        [GraphDirections.Inbound, GraphDirections.Outbound, GraphDirections.Any];

    private static readonly (int? Skip, int Take)[] Pages = [(null, 1), (0, 3), (2, 3), (28, 5), (0, 40)];

    [Fact]
    public async Task CountOnly_CountsOnTheServer_OneDocumentPerOrigin_AndTheTotalsOfTheItemForm()
    {
        var seed = await SeedAsync();

        foreach (var direction in Directions)
        {
            foreach (var (name, filter) in Filters(seed))
            {
                var all = await GetAsync(seed, direction, filter, null, null);
                var (countOnly, reads) = await ProfileAsync(seed, () => GetAsync(seed, direction, filter, null, 0));

                var context = $"{direction}, {name}";
                Assert.Equal(seed.CkTypeGroups * DirectionCount(direction), reads.Count);
                var originsWithRecords = 0;
                foreach (var singleDirection in SingleDirections(direction))
                {
                    var perDirection = await GetAsync(seed, singleDirection, filter, null, null);
                    originsWithRecords += seed.Origins.Count(o => perDirection[o].TotalCount > 0);
                }

                Assert.Equal(originsWithRecords, reads.Sum(r => r["nreturned"].ToInt32()));
                foreach (var read in reads)
                {
                    Assert.True(read["command"].AsBsonDocument.Contains("aggregate"), $"{context}: {read["command"]}");
                    var group = Stage(read, "$group");
                    Assert.NotNull(group);
                    var accumulators = group.Elements.Where(e => e.Name != "_id").ToList();
                    Assert.Single(accumulators);
                    Assert.Equal(new BsonDocument("$sum", 1), accumulators[0].Value);
                }

                foreach (var origin in seed.Origins)
                {
                    Assert.Equal(all[origin].TotalCount, countOnly[origin].TotalCount);
                    Assert.Empty(countOnly[origin].Items);
                }
            }
        }
    }

    [Fact]
    public async Task APage_LoadsAtMostSkipPlusTakeRecordsPerOrigin_AndKeepsTheResultOfTheUnpagedForm()
    {
        var seed = await SeedAsync();
        var raw = await AssociationRawMongo.OpenRawAsync(fixture);

        foreach (var direction in Directions)
        {
            foreach (var (name, filter) in Filters(seed))
            {
                var all = await GetAsync(seed, direction, filter, null, null);
                foreach (var (skip, take) in Pages)
                {
                    var context = $"{direction}, {name}, skip {skip}, take {take}";
                    var window = (skip ?? 0) + take;
                    var (page, reads) = await ProfileAsync(seed, () => GetAsync(seed, direction, filter, skip, take));

                    AssertSameResult(seed, all, page, skip, take, context);

                    // One aggregate per CK type and direction, each with $firstN of at most skip + take.
                    Assert.Equal(seed.CkTypeGroups * DirectionCount(direction), reads.Count);
                    foreach (var read in reads)
                    {
                        Assert.True(read["command"].AsBsonDocument.Contains("aggregate"), $"{context}: {read["command"]}");
                        // No hint and no $sort: the planner reads the records as for the read of the form without take,
                        // so they keep its order; allowDiskUse lets a large $group spill.
                        Assert.False(read["command"].AsBsonDocument.Contains("hint"), $"{context}: {read["command"]}");
                        Assert.Null(Stage(read, "$sort"));
                        Assert.True(read["command"]["allowDiskUse"].ToBoolean(), $"{context}: {read["command"]}");
                        var firstN = Stage(read, "$group")?["items"]["$firstN"].AsBsonDocument;
                        Assert.NotNull(firstN);
                        Assert.All(Limits(firstN["n"]), n => Assert.InRange(n, 1, window));

                        // The records the aggregate returns per origin, counted by running the recorded pipeline again.
                        var loaded = await LoadedRecordsPerOriginAsync(raw, read);
                        Assert.All(loaded.Values, count => Assert.InRange(count, 0, window));
                    }
                }
            }
        }

        // The country with many records loads exactly one window of them, not all of its records.
        var (_, bigReads) = await ProfileAsync(seed,
            () => GetAsync(seed, GraphDirections.Inbound, NoFilter, 2, 3));
        var loadedBig = await LoadedRecordsPerOriginAsync(raw,
            bigReads.Single(r => Stage(r, "$group")!["_id"] == "$targetRtId" && HasOrigin(r, seed.BigCountry)));
        Assert.Equal(5, loadedBig[seed.BigCountry.RtId.ToString()]);
    }

    /// <summary>
    ///     Parents with different limits in one aggregate (the outbound read of GraphDirections.Any, where each origin
    ///     keeps what its inbound records left): every parent gets exactly its own limit of records, and the server
    ///     returns no parent more than the largest limit; outside and inside a transaction, and with a parent of limit 0
    ///     (count only).
    /// </summary>
    [Fact]
    public async Task DifferentLimitsPerParent_EachParentGetsItsOwnLimit()
    {
        var seed = await SeedAsync();
        var typed = await AssociationRawMongo.OpenTypedAsync(fixture);
        var bigCountry = seed.BigCountry.RtId;
        var smallCountry = seed.Origins[1].RtId;
        var countryCkTypeId = seed.BigCountry.CkTypeId;
        var activeBig = ManyStates - 1;

        foreach (var (limits, expected) in new (Dictionary<OctoObjectId, int> Limits, (int Big, int Small) Expected)[]
                 {
                     (new() { [bigCountry] = 7, [smallCountry] = 1 }, (7, 1)),
                     (new() { [bigCountry] = 4, [smallCountry] = 2 }, (4, 2)),
                     (new() { [bigCountry] = 1, [smallCountry] = 5 }, (1, 3)),
                     (new() { [bigCountry] = 0, [smallCountry] = 4 }, (0, 3)),
                     (new() { [bigCountry] = 40, [smallCountry] = 0 }, (activeBig, 0))
                 })
        {
            var context = string.Join(", ", limits.Select(kvp => $"{kvp.Key}={kvp.Value}"));
            foreach (var inTransaction in new[] { false, true })
            {
                using var session = await seed.Repository.GetSessionAsync();
                if (inTransaction)
                {
                    session.StartTransaction();
                }

                var pages = await AssociationParentPageReader.ReadAsync(typed, session,
                    a => a.RtState != RtState.Archived && a.TargetCkTypeId == countryCkTypeId &&
                         (a.TargetRtId == bigCountry || a.TargetRtId == smallCountry),
                    RtAssociationParentKey.Target, limits);

                var where = $"{context}, transaction {inTransaction}";
                Assert.True(expected.Big == pages[bigCountry].Items.Count,
                    $"{where}: big country returned {pages[bigCountry].Items.Count} records, expected {expected.Big}");
                Assert.True(expected.Small == pages[smallCountry].Items.Count,
                    $"{where}: small country returned {pages[smallCountry].Items.Count} records, expected {expected.Small}");
                Assert.Equal(activeBig, pages[bigCountry].TotalCount);
                // Two states and the Related record of the continent.
                Assert.Equal(3, pages[smallCountry].TotalCount);
                Assert.All(pages[bigCountry].Items, a => Assert.Equal(bigCountry, a.TargetRtId));
                Assert.All(pages[smallCountry].Items, a => Assert.Equal(smallCountry, a.TargetRtId));

                if (inTransaction)
                {
                    await session.AbortTransactionAsync();
                }
            }
        }

        // n is one constant, the largest limit; the smaller limits are cut when the result is read.
        var stages = AssociationParentPageReader.BuildStages(AssociationParentPageReader.TargetRtIdField,
            new Dictionary<OctoObjectId, int> { [bigCountry] = 7, [smallCountry] = 1 });
        Assert.Equal(7, stages.Single(s => s.Contains("$group"))["$group"]["items"]["$firstN"]["n"].ToInt32());

        // An origin with limit 0 gets a null input: the server returns its count and no record, also when the other
        // origins of the aggregate have records left. Any, skip 0, take 7: the big country's 29 inbound records fill the
        // window (outbound limit 0), the others keep 4, 6 and 4 for the outbound read (n = 6). Counted by running the
        // recorded pipeline again, before the reader's cut.
        var raw = await AssociationRawMongo.OpenRawAsync(fixture);
        var (anyPage, anyReads) = await ProfileAsync(seed, () => GetAsync(seed, GraphDirections.Any, NoFilter, 0, 7));
        var outbound = anyReads.Single(r => Stage(r, "$group")?["_id"] == "$originRtId" &&
                                            HasOrigin(r, seed.BigCountry));
        Assert.Equal(6, Stage(outbound, "$group")!["items"]["$firstN"]["n"].ToInt32());
        var loaded = await LoadedRecordsPerOriginAsync(raw, outbound);
        Assert.True(loaded.ContainsKey(bigCountry.ToString()), "the limit-0 origin keeps its count document");
        Assert.Equal(0, loaded[bigCountry.ToString()]);
        Assert.Contains(loaded, kvp => kvp.Key != bigCountry.ToString() && kvp.Value > 0);
        AssertSameResult(seed, await GetAsync(seed, GraphDirections.Any, NoFilter, null, null), anyPage, 0, 7,
            "Any, skip 0, take 7, limit-0 origin");
    }

    /// <summary>
    ///     A page whose aggregate returns more documents than the default first batch of a cursor (101): the outbound read
    ///     of GraphDirections.Any for origins with different limits returns up to the largest limit per origin, and the
    ///     first batch takes them all - no getMore - while the read of the unpaged form (as on main) needs at least as
    ///     many commands for the same request.
    /// </summary>
    [Fact]
    public async Task APageAboveTheDefaultFirstBatch_NeedsNoGetMore_AndNoMoreCommandsThanTheUnpagedForm()
    {
        var seed = await SeedAsync();
        // 40 more Related states for every country: each country has more outbound records than any limit below. The
        // states belong to a holder country outside the origins (a state needs its ParentChild parent); the holder adds
        // one inbound record to the continent.
        var continent = seed.Origins[^1];
        var holder = await InsertAsync(seed.Repository, TestCkIds.RtCkCountryTypeId, async () =>
        {
            var entity = await seed.Repository.CreateTransientRtEntityAsync<RtCountry>();
            entity.Name = "Paging holder country";
            entity.ISOCode = "PH";
            return entity;
        }, continent);
        await InsertRelatedStatesAsync(seed.Repository, seed.Origins.Take(3).ToList(), holder, 40);
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;

        // The unpaged form (unchanged from main), with every operation on the association collection.
        var unpagedOperations = (await MongoProfiler.ProfileAllAsync(config, seed.DatabaseName,
                () => GetAsync(seed, GraphDirections.Any, NoFilter, null, null)))
            .Where(r => r.GetValue("ns", BsonNull.Value) == seed.AssociationNamespace)
            .ToList();
        var all = await GetAsync(seed, GraphDirections.Any, NoFilter, null, null);

        // Skip 0, take 40: the countries keep 40 minus their inbound records (11, 37 and 39) for the outbound read.
        var (page, reads) = await ProfileAsync(seed, () => GetAsync(seed, GraphDirections.Any, NoFilter, 0, 40));

        AssertSameResult(seed, all, page, 0, 40, "Any, skip 0, take 40, above the default first batch");
        Assert.Equal(seed.CkTypeGroups * 2, reads.Count);
        // The outbound read of the countries returns more than 101 documents in its first batch.
        var countryOutbound = reads.Single(r => Stage(r, "$group")?["_id"] == "$originRtId" &&
                                                HasOrigin(r, seed.BigCountry));
        Assert.True(countryOutbound["nreturned"].ToInt32() > 101, countryOutbound.ToJson());
        // Both sides counted the same way: every query, command and getMore on the association collection.
        var pageOperations = (await MongoProfiler.ProfileAllAsync(config, seed.DatabaseName,
                () => GetAsync(seed, GraphDirections.Any, NoFilter, 0, 40)))
            .Where(r => r.GetValue("ns", BsonNull.Value) == seed.AssociationNamespace)
            .ToList();
        Assert.Equal(seed.CkTypeGroups * 2, Commands(pageOperations));
        Assert.Contains(unpagedOperations, r => r.GetValue("op", BsonNull.Value) == "getmore");
        Assert.True(Commands(pageOperations) < Commands(unpagedOperations),
            $"page {Commands(pageOperations)} commands, unpaged form {Commands(unpagedOperations)}");
    }

    /// <summary>
    ///     Inside a transaction a page has the result of the unpaged form too, for every direction, filter and page; the
    ///     commands are the same aggregates (no hint, no <c>$sort</c>), one per CK type and direction.
    /// </summary>
    [Fact]
    public async Task APage_InsideATransaction_HasTheSameResult()
    {
        var seed = await SeedAsync();
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var pageCalls = 0;
        var reads = await MongoProfiler.ProfileReadsAsync(config, seed.DatabaseName, async () =>
        {
            using var session = await seed.Repository.GetSessionAsync();
            session.StartTransaction();
            foreach (var direction in Directions)
            {
                foreach (var (name, filter) in Filters(seed))
                {
                    var all = await seed.Repository.GetRtAssociationsAsync(session, seed.Origins,
                        filter(direction, null, null));
                    foreach (var (skip, take) in Pages)
                    {
                        var page = await seed.Repository.GetRtAssociationsAsync(session, seed.Origins,
                            filter(direction, skip, take));
                        pageCalls += DirectionCount(direction);
                        AssertSameResult(seed, all, page, skip, take,
                            $"{direction}, {name}, skip {skip}, take {take} in a transaction");
                    }
                }
            }

            await session.CommitTransactionAsync();
        });

        var pages = reads.Where(r => r["ns"].AsString == seed.AssociationNamespace &&
                                     Stage(r, "$group")?.Contains("items") == true).ToList();
        Assert.Equal(seed.CkTypeGroups * pageCalls, pages.Count);
        Assert.All(pages, r => Assert.False(r["command"].AsBsonDocument.Contains("hint"), r["command"].ToJson()));
        Assert.All(pages, r => Assert.Null(Stage(r, "$sort")));
    }

    /// <summary>
    ///     A tenant without the parent index (its index update never ran): the page needs no particular index - it is the
    ///     same aggregate, read in the planner's order like the read of the form without take - and keeps the result of the unpaged form
    ///     with at most skip + take records per origin.
    /// </summary>
    [Fact]
    public async Task APage_WithoutTheParentIndex_KeepsTheResult()
    {
        var seed = await SeedAsync();
        var raw = await AssociationRawMongo.OpenRawAsync(fixture);
        var parentIndexKey = new BsonDocument { { "targetCkTypeId", 1 }, { "targetRtId", 1 } };
        using var indexCursor = await raw.Indexes.ListAsync(TestContext.Current.CancellationToken);
        var parentIndex = (await Driver.IAsyncCursorExtensions.ToListAsync(indexCursor,
                TestContext.Current.CancellationToken))
            .Single(i => i["key"].AsBsonDocument == parentIndexKey);
        await raw.Indexes.DropOneAsync(parentIndex["name"].AsString, TestContext.Current.CancellationToken);
        try
        {
            foreach (var direction in Directions)
            {
                var all = await GetAsync(seed, direction, NoFilter, null, null);
                var (page, reads) = await ProfileAsync(seed, () => GetAsync(seed, direction, NoFilter, 2, 3));

                AssertSameResult(seed, all, page, 2, 3, $"{direction} without the parent index");
                Assert.Equal(seed.CkTypeGroups * DirectionCount(direction), reads.Count);
                foreach (var read in reads)
                {
                    Assert.All((await LoadedRecordsPerOriginAsync(raw, read)).Values,
                        count => Assert.InRange(count, 0, 5));
                }
            }
        }
        finally
        {
            await raw.Indexes.CreateOneAsync(new Driver.CreateIndexModel<BsonDocument>(parentIndexKey,
                    new Driver.CreateIndexOptions { Name = parentIndex["name"].AsString }),
                cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static void AssertSameResult(Seed seed, IMultipleOriginResultSet<RtAssociation> all,
        IMultipleOriginResultSet<RtAssociation> page, int? skip, int take, string context)
    {
        foreach (var origin in seed.Origins)
        {
            var expected = all[origin].Items.Skip(skip ?? 0).Take(take).Select(a => a.AssociationId).ToList();
            var actual = page[origin].Items.Select(a => a.AssociationId).ToList();
            Assert.True(expected.SequenceEqual(actual),
                $"{context}, {origin}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
            // The repository returns no pageInfo of its own: the connection derives hasNextPage from this total
            // (skip + take below it), so equal totals are equal pageInfo.
            Assert.Equal(all[origin].TotalCount, page[origin].TotalCount);
        }

        // The store order: the records of the many-states country in the order they were written.
        var bigInbound = all[seed.BigCountry].Items.Where(a => a.TargetRtId == seed.BigCountry.RtId)
            .Select(a => a.AssociationId).ToList();
        Assert.Equal(bigInbound.OrderBy(id => id.ToString(), StringComparer.Ordinal), bigInbound);
    }

    private static RtAssociationExtendedQueryOptions Options(GraphDirections direction,
        RtCkId<CkAssociationRoleId>? roleId = null, RtCkId<CkTypeId>? relatedCkTypeId = null,
        OctoObjectId? relatedRtId = null, int? skip = null, int? take = null) =>
        RtAssociationExtendedQueryOptions.Create(direction, roleId, relatedRtCkTypeId: relatedCkTypeId,
            relatedRtId: relatedRtId, skip: skip, take: take);

    private static int DirectionCount(GraphDirections direction) => direction == GraphDirections.Any ? 2 : 1;

    private static GraphDirections[] SingleDirections(GraphDirections direction) =>
        direction == GraphDirections.Any ? [GraphDirections.Inbound, GraphDirections.Outbound] : [direction];

    private static readonly Func<GraphDirections, int?, int?, RtAssociationExtendedQueryOptions> NoFilter =
        (direction, skip, take) => Options(direction, skip: skip, take: take);

    private static IEnumerable<(string Name, Func<GraphDirections, int?, int?, RtAssociationExtendedQueryOptions> Filter)>
        Filters(Seed seed) =>
    [
        ("no filter", NoFilter),
        ("role", (d, s, t) => Options(d, SystemCkIds.RtCkParentChildRoleId, skip: s, take: t)),
        ("role related", (d, s, t) => Options(d, RelatedRoleId, skip: s, take: t)),
        ("unused role", (d, s, t) => Options(d, UnusedRoleId, skip: s, take: t)),
        ("related CK type", (d, s, t) => Options(d, relatedCkTypeId: TestCkIds.RtCkStateOrProvinceTypeId, skip: s,
            take: t)),
        ("related entity", (d, s, t) => Options(d, relatedRtId: seed.SomeState.RtId, skip: s, take: t)),
        ("archived included", (d, s, t) => (RtAssociationExtendedQueryOptions)Options(d, skip: s, take: t)
            .Global(true))
    ];

    private static async Task<IMultipleOriginResultSet<RtAssociation>> GetAsync(Seed seed, GraphDirections direction,
        Func<GraphDirections, int?, int?, RtAssociationExtendedQueryOptions> filter, int? skip, int? take)
    {
        using var session = await seed.Repository.GetSessionAsync();
        return await seed.Repository.GetRtAssociationsAsync(session, seed.Origins, filter(direction, skip, take));
    }

    // Runs the call with the profiler on and returns its reads of the association collection.
    private async Task<(IMultipleOriginResultSet<RtAssociation> Result, List<BsonDocument> Reads)> ProfileAsync(
        Seed seed, Func<Task<IMultipleOriginResultSet<RtAssociation>>> call)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        IMultipleOriginResultSet<RtAssociation>? result = null;
        var operations = (await MongoProfiler.ProfileAllAsync(config, seed.DatabaseName,
                async () => result = await call()))
            .Where(r => r.GetValue("ns", BsonNull.Value) == seed.AssociationNamespace)
            .ToList();
        Assert.NotNull(result);
        // Every document of a read comes in its first batch: no getMore, no extra command.
        Assert.DoesNotContain(operations, r => r.GetValue("op", BsonNull.Value) == "getmore");
        var reads = operations.Where(r => r.GetValue("command", BsonNull.Value) is BsonDocument command &&
                                          (command.Contains("find") || command.Contains("aggregate"))).ToList();
        return (result, reads);
    }

    // The commands of profiled operations: queries, commands (aggregates) and getMores.
    private static int Commands(IEnumerable<BsonDocument> operations) =>
        operations.Count(r => r.GetValue("op", BsonNull.Value) is { } op &&
                              (op == "query" || op == "command" || op == "getmore"));

    private static BsonDocument? Stage(BsonDocument read, string stageName) =>
        read["command"].AsBsonDocument.TryGetValue("pipeline", out var pipeline)
            ? pipeline.AsBsonArray.Select(s => s.AsBsonDocument)
                .Where(s => s.ElementCount == 1 && s.GetElement(0).Name == stageName)
                .Select(s => s[0].AsBsonDocument)
                .FirstOrDefault()
            : null;

    private static bool HasOrigin(BsonDocument read, RtEntityId origin) =>
        read["command"]["pipeline"].ToJson().Contains(origin.RtId.ToString(), StringComparison.Ordinal);

    // The n of $firstN: one numeric constant.
    private static IEnumerable<int> Limits(BsonValue n)
    {
        // n is one constant for the whole aggregate (a per-origin expression takes no effect per group).
        Assert.True(n.IsNumeric, n.ToJson());
        return [n.ToInt32()];
    }

    // Runs the recorded pipeline again and counts the records (not the count-only markers) it returns per origin.
    private static async Task<Dictionary<string, int>> LoadedRecordsPerOriginAsync(
        Driver.IMongoCollection<BsonDocument> raw, BsonDocument read)
    {
        var stages = read["command"]["pipeline"].AsBsonArray.Select(s => s.AsBsonDocument).ToList();
        using var cursor = await raw.AggregateAsync(Driver.PipelineDefinition<BsonDocument, BsonDocument>.Create(stages),
            cancellationToken: TestContext.Current.CancellationToken);
        var documents = await Driver.IAsyncCursorExtensions.ToListAsync(cursor, TestContext.Current.CancellationToken);
        return documents.GroupBy(d => d["_id"].ToString()!)
            .ToDictionary(g => g.Key, g => g.Count(d => d.TryGetValue("items", out var item) && item.IsBsonDocument));
    }

    private sealed record Seed(ITenantRepository Repository, List<RtEntityId> Origins, RtEntityId BigCountry,
        RtEntityId SomeState, int CkTypeGroups, string DatabaseName, string AssociationNamespace);

    /// <summary>
    ///     A continent with three countries (30, 2 and 0 states). Origins: the countries (inbound states, outbound the
    ///     continent) and the continent (inbound countries). One state record of the first country is archived.
    ///     Related records give the origins several outbound records each (countries 6, 3 and 4 states; the continent the
    ///     second and third country), so the outbound read of GraphDirections.Any meets origins with different limits:
    ///     what their different numbers of inbound records leave of skip + take (none, some, all).
    /// </summary>
    private async Task<Seed> SeedAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        var continent = await InsertAsync(repository, TestCkIds.RtCkContinentTypeId, async () =>
        {
            var entity = await repository.CreateTransientRtEntityAsync<RtContinent>();
            entity.Name = "Paging continent";
            return entity;
        }, null);

        var countries = new List<RtEntityId>();
        var states = new List<RtEntityId>();
        foreach (var stateCount in new[] { ManyStates, 2, 0 })
        {
            var country = await InsertAsync(repository, TestCkIds.RtCkCountryTypeId, async () =>
            {
                var entity = await repository.CreateTransientRtEntityAsync<RtCountry>();
                entity.Name = $"Paging country {countries.Count}";
                entity.ISOCode = $"P{countries.Count}";
                return entity;
            }, continent);
            countries.Add(country);

            for (var i = 0; i < stateCount; i++)
            {
                states.Add(await InsertAsync(repository, TestCkIds.RtCkStateOrProvinceTypeId, async () =>
                {
                    var entity = await repository.CreateTransientRtEntityAsync<RtStateOrProvince>();
                    entity.Name = $"Paging state {states.Count}";
                    return entity;
                }, country));
            }
        }

        await AssociationRawMongo.SetStateAsync(fixture, states[3], countries[0], SystemCkIds.RtCkParentChildRoleId,
            (int)RtState.Archived);

        var related = new List<(RtEntityId Origin, RtEntityId Target)>();
        related.AddRange(states.Take(6).Select(s => (countries[0], s)));
        related.AddRange(states.Skip(30).Take(2).Append(states[6]).Select(s => (countries[1], s)));
        related.AddRange(states.Skip(7).Take(4).Select(s => (countries[2], s)));
        related.Add((continent, countries[1]));
        related.Add((continent, countries[2]));
        await InsertRelatedAsync(repository, related);

        // The association indexes, as the full index update creates them on every tenant (the fixture's reset has none).
        var systemContext = fixture.GetSystemContext();
        using (var adminSession = await systemContext.GetAdminSessionAsync())
        {
            await systemContext.UpdateIndexesAsync(adminSession);
        }

        var raw = await AssociationRawMongo.OpenRawAsync(fixture);
        return new Seed(repository, countries.Append(continent).ToList(), countries[0], states[5], 2,
            raw.Database.DatabaseNamespace.DatabaseName, raw.CollectionNamespace.FullName);
    }

    // Creates count states below the given parent country and a Related record from every origin to each of them, in
    // one transaction.
    private static async Task InsertRelatedStatesAsync(ITenantRepository repository, IReadOnlyList<RtEntityId> origins,
        RtEntityId parent, int count)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var entities = new List<IEntityUpdateInfo<RtEntity>>();
        var associations = new List<AssociationUpdateInfo>();
        for (var i = 0; i < count; i++)
        {
            var entity = await repository.CreateTransientRtEntityAsync<RtStateOrProvince>();
            entity.Name = $"Related state {i}";
            entity.RtId = OctoObjectId.GenerateNewId();
            entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(entity));
            var state = new RtEntityId(TestCkIds.RtCkStateOrProvinceTypeId, entity.RtId);
            associations.Add(AssociationUpdateInfo.CreateInsert(state, parent, SystemCkIds.RtCkParentChildRoleId));
            associations.AddRange(origins.Select(o => AssociationUpdateInfo.CreateInsert(o, state, RelatedRoleId)));
        }

        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, entities, [.. associations], operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
    }

    private static async Task InsertRelatedAsync(ITenantRepository repository,
        IEnumerable<(RtEntityId Origin, RtEntityId Target)> records)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(),
            [.. records.Select(r => AssociationUpdateInfo.CreateInsert(r.Origin, r.Target, RelatedRoleId))],
            operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
    }

    private static async Task<RtEntityId> InsertAsync(ITenantRepository repository, RtCkId<CkTypeId> ckTypeId,
        Func<Task<RtEntity>> create, RtEntityId? parent)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var entity = await create();
        entity.RtId = OctoObjectId.GenerateNewId();
        var id = new RtEntityId(ckTypeId, entity.RtId);
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session,
            new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(entity) },
            parent == null
                ? []
                : [AssociationUpdateInfo.CreateInsert(id, parent.Value, SystemCkIds.RtCkParentChildRoleId)],
            operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
        return id;
    }
}
