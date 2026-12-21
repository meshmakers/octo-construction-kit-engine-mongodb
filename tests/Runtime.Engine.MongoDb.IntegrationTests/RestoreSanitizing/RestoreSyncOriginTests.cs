using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

[Collection(ImportTestCkModelCollection.Name)]
public class RestoreSyncOriginTests(ImportTestCkModelFixture fixture)
{
    [Fact]
    public async Task OwnArchive_KeepsTheOriginOfAValidCopy_SoOnlyTheSyncWriterChangesIt()
    {
        await using var scenario = new RestoreScenario(fixture);

        var restored = await RestoreAsync(scenario, ArchiveRestoreMode.OwnArchive);

        var repository = await RepositoryOfAsync(scenario, restored.TenantId);
        var copyId = restored.Planted.ValidCopyId;
        using (var plainSession = await repository.GetSessionAsync(PlantedSyncCopies.Caller))
        {
            var refusal = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
                PlantedSyncCopies.WriteAsync(plainSession, repository, UpdateOf(copyId, "changed locally")));
            Assert.True(SyncOriginWriteRules.IsRefusal(refusal));
        }

        using (var syncSession = await repository.GetSyncWriterSessionAsync(PlantedSyncCopies.Caller,
                   PlantedSyncCopies.SourceTenant))
        {
            await PlantedSyncCopies.WriteAsync(syncSession, repository,
                UpdateOf(copyId, "synced again", PlantedSyncCopies.SourceTenant));
        }

        Assert.DoesNotContain(copyId.ToString(), restored.Result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OwnArchive_StripsMalformedAndIdentityOrigins_AndNamesThem()
    {
        await using var scenario = new RestoreScenario(fixture);

        var restored = await RestoreAsync(scenario, ArchiveRestoreMode.OwnArchive);

        await AssertStrippedAndNamedAsync(scenario, restored, restored.Planted.AlwaysStrippedIds);
    }

    [Fact]
    public async Task ForeignArchive_StripsEveryOrigin_SoTheTenantOwnsTheEntities_AndTheSyncIsRefused()
    {
        await using var scenario = new RestoreScenario(fixture);

        var restored = await RestoreAsync(scenario, ArchiveRestoreMode.ForeignArchive);

        var copyId = restored.Planted.ValidCopyId;
        await AssertStrippedAndNamedAsync(scenario, restored,
            [.. restored.Planted.MalformedOriginIds, ObjectId.Parse(copyId.ToString())]);
        var repository = await RepositoryOfAsync(scenario, restored.TenantId);
        using (var syncSession = await repository.GetSyncWriterSessionAsync(PlantedSyncCopies.Caller,
                   PlantedSyncCopies.SourceTenant))
        {
            var refusal = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
                PlantedSyncCopies.WriteAsync(syncSession, repository,
                    UpdateOf(copyId, "synced again", PlantedSyncCopies.SourceTenant)));
            Assert.True(SyncOriginWriteRules.IsRefusal(refusal));
        }

        using (var plainSession = await repository.GetSessionAsync(PlantedSyncCopies.Caller))
        {
            await PlantedSyncCopies.WriteAsync(plainSession, repository, UpdateOf(copyId, "changed locally"));
        }

        using (var plainSession = await repository.GetSessionAsync(PlantedSyncCopies.Caller))
        {
            await PlantedSyncCopies.WriteAsync(plainSession, repository,
                EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(PlantedSyncCopies.EntityType, copyId)));
        }

