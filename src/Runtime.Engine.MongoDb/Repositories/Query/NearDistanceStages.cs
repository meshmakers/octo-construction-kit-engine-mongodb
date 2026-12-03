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

        var pointLatitude = DegreesToRadians(nearFilter.Point.Coordinates.Latitude);
        var pointLongitude = DegreesToRadians(nearFilter.Point.Coordinates.Longitude);
        var nearestDistanceInMetres = NearestDistanceInMetres($"${attributePath}", pointLatitude, pointLongitude);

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
            new("$addFields", new BsonDocument(distanceFieldPath, nearestDistanceInMetres)),
            new("$match", new BsonDocument(distanceFieldPath, distanceRange))
        };

        return new NearDistanceStages(stages, distanceFieldPath);
    }

    /// <summary>
    ///     A path through a record array resolves to an array of positions, as for <c>$geoNear</c> on a multikey
    ///     index; the distance is that of the nearest point, the distance <c>$geoNear</c> reports. A position that is no
    ///     point with valid coordinates is ignored; a target without any gives no distance (null) and is dropped
    ///     instead of failing the aggregation.
    /// </summary>
    private static BsonDocument NearestDistanceInMetres(string attributeValuePath, double pointLatitude,
        double pointLongitude)
    {
        var positionsAsArray = new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$isArray", attributeValuePath),
            attributeValuePath,
            new BsonArray { attributeValuePath }
        });

        var distanceOfOnePosition = new BsonDocument("$cond", new BsonArray
        {
            IsPointWithNumericCoordinates("$$position"),
            DistanceInMetres("$$position.coordinates", pointLatitude, pointLongitude),
            BsonNull.Value
        });

        var distancesOfAllPositions = new BsonDocument("$map", new BsonDocument
        {
            { "input", positionsAsArray },
            { "as", "position" },
            { "in", distanceOfOnePosition }
        });

        return new BsonDocument("$min", distancesOfAllPositions);
    }

    /// <summary>
    ///     True for a point whose longitude lies in [-180, 180] and latitude in [-90, 90]. The range also rejects NaN
    ///     and the infinities, which <c>$sin</c> and <c>$cos</c> refuse or turn into a distance below every range.
    /// </summary>
    private static BsonDocument IsPointWithNumericCoordinates(string positionVariable)
    {
        var coordinatesPath = positionVariable + ".coordinates";
        var coordinatesOrEmpty = new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$isArray", coordinatesPath),
            coordinatesPath,
            new BsonArray()
        });
        var longitude = new BsonDocument("$arrayElemAt", new BsonArray { coordinatesOrEmpty, 0 });
        var latitude = new BsonDocument("$arrayElemAt", new BsonArray { coordinatesOrEmpty, 1 });

        return new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { positionVariable + ".type", "Point" }),
            IsNumberWithin(longitude, 180),
            IsNumberWithin(latitude, 90)
        });
    }

    private static BsonDocument IsNumberWithin(BsonDocument coordinate, double maximumMagnitude) =>
        new("$and", new BsonArray
        {
            new BsonDocument("$isNumber", coordinate),
            new BsonDocument("$gte", new BsonArray { coordinate, -maximumMagnitude }),
            new BsonDocument("$lte", new BsonArray { coordinate, maximumMagnitude })
        });

    private static BsonDocument DistanceInMetres(string coordinatesPath, double pointLatitude, double pointLongitude)
    {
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

        return new BsonDocument("$multiply", new BsonArray
        {
            2 * EarthRadiusInMetres,
            new BsonDocument("$asin", new BsonDocument("$sqrt", new BsonDocument("$min", new BsonArray { 1, haversine })))
        });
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
