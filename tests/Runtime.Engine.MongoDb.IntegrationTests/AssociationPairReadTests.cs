using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The pair overload of the MongoDB data source (association records by origin, target and role): only the
///     requested pairs are returned, every stored copy of a pair is returned, and archived records are returned
///     whether or not the global filter includes them (the current behaviour, pinned here; the local data source
///     excludes them unless included).
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class AssociationPairReadTests(ImportTestCkModelFixture fixture)
{
    private static readonly RtCkId<CkAssociationRoleId> ReferencesRoleId = new("Test/References");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pairs_ReturnOnlyTheRequestedPairs(bool includeArchived)
    {
        var (repository, origin, target1, target2) = await SeedTwoPairsAsync();
        var requested = new RtOriginTargetPair(origin, target1, ReferencesRoleId);

        var result = await ReadAsync(repository, includeArchived, requested);

        var record = Assert.Single(result);
        Assert.Equal(origin.RtId, record.OriginRtId);
        Assert.Equal(target1.RtId, record.TargetRtId);
        Assert.Equal(ReferencesRoleId, record.AssociationRoleId);
        Assert.DoesNotContain(result, a => a.TargetRtId == target2.RtId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairStoredTwice_ReturnsEveryCopy(bool includeArchived)
    {
        var (repository, origin, target1, _) = await SeedTwoPairsAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target1, ReferencesRoleId, 1);
        var storedIds = await AssociationRawMongo.IdsAsync(fixture, origin, target1, ReferencesRoleId);
        Assert.Equal(2, storedIds.Count);

        var requested = new RtOriginTargetPair(origin, target1, ReferencesRoleId);
        var result = await ReadAsync(repository, includeArchived, requested);

        Assert.Equal(storedIds.Order(), result.Select(a => a.AssociationId.ToString()).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivedRecords_AreReturned_WhetherOrNotIncluded(bool includeArchived)
    {
        var (repository, origin, target1, target2) = await SeedTwoPairsAsync();
        await AssociationRawMongo.SetStateAsync(fixture, origin, target1, ReferencesRoleId, (int)RtState.Archived);

        var result = await ReadAsync(repository, includeArchived,
            new RtOriginTargetPair(origin, target1, ReferencesRoleId),
            new RtOriginTargetPair(origin, target2, ReferencesRoleId));

        Assert.Equal(2, result.Count);
        Assert.Contains(result, a => a.TargetRtId == target1.RtId && a.RtState == RtState.Archived);
        Assert.Contains(result, a => a.TargetRtId == target2.RtId && a.RtState != RtState.Archived);
    }

    private static async Task<IReadOnlyList<RtAssociation>> ReadAsync(ITenantRepository repository,
        bool includeArchived, params RtOriginTargetPair[] pairs)
    {
        var dataSource = ((TenantRepository)repository).DataSource;
        using var session = await repository.GetSessionAsync();
        return await dataSource.GetRtAssociationsAsync(session, pairs,
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Any).Global(includeArchived));
    }

    // One origin with two targets: pair 1 (origin -> target 1) and pair 2 (origin -> target 2), same role.
    private async Task<(ITenantRepository Repository, RtEntityId Origin, RtEntityId Target1, RtEntityId Target2)>
        SeedTwoPairsAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var origin = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Origin"));
        var target1 = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Target1"));
        var target2 = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Target2"));

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(),
        [
            AssociationUpdateInfo.CreateInsert(origin, target1, ReferencesRoleId),
            AssociationUpdateInfo.CreateInsert(origin, target2, ReferencesRoleId)
        ], operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());

        return (repository, origin, target1, target2);
    }

    private static async Task<OctoObjectId> InsertCustomerAsync(ITenantRepository repository, string name)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var customer = await repository.CreateTransientRtEntityAsync<RtCustomer>();
        customer.RtId = OctoObjectId.GenerateNewId();
        customer.Name = new RtContactNameRecord { LastName = name };
        await repository.InsertOneRtEntityAsync(session, customer);
        await session.CommitTransactionAsync();
        return customer.RtId;
    }
}
