using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using TestCkModel.Generated.Test.v1;

using Xunit;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
/// Tests for <see cref="MultipleOriginDirectAssociationsRtQuery{TTargetEntity}"/>
/// focusing on correct totalCount calculation when pagination ($limit) is used.
/// Runs in <see cref="ReverseNavigationThresholdCollection"/>: several tests lower the static
/// <c>ReverseNavigationOptions.EdgeThreshold</c>, which no test of a parallel collection may see.
/// </summary>
[Collection(ReverseNavigationThresholdCollection.Name)]
public class MultipleOriginDirectAssociationsRtQueryTests
{
    private readonly SampleRtModelDataFixture _fixture;

    public MultipleOriginDirectAssociationsRtQueryTests(SampleRtModelDataFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Fact]
    public async Task Sorted_Paginated_TotalCount_ReflectsRealTotal()
    {
        // Arrange: Salzburg has 6 non-archived districts.
        // With sort+take, the OPTIMIZED path is used which includes $limit inside the pipeline.
        // totalCount must still reflect the real total (6), not the limited page size.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Descending);

        // Act: Take only 2 of the 6 districts
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 2);

        // Assert
        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(6, salzburg.TotalCount); // Real total, not limited to 3 (=0+2+1)
        Assert.Equal(2, salzburg.Items.Count());
    }

    [Fact]
    public async Task Sorted_Paginated_WithSkip_TotalCount_ReflectsRealTotal()
    {
        // Arrange: Same scenario but with skip to test the second page
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending);

        // Act: Skip 2, take 2 (second page of 6 districts)
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 2, 2);

        // Assert
        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(6, salzburg.TotalCount); // Real total regardless of skip/take
        Assert.Equal(2, salzburg.Items.Count());
    }

    [Fact]
    public async Task Sorted_TakeOnly_TotalCount_ReflectsRealTotal()
    {
        // Arrange: Take without skip (null skip triggers different $replaceWith branch)
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Descending);

        // Act: Take 3 without skip
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, null, 3);

        // Assert
        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(6, salzburg.TotalCount);
        Assert.Equal(3, salzburg.Items.Count());
    }

    [Fact]
    public async Task Unsorted_Paginated_TotalCount_ReflectsRealTotal()
    {
        // Arrange: Without sort, the STANDARD path is used.
        // $limit is still applied but via $setWindowFields the total should be preserved.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create();

        // Act: Take 2 without sort (standard path)
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 2);

        // Assert
        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(6, salzburg.TotalCount);
        Assert.Equal(2, salzburg.Items.Count());
    }

    [Fact]
    public async Task MultipleOrigins_Sorted_Paginated_TotalCount_PerOrigin()
    {
        // Arrange: Multiple origins with different child counts.
        // Salzburg: 6 districts, Tirol: 2 non-archived districts (4 total, 2 archived).
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");
        var tirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending);

        // Act: Take 1 per origin with sort (optimized path)
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId, tirolRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 1);

        // Assert: Each origin should have correct totalCount
        Assert.Equal(2, result.Count);

        Assert.True(result.TryGetValue(new RtEntityId(TestCkIds.RtCkStateOrProvinceTypeId, salzburgRtId), out var salzburg));
        Assert.Equal(6, salzburg!.TotalCount);
        Assert.Single(salzburg.Items);

        Assert.True(result.TryGetValue(new RtEntityId(TestCkIds.RtCkStateOrProvinceTypeId, tirolRtId), out var tirol));
        Assert.Equal(2, tirol!.TotalCount); // 2 non-archived
        Assert.Single(tirol.Items);
    }

    [Fact]
    public async Task NoPagination_TotalCount_EqualsItemCount()
    {
        // Arrange: Without pagination, totalCount should equal the number of returned items.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create();

        // Act: No skip/take
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions);

        // Assert
        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(6, salzburg.TotalCount);
        Assert.Equal(salzburg.TotalCount, salzburg.Items.Count());
    }

    [Fact]
    public async Task Sorted_Paginated_ArchivedExcluded_TotalCount_ReflectsNonArchived()
    {
        // Arrange: Tirol has 4 districts total, 2 archived (Imst, Kitzbühel).
        // TotalCount should reflect only non-archived: 2.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var tirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending);

        // Act: Take 1 of 2 non-archived districts
        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [tirolRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 1);

        // Assert
        Assert.Single(result);
        var tirol = result.First().Value;
        Assert.Equal(2, tirol.TotalCount); // Only non-archived districts
        Assert.Single(tirol.Items);
    }

    [Fact]
    public async Task DenseOrigin_ReversedPath_MatchesEdgeDrivenPage()
    {
        // AB#4369: with the edge threshold forced to 0, every origin routes through the
        // reversed, entity-driven navigation. The returned page must be identical to the
        // edge-driven optimized path (same sort, same skip/take, same items).
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Descending);

        var baseline = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 2, 2);

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = 0;
        try
        {
            var reversed = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, 2, 2);

            Assert.Single(reversed);
            var baselineSet = baseline.First().Value;
            var reversedSet = reversed.First().Value;

            Assert.Equal(baselineSet.TotalCount, reversedSet.TotalCount);
            Assert.Equal(
                baselineSet.Items.Select(i => i.RtId).ToList(),
                reversedSet.Items.Select(i => i.RtId).ToList());
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Fact]
    public async Task DenseOrigin_ReversedPath_AppliesFieldFilter()
    {
        // Field filters must survive the reversed path (they run as a $match before the sort).
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.Equals, "Tennengau / Hallein");

        var baseline = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 5);
        Assert.Single(baseline.First().Value.Items);

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = 0;
        try
        {
            var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, 0, 5);

            Assert.Single(result);
            var salzburg = result.First().Value;
            Assert.Single(salzburg.Items);
            Assert.Equal("Tennengau / Hallein", salzburg.Items.Single().GetAttributeStringValue("Name"));
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Fact]
    public async Task Sorted_Paginated_WithFieldFilter_TotalCount_ReflectsFilteredSet()
    {
        // AB#6249: sort + take + fieldFilter runs on the optimized path. totalCount used to be the
        // number of associations (6) instead of the number of matching targets (1), which made
        // the consumer report INCOMPLETE_SLICE.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.Equals, "Tennengau / Hallein");

        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, null, 2);

        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(1, salzburg.TotalCount);
        Assert.Single(salzburg.Items);
    }

    [Fact]
    public async Task Sorted_Paginated_WithFieldFilter_NoMatch_TotalCountIsZero()
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.Equals, "does not exist");

        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 2);

        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(0, salzburg.TotalCount);
        Assert.Empty(salzburg.Items);
    }

    [Fact]
    public async Task Sorted_Paginated_WithFieldFilter_ManyMatches_TotalCountIsFilteredTotal()
    {
        // The filter matches more targets than the page holds: totalCount must be the filtered total.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var all = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            RtEntityQueryOptions.Create());
        var excluded = all.First().Value.Items.First().GetAttributeStringValue("Name");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.NotEquals, excluded);

        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, 0, 2);

        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(5, salzburg.TotalCount);
        Assert.Equal(2, salzburg.Items.Count());
    }

    [Fact]
    public async Task DenseOrigin_ReversedPath_WithFieldFilter_TotalCountReflectsFilteredSet()
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.Equals, "Tennengau / Hallein");

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = 0;
        try
        {
            var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, 0, 2);

            var salzburg = result.Single().Value;
            Assert.Equal(1, salzburg.TotalCount);
            Assert.Single(salzburg.Items);
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Fact]
    public async Task DenseOrigin_ReversedPath_WithFieldFilter_FullPage_TotalCountReflectsFilteredSet()
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending)
            .FieldFilter("Name", FieldFilterOperator.NotEquals, "Tennengau / Hallein");

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = 0;
        try
        {
            var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, 0, 2);

            var salzburg = result.Single().Value;
            Assert.Equal(5, salzburg.TotalCount);
            Assert.Equal(2, salzburg.Items.Count());
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Fact]
    public async Task MixedOrigins_DenseAndSparse_BothAnswered()
    {
        // A dataloader batch can mix dense and sparse origins: dense ones go reversed,
        // sparse ones stay on the edge-driven path, and the merged result must contain both.
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");
        var tirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Ascending);

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        // Salzburg has 6 district edges, Tirol 4 -> threshold 5 splits the batch.
        ReverseNavigationOptions.EdgeThreshold = 5;
        try
        {
            var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId, tirolRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, 0, 3);

            Assert.Equal(2, result.Count);
            var salzburg = result.Single(r => r.Key.RtId == salzburgRtId).Value;
            var tirol = result.Single(r => r.Key.RtId == tirolRtId).Value;

            Assert.Equal(3, salzburg.Items.Count());
            // Tirol has 4 districts, 2 archived -> 2 visible items on the edge-driven path
            Assert.Equal(2, tirol.Items.Count());
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Theory]
    // Every origin sparse: the dense/sparse aggregate + the edge-driven pipeline.
    [InlineData(10_000, false, 2)]
    // Salzburg dense (six edges > 5): the aggregate + the origin type lookup + Salzburg's reversed page + the
    // edge-driven pipeline for the sparse rest.
    [InlineData(5, false, 4)]
    // The same with a field filter: Salzburg's full reversed page adds its exact filtered count pass.
    [InlineData(5, true, 5)]
    public async Task SortedPage_OfABatchOfOrigins_TakesTheSameRoundTripsForTwoOrEightOrigins(int threshold,
        bool fieldFilter, int expectedCommands)
    {
        // The dense/sparse decision of a sorted, limited page is one aggregate for the whole batch, so the
        // number of database commands does not grow with the number of origins (it was one capped edge count per
        // origin before, plus the full count for every dense one). Totals and pages are unchanged.
        var tenantRepository = (TenantRepository)_fixture.GetSystemContext().GetTenantRepository();
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");
        var tirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");
        OctoObjectId[] originsWithoutEdges =
        [
            OctoObjectId.Parse("6a000000000000000000ab01"), OctoObjectId.Parse("6a000000000000000000ab02"),
            OctoObjectId.Parse("6a000000000000000000ab03"), OctoObjectId.Parse("6a000000000000000000ab04"),
            OctoObjectId.Parse("6a000000000000000000ab05"), OctoObjectId.Parse("6a000000000000000000ab06")
        ];

        var queryOptions = RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending);
        if (fieldFilter)
        {
            queryOptions = queryOptions.FieldFilter("Name", FieldFilterOperator.NotEquals, "no-such-district");
        }

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = threshold;
        try
        {
            var small = await RunAsync([salzburgRtId, tirolRtId]);
            var large = await RunAsync([salzburgRtId, tirolRtId, .. originsWithoutEdges]);

            await session.CommitTransactionAsync();

            Assert.Equal(expectedCommands, small.Commands);
            Assert.Equal(expectedCommands, large.Commands);
            foreach (var result in new[] { small.Result, large.Result })
            {
                Assert.Equal(2, result.Count);
                var salzburg = result.Single(r => r.Key.RtId == salzburgRtId).Value;
                var tirol = result.Single(r => r.Key.RtId == tirolRtId).Value;
                Assert.Equal(6, salzburg.TotalCount);
                Assert.Equal(3, salzburg.Items.Count());
                Assert.Equal(2, tirol.TotalCount);
                Assert.Equal(2, tirol.Items.Count());
            }

            async Task<(int Commands, IMultipleOriginResultSet<RtEntity> Result)> RunAsync(OctoObjectId[] origins)
            {
                var query = await tenantRepository.CreateRtAssociationTargetsQueryAsync<RtEntity>(session, origins,
                    TestCkIds.RtCkStateOrProvinceTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
                    null, [TestCkIds.RtCkDistrictTypeId], queryOptions);
                using var scope = MongoRequestScope.Begin(out var stats);
                var result = await query.ExecuteQuery(session, 0, 3);
                return (stats.CommandCount, result);
            }
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    // AB#6892: take 0 is the count-only use case (children(first: 0) { totalCount }); Mongo rejects
    // "$limit: 0" and "$slice: [x, skip, 0]", which used to surface as MONGO_COMMAND.
    [Theory]
    [InlineData(false, false, null, 6)]
    [InlineData(true, false, null, 6)]
    [InlineData(true, false, 2, 6)]
    [InlineData(false, false, 0, 6)]
    [InlineData(true, true, null, 1)]
    [InlineData(false, true, null, 1)]
    public async Task Take0_ReturnsNoItemsAndRealTotalCount(bool sorted, bool filtered, int? skip, long expectedTotal)
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create();
        if (sorted)
        {
            queryOptions.SortOrder("Name", SortOrders.Ascending);
        }

        if (filtered)
        {
            queryOptions.FieldFilter("Name", FieldFilterOperator.Equals, "Tennengau / Hallein");
        }

        var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
            [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
            SystemCkIds.RtCkParentChildRoleId,
            TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
            queryOptions, skip, 0);

        Assert.Single(result);
        var salzburg = result.First().Value;
        Assert.Equal(expectedTotal, salzburg.TotalCount);
        Assert.Empty(salzburg.Items);
    }

    [Fact]
    public async Task Take0_DenseOriginReversedPath_ReturnsNoItemsAndRealTotalCount()
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantRepository = systemContext.GetTenantRepository();

        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var salzburgRtId = OctoObjectId.Parse("66803ecf4aa85720dda96a99");

        var queryOptions = RtEntityQueryOptions.Create()
            .SortOrder("Name", SortOrders.Descending);

        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        ReverseNavigationOptions.EdgeThreshold = 0;
        try
        {
            var result = await tenantRepository.GetRtAssociationTargetsAsync(session,
                [salzburgRtId], TestCkIds.RtCkStateOrProvinceTypeId,
                SystemCkIds.RtCkParentChildRoleId,
                TestCkIds.RtCkDistrictTypeId, GraphDirections.Inbound, null,
                queryOptions, null, 0);

            Assert.Single(result);
            var salzburg = result.First().Value;
            Assert.Equal(6, salzburg.TotalCount);
            Assert.Empty(salzburg.Items);
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }
}
