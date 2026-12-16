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

    private const string OwnArchive = "OwnArchive";
    private const string ForeignArchiveWithKeepIdentity = "ForeignArchiveWithKeepIdentity";
    private const string Clone = "Clone";

    private sealed record PlatformCreatedPrincipal(string Name, string CollectionName, ObjectId PrincipalId);

    private static IEnumerable<PlatformCreatedPrincipal> PlatformCreatedPrincipals(PlantedTenantData planted) =>
    [
        new("ShadowUser", PlantedTenantData.UserCollection, planted.ShadowUserId),
        new("ShadowClient", PlantedTenantData.ClientCollection, planted.ShadowClientId),
        new("ClientMirrorCopy", PlantedTenantData.ClientCollection, planted.MirrorClientId),
        new("ShadowUserWithPascalCaseNameKey", PlantedTenantData.UserCollection, planted.PascalKeyShadowUserId),
        new("ShadowClientWithPascalCaseClientIdKey", PlantedTenantData.ClientCollection,
            planted.PascalKeyShadowClientId),
        new("ClientMirrorCopyWithPascalCaseParentKey", PlantedTenantData.ClientCollection,
            planted.PascalKeyMirrorClientId),
        new("ShadowUserWithWrappedName", PlantedTenantData.UserCollection, planted.WrappedShadowUserId),
        new("ShadowClientWithWrappedClientId", PlantedTenantData.ClientCollection, planted.WrappedShadowClientId),
        new("ClientMirrorCopyWithWrappedParentKey", PlantedTenantData.ClientCollection,
            planted.WrappedKeyMirrorClientId),
        new("ShadowUserOnlyInNormalizedName", PlantedTenantData.UserCollection,
            planted.ShadowOnlyInNormalizedNameUserId),
        new("ShadowUserOnlyInPascalCaseNormalizedNameKey", PlantedTenantData.UserCollection,
            planted.ShadowOnlyInPascalNormalizedNameUserId),
        new("ShadowUserWithOnlyUserNameWrapped", PlantedTenantData.UserCollection,
            planted.OnlyUserNameWrappedUserId),
        new("ShadowUserWithOnlyNormalizedNameWrapped", PlantedTenantData.UserCollection,
            planted.OnlyNormalizedNameWrappedUserId),
        new("ShadowUserWithNullAndWrappedNameInAnArray", PlantedTenantData.UserCollection,
            planted.NullAndWrappedNameArrayUserId)
    ];

    private static async Task<(string DatabaseName, PlantedTenantData Planted)> RestoreInModeAsync(
        RestoreScenario scenario, string restoreMode)
    {
        if (restoreMode == OwnArchive)
        {
            var restoredOwnArchive = await RestoreOwnEditedArchiveAsync(scenario);
            return (restoredOwnArchive.DatabaseName, restoredOwnArchive.Planted);
        }

        var sourceTenantId = RestoreScenario.NewTenantId("rsmsrc_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        var planted = await PlantedTenantData.PlantAsync(scenario.Database(sourceDatabaseName), "source-user",
            "source-data");
        var targetTenantId = RestoreScenario.NewTenantId("rsmtgt_");
        scenario.Track(targetTenantId);
        var result = restoreMode switch
        {
            ForeignArchiveWithKeepIdentity => await scenario.SystemContext.RestoreTenantAsync(targetTenantId,
                targetTenantId, await scenario.DumpWholeDatabaseAsync(sourceDatabaseName), keepIdentity: true),
            Clone => await scenario.SystemContext.CloneTenantToTempAsync(sourceTenantId, targetTenantId,
                targetTenantId),
            _ => throw new ArgumentOutOfRangeException(nameof(restoreMode), restoreMode, null)
        };

        Assert.True(result.Success, $"The {restoreMode} restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.TakenOverByKeepIdentity, result.IdentityHandling);
        return (await scenario.DatabaseNameOfAsync(targetTenantId), planted);
    }

    [Theory]
    [InlineData(OwnArchive)]
    [InlineData(ForeignArchiveWithKeepIdentity)]
    [InlineData(Clone)]
    public async Task Restore_RemovesPrincipalOnlyThePlatformCreatesWithItsAssociations(string restoreMode)
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var (databaseName, planted) = await RestoreInModeAsync(scenario, restoreMode);

        var survivingPrincipals = new List<string>();
        foreach (var principal in PlatformCreatedPrincipals(planted))
        {
            var remainingEntities =
                await scenario.CountByIdAsync(databaseName, principal.CollectionName, principal.PrincipalId);
            var remainingAssociations = await scenario.CountAssociationsOfAsync(databaseName, principal.PrincipalId);
            if (remainingEntities + remainingAssociations > 0)
            {
                survivingPrincipals.Add(
                    $"{principal.Name} ({remainingEntities} entities, {remainingAssociations} associations)");
            }
        }

        Assert.Empty(survivingPrincipals);
        Assert.Equal(1, await scenario.CountUsersNamedAsync(databaseName, planted.UserName));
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
