using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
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

    private static BlueprintUpdateOptions WithBackup => new() { Snapshot = BlueprintSnapshotMode.AllowWithout };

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

            var preview = await service.PreviewUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, WithBackup, Ct);
            preview.Reversibility!.IsReversible.Should().BeTrue(
                string.Join("; ", preview.Reversibility.Reasons.Select(r => r.Message)));
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty("a preview writes nothing");

            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, WithBackup, Ct);

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            var header = (await Store().ListAsync(tenantId, "TestBp", Ct)).Should().ContainSingle().Subject;
            header.Id.Should().Be(result.SnapshotId);
            header.State.Should().Be(BlueprintSnapshotState.Completed);
            (header.FromVersion, header.ToVersion).Should().Be(("1.0.0", "2.0.0"));

            var snapshot = (await Store().GetAsync(tenantId, header.Id, Ct))!;
            var alpha = snapshot.Entities.Single(e => e.WellKnownName == "Alpha");
            alpha.Action.Should().Be(BlueprintSnapshotAction.Changed);
            // Before holds the old value only: "Street 1" alone would also match the new value "Street 1 (renamed)".
            alpha.Attributes.Should().Contain(a => a.Before.ToString()!.Contains("Street 1")
                                                   && !a.Before.ToString()!.Contains("(renamed)")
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

    /// <summary>AB#11340: base and derived type share a collection; every entity is saved with the type it is stored with.</summary>
    [Fact]
    public async Task FullUpdate_WithBaseAndDerivedType_SavesTheStoredTypesAndTheAssociations()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("snapderived");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, new BlueprintId("TestDerivedBp", "1.0.0"), force: false, Ct))
                .IsSuccess.Should().BeTrue();

            var result = await service.ApplyUpdateAsync(tenantId, new BlueprintId("TestDerivedBp", "2.0.0"),
                BlueprintUpdateMode.Full, WithBackup, Ct);

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            result.Reversibility!.IsReversible.Should().BeTrue();
            var entities = (await Store().GetAsync(tenantId, result.SnapshotId!, Ct))!.Entities;
            var deleted = entities.Where(e => e.Action == BlueprintSnapshotAction.Deleted).ToList();
            deleted.Select(e => (e.CkTypeId, e.WellKnownName)).Should().BeEquivalentTo(new[]
            {
                ("Test/Room", "OldRoom"), ("Test/TechnicalRoom", "OldTechnical"),
                ("Test/Room", "Changing") // the new seed makes it a TechnicalRoom
            });
            foreach (var entity in deleted)
            {
                var edge = entity.Associations.Should().ContainSingle(entity.WellKnownName).Subject;
                (edge.ExistedBefore, edge.OriginCkTypeId).Should().Be((true, entity.CkTypeId));
            }

            entities.Where(e => e.Action == BlueprintSnapshotAction.Added)
                .Select(e => (e.CkTypeId, e.WellKnownName)).Should().BeEquivalentTo(new[] { ("Test/TechnicalRoom", "Changing") });
            entities.Where(e => e.Action == BlueprintSnapshotAction.Changed)
                .Select(e => (e.CkTypeId, e.WellKnownName)).Should().BeEquivalentTo(new[]
                {
                    ("Test/HouseHold", "House"), ("Test/Room", "Kitchen"),
                    ("Test/TechnicalRoom", "Boiler"), ("Test/TechnicalRoom", "Server")
                });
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
            (await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Merge, WithBackup, Ct)).Success.Should().BeTrue();
            (await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Merge, WithBackup, Ct)).Success.Should().BeTrue();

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
    public async Task ASnapshotSavedAgain_KeepsItsId_AndHeadersAreListedWithoutPartsAndLocks()
    {
        var tenantId = await fixture.CreateTestTenantAsync("snapagain");
        try
        {
            var store = Store();
            BlueprintSnapshot Snapshot(string name) => new()
            {
                BlueprintName = name, FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Merge", CreatedAt = DateTime.UtcNow,
                Entities = [new BlueprintSnapshotEntity { CkTypeId = "Test/Customer", RtId = OctoObjectId.GenerateNewId().ToString()! }]
            };
            var first = Snapshot("First");
            var id = await store.SaveAsync(tenantId, first, Ct);
            await store.SaveAsync(tenantId, Snapshot("Second"), Ct);
            first.Entities.Add(new BlueprintSnapshotEntity
            {
                CkTypeId = "Test/Customer", RtId = OctoObjectId.GenerateNewId().ToString()!
            });

            (await store.SaveAsync(tenantId, first, Ct)).Should().Be(id);
            (await store.TryLockAsync(tenantId, "First", Ct)).Should().NotBeNull();

            (await store.GetAsync(tenantId, id, Ct))!.Entities.Should().HaveCount(2);
            (await store.ListAsync(tenantId, null, Ct)).Select(s => s.BlueprintName).Should().BeEquivalentTo("First", "Second");
            (await QueryAsync(tenantId, BackupType)).Should().HaveCount(5, "two headers, two parts and one lock");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task Lock_OfManyAtOnceOnlyOneGetsIt_AndACrashedOneIsReplacedByOne()
    {
        var tenantId = await fixture.CreateTestTenantAsync("snaplock");
        try
        {
            var store = Store();
            async Task<string> OneOfManyAsync()
            {
                var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.TryLockAsync(tenantId, "TestBp", Ct)));
                return tokens.Where(t => t != null).Should().ContainSingle().Subject!;
            }

            for (var round = 0; round < 10; round++)
            {
                await store.ReleaseLockAsync(tenantId, "TestBp", await OneOfManyAsync(), Ct);
            }

            var token = await OneOfManyAsync();
            (await store.TryLockAsync(tenantId, "Other", Ct)).Should().NotBeNull("the lock is per blueprint");
            (await store.RenewLockAsync(tenantId, "TestBp", token, Ct)).Should().BeTrue();
            (await store.RenewLockAsync(tenantId, "TestBp", "foreign", Ct)).Should().BeFalse();
            await store.ReleaseLockAsync(tenantId, "TestBp", "foreign", Ct);
            (await store.TryLockAsync(tenantId, "TestBp", Ct)).Should().BeNull("a foreign token releases nothing");

            // The update crashed: its time runs out.
            var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct);
            var held = (await QueryAsync(tenantId, BackupType)).Single(e =>
                e.GetAttributeStringValueOrDefault("BlueprintName") == "TestBp#lock");
            held.SetAttributeValue("SnapshotJson", AttributeValueTypesDto.String,
                """{"lockToken":"crashed","lockedUntil":"2020-01-01T00:00:00Z"}""");
            using (var session = await repository!.GetSessionAsync())
            {
                await repository.UpdateOneRtEntityByIdAsync(session, BackupType, held.RtId, held);
            }

            token = await OneOfManyAsync();
            await store.ReleaseLockAsync(tenantId, "TestBp", token, Ct);
            (await store.TryLockAsync(tenantId, "TestBp", Ct)).Should().NotBeNull();
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task ByDefault_AnUpdateWritesNoBackupDocument_AndThePreviewSaysSo()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("snapoff");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();

            var preview = await service.PreviewUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, Ct);
            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, null, Ct);

            preview.Warnings.Should().ContainSingle(w => w.StartsWith("No backup, no way back"));
            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            result.SnapshotId.Should().BeNull();
            result.Reversibility!.Reasons.Should().ContainSingle(r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task TwoUpdatesAtOnce_OneIsRefused_AndOneWholeBackupRemains()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("snaprace");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();
            var token = await Store().TryLockAsync(tenantId, "TestBp", Ct);

            var refused = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, WithBackup, Ct);

            refused.Success.Should().BeFalse();
            refused.SnapshotErrorCode.Should().Be(BlueprintSnapshotErrorCodes.Running);
            (await Store().ListAsync(tenantId, "TestBp", Ct)).Should().BeEmpty();
            await Store().ReleaseLockAsync(tenantId, "TestBp", token!, Ct);

            var accepted = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, WithBackup, Ct);

            accepted.Success.Should().BeTrue(string.Join("; ", accepted.Errors));
            (await Store().ListAsync(tenantId, "TestBp", Ct)).Should().ContainSingle()
                .Which.Id.Should().Be(accepted.SnapshotId);
            (await QueryAsync(tenantId, BackupType)).Should().NotContain(e =>
                e.GetAttributeStringValueOrDefault("BlueprintName")!.EndsWith("#lock"), "the reservation ends with the update");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task Update_WhoseBackupIsTooLarge_IsRefusedWhenRequired_AndRunsWhenAllowed()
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

            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full,
                new BlueprintUpdateOptions { Snapshot = BlueprintSnapshotMode.Required }, Ct);

            result.Success.Should().BeFalse();
            result.SnapshotErrorCode.Should().Be(BlueprintSnapshotErrorCodes.TooLarge);
            (await QueryAsync(tenantId, CustomerType)).ToDictionary(e => e.RtId, e => e.RtVersion).Should().Equal(before);
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty();
            (await fixture.GetBlueprintHistory().GetCurrentByBlueprintNameAsync(tenantId, "TestBp", Ct))!
                .BlueprintId.Should().Be(V1);

            var without = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, WithBackup, Ct);

            without.Success.Should().BeTrue(string.Join("; ", without.Errors));
            without.SnapshotId.Should().BeNull();
            without.Reversibility!.Reasons.Should().Contain(r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
            (await QueryAsync(tenantId, BackupType)).Should().BeEmpty();
        }
        finally
        {
            options.MaxTotalBytes = limit;
            await fixture.DropTenantAsync(tenantId);
        }
    }
}
