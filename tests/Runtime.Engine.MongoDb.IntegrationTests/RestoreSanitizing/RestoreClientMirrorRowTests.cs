using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

[Collection(SystemCollection.Name)]
public class RestoreClientMirrorRowTests(SystemFixture systemFixture)
{
    private const string ClientMirrorCollection = "RtEntity_SystemIdentityClientMirror";

    private static Task PlantMirrorRowsAsync(IMongoDatabase database, params string[] childTenantIds) =>
        database.GetCollection<BsonDocument>(ClientMirrorCollection).InsertManyAsync(
            childTenantIds.Select(childTenantId => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "ckTypeId", "System.Identity/ClientMirror" },
                { "attributes", new BsonDocument { { "parentClientId", "svc" }, { "childTenantId", childTenantId } } }
            }), cancellationToken: TestContext.Current.CancellationToken);

    private static Task<long> CountMirrorRowsNamingAsync(RestoreScenario scenario, string databaseName,
        string childTenantId) =>
        scenario.CountAsync(databaseName, ClientMirrorCollection,
            Builders<BsonDocument>.Filter.Eq("attributes.childTenantId", childTenantId));

    [Fact]
    public async Task Restore_OwnArchive_KeepsOnlyMirrorRowsOfRegisteredDescendants()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsmir_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        var childTenantId = RestoreScenario.NewTenantId("rsmirc_");
        await scenario.CreateChildTenantAsync(tenantId, childTenantId);
        var unrelatedTenantId = RestoreScenario.NewTenantId("rsmiru_");
        await scenario.CreateTenantAsync(unrelatedTenantId);
        var systemTenantId = scenario.SystemContext.TenantId;
        await PlantMirrorRowsAsync(scenario.Database(databaseName), childTenantId,
            childTenantId.ToUpperInvariant(), unrelatedTenantId, systemTenantId, "never-registered");
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);

        var result = await scenario.SystemContext.RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.KeptFromOwnArchive, result.IdentityHandling);
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        Assert.Equal(1, await CountMirrorRowsNamingAsync(scenario, restoredDatabaseName, childTenantId));
        Assert.Equal(1,
            await CountMirrorRowsNamingAsync(scenario, restoredDatabaseName, childTenantId.ToUpperInvariant()));
        Assert.Equal(0, await CountMirrorRowsNamingAsync(scenario, restoredDatabaseName, unrelatedTenantId));
        Assert.Equal(0, await CountMirrorRowsNamingAsync(scenario, restoredDatabaseName, systemTenantId));
        Assert.Equal(0, await CountMirrorRowsNamingAsync(scenario, restoredDatabaseName, "never-registered"));
    }

    [Fact]
    public async Task Restore_RemovesMirrorRowWhosePascalCaseChildKeyNamesAnotherTenant()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsmirp_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        var childTenantId = RestoreScenario.NewTenantId("rsmirpc_");
        await scenario.CreateChildTenantAsync(tenantId, childTenantId);
        var unrelatedTenantId = RestoreScenario.NewTenantId("rsmirpu_");
        await scenario.CreateTenantAsync(unrelatedTenantId);
        var twoKeyRowId = ObjectId.GenerateNewId();
        var pascalKeyRowId = ObjectId.GenerateNewId();
        await scenario.Database(databaseName).GetCollection<BsonDocument>(ClientMirrorCollection).InsertManyAsync(
        [
            new BsonDocument
            {
                { "_id", twoKeyRowId },
                { "ckTypeId", "System.Identity/ClientMirror" },
                {
                    "attributes",
                    new BsonDocument
                    {
                        { "parentClientId", "svc" }, { "childTenantId", childTenantId },
                        { "ChildTenantId", unrelatedTenantId }
                    }
                }
            },
            new BsonDocument
            {
                { "_id", pascalKeyRowId },
                { "ckTypeId", "System.Identity/ClientMirror" },
                { "attributes", new BsonDocument { { "parentClientId", "svc" }, { "ChildTenantId", childTenantId } } }
            }
        ], cancellationToken: TestContext.Current.CancellationToken);
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);

        var result = await scenario.SystemContext.RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        Assert.Equal(0,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, twoKeyRowId));
        Assert.Equal(1,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, pascalKeyRowId));
    }

    private static BsonDocument MirrorRowWithChildKey(ObjectId rowId, string childKey, BsonValue childTenantValue) =>
        new()
        {
            { "_id", rowId },
            { "ckTypeId", "System.Identity/ClientMirror" },
            { "attributes", new BsonDocument { { "parentClientId", "svc" }, { childKey, childTenantValue } } }
        };

    private static BsonDocument Wrapped(string value) => new() { { "_v", value } };

    [Fact]
    public async Task Restore_RemovesEveryMirrorRowWhoseChildTenantIsWrapped_AlsoOneNamingARegisteredChild()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsmirw_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        var childTenantId = RestoreScenario.NewTenantId("rsmirwc_");
        await scenario.CreateChildTenantAsync(tenantId, childTenantId);
        var unrelatedTenantId = RestoreScenario.NewTenantId("rsmirwu_");
        await scenario.CreateTenantAsync(unrelatedTenantId);
        var wrappedCamelForeignRowId = ObjectId.GenerateNewId();
        var wrappedPascalForeignRowId = ObjectId.GenerateNewId();
        var wrappedRegisteredChildRowId = ObjectId.GenerateNewId();
        var plainRegisteredChildRowId = ObjectId.GenerateNewId();
        await scenario.Database(databaseName).GetCollection<BsonDocument>(ClientMirrorCollection).InsertManyAsync(
        [
            MirrorRowWithChildKey(wrappedCamelForeignRowId, "childTenantId", Wrapped(unrelatedTenantId)),
            MirrorRowWithChildKey(wrappedPascalForeignRowId, "ChildTenantId", Wrapped(unrelatedTenantId)),
            MirrorRowWithChildKey(wrappedRegisteredChildRowId, "childTenantId", Wrapped(childTenantId)),
            MirrorRowWithChildKey(plainRegisteredChildRowId, "childTenantId", childTenantId)
        ], cancellationToken: TestContext.Current.CancellationToken);
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);

        var result = await scenario.SystemContext.RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        Assert.Equal(0,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, wrappedCamelForeignRowId));
        Assert.Equal(0,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, wrappedPascalForeignRowId));
        Assert.Equal(0,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, wrappedRegisteredChildRowId));
        Assert.Equal(1,
            await scenario.CountByIdAsync(restoredDatabaseName, ClientMirrorCollection, plainRegisteredChildRowId));
    }

    [Fact]
    public async Task Restore_KeepIdentityIntoNewTenant_RemovesEveryMirrorRow()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var sourceTenantId = RestoreScenario.NewTenantId("rsmirs_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        var sourceChildTenantId = RestoreScenario.NewTenantId("rsmirsc_");
        await scenario.CreateChildTenantAsync(sourceTenantId, sourceChildTenantId);
        await PlantMirrorRowsAsync(scenario.Database(sourceDatabaseName), sourceChildTenantId);
        var archive = await scenario.DumpWholeDatabaseAsync(sourceDatabaseName);
        var targetTenantId = RestoreScenario.NewTenantId("rsmirt_");
        scenario.Track(targetTenantId);

        var result = await scenario.SystemContext.RestoreTenantAsync(targetTenantId, targetTenantId, archive,
            keepIdentity: true);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.TakenOverByKeepIdentity, result.IdentityHandling);
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(targetTenantId);
        Assert.Equal(0, await scenario.CountAsync(restoredDatabaseName, ClientMirrorCollection));
    }
}
