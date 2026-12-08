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
[Collection(ImportTestCkModelQueryCollection.Name)]
public class NearDistanceStagesTests(ImportTestCkModelFixture fixture)
{
    private const string PositionPath = "attributes.locations.attributes.position";

    private const double OutOfRangeLongitudeAtTheSearchPoint = 13.0 + 360.0;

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

            var matchedDocuments = await RunNearStagesWithinTenKilometresAsync(scratchCollection);

            Assert.Equal(["single-point-at-the-point", "array-nearest-five-kilometres"],
                matchedDocuments.Select(document => document["name"].AsString));
            Assert.InRange(NearestDistanceOfArrayDocument(matchedDocuments[1]), 4_900, 5_100);
        }
        finally
        {
            await DropScratchCollectionAsync(scratchCollection);
        }
    }

    [Fact]
    public async Task NearStages_IgnorePositionsWithInvalidCoordinates_AndKeepTheirValidSiblings()
    {
        var scratchCollection = await CreateScratchCollectionAsync();
        try
        {
            await scratchCollection.InsertManyAsync(
            [
                Document("single-point-at-the-point", SingleLocation(Point(13.0, 47.8))),
                Document("array-infinity-and-five-kilometres",
                    LocationArray(Point(double.PositiveInfinity, 47.8), Point(13.0, 47.845))),
                Document("array-nan-and-five-kilometres",
                    LocationArray(Point(double.NaN, 47.8), Point(13.0, 47.845))),
                Document("array-out-of-range-and-five-kilometres",
                    LocationArray(Point(OutOfRangeLongitudeAtTheSearchPoint, 47.8), Point(13.0, 47.845))),
                Document("single-point-positive-infinity", SingleLocation(Point(double.PositiveInfinity, 47.8))),
                Document("single-point-negative-infinity", SingleLocation(Point(13.0, double.NegativeInfinity))),
                Document("single-point-nan", SingleLocation(Point(13.0, double.NaN))),
                Document("single-point-longitude-out-of-range",
                    SingleLocation(Point(OutOfRangeLongitudeAtTheSearchPoint, 47.8)))
            ], cancellationToken: TestContext.Current.CancellationToken);

            var matchedDocuments = await RunNearStagesWithinTenKilometresAsync(scratchCollection);

            Assert.Equal(
                [
                    "single-point-at-the-point", "array-infinity-and-five-kilometres",
                    "array-nan-and-five-kilometres", "array-out-of-range-and-five-kilometres"
                ],
                matchedDocuments.Select(document => document["name"].AsString));
            Assert.All(matchedDocuments.Skip(1),
                arrayDocument => Assert.InRange(NearestDistanceOfArrayDocument(arrayDocument), 4_900, 5_100));
        }
        finally
        {
            await DropScratchCollectionAsync(scratchCollection);
        }
    }

    private static async Task<List<BsonDocument>> RunNearStagesWithinTenKilometresAsync(
        IMongoCollection<BsonDocument> scratchCollection)
    {
        var nearStages = NearDistanceStages.Create(PositionPath,
            new NearGeospatialFilter("Locations.Position", SearchPoint, null, 10_000));
        var sortByDistanceThenName = new BsonDocument("$sort", new BsonDocument
        {
            { nearStages.DistanceFieldPath, 1 },
            { "name", 1 }
        });
        var pipelineStages = nearStages.Stages.Append(sortByDistanceThenName).ToList();

        return await scratchCollection
            .Aggregate<BsonDocument>(pipelineStages, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    private static double NearestDistanceOfArrayDocument(BsonDocument matchedDocument)
    {
        var locations = matchedDocument["attributes"]["locations"].AsBsonArray;
        return locations[0]["attributes"]["position_distance"].AsDouble;
    }

    private static Task DropScratchCollectionAsync(IMongoCollection<BsonDocument> scratchCollection) =>
        scratchCollection.Database.DropCollectionAsync(scratchCollection.CollectionNamespace.CollectionName,
            TestContext.Current.CancellationToken);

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
