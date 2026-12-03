using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     The near stages on stored documents of every shape a resolved attribute path can reach: one point, the points of
///     a record array (the path through a record array resolves to an array of positions, as for <c>$geoNear</c> on a
///     multikey index) and values that are no usable point. A record array is kept by its nearest point; a value that
///     is no point with two numeric coordinates drops its document and never fails the aggregation.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class NearDistanceStagesTests(ImportTestCkModelFixture fixture)
{
    private const string PositionPath = "attributes.locations.attributes.position";

    private static readonly Point SearchPoint = new(new Position(47.8, 13.0));

    [Fact]
    public async Task NearStages_KeepARecordArrayByItsNearestPoint_AndDropValuesThatAreNoPoint()
    {
        var scratchCollection = await CreateScratchCollectionAsync();
        try
        {
            await scratchCollection.InsertManyAsync(
            [
                Document("single-point-at-the-point", SingleLocation(Point(13.0, 47.8))),
                Document("array-nearest-five-kilometres", LocationArray(Point(13.0, 48.25), Point(13.0, 47.845))),
                Document("array-only-fifty-kilometres", LocationArray(Point(13.0, 48.25))),
                Document("array-empty", new BsonArray()),
                Document("without-locations", BsonNull.Value),
                Document("polygon-instead-of-point", SingleLocation(new BsonDocument
                {
                    { "type", "Polygon" },
                    { "coordinates", new BsonArray { new BsonArray { 13.0, 47.8 } } }
                })),
                Document("point-with-text-coordinates", SingleLocation(new BsonDocument
                {
                    { "type", "Point" },
                    { "coordinates", new BsonArray { "13.0", "47.8" } }
                })),
                Document("point-without-coordinates", SingleLocation(new BsonDocument("type", "Point")))
            ], cancellationToken: TestContext.Current.CancellationToken);

            var nearStages = NearDistanceStages.Create(PositionPath,
                new NearGeospatialFilter("Locations.Position", SearchPoint, null, 10_000));
            var pipelineStages = nearStages.Stages
                .Append(new BsonDocument("$sort", new BsonDocument(nearStages.DistanceFieldPath, 1)))
                .ToList();

            var matchedDocuments = await scratchCollection
                .Aggregate<BsonDocument>(pipelineStages, cancellationToken: TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);

            Assert.Equal(["single-point-at-the-point", "array-nearest-five-kilometres"],
                matchedDocuments.Select(document => document["name"].AsString));
            var locationsOfTheArrayDocument = matchedDocuments[1]["attributes"]["locations"].AsBsonArray;
            var nearestDistanceOfTheArray = locationsOfTheArrayDocument[0]["attributes"]["position_distance"].AsDouble;
            Assert.InRange(nearestDistanceOfTheArray, 4_900, 5_100);
        }
        finally
        {
            await scratchCollection.Database.DropCollectionAsync(scratchCollection.CollectionNamespace.CollectionName,
                TestContext.Current.CancellationToken);
        }
    }

    private async Task<IMongoCollection<BsonDocument>> CreateScratchCollectionAsync()
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var tenantDatabase = ((TenantRepository)repository).DataSource
            .GetRtDatabaseCollectionByTypeId<RtEntity>(TestCkIds.RtCkTestPositionTypeId)
            .GetMongoCollection()
            .Database;
        var scratchCollectionName = "NearDistanceStagesTests_" + Guid.NewGuid().ToString("N");
        await tenantDatabase.CreateCollectionAsync(scratchCollectionName,
            cancellationToken: TestContext.Current.CancellationToken);
        return tenantDatabase.GetCollection<BsonDocument>(scratchCollectionName);
    }

    private static BsonDocument Point(double longitude, double latitude) => new()
    {
        { "type", "Point" },
        { "coordinates", new BsonArray { longitude, latitude } }
    };

    private static BsonDocument SingleLocation(BsonDocument position) =>
        new("attributes", new BsonDocument("position", position));

    private static BsonArray LocationArray(params BsonDocument[] positions) =>
        new(positions.Select(SingleLocation));

    private static BsonDocument Document(string name, BsonValue locations) => new()
    {
        { "name", name },
        { "attributes", new BsonDocument("locations", locations) }
    };
}
