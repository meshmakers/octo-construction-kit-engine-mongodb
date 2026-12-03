using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     Against real MongoDB: every read kind of the tenant repository reaches the runtime read guard -
///     indirect association targets, the deep graph (both overloads), the graph by id, the graph by type on its cached
///     page path and the direct association targets in direction <c>Any</c>. A multiple-origin read that is bounded
///     per origin records its effective size (take x origins, x2 for <c>Any</c>) without a warning; unbounded per
///     origin it still warns. The prune path of the deep graph is covered in <c>DeepGraphDataPermissionTests</c>.
/// </summary>
[Collection(SampleRtModelDataCollection.Name)]
public sealed class RuntimeReadGuardCoverageTests(SampleRtModelDataFixture fixture)
{
    private static readonly OctoObjectId SalzburgRtId = OctoObjectId.Parse(KnownRtIds.SalzburgStateOrProvince);
    private static readonly OctoObjectId TirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");
    private static readonly OctoObjectId ContinentRtId = new("66803ecf4aa85720dda96a97");

    private readonly RuntimeReadGuardOptions _options = new();

    private TenantRepository Repository => (TenantRepository)fixture.GetSystemContext().GetTenantRepository();

    private static Task<IMultipleOriginResultSet<RtEntity>> IndirectAsync(TenantRepository repository,
        IOctoSession session, int? take) =>
        repository.GetIndirectRtAssociationTargetsAsync(session, [SalzburgRtId, TirolRtId],
            TestCkIds.RtCkStateOrProvinceTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            TestCkIds.RtCkMunicipalityTypeId, RtEntityQueryOptions.Create(), null, take);

    [Fact]
    public async Task IndirectAssociationTargets_WithoutTake_IsReported_WithTheSummedReturnedCount()
    {
        var repository = Repository;
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        using var execution = ReadGuardProbe.Execution();

        IMultipleOriginResultSet<RtEntity> targets;
        using (ReadGuardProbe.Node("GetIndirect@1", 0))
        {
            targets = await IndirectAsync(repository, session, null);
        }

        var returned = targets.Values.Sum(r => r.Items.Count());
        Assert.True(returned > 0);
        var warning = Assert.Single(probe.UnboundedWarnings);
        Assert.Equal(RuntimeReadKinds.IndirectAssociationTargets, warning["ReadKind"]);
        Assert.Equal(TestCkIds.RtCkMunicipalityTypeId.ToString(), warning["CkTypeId"]);
        Assert.Equal((long)returned, warning["ReturnedCount"]);
        Assert.Empty(probe.EffectiveTakes);
    }

    [Fact]
    public async Task IndirectAssociationTargets_BoundedPerOrigin_RecordsTakeTimesOrigins_WithoutWarning()
    {
        _options.MaxTake = 1;
        var repository = Repository;
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        using var execution = ReadGuardProbe.Execution();

        using (ReadGuardProbe.Node("GetIndirect@1", 0))
        {
            await IndirectAsync(repository, session, 1);
        }

        Assert.Empty(probe.UnboundedWarnings);
        var recorded = Assert.Single(probe.EffectiveTakes);
        Assert.Equal(2, recorded.Value);
        Assert.Equal(RuntimeReadKinds.IndirectAssociationTargets, recorded.Tags["read_kind"]);
        Assert.Equal("GetIndirect@1", recorded.Tags["node_type"]);
    }

    [Fact]
    public async Task AssociationTargets_DirectionAny_WithoutTake_IsReported_WithTake_RecordsTwiceTheOrigins()
    {
        var repository = Repository;
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        var origins = (await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkStateOrProvinceTypeId,
            RtEntityQueryOptions.Create(), 0, 10)).Items.Select(s => s.RtId).ToList();
        Assert.True(origins.Count > 1);
        using var execution = ReadGuardProbe.Execution();

        IMultipleOriginResultSet<RtEntity> unbounded;
        using (ReadGuardProbe.Node("AnyNoTake@1", 0))
        {
            unbounded = await repository.GetRtAssociationTargetsAsync(session, origins,
                TestCkIds.RtCkStateOrProvinceTypeId, SystemCkIds.RtCkParentChildRoleId, TestCkIds.RtCkDistrictTypeId,
                GraphDirections.Any, null, RtEntityQueryOptions.Create());
        }

        _options.MaxTake = 1;
        using (ReadGuardProbe.Node("AnyTake@1", 1))
        {
            await repository.GetRtAssociationTargetsAsync(session, origins, TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId, TestCkIds.RtCkDistrictTypeId, GraphDirections.Any, null,
                RtEntityQueryOptions.Create(), null, 1);
        }

