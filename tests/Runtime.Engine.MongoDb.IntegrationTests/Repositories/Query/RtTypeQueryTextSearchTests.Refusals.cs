using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using Microsoft.Extensions.Logging;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     The two cases in which a runtime-entity query by CK type does not filter by its text search: the collection has
///     no text index (unfiltered as before, one warning), and a geospatial filter in the same query (refused).
/// </summary>
public partial class RtTypeQueryTextSearchTests
{
    [Fact]
    public async Task TextSearch_WithoutTextIndex_KeepsTheUnfilteredResult_AndWarns()
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        await SeedContinentsAsync(repository, session);

        var unfiltered = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
            RtEntityQueryOptions.Create());
        var textSearched = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
            RtEntityQueryOptions.Create().TextSearch(SearchWord));

        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create());
        var logs = new CapturingLoggerProvider();
        TextSearchIndexCheck.ForgetWarnings();
        await query.ApplyTextSearchFilterAsync(RtEntityQueryOptions.Create().TextSearch(SearchWord).TextSearchFilter,
            logs.CreateLogger("test"));
        await query.ApplyTextSearchFilterAsync(RtEntityQueryOptions.Create().TextSearch(SearchWord).TextSearchFilter,
            logs.CreateLogger("test"));

        Assert.Equal(unfiltered.Items.Select(entity => entity.RtId), textSearched.Items.Select(entity => entity.RtId));
        Assert.Equal(unfiltered.TotalCount, textSearched.TotalCount);
        var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("Continent", warning.Message);
        Assert.Contains(fixture.GetSystemContext().TenantId, warning.Message);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task TextSearch_WithNearFilter_IsRefusedWithACode()
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        var options = RtEntityQueryOptions.Create().TextSearch(SearchWord)
            .NearGeospatialFilter("GeoPosition", new Point(new Position(47.8, 13.0)), null, 1_000);

        var refusal = await Assert.ThrowsAsync<TextSearchWithGeospatialFilterException>(() =>
            repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkTestPositionTypeId, options));

        Assert.Equal(TextSearchWithGeospatialFilterException.RefusalCode, refusal.Code);
        Assert.StartsWith(TextSearchWithGeospatialFilterException.RefusalCode, refusal.Message);
    }
}
