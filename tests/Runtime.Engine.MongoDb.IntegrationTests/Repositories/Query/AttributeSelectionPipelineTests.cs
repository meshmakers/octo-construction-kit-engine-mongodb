using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using MongoDB.Bson;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     AB#8902 - the attribute selection of the single-origin runtime queries (by type, by id, graph by type, the
///     enrichment of cached ids). For every query shape of <see cref="CountParityCases" /> the query runs once without
///     and once with a selection, and the executed pipelines are compared: the same pipelines in the same order, each
///     with the same stages, and every pipeline that returns entities ends with exactly one more stage - a
///     <c>$project</c> that only excludes attributes (AC1, AC2, AC7). The results are the same entities in the same
///     order with the same total, the same system fields, and the attributes narrowed to the selection plus what the
///     query names itself (AC2, AC4).
/// </summary>
[Collection(SampleRtModelDataCollection.Name)]
public class AttributeSelectionPipelineTests(SampleRtModelDataFixture fixture)
{
    /// <summary>
    ///     The sample types have few attributes (Location: Name), so the tests select none: the entities keep only
    ///     the attributes the query names itself. A shape whose query names every attribute of its type has nothing to
    ///     exclude and must stay unchanged.
    /// </summary>
    private static RtEntityQueryOptions Select(RtEntityQueryOptions options) => options.SelectAttributes();

    [Theory]
    [MemberData(nameof(CountParityCases.Names), MemberType = typeof(CountParityCases))]
    public async Task PagedQuery_WithSelection_AddsOnlyATrailingExclusionAndKeepsTheResult(string caseName)
    {
        await AssertSelectionAsync(CountParityCases.Get(caseName), skip: 0, take: 3);
    }

    [Theory]
    [MemberData(nameof(CountParityCases.Names), MemberType = typeof(CountParityCases))]
    public async Task UnpagedQuery_WithSelection_AddsOnlyATrailingExclusionAndKeepsTheResult(string caseName)
    {
        await AssertSelectionAsync(CountParityCases.Get(caseName), skip: null, take: null);
    }

