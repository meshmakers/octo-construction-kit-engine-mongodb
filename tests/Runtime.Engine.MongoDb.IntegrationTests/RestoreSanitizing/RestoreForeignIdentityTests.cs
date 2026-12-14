using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     The archive of another tenant brings its data, never its identities: its users, roles, clients and their
///     assignments are dropped and the target keeps its own. An archive that records no source tenant counts as foreign.
///     A migration may take the identities over with <c>keepIdentity</c>, which the result names; shadow users and
///     clients, mirror copies and sessions are stripped even then.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreForeignIdentityTests(SystemFixture systemFixture)
{
    [Fact]
    public async Task Clone_KeepsTheSourceTenantsUsersRolesAndClients()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var sourceTenantId = RestoreScenario.NewTenantId("rsclsrc_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        var planted = await PlantedTenantData.PlantAsync(scenario.Database(sourceDatabaseName), "source-user",
            "source-data");
        var cloneTenantId = RestoreScenario.NewTenantId("rscltmp_");
        scenario.Track(cloneTenantId);

        var result = await scenario.SystemContext.CloneTenantToTempAsync(sourceTenantId, cloneTenantId, cloneTenantId);

        Assert.True(result.Success, $"The clone should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.TakenOverByKeepIdentity, result.IdentityHandling);
        var cloneDatabaseName = await scenario.DatabaseNameOfAsync(cloneTenantId);
        Assert.Equal(1, await scenario.CountUsersNamedAsync(cloneDatabaseName, "source-user"));
        Assert.Equal(1, await scenario.CountByIdAsync(cloneDatabaseName, PlantedTenantData.RoleCollection,
            planted.RoleId));
        Assert.Equal(1, await scenario.CountByIdAsync(cloneDatabaseName, PlantedTenantData.ClientCollection,
            planted.OwnClientId));
        Assert.Equal(0, await scenario.CountByIdAsync(cloneDatabaseName, PlantedTenantData.UserCollection,
            planted.ShadowUserId));
    }

    private static async Task<(string Archive, PlantedTenantData Planted)> ArchiveOfAnotherTenantAsync(
        RestoreScenario scenario)
    {
        var sourceTenantId = RestoreScenario.NewTenantId("rssrc_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        var planted = await PlantedTenantData.PlantAsync(scenario.Database(sourceDatabaseName), "foreign-user",
            "foreign-data");
        return (await scenario.DumpWholeDatabaseAsync(sourceDatabaseName), planted);
    }

    [Fact]
    public async Task Restore_ForeignArchiveIntoNewTenant_TakesTheDataButNoIdentity()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var (archive, planted) = await ArchiveOfAnotherTenantAsync(scenario);
        var targetTenantId = RestoreScenario.NewTenantId("rsnew_");
        scenario.Track(targetTenantId);

        var result = await scenario.SystemContext.RestoreTenantAsync(targetTenantId, targetTenantId, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, result.IdentityHandling);
        var databaseName = await scenario.DatabaseNameOfAsync(targetTenantId);
        Assert.Equal(1, await scenario.CountDataMarkedAsync(databaseName, "foreign-data"));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.UserCollection));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.RoleCollection));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.ClientCollection));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(databaseName, planted.UserId));
        Assert.Contains("identity", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Restore_ForeignArchiveOverExistingTenant_KeepsTheTargetsIdentity()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var (archive, foreignPlanted) = await ArchiveOfAnotherTenantAsync(scenario);
        var targetTenantId = RestoreScenario.NewTenantId("rstgt_");
        var targetDatabaseName = await scenario.CreateTenantAsync(targetTenantId);
        var targetPlanted = await PlantedTenantData.PlantAsync(scenario.Database(targetDatabaseName), "target-user",
            "target-data");

        var result = await scenario.SystemContext.RestoreTenantAsync(targetTenantId, targetDatabaseName, archive);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, result.IdentityHandling);
        var databaseName = await scenario.DatabaseNameOfAsync(targetTenantId);
        Assert.Equal(1, await scenario.CountDataMarkedAsync(databaseName, "foreign-data"));
        Assert.Equal(0, await scenario.CountDataMarkedAsync(databaseName, "target-data"));
        Assert.Equal(0, await scenario.CountUsersNamedAsync(databaseName, "foreign-user"));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(databaseName, foreignPlanted.UserId));
        Assert.Equal(1, await scenario.CountUsersNamedAsync(databaseName, "target-user"));
        Assert.Equal(1, await scenario.CountAssociationsOfAsync(databaseName, targetPlanted.UserId));
        Assert.Equal(1, await scenario.CountByIdAsync(databaseName, PlantedTenantData.ClientCollection,
            targetPlanted.OwnClientId));
        Assert.Equal(0, await scenario.CountByIdAsync(databaseName, PlantedTenantData.UserCollection,
            targetPlanted.ShadowUserId));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.DataProtectionKeyCollection));
        Assert.Equal(0,
            await scenario.CountAsync(databaseName, PlantedTenantData.VerifiedExternalIdentifierCollection));
        Assert.Equal(0, await scenario.CountAssociationsOfAsync(databaseName, targetPlanted.VerifiedIdentifierId));
        foreach (var sessionCollection in PlantedTenantData.SessionCollections)
        {
            Assert.Equal(0, await scenario.CountAsync(databaseName, sessionCollection));
        }
    }

    [Fact]
    public async Task Restore_ArchiveWithoutRecordedSourceTenant_CountsAsForeign()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var unregisteredDatabaseName = RestoreScenario.NewTenantId("rsraw_");
        var targetTenantId = RestoreScenario.NewTenantId("rsunk_");
        scenario.Track(targetTenantId);
        try
        {
            await PlantedTenantData.PlantAsync(scenario.Database(unregisteredDatabaseName), "unknown-user",
                "unknown-data");
            var archive = await scenario.DumpWholeDatabaseAsync(unregisteredDatabaseName);

            var result = await scenario.SystemContext.RestoreTenantAsync(targetTenantId, targetTenantId, archive);

            Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
            Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, result.IdentityHandling);
            var databaseName = await scenario.DatabaseNameOfAsync(targetTenantId);
            Assert.Equal(1, await scenario.CountDataMarkedAsync(databaseName, "unknown-data"));
            Assert.Equal(0, await scenario.CountUsersNamedAsync(databaseName, "unknown-user"));
        }
        finally
        {
            await scenario.Database(unregisteredDatabaseName).Client.DropDatabaseAsync(unregisteredDatabaseName,
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Restore_ForeignArchiveWithKeepIdentity_TakesUsersOverButNoShadowsMirrorsOrSessions()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var (archive, planted) = await ArchiveOfAnotherTenantAsync(scenario);
        var targetTenantId = RestoreScenario.NewTenantId("rskeep_");
        scenario.Track(targetTenantId);

        var result = await scenario.SystemContext.RestoreTenantAsync(targetTenantId, targetTenantId, archive,
            keepIdentity: true);

        Assert.True(result.Success, $"The restore should succeed. Error: {result.Error}");
        Assert.Equal(RestoredIdentityHandling.TakenOverByKeepIdentity, result.IdentityHandling);
        Assert.Contains("keepIdentity", result.Output, StringComparison.Ordinal);
        var databaseName = await scenario.DatabaseNameOfAsync(targetTenantId);
        Assert.Equal(1, await scenario.CountUsersNamedAsync(databaseName, "foreign-user"));
        Assert.Equal(1, await scenario.CountAssociationsOfAsync(databaseName, planted.UserId));
        Assert.Equal(0, await scenario.CountByIdAsync(databaseName, PlantedTenantData.UserCollection,
            planted.ShadowUserId));
        Assert.Equal(0, await scenario.CountByIdAsync(databaseName, PlantedTenantData.ClientCollection,
            planted.ShadowClientId));
        Assert.Equal(0, await scenario.CountByIdAsync(databaseName, PlantedTenantData.ClientCollection,
            planted.MirrorClientId));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.SecretDefaultCollection));
        Assert.Equal(0, await scenario.CountAsync(databaseName, PlantedTenantData.DataProtectionKeyCollection));
        Assert.Equal(0,
            await scenario.CountAsync(databaseName, PlantedTenantData.VerifiedExternalIdentifierCollection));
        foreach (var sessionCollection in PlantedTenantData.SessionCollections)
        {
            Assert.Equal(0, await scenario.CountAsync(databaseName, sessionCollection));
        }
    }
}
