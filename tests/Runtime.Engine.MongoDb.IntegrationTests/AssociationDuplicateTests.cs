using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Invariant: a revoked association has no remaining copy. An association (origin, role, target) that is stored
///     more than once (written before the unique index existed, or by a raw tool) must be removed completely by one
///     delete, a create of it must answer AssociationAlreadyExists instead of failing with an unhandled exception, and
///     an import must not add a further copy. The copies are planted with raw MongoDB writes, because no repository
///     write path can create them any more.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class AssociationDuplicateTests(ImportTestCkModelFixture fixture)
{
    private static readonly RtCkId<CkAssociationRoleId> ReferencesRoleId = new("Test/References");

    private static readonly OctoObjectId Europe = new("66803ecf4aa85720dda96c97");
    private static readonly OctoObjectId Austria = new("66803ecf4aa85720dda96c98");

    [Fact]
    public async Task Delete_OfADuplicatedAssociation_RemovesEveryCopy()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 1);
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));

        await ApplyAsync(repository, AssociationUpdateInfo.CreateDelete(origin, target, ReferencesRoleId));

        Assert.Equal(0, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task Delete_OfATripledAssociation_RemovesEveryCopy_AlsoWhenTheBatchNamesItTwice()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 2);

        await ApplyAsync(repository, AssociationUpdateInfo.CreateDelete(origin, target, ReferencesRoleId),
            AssociationUpdateInfo.CreateDelete(origin, target, ReferencesRoleId));

        Assert.Equal(0, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task Delete_OfADuplicatedAssociation_LeavesOtherAssociationsOfTheOrigin()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        var otherTarget = new RtEntityId(TestCkIds.RtCkCustomerTypeId,
            await InsertCustomerAsync(repository, "Other-Target"));
        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, otherTarget, ReferencesRoleId));
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 1);

        await ApplyAsync(repository, AssociationUpdateInfo.CreateDelete(origin, target, ReferencesRoleId));

        Assert.Equal(0, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, otherTarget, ReferencesRoleId));
    }

    [Fact]
    public async Task Create_OfADuplicatedAssociation_AnswersAssociationAlreadyExists()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 1);

        var exception = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId)));

        Assert.Contains(exception.OperationResult.Messages, m => m.MessageNumber == AssociationAlreadyExistsNumber);
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task Create_OfAnExistingAssociation_AnswersAssociationAlreadyExists()
    {
        var (repository, origin, target) = await SeedReferenceAsync();

        var exception = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId)));

        Assert.Contains(exception.OperationResult.Messages, m => m.MessageNumber == AssociationAlreadyExistsNumber);
        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task Create_NamedTwiceInOneBatch_StoresOneCopy()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var origin = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Origin"));
        var target = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Target"));

        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId),
            AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId));

        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task InsertImport_NamingAnAssociationTwice_StoresOneCopy()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        await repository.GetCkTypeGraphAsync(TestCkIds.RtCkCountryTypeId);

        await fixture.GetService<IImportRtModelCommand>()
            .ImportTextAsync(repository, CountryModelWithParentTwice, ImportStrategy.Insert);

        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture,
            new RtEntityId(TestCkIds.RtCkCountryTypeId, Austria),
            new RtEntityId(TestCkIds.RtCkContinentTypeId, Europe),
            new RtCkId<CkAssociationRoleId>("System/ParentChild")));
    }

    private const int AssociationAlreadyExistsNumber = 16;

    private static readonly string CountryModelWithParentTwice = $$"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - Test-1.0.0
        entities:
          - rtId: {{Europe}}
            ckTypeId: Test/Continent
            attributes:
              - id: Test/Name
                value: Europe
          - rtId: {{Austria}}
            ckTypeId: Test/Country
            attributes:
              - id: Test/Name
                value: Austria
              - id: Test/ISOCode
                value: AT
            associations:
              - roleId: System/ParentChild
                targetRtId: {{Europe}}
                targetCkTypeId: Test/Continent
              - roleId: System/ParentChild
                targetRtId: {{Europe}}
                targetCkTypeId: Test/Continent
        """;

    private async Task<(ITenantRepository Repository, RtEntityId Origin, RtEntityId Target)> SeedReferenceAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var origin = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Origin"));
        var target = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Target"));
        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId));
        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
        return (repository, origin, target);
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

    private static async Task ApplyAsync(ITenantRepository repository, params AssociationUpdateInfo[] updates)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(), updates.ToList(),
            operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
    }
}
