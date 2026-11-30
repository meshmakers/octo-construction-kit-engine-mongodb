using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Invariant: once the unique association index exists, no write path can store a second active copy of an
///     association (origin, role, target); archived copies stay possible. The index is built by the normal index
///     update only in a tenant without duplicates; duplicates are removed only by the explicit, idempotent
///     deduplication, which keeps one copy per association and logs counts per role.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class AssociationUniqueIndexTests(ImportTestCkModelFixture fixture)
{
    private static readonly RtCkId<CkAssociationRoleId> ReferencesRoleId = new("Test/References");

    [Fact]
    public async Task IndexUpdate_OfATenantWithoutDuplicates_BuildsTheUniqueIndex_WithTheUniqueNotDeletedFilter()
    {
        await fixture.ClearCollectionAsync();
        await UpdateIndexesAsync();

        var index = Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));
        Assert.Equal(RtAssociationUniqueIndex.IndexName, index["name"].AsString);
        Assert.Equal(
            new BsonDocument
            {
                { "originRtId", 1 }, { "originCkTypeId", 1 }, { "associationRoleId", 1 }, { "targetRtId", 1 },
                { "targetCkTypeId", 1 }
            },
            index["key"].AsBsonDocument);
        // The same operator as the CK UniqueNotDeleted index: {rtState: {$in: [null, 0]}}.
        Assert.Equal(
            new BsonDocument("rtState", new BsonDocument("$in", new BsonArray { BsonNull.Value, 0 })),
            index["partialFilterExpression"].AsBsonDocument);
    }

    [Fact]
    public async Task UniqueIndex_RejectsASecondActiveCopy_AndAcceptsAnArchivedCopy()
    {
        var (_, origin, target) = await SeedReferenceAsync();
        await UpdateIndexesAsync();

        var activeCopy = await AssociationRawMongo.TryInsertCopyWithStateAsync(fixture, origin, target,
            ReferencesRoleId, (int)RtState.Active);
        Assert.NotNull(activeCopy);
        Assert.Equal(ServerErrorCategory.DuplicateKey, activeCopy.WriteError.Category);

        var archivedCopy = await AssociationRawMongo.TryInsertCopyWithStateAsync(fixture, origin, target,
            ReferencesRoleId, (int)RtState.Archived);
        Assert.Null(archivedCopy);
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task UniqueIndex_SurvivesASecondIndexUpdate()
    {
        await fixture.ClearCollectionAsync();

        await UpdateIndexesAsync();

        var index = Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));
        Assert.Equal(RtAssociationUniqueIndex.IndexName, index["name"].AsString);
    }

    [Fact]
    public async Task IndexUpdate_OfATenantWithDuplicates_SkipsTheIndex_AndRemovesNothing()
    {
        var (_, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 1);

        await UpdateIndexesAsync();

        Assert.Empty(await AssociationRawMongo.UniqueIndexesAsync(fixture));
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task EnsureIndex_WithDuplicates_WarnsWithTenantAndCounts()
    {
        var (_, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 2);
        using var logs = new CapturingLoggerProvider();
        var tenantId = fixture.GetSystemContext().TenantId;

        var state = await RtAssociationUniqueIndex.EnsureAsync(await AssociationRawMongo.OpenTypedAsync(fixture),
            tenantId, logs.CreateLogger("test"), TestContext.Current.CancellationToken);

        Assert.Equal(RtAssociationUniqueIndexState.SkippedDuplicates, state);
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"tenant '{tenantId}'", warning.Message);
        Assert.Contains("1 association(s) are stored more than once (2 surplus document(s))", warning.Message);
    }

    [Fact]
    public async Task Deduplicate_KeepsOneCopyPerAssociation_BuildsTheIndex_AndIsIdempotent()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        var secondTarget = new RtEntityId(TestCkIds.RtCkCustomerTypeId,
            await InsertCustomerAsync(repository, "Second-Target"));
        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, secondTarget, ReferencesRoleId));
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, target, ReferencesRoleId, 2);
        await AssociationRawMongo.PlantCopiesAsync(fixture, origin, secondTarget, ReferencesRoleId, 1);
        var totalBefore = await AssociationRawMongo.CountAllAsync(fixture);

        var dryRun = await DeduplicateAsync(dryRun: true);
        Assert.True(dryRun.DryRun);
        Assert.Equal(2, dryRun.DuplicateGroups);
        Assert.Equal(0, dryRun.RemovedDocuments);
        Assert.Equal(3, Assert.Single(dryRun.SurplusPerRole).Value);
        Assert.Equal(RtAssociationUniqueIndexState.SkippedDuplicates, dryRun.IndexState);
        Assert.Equal(totalBefore, await AssociationRawMongo.CountAllAsync(fixture));

        var run = await DeduplicateAsync(dryRun: false);
        Assert.Equal(2, run.DuplicateGroups);
        Assert.Equal(3, run.RemovedDocuments);
        Assert.Equal(RtAssociationUniqueIndexState.Created, run.IndexState);
        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, secondTarget, ReferencesRoleId));
        Assert.Equal(totalBefore - 3, await AssociationRawMongo.CountAllAsync(fixture));
        Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));

        var again = await DeduplicateAsync(dryRun: false);
        Assert.Equal(0, again.DuplicateGroups);
        Assert.Equal(0, again.RemovedDocuments);
        Assert.Equal(RtAssociationUniqueIndexState.Present, again.IndexState);
        Assert.Equal(totalBefore - 3, await AssociationRawMongo.CountAllAsync(fixture));
    }

    [Fact]
    public async Task Deduplicate_LeavesArchivedCopies()
    {
        var (_, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.DropUniqueIndexesAsync(fixture);
        Assert.Null(await AssociationRawMongo.TryInsertCopyWithStateAsync(fixture, origin, target, ReferencesRoleId,
            (int)RtState.Archived));

        var run = await DeduplicateAsync(dryRun: false);

        Assert.Equal(0, run.RemovedDocuments);
        Assert.Equal(RtAssociationUniqueIndexState.Created, run.IndexState);
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task InsertOnlyBulkImport_OfAStoredAssociation_AddsNoCopy()
    {
        var (repository, origin, target) = await SeedReferenceAsync();

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var edge = repository.CreateTransientRtAssociation(origin, ReferencesRoleId, target);
            await repository.BulkRtAssociationsAsync(session, [edge],
                new BulkOperationOptions { InsertStrategy = BulkInsertStrategies.InsertOnly });
            await session.CommitTransactionAsync();
        }

        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
    }

    private async Task<RtAssociationDeduplicationResult> DeduplicateAsync(bool dryRun)
    {
        var systemContext = fixture.GetSystemContext();
        using var adminSession = await systemContext.GetAdminSessionAsync();
        return await systemContext.DeduplicateRtAssociationsAsync(adminSession, dryRun,
            TestContext.Current.CancellationToken);
    }

    private async Task UpdateIndexesAsync()
    {
        var systemContext = fixture.GetSystemContext();
        using var adminSession = await systemContext.GetAdminSessionAsync();
        await systemContext.UpdateIndexesAsync(adminSession);
    }

    private async Task<(ITenantRepository Repository, RtEntityId Origin, RtEntityId Target)> SeedReferenceAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var origin = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Origin"));
        var target = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Target"));
        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, target, ReferencesRoleId));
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
