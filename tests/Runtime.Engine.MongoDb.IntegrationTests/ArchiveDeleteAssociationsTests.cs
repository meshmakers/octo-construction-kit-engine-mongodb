using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Contract: what happens to the associations of an entity that is deleted through
///     <c>ApplyChangesAsync</c> with <see cref="DeleteStrategies.Archive" /> (the default) or
///     <see cref="DeleteStrategies.Erase" />. Archive keeps the entity with <see cref="RtState.Archived" /> and removes
///     its associations; Erase removes both. No association record is left, neither for an <c>includeArchived</c>
///     reader nor in the raw collection.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class ArchiveDeleteAssociationsTests(ImportTestCkModelFixture fixture)
{
    private static readonly OctoObjectId CustomerId = new("66803ecf4aa85720dda96ab1");
    private static readonly OctoObjectId MeasuringPointId = new("66803ecf4aa85720dda96ab2");

    private static readonly RtEntityId Customer = new(TestCkIds.RtCkCustomerTypeId, CustomerId);
    private static readonly RtEntityId MeasuringPoint = new(TestCkIds.RtCkMeasuringPointTypeId, MeasuringPointId);

    private static string Model() => $$"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - Test-1.0.0
        entities:
          - rtId: {{MeasuringPointId}}
            ckTypeId: Test/MeasuringPoint
            attributes:
              - id: Test/Name
                value: MP-ArchiveDelete
              - id: Test/CounterNumber
                value: C-ArchiveDelete
              - id: Test/CounterReading
                value: 1.5
          - rtId: {{CustomerId}}
            ckTypeId: Test/Customer
            attributes:
              - id: Test/Contacts.Name
                value:
                  ckRecordId: Test/ContactName
                  attributes:
                    - id: Test/Contacts.LastName
                      value: Customer ArchiveDelete
            associations:
              - roleId: Test/CustomerMeasuringPoint
                targetRtId: {{MeasuringPointId}}
                targetCkTypeId: Test/MeasuringPoint
        """;

    private async Task<ITenantRepository> SeedAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        await repository.GetCkTypeGraphAsync(TestCkIds.RtCkCustomerTypeId);
        await fixture.GetService<IImportRtModelCommand>().ImportTextAsync(repository, Model(), ImportStrategy.Insert);
        Assert.Equal(1, await RawCountAsync());
        Assert.Equal(1, await ReadAsync(repository, Customer, GraphDirections.Outbound, includeArchived: false));
        return repository;
    }

    private static async Task DeleteAsync(ITenantRepository repository, RtEntityId entity, DeleteStrategies strategy)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = new OperationResult();
        await repository.ApplyChangesAsync(session, [EntityUpdateInfo<RtEntity>.CreateDelete(entity)],
            new DeleteOptions { Strategy = strategy }, result);
        Assert.False(result.HasErrors);
        await session.CommitTransactionAsync();
    }

    // Non-pair read path: GetRtAssociationsAsync(session, RtEntityId, options) -> RepositoryDataSource filter.
    private static async Task<int> ReadAsync(ITenantRepository repository, RtEntityId entity,
        GraphDirections direction, bool includeArchived)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var options = RtAssociationExtendedQueryOptions.Create(direction, TestCkIds.RtCkCustomerMeasuringPointRoleId);
        if (includeArchived)
        {
            options = (RtAssociationExtendedQueryOptions)options.Global(true);
        }

        var edges = await repository.GetRtAssociationsAsync(session, entity, options);
        return edges.Items.Count();
    }

    private async Task<long> RawCountAsync() =>
        await AssociationRawMongo.CountAsync(fixture, Customer, MeasuringPoint,
            TestCkIds.RtCkCustomerMeasuringPointRoleId);

    [Fact]
    public async Task ArchiveDeleteOfOrigin_ArchivesEntityAndRemovesAssociationRecord()
    {
        var repository = await SeedAsync();

        await DeleteAsync(repository, Customer, DeleteStrategies.Archive);

        using (var session = await repository.GetSessionAsync())
        {
            var customer = await repository.GetRtEntityByRtIdAsync(session, Customer);
            Assert.NotNull(customer);
            Assert.Equal(RtState.Archived, customer.RtState);
        }

        var outboundArchived = await ReadAsync(repository, Customer, GraphDirections.Outbound, includeArchived: true);
        var inboundArchived = await ReadAsync(repository, MeasuringPoint, GraphDirections.Inbound,
            includeArchived: true);
        var raw = await RawCountAsync();
        Assert.True(outboundArchived == 0 && inboundArchived == 0 && raw == 0,
            $"archive/origin: outbound(includeArchived)={outboundArchived}, " +
            $"inbound(includeArchived)={inboundArchived}, raw documents={raw}");
    }

    [Fact]
    public async Task ArchiveDeleteOfTarget_ArchivesEntityAndRemovesAssociationRecord()
    {
        var repository = await SeedAsync();

        await DeleteAsync(repository, MeasuringPoint, DeleteStrategies.Archive);

        using (var session = await repository.GetSessionAsync())
        {
            var measuringPoint = await repository.GetRtEntityByRtIdAsync(session, MeasuringPoint);
            Assert.NotNull(measuringPoint);
            Assert.Equal(RtState.Archived, measuringPoint.RtState);
        }

        var outboundArchived = await ReadAsync(repository, Customer, GraphDirections.Outbound, includeArchived: true);
        var inboundArchived = await ReadAsync(repository, MeasuringPoint, GraphDirections.Inbound,
            includeArchived: true);
        var raw = await RawCountAsync();
        Assert.True(outboundArchived == 0 && inboundArchived == 0 && raw == 0,
            $"archive/target: outbound(includeArchived)={outboundArchived}, " +
            $"inbound(includeArchived)={inboundArchived}, raw documents={raw}");
    }

    [Fact]
    public async Task EraseDeleteOfOrigin_RemovesEntityAndAssociationRecord()
    {
        var repository = await SeedAsync();

        await DeleteAsync(repository, Customer, DeleteStrategies.Erase);

        using (var session = await repository.GetSessionAsync())
        {
            Assert.Null(await repository.GetRtEntityByRtIdAsync(session, Customer));
        }

        var outboundArchived = await ReadAsync(repository, Customer, GraphDirections.Outbound, includeArchived: true);
        var raw = await RawCountAsync();
        Assert.True(outboundArchived == 0 && raw == 0,
            $"erase/origin: outbound(includeArchived)={outboundArchived}, raw documents={raw}");
    }
}
