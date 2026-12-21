using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using DeleteOptions = Meshmakers.Octo.Runtime.Contracts.Repositories.DeleteOptions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     An archived entity is deleted: an update or replace through a tenant repository is refused like one of a missing
///     id and changes nothing. Deletes, and the writers that work on archived entities on purpose (re-import, the
///     maintenance repository, migrations), keep working.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class ArchivedEntityWriteRuleTests(ImportTestCkModelFixture fixture)
{
    private static readonly RtCkId<CkTypeId> EntityType = new("Test/SeedGuardEntity");

    private static readonly RtSecurityContext Caller =
        RtSecurityContext.ForUser("caller-1", ["TenantManagement"], RtPrincipalKind.Interactive);

    private async Task<ITenantRepository> CleanRepositoryAsync()
    {
        await fixture.ClearCollectionAsync();
        return fixture.GetSystemContext().GetTenantRepository();
    }

    private static RtEntity Entity(OctoObjectId rtId, string text, RtState? state = null) =>
        new(EntityType, rtId, new Dictionary<string, object?> { { "GuardText", text } }) { RtState = state };

    private static RtEntityId Id(OctoObjectId rtId) => new(EntityType, rtId);

    private static async Task WriteAsync(IRuntimeRepository repository, Func<IOctoSession, Task> write,
        IOctoSession? given = null)
    {
        using var session = given ?? await repository.GetSessionAsync();
        session.StartTransaction();
        await write(session);
        await session.CommitTransactionAsync();
    }

    private static Task ApplyAsync(ITenantRepository repository, params IEntityUpdateInfo<RtEntity>[] updates) =>
        WriteAsync(repository, s => repository.ApplyChangesAsync(s, updates, new OperationResult()));

    private static async Task<OctoObjectId> InsertAsync(ITenantRepository repository, bool archived)
    {
        var rtId = OctoObjectId.GenerateNewId();
        await ApplyAsync(repository, EntityUpdateInfo<RtEntity>.CreateInsert(Entity(rtId, "stored")));
        if (archived)
        {
            await ApplyAsync(repository, EntityUpdateInfo<RtEntity>.CreateDelete(Id(rtId)));
        }

        return rtId;
    }

    private static async Task<RtEntity?> ReadAsync(ITenantRepository repository, OctoObjectId rtId)
    {
        using var session = await repository.GetSessionAsync();
        return await repository.GetRtEntityByRtIdAsync(session, Id(rtId));
    }

    private static async Task AssertStoredAsync(ITenantRepository repository, OctoObjectId rtId, string text,
        bool archived)
    {
        var stored = await ReadAsync(repository, rtId);
        Assert.NotNull(stored);
        Assert.Equal(text, stored.GetAttributeStringValueOrDefault("GuardText"));
        Assert.Equal(archived, stored.RtState == RtState.Archived);
    }

    public static TheoryData<string> Writes => new()
    {
        "update", "replace", "updateById", "replaceById", "versionedUpdate", "versionedReplace", "archivedPayload"
    };

    private static Task WriteByIdAsync(ITenantRepository repository, IOctoSession session, string write,
        OctoObjectId rtId) => write switch
    {
        "update" => repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(Id(rtId), Entity(rtId, "edited"))], new OperationResult()),
        "replace" => repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateReplace(Id(rtId), Entity(rtId, "edited"))], new OperationResult()),
        "updateById" => repository.UpdateOneRtEntityByIdAsync(session, EntityType, rtId, Entity(rtId, "edited")),
        "replaceById" => repository.ReplaceOneRtEntityByIdAsync(session, EntityType, rtId, Entity(rtId, "edited")),
        "versionedUpdate" => repository.UpdateOneRtEntityByIdAsync(session, EntityType, rtId, Entity(rtId, "edited"), 1),
        "versionedReplace" => repository.ReplaceOneRtEntityByIdAsync(session, EntityType, rtId, Entity(rtId, "edited"), 1),
        "archivedPayload" => repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(Id(rtId), Entity(rtId, "edited", RtState.Archived))],
            new OperationResult()),
        _ => throw new ArgumentOutOfRangeException(nameof(write))
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task WriteToAnArchivedEntity_AnswersLikeAMissingId_AndChangesNothing(string write)
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);
        var missing = OctoObjectId.GenerateNewId();

        foreach (var asCaller in new[] { false, true })
        {
            async Task<EntityNotFoundException> RefusalAsync(OctoObjectId rtId)
            {
                var session = asCaller ? await repository.GetSessionAsync(Caller) : await repository.GetSessionAsync();
                return await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                    WriteAsync(repository, s => WriteByIdAsync(repository, s, write, rtId), session));
            }

            var ofArchived = await RefusalAsync(archived);
            var ofMissing = await RefusalAsync(missing);
            Assert.Equal(ofMissing.Message.Replace(missing.ToString(), archived.ToString()), ofArchived.Message);
        }

        await AssertStoredAsync(repository, archived, "stored", archived: true);
    }

    [Fact]
    public async Task FilterWrites_SelectOnlyActiveEntities()
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);
        var active = await InsertAsync(repository, archived: false);
        var byText = FieldFilterCriteria.Create().FieldEquals("GuardText", "stored");

        // One match although the archived entity has the same value.
        await WriteAsync(repository, s => repository.UpdateOneRtEntityAsync(s, byText, Entity(active, "edited")));
        await AssertStoredAsync(repository, active, "edited", archived: false);

        await WriteAsync(repository, s => repository.UpdateManyRtEntityAsync(s, byText, Entity(active, "many")));
        await AssertStoredAsync(repository, archived, "stored", archived: true);

        // The archived entity is the only match, so there is nothing to replace.
        await Assert.ThrowsAnyAsync<Exception>(() => WriteAsync(repository,
            s => repository.ReplaceOneRtEntityAsync(s, byText, Entity(archived, "replaced"))));
        await AssertStoredAsync(repository, archived, "stored", archived: true);
    }

    [Fact]
    public async Task MixedBatch_IsRefusedAsAWhole()
    {
        var repository = await CleanRepositoryAsync();
        var active = await InsertAsync(repository, archived: false);
        var archived = await InsertAsync(repository, archived: true);

        await Assert.ThrowsAsync<EntityNotFoundException>(() => ApplyAsync(repository,
            EntityUpdateInfo<RtEntity>.CreateUpdate(Id(active), Entity(active, "edited")),
            EntityUpdateInfo<RtEntity>.CreateUpdate(Id(archived), Entity(archived, "edited"))));

        await AssertStoredAsync(repository, active, "stored", archived: false);
    }

    // ---- unchanged on purpose ------------------------------------------------------------------------------------

    /// <summary>The stream data archive stores delete an archive this way.</summary>
    [Fact]
    public async Task UpdateThatArchivesAnActiveEntity_StillWorks()
    {
        var repository = await CleanRepositoryAsync();
        var active = await InsertAsync(repository, archived: false);

        await ApplyAsync(repository,
            EntityUpdateInfo<RtEntity>.CreateUpdate(Id(active), Entity(active, "last", RtState.Archived)));

        await AssertStoredAsync(repository, active, "last", archived: true);
    }

    [Fact]
    public async Task DeletesOfAnArchivedEntity_StillWork()
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);

        await ApplyAsync(repository, EntityUpdateInfo<RtEntity>.CreateDelete(Id(archived)));
        await AssertStoredAsync(repository, archived, "stored", archived: true);

        await WriteAsync(repository,
            s => repository.DeleteOneRtEntityByRtIdAsync(s, EntityType, archived, DeleteOptions.Erase));
        Assert.Null(await ReadAsync(repository, archived));
    }

    [Theory]
    [InlineData(BulkInsertStrategies.InsertOnly)]
    [InlineData(BulkInsertStrategies.Upsert)]
    public async Task ReImport_StillReplacesAndActivatesAnArchivedEntity(BulkInsertStrategies strategy)
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);

        await WriteAsync(repository, s => repository.BulkInsertRtEntitiesAsync(s, [Entity(archived, "imported")],
            new BulkOperationOptions { InsertStrategy = strategy }));

        await AssertStoredAsync(repository, archived, "imported", archived: false);
    }

    [Fact]
    public async Task MaintenanceRepository_StillUpdatesAndReplacesAnArchivedEntity()
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);
        var provider = new MongoRuntimeRepositoryProvider(fixture.GetSystemContext(),
            NullLogger<MongoRuntimeRepositoryProvider>.Instance, []);
        var maintenance = await provider.GetRepositoryAsync(repository.TenantId, TestContext.Current.CancellationToken);
        Assert.NotNull(maintenance);

        await WriteAsync(maintenance,
            s => maintenance.UpdateOneRtEntityByIdAsync(s, EntityType, archived, Entity(archived, "migrated")));
        await AssertStoredAsync(repository, archived, "migrated", archived: true);

        await WriteAsync(maintenance, s => maintenance.ReplaceOneRtEntityByIdAsync(s, EntityType, archived,
            Entity(archived, "rewritten", RtState.Archived)));
        await AssertStoredAsync(repository, archived, "rewritten", archived: true);
    }

    [Fact]
    public async Task MigrationRewrite_StillReachesAnArchivedEntity()
    {
        var repository = await CleanRepositoryAsync();
        var archived = await InsertAsync(repository, archived: true);

        await WriteAsync(repository, s => repository.RewriteAttributeValueForMigrationAsync(s, EntityType, archived,
            "GuardText", "migrated"));

        await AssertStoredAsync(repository, archived, "migrated", archived: true);
    }
}
