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
///     A nested direct-association connection with a near filter returns and counts what the top-level near query
///     returns for the same targets: only targets with a position, at least minDistance and at most maxDistance
///     metres from the point, nearest first unless the caller sorts. The data is written in the transaction of the
///     test and never committed.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class NestedAssociationNearFilterTests(ImportTestCkModelFixture fixture)
{
    private const string AtThePoint = "a-at-the-point";
    private const string FiveKilometres = "b-five-kilometres";
    private const string FiftyKilometres = "c-fifty-kilometres";
    private const string WithoutPosition = "d-without-position";
    private const string OneKilometreNotAssociated = "e-one-kilometre-not-associated";

    private static readonly Point SearchPoint = new(new Position(47.8, 13.0));

    private static readonly RtCkId<CkAssociationRoleId> ReferencesRoleId = new("Test/References");

    public static TheoryData<double?, double?, string[]> DistanceShapes => new()
    {
        { null, 10_000, [AtThePoint, FiveKilometres] },
        { 10_000, null, [FiftyKilometres] },
        { 1_000, 100_000, [FiveKilometres, FiftyKilometres] },
        { null, null, [AtThePoint, FiveKilometres, FiftyKilometres] }
    };

    [Theory]
    [MemberData(nameof(DistanceShapes))]
    public async Task NearFilter_ReturnsTheTargetsInRange_NearestFirst_LikeTheTopLevelQuery(double? minDistance,
        double? maxDistance, string[] expectedNames)
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var positionCollection = TestPositionCollection(repository);
        var geoIndexName = await positionCollection.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("attributes.geoPosition", "2dsphere")),
            cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            var (nestedNames, nestedTotal, topLevelNamesOfTheTargets) =
                await QueryNestedAndTopLevelAsync(repository, minDistance, maxDistance);

            Assert.Equal(expectedNames, nestedNames);
            Assert.Equal(expectedNames.Length, nestedTotal);
            Assert.Equal(topLevelNamesOfTheTargets, nestedNames);
        }
        finally
        {
            await positionCollection.Indexes.DropOneAsync(geoIndexName, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [MemberData(nameof(DistanceShapes))]
    public async Task NearFilter_PageAndCountOnly_ReportTheTotalOfTheFilteredTargets(double? minDistance,
        double? maxDistance, string[] expectedNames)
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var seeded = await SeedAsync(repository, session);

        var secondPage = await repository.GetRtAssociationTargetsAsync(session, seeded.OriginRtId,
            TestCkIds.RtCkCustomerTypeId, ReferencesRoleId, TestCkIds.RtCkTestPositionTypeId,
            GraphDirections.Outbound, null, NearOptions(minDistance, maxDistance), 1, 1);
        var countOnly = await repository.GetRtAssociationTargetsAsync(session, seeded.OriginRtId,
            TestCkIds.RtCkCustomerTypeId, ReferencesRoleId, TestCkIds.RtCkTestPositionTypeId,
            GraphDirections.Outbound, null, NearOptions(minDistance, maxDistance), null, 0);

        Assert.Equal(expectedNames.Length, secondPage.TotalCount);
        Assert.Equal(expectedNames.Skip(1).Take(1),
            secondPage.Items.Select(entity => entity.GetAttributeStringValue("Name")));
        Assert.Equal(expectedNames.Length, countOnly.TotalCount);
        Assert.Empty(countOnly.Items);
    }

    [Fact]
    public async Task NearFilter_WithACallerSort_ReturnsTheTargetsInRangeInTheCallerOrder()
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var seeded = await SeedAsync(repository, session);
        var options = NearOptions(null, 100_000).SortOrder("Name", SortOrders.Descending);

        var nested = await repository.GetRtAssociationTargetsAsync(session, seeded.OriginRtId,
            TestCkIds.RtCkCustomerTypeId, ReferencesRoleId, TestCkIds.RtCkTestPositionTypeId,
            GraphDirections.Outbound, null, options, 0, 10);

        Assert.Equal([FiftyKilometres, FiveKilometres, AtThePoint],
            nested.Items.Select(entity => entity.GetAttributeStringValue("Name")));
        Assert.Equal(3, nested.TotalCount);
    }

    private static RtEntityQueryOptions NearOptions(double? minDistance, double? maxDistance) =>
        RtEntityQueryOptions.Create().NearGeospatialFilter("GeoPosition", SearchPoint, minDistance, maxDistance);

    /// <summary>
    ///     Runs in its own session, which ends before the caller drops the 2dsphere index the top-level
    ///     <c>$geoNear</c> needs.
    /// </summary>
    private static async Task<(List<string> NestedNames, long NestedTotal, List<string> TopLevelNamesOfTheTargets)>
        QueryNestedAndTopLevelAsync(ITenantRepository repository, double? minDistance, double? maxDistance)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var seeded = await SeedAsync(repository, session);

        var nested = await repository.GetRtAssociationTargetsAsync(session, seeded.OriginRtId,
            TestCkIds.RtCkCustomerTypeId, ReferencesRoleId, TestCkIds.RtCkTestPositionTypeId,
            GraphDirections.Outbound, null, NearOptions(minDistance, maxDistance));
        var topLevel = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkTestPositionTypeId,
            NearOptions(minDistance, maxDistance));
        await session.AbortTransactionAsync();

        var associatedRtIds = seeded.AssociatedRtIds.ToHashSet();
        var topLevelNamesOfTheTargets = topLevel.Items
            .Where(entity => associatedRtIds.Contains(entity.RtId))
            .Select(entity => entity.GetAttributeStringValue("Name"))
            .ToList();
        var nestedNames = nested.Items.Select(entity => entity.GetAttributeStringValue("Name")).ToList();
        return (nestedNames, nested.TotalCount, topLevelNamesOfTheTargets);
    }

    private static IMongoCollection<BsonDocument> TestPositionCollection(ITenantRepository repository)
    {
        var typedCollection = ((TenantRepository)repository).DataSource
            .GetRtDatabaseCollectionByTypeId<RtEntity>(TestCkIds.RtCkTestPositionTypeId)
            .GetMongoCollection();
        return typedCollection.Database.GetCollection<BsonDocument>(
            typedCollection.CollectionNamespace.CollectionName);
    }

    private static async Task<(OctoObjectId OriginRtId, IReadOnlyList<OctoObjectId> AssociatedRtIds)> SeedAsync(
        ITenantRepository repository, IOctoSession session)
    {
        var origin = await repository.CreateTransientRtEntityAsync<RtCustomer>();
        origin.RtId = OctoObjectId.GenerateNewId();
        origin.Name = new RtContactNameRecord { LastName = "near-filter-origin" };
        await repository.InsertOneRtEntityAsync(session, origin);

        var associatedRtIds = new List<OctoObjectId>
        {
            await InsertPositionAsync(repository, session, FiftyKilometres, new Position(48.25, 13.0)),
            await InsertPositionAsync(repository, session, AtThePoint, new Position(47.8, 13.0)),
            await InsertPositionAsync(repository, session, FiveKilometres, new Position(47.845, 13.0)),
            await InsertTargetWhosePositionWasRemovedAsync(repository, session)
        };
        await InsertPositionAsync(repository, session, OneKilometreNotAssociated, new Position(47.809, 13.0));

        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(),
            associatedRtIds.Select(targetRtId => AssociationUpdateInfo.CreateInsert(
                new RtEntityId(TestCkIds.RtCkCustomerTypeId, origin.RtId),
                new RtEntityId(TestCkIds.RtCkTestPositionTypeId, targetRtId),
                ReferencesRoleId)).ToList(),
            operationResult);
        Assert.False(operationResult.HasErrors);

        return (origin.RtId, associatedRtIds);
    }

    private static async Task<OctoObjectId> InsertPositionAsync(ITenantRepository repository,
        IOctoSession session, string name, Position position)
    {
        var testPosition = await repository.CreateTransientRtEntityAsync<RtTestPosition>();
        testPosition.RtId = OctoObjectId.GenerateNewId();
        testPosition.Name = name;
        testPosition.GeoPosition = new Point(position);

        await repository.InsertOneRtEntityAsync(session, testPosition);
        return testPosition.RtId;
    }

    /// <summary>
    ///     GeoPosition is mandatory in the test model, so the repository refuses a target without one; a stored
    ///     document can still lack it (written before the attribute became mandatory), so it is removed in the store.
    /// </summary>
    private static async Task<OctoObjectId> InsertTargetWhosePositionWasRemovedAsync(ITenantRepository repository,
        IOctoSession session)
    {
        var targetRtId = await InsertPositionAsync(repository, session, WithoutPosition, new Position(47.8, 13.0));
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
        var updateResult = await TestPositionCollection(repository).UpdateOneAsync(sessionHandle,
            new BsonDocument("_id", targetRtId.ToObjectId()),
            new BsonDocument("$unset", new BsonDocument("attributes.geoPosition", "")));
        Assert.Equal(1, updateResult.ModifiedCount);
        return targetRtId;
    }
}
