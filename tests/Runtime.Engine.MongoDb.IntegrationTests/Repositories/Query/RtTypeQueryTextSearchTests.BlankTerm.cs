using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     A blank search term (empty or whitespace only), as a list view sends it after its search box was cleared, is no
///     text search: the query returns what it returns without a term, also on a collection with a text index, and a
///     geospatial filter next to it is not refused.
/// </summary>
public partial class RtTypeQueryTextSearchTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public async Task BlankTerm_WithTextIndex_ReturnsTheSameAsNoTerm(string blankTerm)
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);

            var withoutTerm = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create());
            var withBlankTerm = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(blankTerm));
            var pagedWithoutTerm = await repository.GetRtEntitiesByTypeAsync(session,
                TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create(), 0, 2, true);
            var pagedWithBlankTerm = await repository.GetRtEntitiesByTypeAsync(session,
                TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create().TextSearch(blankTerm), 0, 2, true);
            var countedWithBlankTerm = await repository.CountRtEntitiesByTypeAsync(session,
                TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create().TextSearch(blankTerm));

            Assert.NotEqual(0, withoutTerm.TotalCount);
            Assert.Equal(IdsOf(withoutTerm.Items), IdsOf(withBlankTerm.Items));
            Assert.Equal(withoutTerm.TotalCount, withBlankTerm.TotalCount);
            Assert.Equal(IdsOf(pagedWithoutTerm.Items), IdsOf(pagedWithBlankTerm.Items));
            Assert.Equal(pagedWithoutTerm.TotalCount, pagedWithBlankTerm.TotalCount);
            Assert.Equal(withoutTerm.TotalCount, countedWithBlankTerm);
            await session.AbortTransactionAsync();
        });
    }

    [Fact]
    public async Task BlankTerm_WithNearFilter_IsNotRefused()
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        var options = RtEntityQueryOptions.Create().TextSearch(" ")
            .NearGeospatialFilter("GeoPosition", new Point(new Position(47.8, 13.0)), null, 1_000);

        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkTestPositionTypeId, options);
        var stages = CountOnlyParityTests.Render<RtEntity, RtEntity>(query.CreatePagePipelineStageDefinitions(0, 10));

        Assert.Equal("$geoNear", stages[0].GetElement(0).Name);
        Assert.DoesNotContain("$text", string.Concat(stages));
    }

    private static List<OctoObjectId> IdsOf(IEnumerable<RtEntity> entities) =>
        entities.Select(entity => entity.RtId).ToList();
}