        var warning = Assert.Single(probe.UnboundedWarnings);
        Assert.Equal("AnyNoTake@1", warning["NodeType"]);
        Assert.Equal(RuntimeReadKinds.AssociationTargets, warning["ReadKind"]);
        Assert.Equal((long)unbounded.Values.Sum(r => r.Items.Count()), warning["ReturnedCount"]);
        var recorded = Assert.Single(probe.EffectiveTakes);
        Assert.Equal(origins.Count * 2L, recorded.Value);
        Assert.Equal("AnyTake@1", recorded.Tags["node_type"]);
        Assert.Equal(RuntimeReadKinds.AssociationTargets, recorded.Tags["read_kind"]);
    }

    [Fact]
    public async Task DeepGraph_BothOverloads_WithoutTake_AreReported()
    {
        var repository = Repository;
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        using var execution = ReadGuardProbe.Execution();

        IResultSet<RtDeepGraphQueryResult> parentChild;
        IResultSet<RtDeepGraphQueryResult> directed;
        using (ReadGuardProbe.Node("DeepGraph@1", 0))
        {
            parentChild = await repository.GetRtDeepGraphAsync(session, [ContinentRtId],
                TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create());
        }

        using (ReadGuardProbe.Node("DeepGraphDirected@1", 1))
        {
            directed = await repository.GetRtDeepGraphAsync(session, [ContinentRtId], TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create(),
                [new RtDeepGraphFollowSpec(SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound)]);
        }

        var warnings = probe.UnboundedWarnings;
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Equal(RuntimeReadKinds.DeepGraph, w["ReadKind"]));
        Assert.All(warnings, w => Assert.Equal(TestCkIds.RtCkContinentTypeId.ToString(), w["CkTypeId"]));
        Assert.Equal((long)parentChild.Items.Count(), warnings[0]["ReturnedCount"]);
        Assert.Equal((long)directed.Items.Count(), warnings[1]["ReturnedCount"]);
        Assert.Equal("DeepGraphDirected@1", warnings[1]["NodeType"]);
    }

    [Fact]
    public async Task GraphById_KeysAboveTheLimit_IsReported_WithinTheLimitIsNot()
    {
        var repository = Repository;
        var navigation = Navigation();
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        var ids = (await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkDistrictTypeId,
            RtEntityQueryOptions.Create(), 0, 2)).Items.Select(d => d.RtId).ToList();
        Assert.Equal(2, ids.Count);
        _options.MaxTake = 1;
        using var execution = ReadGuardProbe.Execution();

        IResultSet<RtEntityGraphItem> graph;
        using (ReadGuardProbe.Node("GraphById@1", 0))
        {
            graph = await repository.GetRtEntitiesGraphByIdAsync(session, TestCkIds.RtCkDistrictTypeId, ids,
                RtEntityQueryOptions.Create(), navigation);
        }

        using (ReadGuardProbe.Node("GraphByIdOne@1", 1))
        {
            await repository.GetRtEntitiesGraphByIdAsync(session, TestCkIds.RtCkDistrictTypeId, [ids[0]],
                RtEntityQueryOptions.Create(), navigation);
        }

        var warning = Assert.Single(probe.UnboundedWarnings);
        Assert.Equal(RuntimeReadKinds.GraphById, warning["ReadKind"]);
        Assert.Equal("GraphById@1", warning["NodeType"]);
        Assert.Equal((long)graph.Items.Count(), warning["ReturnedCount"]);
    }

    /// <summary>
    ///     A filtered navigation with a skip and no take is served from the query result cache (ids of all matches,
    ///     then the page); that path reports like the uncached one.
    /// </summary>
    [Fact]
    public async Task GraphByType_CachedPagePath_SkipWithoutTake_IsReported()
    {
        var repository = Repository;
        var navigation = Navigation();
        using var probe = new ReadGuardProbe(_options, repository);
        using var session = await repository.GetSessionAsync();
        using var execution = ReadGuardProbe.Execution();

        IResultSet<RtEntityGraphItem> page;
        using (ReadGuardProbe.Node("GraphByTypeCached@1", 0))
        {
            page = await repository.GetRtEntitiesGraphByTypeAsync(session, TestCkIds.RtCkDistrictTypeId,
                RtEntityQueryOptions.Create(), navigation, 1, null);
        }

        var warning = Assert.Single(probe.UnboundedWarnings);
        Assert.Equal(RuntimeReadKinds.GraphByType, warning["ReadKind"]);
        Assert.Equal("null", warning["Take"]);
        Assert.Equal((long)page.Items.Count(), warning["ReturnedCount"]);
    }

    private List<NavigationPair> Navigation() => RtPathEvaluator.TokenizeAndGetNavigationPairs(
        fixture.GetService<ICkCacheService>(), fixture.GetSystemContext().TenantId, TestCkIds.CkDistrictTypeId,
        ["name", "parent.testStateOrProvince->name"]).ToList();
}
