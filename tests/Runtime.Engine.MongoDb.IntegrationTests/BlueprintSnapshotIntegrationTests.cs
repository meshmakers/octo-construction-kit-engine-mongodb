using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
/// AB#11302 - the backup a blueprint update saves before its first change, against a real MongoDB tenant: the stored
/// documents, their transaction and the values read back.
/// </summary>
[Collection(BlueprintServiceCollection.Name)]
public class BlueprintSnapshotIntegrationTests(BlueprintServiceFixture fixture)
{
    private static readonly BlueprintId V1 = new("TestBp", "1.0.0");
    private static readonly BlueprintId V2 = new("TestBp", "2.0.0");
    private static readonly RtCkId<CkTypeId> CustomerType = new("Test/Customer");
    private static readonly RtCkId<CkTypeId> BackupType = new("System", "BlueprintBackup");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBlueprintSnapshotStore Store(BlueprintSnapshotOptions? options = null) => new EntityBlueprintSnapshotStore(
        fixture.GetRuntimeRepositoryProvider(), Options.Create(options ?? new BlueprintSnapshotOptions()),
        NullLogger<EntityBlueprintSnapshotStore>.Instance);

    private async Task<List<RtEntity>> QueryAsync(string tenantId, RtCkId<CkTypeId> type)
    {
        var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct);
        using var session = await repository!.GetSessionAsync();
        return (await repository.GetRtEntitiesByTypeAsync(session, type, RtEntityQueryOptions.Create())).Items.ToList();
    }

    [Fact]
    public async Task FullUpdate_SavesChangedAddedAndDeletedEntities_AndUninstallRemovesTheBackup()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("snap");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty("a first install overwrites nothing");

            var preview = await service.PreviewUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, Ct);
            preview.Reversibility!.IsReversible.Should().BeTrue(
                string.Join("; ", preview.Reversibility.Reasons.Select(r => r.Message)));
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty("a preview writes nothing");

            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, null, Ct);

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            var header = (await Store().ListAsync(tenantId, "TestBp", Ct)).Should().ContainSingle().Subject;
            header.Id.Should().Be(result.SnapshotId);
            header.State.Should().Be(BlueprintSnapshotState.Completed);
            (header.FromVersion, header.ToVersion).Should().Be(("1.0.0", "2.0.0"));

            var snapshot = (await Store().GetAsync(tenantId, header.Id, Ct))!;
            var alpha = snapshot.Entities.Single(e => e.WellKnownName == "Alpha");
            alpha.Action.Should().Be(BlueprintSnapshotAction.Changed);
            alpha.Attributes.Should().Contain(a => a.Before.ToString()!.Contains("Street 1")
                                                   && a.Written.ToString()!.Contains("Street 1 (renamed)"));
            snapshot.Entities.Single(e => e.WellKnownName == "Gamma").Action.Should().Be(BlueprintSnapshotAction.Added);
            var beta = snapshot.Entities.Single(e => e.WellKnownName == "Beta");
            beta.Action.Should().Be(BlueprintSnapshotAction.Deleted);
            beta.Attributes.Should().Contain(a => a.Before.ToString()!.Contains("Beta Customer"));

            (await service.UninstallAsync(tenantId, "TestBp", cascade: false, Ct)).Success.Should().BeTrue();
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty("uninstalling the blueprint deletes its backups");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task SecondUpdateInARow_HasItsOwnBackupWithoutUnchangedValues()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("snaptwice");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();
            (await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Merge, null, Ct)).Success.Should().BeTrue();
            (await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Merge, null, Ct)).Success.Should().BeTrue();

            var snapshots = await Store().ListAsync(tenantId, "TestBp", Ct);

            snapshots.Should().HaveCount(2, "every update has its own backup");
            var second = (await Store().GetAsync(tenantId, snapshots[0].Id, Ct))!;
            second.FromVersion.Should().Be("2.0.0");
            second.Entities.Single(e => e.WellKnownName == "Alpha").Attributes.Select(a => a.Name)
                .Should().OnlyContain(n => n.StartsWith("RtBlueprint"), "the second update changes no content");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task ManyEntities_AreStoredInPartsAndReadBack_AndAFailedSaveLeavesNothing()
    {
        var tenantId = await fixture.CreateTestTenantAsync("snapmany");
        try
        {
            var snapshot = new BlueprintSnapshot
            {
                BlueprintName = "Big", FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Merge", CreatedAt = DateTime.UtcNow,
                Entities = Enumerable.Range(0, 3000).Select(i => new BlueprintSnapshotEntity
                {
                    CkTypeId = "Test/Customer", RtId = OctoObjectId.GenerateNewId().ToString()!, WellKnownName = $"c{i}",
                    Action = BlueprintSnapshotAction.Added
                }).ToList()
            };
            var store = Store(new BlueprintSnapshotOptions { MaxDocumentBytes = 60_000 });

            var id = await store.SaveAsync(tenantId, snapshot, Ct);

            var stored = (await store.GetAsync(tenantId, id, Ct))!;
            stored.PartCount.Should().BeGreaterThan(1);
            stored.Entities.Select(e => e.WellKnownName).Should().Equal(snapshot.Entities.Select(e => e.WellKnownName));

            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            snapshot.BlueprintName = "Canceled";
            snapshot.Id = string.Empty;
            var save = () => store.SaveAsync(tenantId, snapshot, canceled.Token);
            await save.Should().ThrowAsync<OperationCanceledException>();
            (await store.ListAsync(tenantId, "Canceled", Ct)).Should().BeEmpty("the transaction was aborted");

            (await store.PruneAsync(tenantId, "Big", 0, Ct)).Should().Be(1);
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty("all parts are deleted with their header");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task Update_WhoseBackupIsTooLarge_LeavesTheTenantUnchanged()
    {
        var service = fixture.GetBlueprintService();
        var options = fixture.GetService<IOptions<BlueprintSnapshotOptions>>().Value;
        var limit = options.MaxTotalBytes;
        var tenantId = await fixture.CreateTestTenantAsync("snaplimit");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();
            var before = (await QueryAsync(tenantId, CustomerType)).ToDictionary(e => e.RtId, e => e.RtVersion);
            options.MaxTotalBytes = 10;

            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, null, Ct);

            result.Success.Should().BeFalse();
            result.SnapshotErrorCode.Should().Be(BlueprintSnapshotErrorCodes.TooLarge);
            (await QueryAsync(tenantId, CustomerType)).ToDictionary(e => e.RtId, e => e.RtVersion).Should().Equal(before);
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty();
            (await fixture.GetBlueprintHistory().GetCurrentByBlueprintNameAsync(tenantId, "TestBp", Ct))!
                .BlueprintId.Should().Be(V1);
        }
        finally
        {
            options.MaxTotalBytes = limit;
            await fixture.DropTenantAsync(tenantId);
        }
    }
}
