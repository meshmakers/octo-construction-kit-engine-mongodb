using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     AB#8902 AC4 for geospatial filters: a near filter on <c>GeoPosition</c> with a selection that does not name it
///     (an empty selection, and the selection <c>Name</c> with a sort on <c>Name</c>) returns the same entities in the
///     same (distance or caller) order with the same totalCount as the query without a selection, paged and unpaged.
///     The pipelines are the same plus one trailing exclusion (AC7). The test positions are created in an aborted
///     transaction of the own <see cref="AttributeSelectionCollection" /> fixture.
/// </summary>
[Collection(AttributeSelectionCollection.Name)]
public class AttributeSelectionGeospatialParityTests(ImportTestCkModelFixture fixture)
{
    private static readonly Point SearchPoint = new(new Position(47.8, 13.0));

    public static TheoryData<string, double?, double?, int?, int?> Shapes => new()
    {
        { "Empty", null, 10_000, null, null },
        { "Empty", null, 100_000, 1, 2 },
        { "Empty", 2_000, null, null, null },
        { "NameSorted", null, 100_000, null, null },
        { "NameSorted", null, 100_000, 0, 2 }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task NearFilter_OnAnUnselectedAttribute_ReturnsTheSameEntitiesOrderAndTotal(string selection,
        double? minDistance, double? maxDistance, int? skip, int? take)
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        var positionCollection = TestPositionCollection(repository);
        var geoIndexName = await positionCollection.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("attributes.geoPosition", "2dsphere")),
            cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedAsync(repository, session);

            var (plain, without) = await RunAsync(repository, session,
                Options(selection, minDistance, maxDistance), skip, take);
            var (projected, with) = await RunAsync(repository, session,
                Select(selection, Options(selection, minDistance, maxDistance)), skip, take);

            await session.AbortTransactionAsync();

            Assert.NotEmpty(plain.Items);
            AttributeSelectionPipelineTests.AssertSameReadsPlusTrailingExclusion(without, with, expectExclusion: true);
            AttributeSelectionPipelineTests.AssertSameEntities(plain.Items, plain.TotalCount, projected.Items,
                projected.TotalCount, Select(selection, Options(selection, minDistance, maxDistance)),
                computedAttributes: ["GeoPosition_distance"]);

            // The geo attribute the filter names is kept, and the distance $geoNear computes; with the empty selection
            // the unselected Name is not read.
            Assert.All(projected.Items, e => Assert.True(HasAttribute(e, "GeoPosition")));
            Assert.All(projected.Items, e => Assert.True(HasAttribute(e, "GeoPosition_distance")));
            if (selection == "Empty")
            {
                Assert.All(projected.Items, e => Assert.False(HasAttribute(e, "Name")));
            }
        }
        finally
        {
            await positionCollection.Indexes.DropOneAsync(geoIndexName, TestContext.Current.CancellationToken);
        }
    }

    private static bool HasAttribute(RtEntity entity, string name) =>
        entity.Attributes.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static RtEntityQueryOptions Options(string selection, double? minDistance, double? maxDistance)
    {
        var options = RtEntityQueryOptions.Create().NearGeospatialFilter("GeoPosition", SearchPoint, minDistance,
            maxDistance);
        return selection == "NameSorted" ? options.SortOrder("Name", SortOrders.Descending) : options;
    }

    private static RtEntityQueryOptions Select(string selection, RtEntityQueryOptions options) =>
        selection == "NameSorted" ? options.SelectAttributes("Name") : options.SelectAttributes();

    private static async Task<((List<RtEntity> Items, long TotalCount) Result, List<(string Purpose,
            IReadOnlyList<BsonDocument> Stages, int DocumentCount)> Executed)>
        RunAsync(TenantRepository repository, IOctoSession session, RtEntityQueryOptions options, int? skip, int? take)
    {
        var executed = new List<(string, IReadOnlyList<BsonDocument>, int)>();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkTestPositionTypeId, options);
        query.PipelineObserver = e => executed.Add((e.Purpose, e.Stages, e.DocumentCount));
        var result = await query.ExecuteQuery(session, skip, take);
        return ((result.Items.ToList(), result.TotalCount), executed);
    }

    private static IMongoCollection<BsonDocument> TestPositionCollection(ITenantRepository repository)
    {
        var typedCollection = ((TenantRepository)repository).DataSource
            .GetRtDatabaseCollectionByTypeId<RtEntity>(TestCkIds.RtCkTestPositionTypeId)
            .GetMongoCollection();
        return typedCollection.Database.GetCollection<BsonDocument>(
            typedCollection.CollectionNamespace.CollectionName);
    }

    /// <summary>Five positions north of the search point: 0, 1, 5, 50 and 200 km.</summary>
    private static async Task SeedAsync(ITenantRepository repository, IOctoSession session)
    {
        (string Name, double Latitude)[] positions =
        [
            ("c-fifty-kilometres", 48.25),
            ("a-at-the-point", 47.8),
            ("e-two-hundred-kilometres", 49.6),
            ("b-one-kilometre", 47.809),
            ("d-five-kilometres", 47.845)
        ];

        foreach (var (name, latitude) in positions)
        {
            var testPosition = await repository.CreateTransientRtEntityAsync<RtTestPosition>();
            testPosition.RtId = OctoObjectId.GenerateNewId();
            testPosition.Name = name;
            testPosition.GeoPosition = new Point(new Position(latitude, 13.0));
            await repository.InsertOneRtEntityAsync(session, testPosition);
        }
    }
}
