using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     A restore never takes over values only the platform may write, whatever the archive carries: shadow users and
///     clients, client mirror copies, persisted OAuth tokens, authorizations, grants and sessions, secret defaults and the
///     sealed caller of a queued execution. The tenant's own users, roles and clients of its own archive stay. Each test
///     restores the tenant's own edited archive over the tenant (the staged restore).
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreStripsPlatformOwnedValuesTests(SystemFixture systemFixture)
{
    private sealed record RestoredOwnArchive(string DatabaseName, PlantedTenantData Planted, CommandResult Result);

    private static async Task<RestoredOwnArchive> RestoreOwnEditedArchiveAsync(RestoreScenario scenario)
    {
        var tenantId = RestoreScenario.NewTenantId("rsown_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        var planted = await PlantedTenantData.PlantAsync(scenario.Database(databaseName), "owner-user", "own-data");
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);

        var result = await scenario.SystemContext.RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        return new RestoredOwnArchive(await scenario.DatabaseNameOfAsync(tenantId), planted, result);
    }

    [Fact]
    public async Task Restore_OwnArchive_KeepsUsersRolesClientsAndTheirAssignments()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(RestoredIdentityHandling.KeptFromOwnArchive, restored.Result.IdentityHandling);
        Assert.Equal(1, await scenario.CountUsersNamedAsync(restored.DatabaseName, "owner-user"));
        Assert.Equal(1, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.RoleCollection,
            restored.Planted.RoleId));
        Assert.Equal(1, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.ClientCollection,
            restored.Planted.OwnClientId));
        Assert.Equal(1, await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.UserId));
        Assert.Equal(1, await scenario.CountDataMarkedAsync(restored.DatabaseName, "own-data"));
    }

    [Fact]
    public async Task Restore_StripsShadowUsersAndTheirRoleAssignments()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.UserCollection,
            restored.Planted.ShadowUserId));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.ShadowUserId));
    }

    [Fact]
    public async Task Restore_StripsShadowClientsAndTheirRoleAssignments()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.ClientCollection,
            restored.Planted.ShadowClientId));
        Assert.Equal(0,
            await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.ShadowClientId));
    }

    [Fact]
    public async Task Restore_RemovesClientMirrorCopiesForTheParentToDeriveAgain()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.ClientCollection,
            restored.Planted.MirrorClientId));
        Assert.Equal(0,
            await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.MirrorClientId));
    }

    [Fact]
    public async Task Restore_ClearsTokensAuthorizationsGrantsAndSessions()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        foreach (var sessionCollection in PlantedTenantData.SessionCollections)
        {
            Assert.Equal(0, await scenario.CountAsync(restored.DatabaseName, sessionCollection));
        }
    }

    [Fact]
    public async Task Restore_TakesNoSecretDefaultOfAnEditedArchive()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountAsync(restored.DatabaseName, PlantedTenantData.SecretDefaultCollection));
    }

    [Fact]
    public async Task Restore_RemovesSealedCallerAndCallerAccessTokenOfQueuedExecutions()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        var execution = await scenario.ExecutionAsync(restored.DatabaseName, restored.Planted.ExecutionId);
        var attributes = execution["attributes"].AsBsonDocument;
        Assert.False(attributes.Contains("sealedCaller"));
        Assert.False(attributes.Contains("callerAccessToken"));
        Assert.Equal(new BsonString("Queued"), attributes["executionStatus"]);
    }

    [Fact]
    public async Task Restore_RemovesDataProtectionKeysAndVerifiedExternalIdentifiersOfAnOwnArchive()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountAsync(restored.DatabaseName,
            PlantedTenantData.DataProtectionKeyCollection));
        Assert.Equal(0, await scenario.CountAsync(restored.DatabaseName,
            PlantedTenantData.VerifiedExternalIdentifierCollection));
        Assert.Equal(0,
            await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.VerifiedIdentifierId));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(restored.DatabaseName,
            restored.Planted.OrphanVerifiedIdentifierId));
    }

    [Fact]
    public async Task Restore_StripsShadowUserWhoseNameKeyIsPascalCase()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.UserCollection,
            restored.Planted.PascalKeyShadowUserId));
        Assert.Equal(0,
            await scenario.CountAssociationsOfAsync(restored.DatabaseName, restored.Planted.PascalKeyShadowUserId));
    }

    [Fact]
    public async Task Restore_StripsShadowClientWhoseClientIdKeyIsPascalCase()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.ClientCollection,
            restored.Planted.PascalKeyShadowClientId));
    }

    [Fact]
    public async Task Restore_RemovesClientMirrorCopyWhoseParentKeyIsPascalCase()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, PlantedTenantData.ClientCollection,
            restored.Planted.PascalKeyMirrorClientId));
    }

    [Fact]
    public async Task Restore_RemovesSealedCallerAndCallerAccessTokenStoredUnderPascalCaseKeys()
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        var execution = await scenario.ExecutionAsync(restored.DatabaseName, restored.Planted.PascalKeyExecutionId);
        var attributes = execution["attributes"].AsBsonDocument;
        Assert.False(attributes.Contains("SealedCaller"));
        Assert.False(attributes.Contains("CallerAccessToken"));
        Assert.Equal(new BsonString("Queued"), attributes["executionStatus"]);
    }
}
