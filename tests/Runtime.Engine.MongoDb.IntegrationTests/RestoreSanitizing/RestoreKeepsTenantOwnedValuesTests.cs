using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     Values the inventory decides as owned by the tenant come back exactly as the archive carries them: the blueprint
///     installations and blueprint backups bring back the installed state, and the controller checks the deployments
///     again.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreKeepsTenantOwnedValuesTests(SystemFixture systemFixture)
{
    private const string BlueprintInstallationCollection = "RtEntity_SystemBlueprintInstallation";
    private const string BlueprintBackupCollection = "RtEntity_SystemBlueprintBackup";

    [Fact]
    public async Task Restore_BringsBackTheArchivedBlueprintInstallationsAndBackupsAsTheyWere()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsbp_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        var installationId = ObjectId.GenerateNewId();
        var backupId = ObjectId.GenerateNewId();
        var tenantDatabase = scenario.Database(databaseName);
        await InsertAsync(tenantDatabase, BlueprintInstallationCollection,
            BlueprintEntity(installationId, "System/BlueprintInstallation", "Archived.Blueprint-1.2.0"));
        await InsertAsync(tenantDatabase, BlueprintBackupCollection,
            BlueprintEntity(backupId, "System/BlueprintBackup", "Archived.Blueprint-1.1.0"));
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);
        await DeleteAllAsync(tenantDatabase, BlueprintInstallationCollection);
        await DeleteAllAsync(tenantDatabase, BlueprintBackupCollection);

        var result = await scenario.SystemContext.RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        var restoredInstallation = await FindAsync(scenario, restoredDatabaseName, BlueprintInstallationCollection,
            installationId);
        var restoredBackup = await FindAsync(scenario, restoredDatabaseName, BlueprintBackupCollection, backupId);
        Assert.Equal("Archived.Blueprint-1.2.0", restoredInstallation["attributes"]["name"].AsString);
        Assert.Equal("Archived.Blueprint-1.1.0", restoredBackup["attributes"]["name"].AsString);
    }

    private static BsonDocument BlueprintEntity(ObjectId id, string ckTypeId, string name) => new()
    {
        { "_id", id },
        { "ckTypeId", ckTypeId },
        { "attributes", new BsonDocument { { "name", name } } }
    };

    private static Task InsertAsync(IMongoDatabase database, string collectionName, BsonDocument document) =>
        database.GetCollection<BsonDocument>(collectionName)
            .InsertOneAsync(document, cancellationToken: TestContext.Current.CancellationToken);

    private static Task DeleteAllAsync(IMongoDatabase database, string collectionName) =>
        database.GetCollection<BsonDocument>(collectionName)
            .DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, TestContext.Current.CancellationToken);

    private static async Task<BsonDocument> FindAsync(RestoreScenario scenario, string databaseName,
        string collectionName, ObjectId id) =>
        await scenario.Database(databaseName).GetCollection<BsonDocument>(collectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
            .SingleAsync(TestContext.Current.CancellationToken);
}
