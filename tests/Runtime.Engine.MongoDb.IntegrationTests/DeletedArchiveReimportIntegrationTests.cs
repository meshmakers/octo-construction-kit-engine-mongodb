using System.Globalization;

using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>A deleted stream data archive that comes back, against MongoDB and a real CrateDB.</summary>
[Collection(BlueprintArchiveActivationCollection.Name)]
public class DeletedArchiveReimportIntegrationTests(BlueprintArchiveActivationFixture fixture)
{
    private static readonly BlueprintId Bp = new("ArchiveActivationBp", "1.1.0");
    private static readonly OctoObjectId Raw = new("6a7991000000000000000a03");
    private static readonly OctoObjectId Rollup = new("6a7991000000000000000b02");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("import")]
    [InlineData("reapply")]
    public async Task DeletedArchive_DoesNotComeBackActivatedWithoutATable(string path)
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("archback");
        try
        {
            var tenant = await fixture.EnableStreamDataAsync(tenantId);
            (await service.ApplyBlueprintAsync(tenantId, Bp, force: false, Ct)).IsSuccess.Should().BeTrue();
            var lifecycle = tenant.GetArchiveLifecycleService()!;
            foreach (var archive in new[] { Raw, Rollup })
            {
                (await tenant.GetArchiveRuntimeStore().GetAsync(archive))!.Status.Should().Be(CkArchiveStatus.Activated);
                (await TableExistsAsync(tenantId, archive)).Should().BeTrue();
                await lifecycle.DeleteAsync(archive);
                (await TableExistsAsync(tenantId, archive)).Should().BeFalse();
            }

            if (path == "import")
            {
                var repository = (await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct))!;
                var seed = Path.Combine(AppContext.BaseDirectory, "TestBlueprints", "blueprints", "v1", "ArchiveActivationBp",
                    "1.1.0", "seed-data", "entities.yaml");
                await fixture.GetService<IImportRtModelCommand>().ImportAsync(repository, seed,
                    ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert);
            }
            else
            {
                var applied = await service.ApplyBlueprintAsync(tenantId, Bp, force: true, Ct);
                applied.IsSuccess.Should().BeTrue();
            }

            foreach (var archive in new[] { Raw, Rollup })
            {
                var stored = await tenant.GetArchiveRuntimeStore().GetAsync(archive);
                stored.Should().NotBeNull();
                var table = await TableExistsAsync(tenantId, archive);
                (stored!.Status == CkArchiveStatus.Activated).Should().Be(table, "an activated archive has a table");
                if (archive == Rollup && stored.Status == CkArchiveStatus.Created)
                {
                    (await tenant.GetRollupArchiveRuntimeStore()!.GetAsync(Rollup))!.LastAggregatedBucketEnd.Should()
                        .BeNull("the watermark describes the dropped table");
                }

                if (stored.Status == CkArchiveStatus.Created)
                {
                    await lifecycle.ActivateAsync(archive);
                    (await TableExistsAsync(tenantId, archive)).Should().BeTrue("it can be activated again");
                }
            }

            // The archives the tenant did not delete keep their state and table.
            foreach (var archive in new[] { new OctoObjectId("6a7991000000000000000a01"), new OctoObjectId("6a7991000000000000000b01") })
            {
                (await tenant.GetArchiveRuntimeStore().GetAsync(archive))!.Status.Should().Be(CkArchiveStatus.Activated);
                (await TableExistsAsync(tenantId, archive)).Should().BeTrue();
            }
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
        }
    }

    private async Task<bool> TableExistsAsync(string tenantId, OctoObjectId archive)
    {
        var table = TenantSchema.QualifiedArchiveTable(tenantId, archive.ToString()).Replace("\"", string.Empty).Split('.');
        var count = await fixture.ScalarAsync(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{table[0]}' AND table_name = '{table[1]}'");
        return Convert.ToInt64(count, CultureInfo.InvariantCulture) == 1;
    }
}