    [Fact]
    public async Task QueryWithoutSelection_HasNoAttributeProjection()
    {
        // AC1: without a selection the query has no projection, so every pipeline is the one it was before.
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();

        foreach (var c in CountParityCases.All)
        {
            var query = c.Navigation == null
                ? (object)await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, c.CkTypeId, c.Options())
                : (await repository.CreateRtEntitiesGraphByTypeQueryAsync(session, c.CkTypeId, c.Options(),
                    c.Navigation(fixture))).Query;
            var exclusion = query is SingleOriginRtQuery<RtEntity> typeQuery
                ? typeQuery.AttributeExclusion
                : ((SingleOriginRtQuery<RtEntityGraphItem>)query).AttributeExclusion;
            Assert.Null(exclusion);
        }
    }

    [Fact]
    public async Task CachedIdsEnrichment_WithSelection_EndsWithTheExclusion()
    {
        // The query-result-cache path (Filter mode with navigation and paging) reads the page by its cached ids.
        var c = CountParityCases.Get("Navigation_FilterMode_Existence");
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var (plain, without) = await RunCachedAsync(repository, session, c, c.Options());
        var (projected, with) = await RunCachedAsync(repository, session, c,
            Select(c.Options()));

        await session.CommitTransactionAsync();

        AssertSameReadsPlusTrailingExclusion(without, with, expectExclusion: true);
        AssertSameEntities(plain.Items.Cast<RtEntity>().ToList(), plain.TotalCount,
            projected.Items.Cast<RtEntity>().ToList(), projected.TotalCount, c.Options());
    }

    [Fact]
    public async Task ByIdQuery_WithSelection_ReturnsOnlyTheSelectedAttributes()
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var all = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkDistrictTypeId,
            RtEntityQueryOptions.Create(), 0, 3, true);
        var rtIds = all.Items.Select(e => e.RtId).ToList();
        var full = await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkDistrictTypeId, rtIds,
            RtEntityQueryOptions.Create());
        var projected = await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkDistrictTypeId, rtIds,
            Select(RtEntityQueryOptions.Create()));

        await session.CommitTransactionAsync();

        AssertSameEntities(full.Items.ToList(), full.TotalCount, projected.Items.ToList(), projected.TotalCount,
            RtEntityQueryOptions.Create());
        Assert.Contains(full.Items, e => e.Attributes.Count > 0);
        Assert.All(projected.Items, e => Assert.Empty(e.Attributes));
    }

    private async Task AssertSelectionAsync(CountParityCases.Case c, int? skip, int? take)
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var (plain, without, _) = await RunAsync(repository, session, c, c.Options(), skip, take);
        var (projected, with, exclusion) = await RunAsync(repository, session, c,
            Select(c.Options()), skip, take);

        await session.CommitTransactionAsync();

        // Every sample shape has attributes it does not name; the exclusion never names one the query needs.
        Assert.NotNull(exclusion);
        foreach (var root in AttributeProjection.ReferencedAttributePaths(c.Options()).Select(AttributeProjection.RootOf))
        {
            Assert.DoesNotContain(exclusion!.Names,
                name => name.Equals("attributes." + root, StringComparison.OrdinalIgnoreCase));
        }

        AssertSameReadsPlusTrailingExclusion(without, with, exclusion != null);
        AssertSameEntities(plain.Items, plain.TotalCount, projected.Items, projected.TotalCount, c.Options());
    }

    private async Task<((List<RtEntity> Items, long TotalCount) Result, List<(string Purpose,
            IReadOnlyList<BsonDocument> Stages, int DocumentCount)> Executed, BsonDocument? Exclusion)>
        RunAsync(TenantRepository repository, IOctoSession session, CountParityCases.Case c,
            RtEntityQueryOptions options, int? skip, int? take)
    {
        var executed = new List<(string, IReadOnlyList<BsonDocument>, int)>();
        if (c.Navigation == null)
        {
            var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, c.CkTypeId, options);
            query.PipelineObserver = e => executed.Add((e.Purpose, e.Stages, e.DocumentCount));
            var result = await query.ExecuteQuery(session, skip, take);
            return ((result.Items.ToList(), result.TotalCount), executed, query.AttributeExclusion);
        }

        var (graphQuery, _) =
            await repository.CreateRtEntitiesGraphByTypeQueryAsync(session, c.CkTypeId, options, c.Navigation(fixture));
        graphQuery.PipelineObserver = e => executed.Add((e.Purpose, e.Stages, e.DocumentCount));
        var graphResult = await graphQuery.ExecuteQuery(session, skip, take);
        return ((graphResult.Items.Cast<RtEntity>().ToList(), graphResult.TotalCount), executed,
            graphQuery.AttributeExclusion);
    }

    private async Task<(IResultSet<RtEntityGraphItem> Result, List<(string Purpose, IReadOnlyList<BsonDocument> Stages,
            int DocumentCount)> Executed)>
        RunCachedAsync(TenantRepository repository, IOctoSession session, CountParityCases.Case c,
            RtEntityQueryOptions options)
    {
        var executed = new List<(string, IReadOnlyList<BsonDocument>, int)>();
        var (query, _) =
            await repository.CreateRtEntitiesGraphByTypeQueryAsync(session, c.CkTypeId, options, c.Navigation!(fixture));
        query.PipelineObserver = e => executed.Add((e.Purpose, e.Stages, e.DocumentCount));
        var ids = await query.CollectMatchingEntityIds(session);
        var result = await query.ExecuteEnrichmentForIds(session, ids.Take(3).ToList(), ids.Count);
        return (result, executed);
    }

    /// <summary>
    ///     AC7: the same pipelines (purpose and order), each with the same stages; a pipeline that returns entities
    ///     has exactly one more stage at its end, a <c>$project</c> that only excludes attributes.
    /// </summary>
    internal static void AssertSameReadsPlusTrailingExclusion(
        IReadOnlyList<(string Purpose, IReadOnlyList<BsonDocument> Stages, int DocumentCount)> without,
        IReadOnlyList<(string Purpose, IReadOnlyList<BsonDocument> Stages, int DocumentCount)> with,
        bool expectExclusion)
    {
        Assert.Equal(without.Select(e => e.Purpose), with.Select(e => e.Purpose));
        for (var i = 0; i < without.Count; i++)
        {
            Assert.Equal(without[i].DocumentCount, with[i].DocumentCount);
            if (!expectExclusion || with[i].Purpose is "count" or "capped count")
            {
                Assert.Equal(without[i].Stages, with[i].Stages);
                continue;
            }

            Assert.Equal(without[i].Stages.Count + 1, with[i].Stages.Count);
            Assert.Equal(without[i].Stages, with[i].Stages.Take(without[i].Stages.Count));
            AssertExclusionStage(with[i].Stages[^1]);
        }
    }

    /// <summary>A <c>$project</c> that excludes attributes and nothing else.</summary>
    internal static void AssertExclusionStage(BsonDocument stage)
    {
        Assert.Equal("$project", stage.GetElement(0).Name);
        var projection = stage[0].AsBsonDocument;
        Assert.NotEmpty(projection);
        Assert.All(projection, element =>
        {
            Assert.StartsWith("attributes.", element.Name);
            Assert.DoesNotContain(".", element.Name["attributes.".Length..]);
            Assert.Equal(0, element.Value.ToInt32());
        });
    }

    /// <summary>
    ///     AC2/AC4: the same entities in the same order with the same total; every system field equal; the attributes
    ///     of the projected entity are those of the full one that the selection or the query names, with equal values.
    ///     <paramref name="computedAttributes" /> are attributes the query computes instead of reading (the
    ///     <c>&lt;attribute&gt;_distance</c> of a near filter); they are compared like the kept ones.
    /// </summary>
    internal static void AssertSameEntities(IReadOnlyList<RtEntity> full, long fullTotal,
        IReadOnlyList<RtEntity> projected, long projectedTotal, RtEntityQueryOptions queryOptions,
        IEnumerable<string>? computedAttributes = null)
    {
        Assert.Equal(fullTotal, projectedTotal);
        Assert.Equal(full.Select(e => e.RtId), projected.Select(e => e.RtId));

        var kept = new HashSet<string>(AttributeProjection.ReferencedAttributePaths(queryOptions)
            .Concat(queryOptions.SelectedAttributes ?? []).Select(AttributeProjection.RootOf)
            .Concat(computedAttributes ?? []), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < full.Count; i++)
        {
            var a = full[i];
            var b = projected[i];
            Assert.Equal(a.GetType(), b.GetType());
            Assert.Equal(a.CkTypeId, b.CkTypeId);
            Assert.Equal(a.RtWellKnownName, b.RtWellKnownName);
            Assert.Equal(a.RtState, b.RtState);
            Assert.Equal(a.RtVersion, b.RtVersion);
            Assert.Equal(a.RtCreationDateTime, b.RtCreationDateTime);
            Assert.Equal(a.RtChangedDateTime, b.RtChangedDateTime);
            Assert.Equal(a.RtArchivedDateTime, b.RtArchivedDateTime);
            Assert.Equal(a.RtCreatedBy, b.RtCreatedBy);
            Assert.Equal(a.RtDisplayName, b.RtDisplayName);
            Assert.Equal(a.RtDisplayDescription, b.RtDisplayDescription);
            if (a is RtEntityGraphItem graphA && b is RtEntityGraphItem graphB)
            {
                Assert.Equal(graphA.Associations.Count, graphB.Associations.Count);
            }

            var expectedKeys = a.Attributes.Keys.Where(kept.Contains).OrderBy(k => k, StringComparer.Ordinal);
            Assert.Equal(expectedKeys, b.Attributes.Keys.OrderBy(k => k, StringComparer.Ordinal));
            foreach (var key in b.Attributes.Keys)
            {
                Assert.Equal(a.Attributes[key]?.ToString(), b.Attributes[key]?.ToString());
            }
        }
    }
}
