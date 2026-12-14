using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.Repositories;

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

    // Target of the association written after the graph rule engine's read (no association in the model).
    private static readonly OctoObjectId LateMeasuringPointId = new("66803ecf4aa85720dda96ab3");

    private static readonly RtEntityId LateMeasuringPoint =
        new(TestCkIds.RtCkMeasuringPointTypeId, LateMeasuringPointId);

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
          - rtId: {{LateMeasuringPointId}}
            ckTypeId: Test/MeasuringPoint
            attributes:
              - id: Test/Name
                value: MP-ArchiveDelete-Late
              - id: Test/CounterNumber
                value: C-ArchiveDelete-Late
              - id: Test/CounterReading
                value: 2.5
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

    /// <summary>
    ///     AB#10866, the race of the review thread on PR #433: without a transaction another writer stores an association
    ///     of the deleted entity after the graph rule engine read its associations, so it is not in the rule engine's
    ///     delete list. The delete removes it all the same; before, an archive delete archived it and an erase kept it
    ///     active. The late association is written through a second session in
    ///     <see cref="BulkRtMutationOptions.BeforeApplyAsync" /> (after the rule engines, before any write):
    ///     deterministic, no timing. Deleting the late target must not touch the Customer -> MeasuringPoint edge.
    /// </summary>
    [Theory]
    [InlineData(DeleteStrategies.Archive, true)]
    [InlineData(DeleteStrategies.Archive, false)]
    [InlineData(DeleteStrategies.Erase, true)]
    [InlineData(DeleteStrategies.Erase, false)]
    public async Task Delete_RemovesAnAssociationWrittenAfterTheRuleEngineRead(DeleteStrategies strategy,
        bool deletedIsOrigin)
    {
        var repository = await SeedAsync();
        var dataSource = ((TenantRepository)repository).DataSource;
        var deleted = deletedIsOrigin ? Customer : LateMeasuringPoint;
        long lateWritten = -1;

        var options = new BulkRtMutationOptions
        {
            DeleteStrategy = strategy,
            BeforeApplyAsync = async () =>
            {
                using var otherWriter = await repository.GetSessionAsync();
                await dataSource.RtAssociations.InsertManyAsync(otherWriter,
                [
                    dataSource.CreateTransientRtAssociation(Customer, TestCkIds.RtCkCustomerMeasuringPointRoleId,
                        LateMeasuringPoint)
                ]);
                lateWritten = await LateRawCountAsync();
            }
        };

        using (var session = await repository.GetSessionAsync())
        {
            // No transaction: the case of the review thread (a transaction reads one snapshot, see runtime-semantics).
            await fixture.GetService<IBulkRtMutation>().ApplyChangesAsync(session, dataSource,
                fixture.GetService<ICkCacheService>(), [EntityUpdateInfo<RtEntity>.CreateDelete(deleted)], [],
                options);
        }

        var lateLeft = await LateRawCountAsync();
        var seededLeft = await RawCountAsync();
        var seededExpected = deletedIsOrigin ? 0 : 1;
        Assert.True(lateWritten == 1 && lateLeft == 0 && seededLeft == seededExpected,
            $"{strategy}/{(deletedIsOrigin ? "origin" : "target")}: late edge written={lateWritten}, " +
            $"late edge left={lateLeft}, seeded edge left={seededLeft} (expected {seededExpected})");
    }

    private async Task<long> LateRawCountAsync() =>
        await AssociationRawMongo.CountAsync(fixture, Customer, LateMeasuringPoint,
            TestCkIds.RtCkCustomerMeasuringPointRoleId);
}
