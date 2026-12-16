using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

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

    [Theory]
    [InlineData("ShadowUser")]
    [InlineData("ShadowClient")]
    [InlineData("ClientMirrorCopy")]
    [InlineData("ShadowUserWithPascalCaseNameKey")]
    [InlineData("ShadowClientWithPascalCaseClientIdKey")]
    [InlineData("ClientMirrorCopyWithPascalCaseParentKey")]
    [InlineData("ShadowUserWithWrappedName")]
    [InlineData("ShadowClientWithWrappedClientId")]
    [InlineData("ClientMirrorCopyWithWrappedParentKey")]
    [InlineData("ShadowUserOnlyInNormalizedName")]
    [InlineData("ShadowUserOnlyInPascalCaseNormalizedNameKey")]
    [InlineData("ShadowUserWithOnlyUserNameWrapped")]
    [InlineData("ShadowUserWithOnlyNormalizedNameWrapped")]
    [InlineData("ShadowUserWithNullAndWrappedNameInAnArray")]
    public async Task Restore_RemovesPrincipalOnlyThePlatformCreatesWithItsAssociations(string plantedPrincipal)
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await RestoreOwnEditedArchiveAsync(scenario);

        var (collectionName, principalId) = plantedPrincipal switch
        {
            "ShadowUser" => (PlantedTenantData.UserCollection, restored.Planted.ShadowUserId),
            "ShadowClient" => (PlantedTenantData.ClientCollection, restored.Planted.ShadowClientId),
            "ClientMirrorCopy" => (PlantedTenantData.ClientCollection, restored.Planted.MirrorClientId),
            "ShadowUserWithPascalCaseNameKey" =>
                (PlantedTenantData.UserCollection, restored.Planted.PascalKeyShadowUserId),
            "ShadowClientWithPascalCaseClientIdKey" =>
                (PlantedTenantData.ClientCollection, restored.Planted.PascalKeyShadowClientId),
            "ClientMirrorCopyWithPascalCaseParentKey" =>
                (PlantedTenantData.ClientCollection, restored.Planted.PascalKeyMirrorClientId),
            "ShadowUserWithWrappedName" => (PlantedTenantData.UserCollection, restored.Planted.WrappedShadowUserId),
            "ShadowClientWithWrappedClientId" =>
                (PlantedTenantData.ClientCollection, restored.Planted.WrappedShadowClientId),
            "ClientMirrorCopyWithWrappedParentKey" =>
                (PlantedTenantData.ClientCollection, restored.Planted.WrappedKeyMirrorClientId),
            "ShadowUserOnlyInNormalizedName" =>
                (PlantedTenantData.UserCollection, restored.Planted.ShadowOnlyInNormalizedNameUserId),
            "ShadowUserOnlyInPascalCaseNormalizedNameKey" =>
                (PlantedTenantData.UserCollection, restored.Planted.ShadowOnlyInPascalNormalizedNameUserId),
            "ShadowUserWithOnlyUserNameWrapped" =>
                (PlantedTenantData.UserCollection, restored.Planted.OnlyUserNameWrappedUserId),
            "ShadowUserWithOnlyNormalizedNameWrapped" =>
                (PlantedTenantData.UserCollection, restored.Planted.OnlyNormalizedNameWrappedUserId),
            "ShadowUserWithNullAndWrappedNameInAnArray" =>
                (PlantedTenantData.UserCollection, restored.Planted.NullAndWrappedNameArrayUserId),
            _ => throw new ArgumentOutOfRangeException(nameof(plantedPrincipal), plantedPrincipal, null)
        };
        Assert.Equal(0, await scenario.CountByIdAsync(restored.DatabaseName, collectionName, principalId));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(restored.DatabaseName, principalId));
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
}
