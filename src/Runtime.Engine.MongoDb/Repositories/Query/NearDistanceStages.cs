using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

using MongoDB.Bson;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

/// <summary>
///     A near filter as plain stages that may run at any position of a pipeline, also inside a <c>$lookup</c>, where
///     <c>$geoNear</c> cannot run per edge. They keep what <c>$geoNear</c> keeps - targets with a point position whose
///     spherical distance lies in [minDistance, maxDistance] metres - and write that distance to the same field
///     <c>$geoNear</c> writes, computed on the sphere <c>$geoNear</c> uses (radius 6378.1 km), so that a sort on it is the
///     nearest-first order of <c>$geoNear</c>.
/// </summary>
internal sealed record NearDistanceStages(IReadOnlyList<BsonDocument> Stages, string DistanceFieldPath)
{
    private const double EarthRadiusInMetres = 6_378_100;

    internal static NearDistanceStages Create(string attributePath, NearGeospatialFilter nearFilter)
    {
        var distanceFieldPath = attributePath + "_distance";
        var coordinatesPath = $"${attributePath}.coordinates";

        var pointLatitude = DegreesToRadians(nearFilter.Point.Coordinates.Latitude);
        var pointLongitude = DegreesToRadians(nearFilter.Point.Coordinates.Longitude);
        var targetLongitude = CoordinateInRadians(coordinatesPath, 0);
        var targetLatitude = CoordinateInRadians(coordinatesPath, 1);

        var haversine = new BsonDocument("$add", new BsonArray
        {
            SquaredSineOfHalf(new BsonDocument("$subtract", new BsonArray { targetLatitude, pointLatitude })),
            new BsonDocument("$multiply", new BsonArray
            {
                Math.Cos(pointLatitude),
                new BsonDocument("$cos", targetLatitude),
                SquaredSineOfHalf(new BsonDocument("$subtract", new BsonArray { targetLongitude, pointLongitude }))
            })
        });

        var distanceInMetres = new BsonDocument("$multiply", new BsonArray
        {
            2 * EarthRadiusInMetres,
            new BsonDocument("$asin", new BsonDocument("$sqrt", new BsonDocument("$min", new BsonArray { 1, haversine })))
        });

        var distanceRange = new BsonDocument("$type", "number");
        if (nearFilter.MinDistance.HasValue)
        {
            distanceRange.Add("$gte", nearFilter.MinDistance.Value);
        }

        if (nearFilter.MaxDistance.HasValue)
        {
            distanceRange.Add("$lte", nearFilter.MaxDistance.Value);
        }

        var stages = new List<BsonDocument>
        {
            new("$match", new BsonDocument($"{attributePath}.type", "Point")),
            new("$addFields", new BsonDocument(distanceFieldPath, distanceInMetres)),
            new("$match", new BsonDocument(distanceFieldPath, distanceRange))
        };

        return new NearDistanceStages(stages, distanceFieldPath);
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180;

    private static BsonDocument CoordinateInRadians(string coordinatesPath, int coordinateIndex) =>
        new("$degreesToRadians",
            new BsonDocument("$arrayElemAt", new BsonArray { coordinatesPath, coordinateIndex }));

    private static BsonDocument SquaredSineOfHalf(BsonValue angleDifference) =>
        new("$pow", new BsonArray
        {
            new BsonDocument("$sin", new BsonDocument("$divide", new BsonArray { angleDifference, 2 })),
            2
        });
}
