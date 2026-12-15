using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>The three ways an archive reaches a tenant: its own archive, a foreign one, a foreign one with keepIdentity.</summary>
public enum ArchiveRestoreMode
{
    OwnArchive,
    ForeignArchive,
    ForeignArchiveWithKeepIdentity
}

/// <summary>
///     Plants data into a tenant, dumps it and restores the archive in one of the <see cref="ArchiveRestoreMode" />s: over
///     the same tenant, or into a new tenant.
/// </summary>
internal static class ArchiveRestore
{
    internal sealed record Restored<TPlanted>(CommandResult Result, string TenantId, string DatabaseName,
        TPlanted Planted);

    internal static async Task<Restored<TPlanted>> RestoreAsync<TPlanted>(RestoreScenario scenario,
        ArchiveRestoreMode mode, Func<string, string, Task<TPlanted>> plantIntoTenant)
    {
        var sourceTenantId = RestoreScenario.NewTenantId("rsarc_");
        var sourceDatabaseName = await scenario.CreateTenantAsync(sourceTenantId);
        var planted = await plantIntoTenant(sourceTenantId, sourceDatabaseName);
        var archive = await scenario.DumpWholeDatabaseAsync(sourceDatabaseName);

        CommandResult result;
        string restoredTenantId;
        if (mode == ArchiveRestoreMode.OwnArchive)
        {
            restoredTenantId = sourceTenantId;
            result = await scenario.SystemContext.RestoreTenantAsync(sourceTenantId, sourceDatabaseName, archive);
        }
        else
        {
            restoredTenantId = RestoreScenario.NewTenantId("rstgt_");
            scenario.Track(restoredTenantId);
            result = await scenario.SystemContext.RestoreTenantAsync(restoredTenantId, restoredTenantId, archive,
                keepIdentity: mode == ArchiveRestoreMode.ForeignArchiveWithKeepIdentity);
        }

        Assert.True(result.Success, $"The restore ({mode}) should succeed. Error: {result.Error}");
        var restoredDatabaseName = await scenario.DatabaseNameOfAsync(restoredTenantId);
        return new Restored<TPlanted>(result, restoredTenantId, restoredDatabaseName, planted);
    }
}
