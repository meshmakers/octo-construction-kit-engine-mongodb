using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.CkModelImportGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

using static Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSystemModel.RestoreSystemModelFixture;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSystemModel;

/// <summary>
///     The restore check of service-managed models for a restore that replaces an existing tenant: it is checked and
///     raised in a staging database, and the existing tenant is dropped only afterwards. Split from
///     <see cref="RestoreSystemModelCheckTests" /> by measured duration, on a collection and fixture of its own.
/// </summary>
[Collection(RestoreSystemModelStagedRestoreCollection.Name)]
public sealed class RestoreSystemModelStagedRestoreTests(RestoreSystemModelFixture fixture) : RestoreSystemModelCheckTestBase(fixture)
{
    // ---- a restore that replaces an existing tenant is checked and raised in a staging database ---------

    [Fact]
    public async Task GenuineOlderDump_RestoredOverAnExistingTenant_IsRaisedInStaging_AndReplacesIt()
    {
        var existing = await SourceTenantAsync("stgok", await Fixture.Catalog.LoadAsync(Identity380));
        await PutCanaryAsync(existing);
        var older = await SourceTenantAsync("stgoksrc",
            await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(older);
        using var counters = new CkCounterRecorder();

        var result = await Sys.RestoreTenantAsync(existing, existing, archive, sourceDatabaseName: older,
            dropExistingTenant: true);

        Assert.True(result.Success, result.Error);
        Assert.False(await HasCanaryAsync(existing), "the restore must replace the existing tenant's database");
        var models = await ModelIdsAsync(existing);
        Assert.Contains(Identity380.FullName, models);
        Assert.DoesNotContain(Identity370.FullName, models);
        Assert.True(counters.Sum(CkModelImportDiagnostics.RestoreSystemModelRaisedCounterName,
            ("model", IdentityName)) >= 1);
        Assert.True(await UserExistsAsync(existing));
        await AssertGenericUserWriteRefusedAsync(await ResolveAsync(existing));
        await AssertStagingGoneAsync(existing, expectedRuns: 1, expectedDumps: 1);
    }

    [Theory]
    [InlineData(MigrationFault.Throw)]
    [InlineData(MigrationFault.ReportFailure)]
    public async Task FailingMigrationOfTheRaise_OverAnExistingTenant_LeavesThatTenantUntouched(MigrationFault fault)
    {
        var existing = await SourceTenantAsync("stgmig", await Fixture.Catalog.LoadAsync(Identity380));
        await PutCanaryAsync(existing);
        var before = await SnapshotAsync(existing, IdentityName);
        var older = await SourceTenantAsync("stgmigsrc",
            await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(older);
        var hitsBefore = Fixture.Faults.MigrationFaultsHit;
        CommandResult result;
        Fixture.Faults.Migration = fault;
        try
        {
            result = await Sys.RestoreTenantAsync(existing, existing, archive, sourceDatabaseName: older,
                dropExistingTenant: true);
        }
        finally
        {
            Fixture.Faults.Migration = MigrationFault.None;
        }

        Assert.True(Fixture.Faults.MigrationFaultsHit > hitsBefore, "the raise must have run a migration");
        Assert.False(result.Success);
        Assert.StartsWith(RestoreSystemModelGuard.RefusalCode, result.Error, StringComparison.Ordinal);
        Assert.Contains("(upgrade_failed)", result.Error, StringComparison.Ordinal);
        Assert.Contains($"The existing tenant '{existing}' was not changed", result.Error, StringComparison.Ordinal);
        await AssertExistingTenantUntouchedAsync(existing, before);
        await AssertStagingGoneAsync(existing, expectedRuns: 1, expectedDumps: 0);
    }

    [Fact]
    public async Task MigrationReportingAFailure_RefusesARestoreIntoANewTenant()
    {
        var older = await SourceTenantAsync("migrep", await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(older);
        var target = NewTenantId("migreprt");
        CommandResult result;
        Fixture.Faults.Migration = MigrationFault.ReportFailure;
        try
        {
            result = await Sys.RestoreTenantAsync(target, target, archive);
        }
        finally
        {
            Fixture.Faults.Migration = MigrationFault.None;
        }

        await AssertRefusedAndNothingLeftAsync(result, target, "upgrade_failed");
    }

    [Fact]
    public async Task CatalogGoingAwayAtAnyPointOfTheStagedRestore_NeverDropsTheExistingTenant()
    {
        var existing = await SourceTenantAsync("stgcat", await Fixture.Catalog.LoadAsync(Identity380));
        await PutCanaryAsync(existing);
        var before = await SnapshotAsync(existing, IdentityName);
        var older = await SourceTenantAsync("stgcatsrc",
            await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(older);
        var reasons = new List<string>();

        // The catalog answers 0, 1, 2, ... reads and then goes away: every point of the check and of the raise is hit
        // once, up to the first restore that needs no more reads than the catalog gave.
        CommandResult? success = null;
        for (var reads = 0; reads <= 60 && success == null; reads++)
        {
            CommandResult result;
            Fixture.Catalog.UnreachableAfter(reads);
            try
            {
                result = await Sys.RestoreTenantAsync(existing, existing, archive, sourceDatabaseName: older,
                    dropExistingTenant: true);
            }
            finally
            {
                Fixture.Catalog.UnreachableAfter(null);
            }

            if (result.Success)
            {
                success = result;
                break;
            }

            Assert.StartsWith(RestoreSystemModelGuard.RefusalCode, result.Error, StringComparison.Ordinal);
            reasons.Add(result.Error!);
            await AssertExistingTenantUntouchedAsync(existing, before);
        }

        Assert.NotNull(success);
        Assert.Contains(reasons, r => r.Contains("(catalog_unavailable)", StringComparison.Ordinal));
        // The catalog went away after the check admitted the dump and before the raise completed: the gap staging closes.
        Assert.Contains(reasons, r => r.Contains("(upgrade_failed)", StringComparison.Ordinal));
        Assert.Contains(Identity380.FullName, await ModelIdsAsync(existing));
        await AssertStagingGoneAsync(existing, expectedRuns: reasons.Count + 1, expectedDumps: 1);
    }

    [Fact]
    public async Task ManipulatedDump_RestoredOverAnExistingTenant_IsRefusedInStaging_AndLeavesNoStagingBehind()
    {
        var existing = await SourceTenantAsync("stgman", await Fixture.Catalog.LoadAsync(Identity380));
        await PutCanaryAsync(existing);
        var before = await SnapshotAsync(existing, IdentityName);
        var manipulated = await SourceTenantAsync("stgmansrc", await Fixture.Catalog.LoadAsync(Identity380));
        await ManipulateAsync(manipulated, "writeAccess removed from the element rows");
        var archive = await DumpAsync(manipulated);

        var result = await Sys.RestoreTenantAsync(existing, existing, archive, sourceDatabaseName: manipulated,
            dropExistingTenant: true);

        Assert.False(result.Success);
        Assert.StartsWith(RestoreSystemModelGuard.RefusalCode, result.Error, StringComparison.Ordinal);
        Assert.Contains("(content_differs)", result.Error, StringComparison.Ordinal);
        await AssertExistingTenantUntouchedAsync(existing, before);
        await AssertStagingGoneAsync(existing, expectedRuns: 1, expectedDumps: 0);
    }

    [Fact]
    public async Task RestoreOverAnExistingTenant_IntoAnotherDatabaseThatHoldsData_IsRefusedBeforeAnythingChanges()
    {
        // The copy of the staged archive replaces only its own collections: collections the dump lacks would stay in a
        // pre-filled target unchecked, so such a target is refused before the existing tenant is touched.
        var existing = await SourceTenantAsync("stgoth", await Fixture.Catalog.LoadAsync(Identity380));
        await PutCanaryAsync(existing);
        var before = await SnapshotAsync(existing, IdentityName);
        var source = await SourceTenantAsync("stgothsrc", await Fixture.Catalog.LoadAsync(Identity380));
        var archive = await DumpAsync(source);
        var otherDatabase = NewTenantId("stgothdb");
        await PutCanaryAsync(otherDatabase); // an unattached database that already holds data

        var result = await Sys.RestoreTenantAsync(existing, otherDatabase, archive, sourceDatabaseName: source,
            dropExistingTenant: true);

        Assert.False(result.Success);
        Assert.Contains($"the target database '{otherDatabase}' is not the tenant's database", result.Error,
            StringComparison.Ordinal);
        await AssertExistingTenantUntouchedAsync(existing, before);
        Assert.True(await HasCanaryAsync(otherDatabase), "the pre-filled target must stay as it was");
        Assert.Empty(Fixture.Logs.Find(Microsoft.Extensions.Logging.LogLevel.Information,
            $"Restore of tenant '{existing}': the restore replaces the existing tenant"));
    }

    [Fact]
    public async Task GenuineOlderDump_WhoseAttachFails_LeavesNoDatabaseUserTheRaiseCreated()
    {
        var older = await SourceTenantAsync("attfail", await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(older);
        var target = NewTenantId("attfailrt");
        CommandResult result;
        Fixture.Faults.FailAttachOfTenant = target;
        try
        {
            result = await Sys.RestoreTenantAsync(target, target, archive);
        }
        finally
        {
            Fixture.Faults.FailAttachOfTenant = null;
        }

        Assert.False(result.Success);
        Assert.False(await TenantExistsAsync(target));
        Assert.False(await UserExistsAsync(target), "a user the raise created must not outlive a failed attach");
    }
}