        using var readSession = await repository.GetSessionAsync();
        var remainingCopies = await repository.GetRtEntitiesByIdAsync(readSession, PlantedSyncCopies.EntityType,
            [copyId], RtEntityQueryOptions.Create());
        Assert.Empty(remainingCopies.Items);
    }

    [Fact]
    public async Task ForeignArchiveWithKeepIdentity_StripsTheOriginOfTheIdentityEntity()
    {
        await using var scenario = new RestoreScenario(fixture);

        var restored = await RestoreAsync(scenario, ArchiveRestoreMode.ForeignArchiveWithKeepIdentity);

        var restoredRole = await PlantedSyncCopies.FindRawAsync(scenario.Database(restored.DatabaseName),
            restored.Planted.IdentityRoleId);
        Assert.NotNull(restoredRole);
        Assert.False(PlantedSyncCopies.CarriesAnOrigin(restoredRole), "The identity role must lose its origin.");
        Assert.Contains(restored.Planted.IdentityRoleId.ToString(), restored.Result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForeignArchive_StripsTheOriginOfAnArchivedCopy_AndKeepsItArchivedAndUnchanged()
    {
        // The restore writes archived entities outside the tenant repository's write funnel (raw collection
        // statements); the rule that refuses writes to archived entities must not reach it.
        await using var scenario = new RestoreScenario(fixture);

        var restored = await ArchiveRestore.RestoreAsync(scenario, ArchiveRestoreMode.ForeignArchive,
            async (tenantId, databaseName) =>
            {
                var planted = await PlantedSyncCopies.PlantAsync(scenario, tenantId, databaseName);
                var sourceRepository = await RepositoryOfAsync(scenario, tenantId);
                using var syncSession = await sourceRepository.GetSyncWriterSessionAsync(PlantedSyncCopies.Caller,
                    PlantedSyncCopies.SourceTenant);
                await PlantedSyncCopies.WriteAsync(syncSession, sourceRepository,
                    EntityUpdateInfo<RtEntity>.CreateDelete(
                        new RtEntityId(PlantedSyncCopies.EntityType, planted.ValidCopyId)));
                return planted;
            });

        var copyId = restored.Planted.ValidCopyId;
        var restoredCopy = await PlantedSyncCopies.FindRawAsync(scenario.Database(restored.DatabaseName),
            ObjectId.Parse(copyId.ToString()));
        Assert.NotNull(restoredCopy);
        Assert.Equal((int)RtState.Archived, restoredCopy["rtState"].ToInt32());
        Assert.Equal("copy", restoredCopy["attributes"]["guardText"].AsString);
        Assert.False(PlantedSyncCopies.CarriesAnOrigin(restoredCopy), "The archived copy must lose its origin.");
        Assert.Contains(copyId.ToString(), restored.Result.Output, StringComparison.Ordinal);

        var repository = await RepositoryOfAsync(scenario, restored.TenantId);
        using (var plainSession = await repository.GetSessionAsync(PlantedSyncCopies.Caller))
        {
            await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                PlantedSyncCopies.WriteAsync(plainSession, repository, UpdateOf(copyId, "changed after restore")));
        }

        var unchangedCopy = await PlantedSyncCopies.FindRawAsync(scenario.Database(restored.DatabaseName),
            ObjectId.Parse(copyId.ToString()));
        Assert.NotNull(unchangedCopy);
        Assert.Equal("copy", unchangedCopy["attributes"]["guardText"].AsString);
        Assert.Equal((int)RtState.Archived, unchangedCopy["rtState"].ToInt32());
    }

    private static Task<ArchiveRestore.Restored<PlantedSyncCopies>> RestoreAsync(RestoreScenario scenario,
        ArchiveRestoreMode mode) =>
        ArchiveRestore.RestoreAsync(scenario, mode,
            (tenantId, databaseName) => PlantedSyncCopies.PlantAsync(scenario, tenantId, databaseName));

    private static async Task AssertStrippedAndNamedAsync(RestoreScenario scenario,
        ArchiveRestore.Restored<PlantedSyncCopies> restored, IEnumerable<ObjectId> strippedIds)
    {
        var restoredDatabase = scenario.Database(restored.DatabaseName);
        foreach (var strippedId in strippedIds)
        {
            var restoredEntity = await PlantedSyncCopies.FindRawAsync(restoredDatabase, strippedId);
            Assert.NotNull(restoredEntity);
            Assert.False(PlantedSyncCopies.CarriesAnOrigin(restoredEntity), $"Entity {strippedId} must lose its origin.");
            Assert.Contains(strippedId.ToString(), restored.Result.Output, StringComparison.Ordinal);
        }
    }

    private static async Task<ITenantRepository> RepositoryOfAsync(RestoreScenario scenario, string tenantId) =>
        (await scenario.SystemContext.GetChildTenantContextAsync(tenantId)).GetTenantRepository();

    private static IEntityUpdateInfo<RtEntity> UpdateOf(OctoObjectId copyId, string text,
        string? originSourceTenant = null) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(PlantedSyncCopies.EntityType, copyId),
            PlantedSyncCopies.Entity(copyId, text, originSourceTenant));
}
