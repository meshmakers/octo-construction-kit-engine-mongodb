using FakeItEasy;

using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     A failing read of the archive's recorded source does not abort the restore: the archive counts as foreign, which
///     only takes its identity data away, and the tenant restored over keeps its own.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreMarkerReadFailureTests(SystemFixture systemFixture)
{
    [Fact]
    public async Task Restore_WhoseMarkerReadFails_CountsTheArchiveAsForeignAndStillRestores()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsmrk_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        await PlantedTenantData.PlantAsync(scenario.Database(databaseName), "archived-user", "own-data");
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);
        await scenario.Database(databaseName).GetCollection<BsonDocument>(PlantedTenantData.UserCollection)
            .DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("attributes.userName", "archived-user"),
                TestContext.Current.CancellationToken);
        await PlantedTenantData.PlantAsync(scenario.Database(databaseName), "live-user", "live-data");

        var result = await BackupServiceWithFailingMarkerRead().RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, result.IdentityHandling);
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        Assert.Equal(1, await scenario.CountDataMarkedAsync(restoredDatabaseName, "own-data"));
        Assert.Equal(1, await scenario.CountUsersNamedAsync(restoredDatabaseName, "live-user"));
        Assert.Equal(0, await scenario.CountUsersNamedAsync(restoredDatabaseName, "archived-user"));
    }

    private TenantBackupService BackupServiceWithFailingMarkerRead()
    {
        var repositoryOps = A.Fake<IRepositoryOpsService>(options =>
            options.Wrapping(systemFixture.GetService<IRepositoryOpsService>()));
        A.CallTo(() => repositoryOps.ExecuteMongoRestoreAsync(
                A<MongoRestoreOptions>.That.Matches(restore => IsMarkerRead(restore)), A<TimeSpan?>._,
                A<CancellationToken?>._))
            .ThrowsAsync(new InvalidOperationException("marker read crashed (test)"));
        return new TenantBackupService(systemFixture.GetSystemContext(), repositoryOps,
            NullLogger<TenantBackupService>.Instance, systemFixture.GetService<TenantOwnershipStore>(),
            systemFixture.GetService<TenantDatabaseRegistrationLookup>(),
            systemFixture.GetService<SystemDatabaseMarkerStore>(),
            systemFixture.GetService<RestoreSystemModelGuard>(),
            systemFixture.GetService<RestoredTenantSanitizer>(),
            systemFixture.GetService<ITenantLifecycleStore>(),
            systemFixture.GetService<IOptions<OctoSystemConfiguration>>());
    }

    private static bool IsMarkerRead(MongoRestoreOptions restore) =>
        restore.Database.Contains("restoresource_", StringComparison.Ordinal);
}
