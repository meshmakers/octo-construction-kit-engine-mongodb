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
[Collection(ImportTestCkModelIndexCollection.Name)]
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
        Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));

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
        var original = Assert.Single(await AssociationRawMongo.IdsAsync(fixture, origin, target, ReferencesRoleId));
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
        // The oldest copy - the one the repository wrote - is the one kept.
        Assert.Equal(original,
            Assert.Single(await AssociationRawMongo.IdsAsync(fixture, origin, target, ReferencesRoleId)));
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
    public async Task EnsureIndex_UnderItsNameWithAnotherDefinition_RebuildsIt()
    {
        await fixture.ClearCollectionAsync();
        await AssociationRawMongo.DropUniqueIndexesAsync(fixture);
        var collection = await AssociationRawMongo.OpenTypedAsync(fixture);
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<RtAssociation>(
                new BsonDocumentIndexKeysDefinition<RtAssociation>(new BsonDocument("originRtId", 1)),
                new CreateIndexOptions { Name = RtAssociationUniqueIndex.IndexName }),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(await AssociationRawMongo.UniqueIndexesAsync(fixture));

        var state = await RtAssociationUniqueIndex.EnsureAsync(collection, fixture.GetSystemContext().TenantId,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.Equal(RtAssociationUniqueIndexState.Created, state);
        var index = Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));
        Assert.Equal(RtAssociationUniqueIndex.KeyDocument, index["key"].AsBsonDocument);
    }

    [Theory]
    [InlineData(BulkInsertStrategies.InsertOnly)]
    // Upsert behaves the same: the archived copy stays next to the new active one. That an archive / re-import cycle
    // leaves one more archived copy each time is the known limitation tracked as AB#10166.
    [InlineData(BulkInsertStrategies.Upsert)]
    public async Task BulkImport_OfAnAssociationWhoseOnlyCopyIsArchived_StoresAnActiveCopy(
        BulkInsertStrategies strategy)
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await AssociationRawMongo.SetStateAsync(fixture, origin, target, ReferencesRoleId, (int)RtState.Archived);

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var edge = repository.CreateTransientRtAssociation(origin, ReferencesRoleId, target);
            await repository.BulkRtAssociationsAsync(session, [edge],
                new BulkOperationOptions { InsertStrategy = strategy });
            await session.CommitTransactionAsync();
        }

        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
        Assert.Equal(1, await AssociationRawMongo.CountActiveAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task RoleIdMigration_OfAnAssociationAlsoStoredUnderTheNewRoleId_KeepsOneCopy()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await UpdateIndexesAsync();
        var newRoleId = new RtCkId<CkAssociationRoleId>("Test/ReferencesRenamed");
        await AssociationRawMongo.PlantCopyWithFieldAsync(fixture, origin, target, ReferencesRoleId,
            "associationRoleId", newRoleId.SemanticVersionedFullName);
        Assert.Equal(2, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var updated = await repository.UpdateAssociationRoleIdsForMigrationAsync(session, ReferencesRoleId,
                newRoleId);
            await session.CommitTransactionAsync();
            // The old-version copy was removed as a duplicate of its twin, so no document is left to rewrite.
            Assert.Equal(0, updated);
        }

        var stored = Assert.Single(await AssociationRawMongo.DocumentsAsync(fixture, origin, target));
        Assert.Equal(newRoleId.SemanticVersionedFullName, stored["associationRoleId"].AsString);
    }

    [Fact]
    public async Task CkTypeIdMigration_OfAnAssociationAlsoStoredUnderTheNewTypeId_KeepsOneCopy()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await UpdateIndexesAsync();
        var newTypeId = new RtCkId<CkTypeId>("Test/CustomerRenamed");
        // The twin carries the new type id on both ends, as the rewrite of a self-association would leave it.
        await AssociationRawMongo.PlantCopyWithFieldAsync(fixture, origin, target, ReferencesRoleId,
            "originCkTypeId", newTypeId.SemanticVersionedFullName, "targetCkTypeId");

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.UpdateAssociationCkTypeIdsForMigrationAsync(session, TestCkIds.RtCkCustomerTypeId,
                newTypeId);
            await session.CommitTransactionAsync();
        }

        var stored = Assert.Single(await AssociationRawMongo.DocumentsAsync(fixture, origin, target));
        Assert.Equal(newTypeId.SemanticVersionedFullName, stored["originCkTypeId"].AsString);
        Assert.Equal(newTypeId.SemanticVersionedFullName, stored["targetCkTypeId"].AsString);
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

    [Fact]
    public async Task InsertOnlyBulkImport_OfMoreAssociationsThanOneLookupChunk_StoresEachOnce()
    {
        // The existence lookup runs in chunks of 1000 (MongoDbDataSourceCollection.AssociationLookupChunkSize). The
        // stored edge is named last, so only the second chunk can find it.
        var (repository, origin, target) = await SeedReferenceAsync();
        const int newEdges = 1000;

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var edges = Enumerable.Range(0, newEdges)
                .Select(_ => repository.CreateTransientRtAssociation(origin, ReferencesRoleId,
                    new RtEntityId(TestCkIds.RtCkCustomerTypeId, OctoObjectId.GenerateNewId())))
                .Append(repository.CreateTransientRtAssociation(origin, ReferencesRoleId, target))
                .ToList();
            await repository.BulkRtAssociationsAsync(session, edges,
                new BulkOperationOptions { InsertStrategy = BulkInsertStrategies.InsertOnly });
            await session.CommitTransactionAsync();
        }

        Assert.Equal(1, await AssociationRawMongo.CountAsync(fixture, origin, target, ReferencesRoleId));
        Assert.Equal(newEdges + 1, await AssociationRawMongo.CountAllAsync(fixture));
    }

    [Fact]
    public async Task RoleIdMigration_ToTheSameRoleId_RemovesNothing()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await UpdateIndexesAsync();

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.UpdateAssociationRoleIdsForMigrationAsync(session, ReferencesRoleId, ReferencesRoleId);
            await session.CommitTransactionAsync();
        }

        Assert.Equal(1, await AssociationRawMongo.CountActiveAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task CkTypeIdMigration_ToTheSameTypeId_RemovesNothing()
    {
        var (repository, origin, target) = await SeedReferenceAsync();
        await UpdateIndexesAsync();

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.UpdateAssociationCkTypeIdsForMigrationAsync(session, TestCkIds.RtCkCustomerTypeId,
                TestCkIds.RtCkCustomerTypeId);
            await session.CommitTransactionAsync();
        }

        Assert.Equal(1, await AssociationRawMongo.CountActiveAsync(fixture, origin, target, ReferencesRoleId));
    }

    [Fact]
    public async Task ArchiveDelete_OfEntitiesWithAssociations_Succeeds_AndLeavesNoEdgeWithoutEnds()
    {
        // AB#10578: the archive delete of an entity used to mark every edge of it archived before removing the active
        // ones, and that step overwrote the keys of the edges it matched: edges without ends collided on the unique
        // index (duplicate key error) and an already archived edge kept empty keys for good. Since AB#10866 the archive
        // step is gone and the delete removes every stored edge of the entity, active or archived, so no edge without
        // ends and no archived copy is left.
        var (repository, origin, target) = await SeedReferenceAsync();
        var secondTarget = new RtEntityId(TestCkIds.RtCkCustomerTypeId,
            await InsertCustomerAsync(repository, "Second-Target"));
        var other = new RtEntityId(TestCkIds.RtCkCustomerTypeId, await InsertCustomerAsync(repository, "Other"));
        var otherTarget = new RtEntityId(TestCkIds.RtCkCustomerTypeId,
            await InsertCustomerAsync(repository, "Other-Target"));
        await ApplyAsync(repository, AssociationUpdateInfo.CreateInsert(origin, secondTarget, ReferencesRoleId),
            AssociationUpdateInfo.CreateInsert(other, otherTarget, ReferencesRoleId));
        await UpdateIndexesAsync();
        Assert.Single(await AssociationRawMongo.UniqueIndexesAsync(fixture));
        Assert.Null(await AssociationRawMongo.TryInsertCopyWithStateAsync(fixture, origin, target, ReferencesRoleId,
            (int)RtState.Archived));

        // Two active edges and an archived one, then a second archive delete with one edge in the same tenant.
        await ArchiveDeleteAsync(repository, origin);
        await ArchiveDeleteAsync(repository, other);

        Assert.Equal(0, await AssociationRawMongo.CountWithoutEndsAsync(fixture));
        Assert.Equal(0, await AssociationRawMongo.CountActiveAsync(fixture, origin, target, ReferencesRoleId));
        Assert.Equal(0, await AssociationRawMongo.CountActiveAsync(fixture, origin, secondTarget, ReferencesRoleId));
        Assert.Equal(0, await AssociationRawMongo.CountActiveAsync(fixture, other, otherTarget, ReferencesRoleId));
        // AB#10866: the archived copy of the deleted origin's edge is removed too (an archived entity has no
        // associations, also not archived ones).
        Assert.Empty(await AssociationRawMongo.DocumentsAsync(fixture, origin, target));
        Assert.Empty(await AssociationRawMongo.DocumentsAsync(fixture, origin, secondTarget));
        Assert.Empty(await AssociationRawMongo.DocumentsAsync(fixture, other, otherTarget));
    }

    private static async Task ArchiveDeleteAsync(ITenantRepository repository, RtEntityId entity)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session,
            new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateDelete(entity) },
            new List<AssociationUpdateInfo>(), operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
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
