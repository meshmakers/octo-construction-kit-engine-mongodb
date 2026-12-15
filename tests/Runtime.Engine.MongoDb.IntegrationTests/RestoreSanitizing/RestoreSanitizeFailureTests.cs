using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     A restore whose stripping fails fails closed: the tenant is not attached, the database this restore created is
///     dropped again, and the error names the database.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreSanitizeFailureTests(SystemFixture systemFixture)
{
    private const string SanitizeFailure = "sanitize crashed (test)";

    [Fact]
    public async Task Restore_IntoNewTenant_WhoseStrippingFails_FailsAndLeavesNoDatabase()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var sourceTenantId = RestoreScenario.NewTenantId("rsfsrc_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        await PlantedTenantData.PlantAsync(scenario.Database(sourceDatabaseName), "source-user", "source-data");
        var archive = await scenario.DumpWholeDatabaseAsync(sourceDatabaseName);
        var targetTenantId = RestoreScenario.NewTenantId("rsfnew_");
        scenario.Track(targetTenantId);

        var result = await BackupServiceWithFailingSanitizer()
            .RestoreTenantAsync(targetTenantId, targetTenantId, archive);

        Assert.False(result.Success, "A restore whose stripping failed must not succeed.");
        Assert.Contains(SanitizeFailure, result.Error, StringComparison.Ordinal);
        Assert.Contains(targetTenantId, result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(await scenario.SystemContext.IsTenantRegisteredAsync(targetTenantId));
        Assert.False(await scenario.SystemContext.IsDatabaseExistingAsync(targetTenantId));
    }

    [Fact]
    public async Task Restore_OverExistingTenant_WhoseStrippingFails_FailsAndLeavesTheTenantUnchanged()
    {
        await using var scenario = new RestoreScenario(systemFixture);
        var tenantId = RestoreScenario.NewTenantId("rsfstg_");
        var databaseName = await scenario.CreateTenantAsync(tenantId);
        await PlantedTenantData.PlantAsync(scenario.Database(databaseName), "archived-user", "archived-data");
        var archive = await scenario.DumpWholeDatabaseAsync(databaseName);
        await PlantedTenantData.PlantAsync(scenario.Database(databaseName), "live-user", "live-data");

        var result = await BackupServiceWithFailingSanitizer().RestoreTenantAsync(tenantId, databaseName, archive);

        Assert.False(result.Success, "A restore whose stripping failed must not succeed.");
        Assert.Contains(SanitizeFailure, result.Error, StringComparison.Ordinal);
        Assert.True(await scenario.SystemContext.IsTenantRegisteredAsync(tenantId));
        var liveDatabaseName = await scenario.DatabaseNameOfAsync(tenantId);
        Assert.Equal(databaseName, liveDatabaseName);
        Assert.Equal(1, await scenario.CountDataMarkedAsync(liveDatabaseName, "live-data"));
        Assert.Equal(1, await scenario.CountUsersNamedAsync(liveDatabaseName, "live-user"));
    }

    private TenantBackupService BackupServiceWithFailingSanitizer() =>
        new(systemFixture.GetSystemContext(), systemFixture.GetService<IRepositoryOpsService>(),
            NullLogger<TenantBackupService>.Instance, systemFixture.GetService<TenantOwnershipStore>(),
            systemFixture.GetService<TenantDatabaseRegistrationLookup>(),
            systemFixture.GetService<SystemDatabaseMarkerStore>(),
            systemFixture.GetService<RestoreSystemModelGuard>(),
            new FailingSanitizer(systemFixture.GetService<IAdminRepositoryAccess>(),
                systemFixture.GetService<IOptions<OctoSystemConfiguration>>()),
            systemFixture.GetService<ITenantLifecycleStore>(),
            systemFixture.GetService<IOptions<OctoSystemConfiguration>>());

    private sealed class FailingSanitizer(
        IAdminRepositoryAccess adminRepositoryAccess,
        IOptions<OctoSystemConfiguration> systemConfiguration)
        : RestoredTenantSanitizer(adminRepositoryAccess, systemConfiguration,
            NullLogger<RestoredTenantSanitizer>.Instance)
    {
        public override Task<RestoreSanitizeReport> SanitizeAsync(string databaseName, string restoredTenantId,
            RestoredIdentityHandling identityHandling, string? targetIdentityDatabaseName,
            IReadOnlySet<string> mirrorChildTenantIds, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(SanitizeFailure);
    }
}
