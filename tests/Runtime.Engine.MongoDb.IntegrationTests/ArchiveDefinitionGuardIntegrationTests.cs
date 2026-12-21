using FakeItEasy;
using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#7872 against a real tenant: what an activated archive cannot apply is refused through <c>ImportRt</c>, the generic
///     entity API and a blueprint update, with a message that names the archive and the field. Everything else keeps
///     working, a re-apply of an unchanged definition first of all, and the writes of the stream data stores are not
///     touched.
/// </summary>
[Collection(ArchiveDefinitionGuardCollection.Name)]
public class ArchiveDefinitionGuardIntegrationTests(ArchiveDefinitionGuardFixture fixture)
{
    private static readonly RtCkId<CkTypeId> RollupType = new("System.StreamData/RollupArchive");
    private static readonly RtCkId<CkTypeId> RawType = new("System.StreamData/RawArchive");
    private const string SourceArchive = "6a7000000000000000000001";
    private const string Name = "guarded";

    private const string SumOfAmount =
        """
              - id: System.StreamData/RollupArchive.Aggregations
                value:
                  - ckRecordId: System.StreamData/CkRollupAggregation
                    attributes:
                      - id: System.StreamData/CkRollupAggregation.SourcePath
                        value: Amount.Value
                      - id: System.StreamData/CkRollupAggregation.Function
                        value: Sum
        """;

    private const string SourcesList =
        $"""
              - id: System.StreamData/RollupArchive.Sources
                value:
                  - ckRecordId: System.StreamData/CkRollupSourceReference
                    attributes:
                      - id: System.StreamData/CkRollupSourceReference.SourceArchiveRtId
                        value: {SourceArchive}
        """;

    private static string Column(string path) =>
        $"""
                  - ckRecordId: System.StreamData/CkArchiveColumn
                    attributes:
                      - id: System.StreamData/CkArchiveColumn.Path
                        value: {path}
                      - id: System.StreamData/CkArchiveColumn.Required
                        value: false
                      - id: System.StreamData/CkArchiveColumn.Indexed
                        value: true
        """;

    private static string Computed(string name, string resultType) => Computed(name, resultType, "amountvalue * 2");

    private static string Computed(string name, string resultType, string formula) =>
        $"""
                  - ckRecordId: System.StreamData/CkArchiveColumn
                    attributes:
                      - id: System.StreamData/CkArchiveColumn.Path
                        value: ""
                      - id: System.StreamData/CkArchiveColumn.Required
                        value: false
                      - id: System.StreamData/CkArchiveColumn.Indexed
                        value: true
                      - id: System.StreamData/CkArchiveColumn.Name
                        value: {name}
                      - id: System.StreamData/CkArchiveColumn.Formula
                        value: {formula}
                      - id: System.StreamData/CkArchiveColumn.ResultType
                        value: {resultType}
        """;

    private static string Entity(OctoObjectId rtId, RtCkId<CkTypeId> type, string attributes, string target = "Basic.Energy/EnergyMeasurement") =>
        $"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - System.StreamData-[1.8,2.0)
        entities:
          - rtId: {rtId}
            ckTypeId: {type}
            rtWellKnownName: {Name}
            associations: []
            attributes:
              - id: System.StreamData/Archive.TargetCkTypeId
                value: {target}
              - id: System.StreamData/Archive.Columns
                value:
        {Column("amountvalue_sum")}
        {attributes}
        """;

    private static string Rollup(OctoObjectId rtId, long bucketMs = 3_600_000, long lagMs = 300_000, string? extra = null,
        string aggregations = SumOfAmount, string sources = SourcesList, string target = "Basic.Energy/EnergyMeasurement") =>
        Entity(rtId, RollupType,
            $"""
            {sources}
                  - id: System.StreamData/RollupArchive.BucketSizeMs
                    value: {bucketMs}
                  - id: System.StreamData/RollupArchive.WatermarkLagMs
                    value: {lagMs}
            {aggregations}
            {extra}
            """, target);

    private static string Raw(OctoObjectId rtId, params string[] columns) =>
        $"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - System.StreamData-[1.8,2.0)
        entities:
          - rtId: {rtId}
            ckTypeId: {RawType}
            rtWellKnownName: {Name}
            associations: []
            attributes:
              - id: System.StreamData/Archive.TargetCkTypeId
                value: Basic.Energy/EnergyMeasurement
              - id: System.StreamData/Archive.Columns
                value:
        {string.Join("\n", columns)}
        """;

    // A seed attribute that sets the archive status, appended after the columns of Raw(...). Built as its own
    // literal instead of a string.Replace on a multi-line literal: the line endings of a raw literal follow the
    // checkout (CRLF on Windows with core.autocrlf), so a search text with "\n" silently matched nothing (AB#9383).
    private static string SeedStatus(CkArchiveStatus status) =>
        $"""
              - id: System.StreamData/Archive.Status
                value: {(int)status}
        """;

    private ITenantRepository Repository => fixture.GetSystemContext().GetSystemTenantRepository();

    private async Task ImportAsync(string yaml, ImportStrategy strategy)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab7872-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(file, yaml, TestContext.Current.CancellationToken);
        try
        {
            await fixture.GetService<IImportRtModelCommand>().ImportAsync(Repository, file, ExchangeMimeTypes.MimeTypeYaml, strategy);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task<OctoObjectId> CreateAsync(Func<OctoObjectId, string> yaml, CkArchiveStatus status = CkArchiveStatus.Activated)
    {
        var rtId = OctoObjectId.GenerateNewId();
        await ImportAsync(yaml(rtId), ImportStrategy.Insert);
        await fixture.TenantContext.GetArchiveRuntimeStore().SetStatusAsync(rtId, status);
        return rtId;
    }

    private async Task<object?> FirstActivatedAtOfAsync(OctoObjectId rtId, RtCkId<CkTypeId>? type = null)
    {
        var session = await Repository.GetSessionAsync();
        var entity = await Repository.GetRtEntityByRtIdAsync(session, new RtEntityId(type ?? RollupType, rtId));
        return entity!.Attributes.GetValueOrDefault("FirstActivatedAt");
    }

    private async Task<long?> BucketSizeOfAsync(OctoObjectId rtId)
    {
        var session = await Repository.GetSessionAsync();
        var entity = await Repository.GetRtEntityByRtIdAsync(session, new RtEntityId(RollupType, rtId));
        return entity!.GetAttributeValueOrDefault<long>("BucketSizeMs");
    }

    [Fact]
    public async Task AReApplyOfAnUnchangedDefinition_Passes()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum"), Computed("doubled", "Double")));

        await ImportAsync(Rollup(rollup), ImportStrategy.Upsert);
        await ImportAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double")), ImportStrategy.Upsert);
    }

    [Fact]
    public async Task AReApply_TakesAFunctionByNameOrKey_AndASourceInEitherStorageForm()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var byKey = SumOfAmount.Replace("value: Sum", $"value: {(int)CkRollupFunction.Sum}");
        var scalar = $"      - id: System.StreamData/RollupArchive.SourceArchiveRtId\n        value: {SourceArchive}";

        await ImportAsync(Rollup(rollup, aggregations: byKey), ImportStrategy.Upsert);
        await ImportAsync(Rollup(rollup, sources: scalar), ImportStrategy.Upsert);
        // Now stored in the scalar form; the list form names the same source.
        await ImportAsync(Rollup(rollup), ImportStrategy.Upsert);
    }

    public static TheoryData<string, Func<OctoObjectId, string>> FrozenRollupChanges => new()
    {
        { "BucketSizeMs", id => Rollup(id, bucketMs: 7_200_000) },
        { "Aggregations", id => Rollup(id, aggregations: SumOfAmount.Replace("value: Sum", "value: Max")) },
        { "Aggregations", id => Rollup(id, aggregations: SumOfAmount + "\n" + SumOfAmount[SumOfAmount.IndexOf("          - ckRecordId", StringComparison.Ordinal)..].Replace("Amount.Value", "Other")) },
        { "BucketAlignment", id => Rollup(id, extra: "      - id: System.StreamData/RollupArchive.BucketAlignment\n        value: CalendarDay") },
        { "ReferenceTimeZone", id => Rollup(id, extra: "      - id: System.StreamData/RollupArchive.ReferenceTimeZone\n        value: Europe/Vienna") },
        { "Sources", id => Rollup(id, sources: SourcesList.Replace(SourceArchive, "6a7000000000000000000002")) },
        { "TargetCkTypeId", id => Rollup(id, target: "Basic.Energy/Other") },
    };

    [Theory]
    [MemberData(nameof(FrozenRollupChanges))]
    public async Task ImportRt_AChangeAnActivatedRollupCannotApply_IsRefused_WithTheArchiveAndTheField(string field, Func<OctoObjectId, string> changed)
    {
        var rollup = await CreateAsync(id => Rollup(id));

        var act = () => ImportAsync(changed(rollup), ImportStrategy.Upsert);

        var refused = (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which;
        refused.Field.Should().Be(field);
        refused.Message.Should().Contain(rollup.ToString()).And.Contain(Name).And.Contain(field).And.Contain("needs a new archive");
        (await BucketSizeOfAsync(rollup)).Should().Be(3_600_000, "nothing was written");
    }

    // Seeds import their archives as Disabled, before any table exists; the seed must stay free to change.
    [Fact]
    public async Task ImportRt_ADisabledRollupThatWasNeverActivated_StaysEditable()
    {
        var rollup = await CreateAsync(id => Rollup(id), CkArchiveStatus.Disabled);

        await ImportAsync(Rollup(rollup, bucketMs: 7_200_000), ImportStrategy.Upsert);

        (await BucketSizeOfAsync(rollup)).Should().Be(7_200_000);
    }

    // Disable, change, enable must not be a way around the guard: enabling meets the same table.
    [Fact]
    public async Task ImportRt_ADisabledRollupThatWasActivated_IsRefused()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        await fixture.TenantContext.GetArchiveRuntimeStore().SetStatusAsync(rollup, CkArchiveStatus.Disabled);

        var act = () => ImportAsync(Rollup(rollup, bucketMs: 7_200_000), ImportStrategy.Upsert);

        (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("BucketSizeMs");
        (await BucketSizeOfAsync(rollup)).Should().Be(3_600_000, "nothing was written");
    }

    [Fact]
    public async Task ImportRt_ADisabledRawArchiveThatWasActivated_RefusesRemovingAColumn()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum"), Computed("doubled", "Double")));
        await fixture.TenantContext.GetArchiveRuntimeStore().SetStatusAsync(raw, CkArchiveStatus.Disabled);

        var act = () => ImportAsync(Raw(raw, Column("amountvalue_sum")), ImportStrategy.Upsert);

        await act.Should().ThrowAsync<ArchiveSchemaImmutableException>();
    }

    // A rollup disabled before FirstActivatedAt existed carries no stamp, but activation left its watermark.
    [Fact]
    public async Task ImportRt_ADisabledRollupWithAWatermarkButNoStamp_IsRefused()
    {
        var rollup = await CreateAsync(id => Rollup(id,
            extra: "      - id: System.StreamData/RollupArchive.LastAggregatedBucketEnd\n        value: 2026-01-01T00:00:00Z"), CkArchiveStatus.Disabled);

        var act = () => ImportAsync(Rollup(rollup, bucketMs: 7_200_000), ImportStrategy.Upsert);

        (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("BucketSizeMs");
    }

    // Activated before FirstActivatedAt existed and still Activated today: the marker is set when it stops, so it stays guarded.
    [Fact]
    public async Task SetStatus_StampsAnArchiveLeavingActivatedWithoutAStamp_AndItStaysGuarded()
    {
        var raw = OctoObjectId.GenerateNewId();
        await ImportAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double"), SeedStatus(CkArchiveStatus.Activated)),
            ImportStrategy.Insert);
        (await fixture.TenantContext.GetArchiveRuntimeStore().GetAsync(raw))!.Status.Should().Be(CkArchiveStatus.Activated, "the seed imports the archive as activated");
        (await FirstActivatedAtOfAsync(raw, RawType)).Should().BeNull();

        await fixture.TenantContext.GetArchiveRuntimeStore().SetStatusAsync(raw, CkArchiveStatus.Disabled);

        (await FirstActivatedAtOfAsync(raw, RawType)).Should().NotBeNull();
        var act = () => ImportAsync(Raw(raw, Column("amountvalue_sum")), ImportStrategy.Upsert);
        await act.Should().ThrowAsync<ArchiveSchemaImmutableException>();
    }

    [Fact]
    public async Task SetStatus_StampsTheFirstActivation_AndKeepsIt()
    {
        var rollup = await CreateAsync(id => Rollup(id), CkArchiveStatus.Disabled);
        var store = fixture.TenantContext.GetArchiveRuntimeStore();
        (await FirstActivatedAtOfAsync(rollup)).Should().BeNull("a seed import is no activation");

        await store.SetStatusAsync(rollup, CkArchiveStatus.Activated);
        var first = await FirstActivatedAtOfAsync(rollup);
        await store.SetStatusAsync(rollup, CkArchiveStatus.Disabled);
        await store.SetStatusAsync(rollup, CkArchiveStatus.Activated);

        first.Should().NotBeNull();
        (await FirstActivatedAtOfAsync(rollup)).Should().Be(first);
    }

    // The stamp is runtime state: a re-import of the seed, which never declares it, must not reset it.
    [Fact]
    public async Task ImportRt_KeepsTheFirstActivation()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var first = await FirstActivatedAtOfAsync(rollup);

        await ImportAsync(Rollup(rollup), ImportStrategy.Upsert);

        (await FirstActivatedAtOfAsync(rollup)).Should().Be(first);
    }

    [Fact]
    public async Task TheEntityApi_RefusesAnItemUpdateOfTheAggregations()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var update = EntityUpdateInfo<RtEntity>.CreateRecordArrayItemUpdate(new RtEntityId(RollupType, rollup),
            new RtEntity { RtId = rollup, CkTypeId = RollupType },
            [new RtRecordArrayItemUpdate("Aggregations", "SourcePath", "Amount.Value", new Dictionary<string, object?> { ["TargetColumnName"] = "other" })]);

        var act = () => ApplyAsync(update);

        (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("Aggregations");
    }

    [Fact]
    public async Task ImportRt_WhatMayChange_Passes_AndAnArchiveNotYetActivatedStaysEditable()
    {
        var activated = await CreateAsync(id => Rollup(id));
        var created = await CreateAsync(id => Rollup(id), CkArchiveStatus.Created);
        var failed = await CreateAsync(id => Rollup(id), CkArchiveStatus.Failed);

        await ImportAsync(Rollup(activated, lagMs: 600_000,
            extra: "      - id: System.StreamData/RollupArchive.CarryLookbackMs\n        value: 1000"), ImportStrategy.Upsert);
        await ImportAsync(Rollup(created, bucketMs: 7_200_000), ImportStrategy.Upsert);
        await ImportAsync(Rollup(failed, bucketMs: 7_200_000), ImportStrategy.Upsert);

        (await BucketSizeOfAsync(created)).Should().Be(7_200_000);
        (await BucketSizeOfAsync(failed)).Should().Be(7_200_000);
    }

    [Fact]
    public async Task ImportRt_AnActivatedRawArchive_TakesANewColumn_AndRefusesRemovingOrRetyping()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum"), Computed("doubled", "Double")));

        await ImportAsync(Raw(raw, Column("amountvalue_sum"), Column("otherPath"), Computed("doubled", "Double")), ImportStrategy.Upsert);

        // AB#7997: added through the lifecycle, storage first.
        A.CallTo(() => fixture.StreamDataRepository.AddIngestedColumnStorageAsync(
            A<ArchiveSnapshot>.That.Matches(s => s.RtId == raw), "otherPath", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        (await ColumnsOfAsync(raw)).Should().Contain(c => c.Path == "otherPath");

        var removed = () => ImportAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double")), ImportStrategy.Upsert);
        var removal = (await removed.Should().ThrowAsync<ArchiveSchemaImmutableException>()).Which;
        removal.Field.Should().Be("Columns");
        removal.Message.Should().Contain("otherpath").And.Contain("cannot be removed").And.Contain(raw.ToString()).And.Contain("needs a new archive");

        var retyped = () => ImportAsync(Raw(raw, Column("amountvalue_sum"), Column("otherPath"), Computed("doubled", "Int")), ImportStrategy.Upsert);
        (await retyped.Should().ThrowAsync<ArchiveSchemaImmutableException>()).Which.Message.Should().Contain("type of column 'doubled'");
    }

    private async Task<IReadOnlyList<CkArchiveColumnSpec>> ColumnsOfAsync(OctoObjectId archive)
        => (await fixture.TenantContext.GetArchiveRuntimeStore().GetAsync(archive))!.Columns;

    private async Task<IImportRtModelCommand> ImportCommandAsync(string yaml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab7997-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(file, yaml, TestContext.Current.CancellationToken);
        var command = fixture.GetService<IImportRtModelCommand>();
        try
        {
            await command.ImportAsync(Repository, file, ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert);
        }
        finally
        {
            File.Delete(file);
        }

        return command;
    }

    // AB#7997: a seed that adds a computed column to an activated archive goes through the computed-column add: the column is
    // persisted Pending, its storage added, a backfill job queued, and it waits in Backfilling for the background drain.
    [Fact]
    public async Task ImportRt_AComputedColumnAddedToAnActivatedArchive_QueuesItsBackfill_AndTheResultReportsIt()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")));

        var command = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("tripled", "Double")));

        var column = (await ColumnsOfAsync(raw)).Single(c => c.Name == "tripled");
        column.ComputedState.Should().Be(ComputedColumnState.Backfilling);
        column.Formula.Should().Be("amountvalue * 2");
        A.CallTo(() => fixture.StreamDataRepository.AddComputedColumnStorageAsync(
            A<ArchiveSnapshot>.That.Matches(s => s.RtId == raw), "tripled", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        var job = (await fixture.TenantContext.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Single();
        job.IsComputedColumnBackfill.Should().BeTrue();
        var addition = command.ArchiveColumnAdditions.Should().ContainSingle().Which;
        addition.Should().BeEquivalentTo(new RtImportArchiveColumnAddition(raw, Name, "tripled", true, job.RtId, null));

        // A second apply of the same seed finds the column in place and changes nothing.
        var again = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("tripled", "Double")));
        again.ArchiveColumnAdditions.Should().BeEmpty();
        (await fixture.TenantContext.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Should().ContainSingle();
    }

    // AB#7997: the definition never names a column its table lacks. A failed ADD COLUMN leaves the column out, the import
    // reports it, and the next run of the same import adds it.
    [Fact]
    public async Task ImportRt_WhenTheStorageOfANewColumnFails_TheDefinitionStaysWithoutIt_AndARerunAddsIt()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")));
        A.CallTo(() => fixture.StreamDataRepository.AddIngestedColumnStorageAsync(
                A<ArchiveSnapshot>.That.Matches(s => s.RtId == raw), "late", A<CancellationToken>._))
            .Throws(new ArchiveActivationFailedException(raw, new InvalidOperationException("CrateDB is away"))).Once();

        var act = () => ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Column("late")));

        var failure = (await act.Should().ThrowAsync<ArchiveColumnAdditionFailedException>()).Which;
        failure.Message.Should().Contain("late").And.Contain("CrateDB is away").And.Contain("run the import again");
        failure.Additions.Should().ContainSingle(a => a.Column == "late" && !a.Succeeded);
        (await ColumnsOfAsync(raw)).Should().NotContain(c => c.Path == "late");

        await ImportAsync(Raw(raw, Column("amountvalue_sum"), Column("late")), ImportStrategy.Upsert);

        (await ColumnsOfAsync(raw)).Should().Contain(c => c.Path == "late");
    }

    // AB#7997 (review): a seed naming the same new column twice adds it once; the duplicate does not reach the definition.
    [Fact]
    public async Task ImportRt_TheSameNewColumnTwice_IsAddedOnce()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")));

        var command = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Column("twice"), Column("Twice")));

        (await ColumnsOfAsync(raw)).Count(c => string.Equals(c.Path, "twice", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
        command.ArchiveColumnAdditions.Should().ContainSingle(a => a.Column == "twice" && a.Succeeded);
        A.CallTo(() => fixture.StreamDataRepository.AddIngestedColumnStorageAsync(
            A<ArchiveSnapshot>.That.Matches(s => s.RtId == raw), A<string>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    // AB#7997: a disabled archive keeps its table, but the lifecycle adds columns to an activated one only.
    [Fact]
    public async Task ImportRt_AColumnAddedToADisabledArchiveThatWasActivated_IsRefused_AndNothingIsWritten()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")));
        await fixture.TenantContext.GetArchiveRuntimeStore().SetStatusAsync(raw, CkArchiveStatus.Disabled);

        var act = () => ImportAsync(Raw(raw, Column("amountvalue_sum"), Column("otherPath")), ImportStrategy.Upsert);

        (await act.Should().ThrowAsync<ArchiveSchemaImmutableException>()).Which.Message.Should().Contain("enable it first");
        (await ColumnsOfAsync(raw)).Should().ContainSingle();
    }

    // A seed of an archive that was never activated has no table: the column is written with the definition, as before.
    [Fact]
    public async Task ImportRt_AColumnAddedToAnArchiveNotYetActivated_IsWrittenWithTheDefinition()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")), CkArchiveStatus.Created);

        var command = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Column("otherPath")));

        (await ColumnsOfAsync(raw)).Should().Contain(c => c.Path == "otherPath");
        command.ArchiveColumnAdditions.Should().BeEmpty();
    }

    private static EntityUpdateInfo<RtEntity> UpdateOf(OctoObjectId rtId, RtCkId<CkTypeId> type, string attribute, object? value)
    {
        var entity = new RtEntity { RtId = rtId, CkTypeId = type };
        entity.SetAttributeValue(attribute, value is long ? AttributeValueTypesDto.Int64 : AttributeValueTypesDto.RecordArray, value);
        return EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(type, rtId), entity);
    }

    private async Task ApplyAsync(EntityUpdateInfo<RtEntity> update)
    {
        var session = await Repository.GetSessionAsync();
        session.StartTransaction();
        await Repository.ApplyChangesAsync(session, [update], [], new OperationResult());
        await session.CommitTransactionAsync();
    }

    [Fact]
    public async Task TheEntityApi_RefusesTheBucketSizeOfAnActivatedRollup_AndTakesItsLag()
    {
        var rollup = await CreateAsync(id => Rollup(id));

        var act = () => ApplyAsync(UpdateOf(rollup, RollupType, "BucketSizeMs", 7_200_000L));

        (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("BucketSizeMs");
        await ApplyAsync(UpdateOf(rollup, RollupType, "WatermarkLagMs", 600_000L));
    }

    // AB#11227: GetRtEntityByRtIdAsync applies the caller's read filter. A caller who may write the archive but not
    // read it (role-less, default reader rule in Enforce, no write policy) must still be judged against the stored
    // definition - the guard reads raw. With the filtered read the stored archive would read as null and the frozen
    // change would pass.
    [Fact]
    public async Task TheEntityApi_ACallerWhoMayWriteButNotRead_IsStillRefusedTheFrozenChange()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var caller = new RtSecurityContext
        {
            SubjectId = "client-archive-writer", Roles = [], PrincipalKind = RtPrincipalKind.Client
        }.WithClientId("archive-writer-client");

        fixture.Resolver.DefaultReadPolicy = new RtDefaultReadPolicy(RtDefaultReadMode.Enforce,
            RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
            RtDefaultReadPolicy.DefaultReplacementRolesByModel);
        try
        {
            using (var readSession = await Repository.GetSessionAsync(caller))
            {
                (await Repository.GetRtEntityByRtIdAsync(readSession, new RtEntityId(RollupType, rollup)))
                    .Should().BeNull("the precondition: the caller cannot read the archive by id");
            }

            async Task ApplyAsCallerAsync(EntityUpdateInfo<RtEntity> update)
            {
                using var session = await Repository.GetSessionAsync(caller);
                session.StartTransaction();
                await Repository.ApplyChangesAsync(session, [update], [], new OperationResult());
                await session.CommitTransactionAsync();
            }

            var act = () => ApplyAsCallerAsync(UpdateOf(rollup, RollupType, "BucketSizeMs", 7_200_000L));

            (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("BucketSizeMs");
            // What may change still passes for that caller: the write itself is allowed.
            await ApplyAsCallerAsync(UpdateOf(rollup, RollupType, "WatermarkLagMs", 600_000L));
        }
        finally
        {
            fixture.Resolver.DefaultReadPolicy = null;
        }

        (await BucketSizeOfAsync(rollup)).Should().Be(3_600_000L);
    }

    [Fact]
    public async Task TheEntityApi_RefusesEmptyingTheSources_AndAnUpdateThatDoesNotTouchThemPasses()
    {
        var rollup = await CreateAsync(id => Rollup(id));

        var act = () => ApplyAsync(UpdateOf(rollup, RollupType, "Sources", new List<RtRecord>()));

        (await act.Should().ThrowAsync<RollupSchemaImmutableException>()).Which.Field.Should().Be("Sources");
    }

    [Fact]
    public async Task TheEntityApi_RefusesEmptyingTheColumnsOfAnActivatedRawArchive()
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum")));

        var act = () => ApplyAsync(UpdateOf(raw, RawType, "Columns", new List<RtRecord>()));

        (await act.Should().ThrowAsync<ArchiveSchemaImmutableException>()).Which.Field.Should().Be("Columns");
    }

    // The lifecycle of a computed column and the bookkeeping of a rollup are the stores' own writes.
    [Fact]
    public async Task TheStreamDataStores_KeepWriting()
    {
        var store = fixture.TenantContext.GetArchiveRuntimeStore();
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum"), Computed("doubled", "Double")));

        await store.RemoveComputedColumnAsync(raw, "doubled");

        var rollups = fixture.TenantContext.GetRollupArchiveRuntimeStore()!;
        var rollup = await CreateAsync(id => Rollup(id));
        await rollups.AdvanceWatermarkAsync(rollup, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await rollups.RecordRunFailureAsync(rollup, "Column unknown: x", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await rollups.RecordRunFailureAsync(rollup, "Column unknown: y", new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc));

        var failing = await rollups.GetAsync(rollup);
        failing!.ConsecutiveRunFailures.Should().Be(2);

        await rollups.ClearRunFailureAsync(rollup);

        (await rollups.GetAsync(rollup))!.ConsecutiveRunFailures.Should().Be(0);
        var session = await Repository.GetSessionAsync();
        var entity = await Repository.GetRtEntityByRtIdAsync(session, new RtEntityId(RollupType, rollup));
        entity!.Attributes.GetValueOrDefault("LastRunError").Should().BeNull();
    }

    [Fact]
    public async Task ABlueprintUpdate_ThatMeetsAFrozenChange_Fails_AndOneThatDoesNot_Passes()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("archguard");
        try
        {
            var tenant = await fixture.EnableStreamDataAsync(tenantId);
            var applied = await service.ApplyBlueprintAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.0.0"), force: false, ct);
            applied.IsSuccess.Should().BeTrue();
            var rollup = new OctoObjectId("6a7000000000000000007872");
            await tenant.GetArchiveRuntimeStore().SetStatusAsync(rollup, CkArchiveStatus.Activated);

            var allowed = await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.1.0"), BlueprintUpdateMode.Full, null, ct);
            allowed.Success.Should().BeTrue(string.Join("; ", allowed.Errors));

            foreach (var continueOnError in new[] { false, true })
            {
                var refused = await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "2.0.0"), BlueprintUpdateMode.Full,
                    new BlueprintUpdateOptions { ContinueOnError = continueOnError }, ct);

                refused.Success.Should().BeFalse();
                refused.Errors.Should().Contain(e => e.Contains("BucketSizeMs") && e.Contains("needs a new archive"));
            }
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    // AB#7997: a blueprint update whose seed adds columns to an activated archive adds them through the lifecycle and reports
    // them in the result.
    [Fact]
    public async Task ABlueprintUpdate_ThatAddsColumnsToAnActivatedArchive_AddsAndReportsThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("archcols");
        try
        {
            var tenant = await fixture.EnableStreamDataAsync(tenantId);
            (await service.ApplyBlueprintAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.0.0"), force: false, ct)).IsSuccess.Should().BeTrue();
            (await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.2.0"), BlueprintUpdateMode.Full, null, ct))
                .Success.Should().BeTrue();
            var raw = new OctoObjectId("6a7000000000000000007997");
            await tenant.GetArchiveRuntimeStore().SetStatusAsync(raw, CkArchiveStatus.Activated);

            var updated = await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.3.0"), BlueprintUpdateMode.Full,
                new BlueprintUpdateOptions { Snapshot = BlueprintSnapshotMode.AllowWithout }, ct);

            updated.Success.Should().BeTrue(string.Join("; ", updated.Errors));
            // AB#11302: a column of an archive with a table cannot be removed again, so there is no way back.
            updated.Reversibility!.Reasons.Should().Contain(r => r.Cause == BlueprintIrreversibleCause.ArchiveChange);
            updated.ArchiveColumnsAdded.Select(a => (a.Column, a.IsComputed, a.Succeeded))
                .Should().Equal(("dischargingPower", false, true), ("dischargeKw", true, true));
            var columns = (await tenant.GetArchiveRuntimeStore().GetAsync(raw))!.Columns;
            columns.Should().Contain(c => c.Path == "dischargingPower");
            columns.Single(c => c.Name == "dischargeKw").ComputedState.Should().Be(ComputedColumnState.Backfilling);
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    /// <summary>
    /// AB#8255: a computed column whose formula was changed once (UpdateComputedColumnFormula) is at version 1 - its values
    /// live in the physical column <c>{name}__v1</c>. Puts a computed column <paramref name="name" /> of an activated raw
    /// archive into that state.
    /// </summary>
    private async Task<OctoObjectId> CreateWithComputedAtVersion1Async(string name, string formula,
        CkArchiveStatus status = CkArchiveStatus.Activated)
    {
        var raw = await CreateAsync(id => Raw(id, Column("amountvalue_sum"), Computed(name, "Double", formula)));
        var store = fixture.TenantContext.GetArchiveRuntimeStore();
        await store.SwapComputedColumnFormulaAsync(raw, name, formula, 1);
        await store.SetComputedColumnStateAsync(raw, name, ComputedColumnState.Active);
        if (status != CkArchiveStatus.Activated)
        {
            await store.SetStatusAsync(raw, status);
        }

        return raw;
    }

    // AB#8255: the seed carries no runtime state of a column. A re-apply with the live formula keeps the version pointer and
    // the state; before, the full replace reset the column to version 0, so reads hit the stale physical column.
    [Fact]
    public async Task ImportRt_AnUnchangedFormula_KeepsTheVersionAndStateOfAComputedColumn()
    {
        var raw = await CreateWithComputedAtVersion1Async("doubled", "amountvalue * 2");

        var command = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double", "amountvalue * 2")));

        var column = (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled");
        column.ComputedVersion.Should().Be(1);
        column.ComputedState.Should().Be(ComputedColumnState.Active);
        column.Formula.Should().Be("amountvalue * 2");
        column.HasPendingFormula.Should().BeFalse();
        command.ArchiveFormulaChanges.Should().BeEmpty();
        (await fixture.TenantContext.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Should().BeEmpty();
    }

    // AB#8255: a seed that names a runtime member of a column does not overwrite the stored one.
    [Fact]
    public async Task ImportRt_ARuntimeMemberInTheSeed_DoesNotOverwriteTheStoredOne()
    {
        var raw = await CreateWithComputedAtVersion1Async("doubled", "amountvalue * 2");
        var seed = Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double", "amountvalue * 2")) +
                   """

                                 - id: System.StreamData/CkArchiveColumn.ComputedVersion
                                   value: 0
                   """;

        await ImportCommandAsync(seed);

        (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled").ComputedVersion.Should().Be(1);
    }

    // AB#8255: a changed seed formula goes through the versioned change of UpdateComputedColumnFormula: the definition keeps
    // the live formula and version until the backfill of the new one swaps them; the change is queued and reported. The
    // same seed again while the change runs is no second change.
    [Fact]
    public async Task ImportRt_AChangedFormula_IsQueuedAsAVersionedChangeWithBackfill_AndReported()
    {
        var raw = await CreateWithComputedAtVersion1Async("doubled", "amountvalue * 2");

        var command = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double", "amountvalue * 3")));

        var column = (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled");
        column.Formula.Should().Be("amountvalue * 2");
        column.ComputedVersion.Should().Be(1);
        column.ComputedState.Should().Be(ComputedColumnState.Active);
        column.PendingFormula.Should().Be("amountvalue * 3");
        A.CallTo(() => fixture.StreamDataRepository.AddPendingComputedColumnStorageAsync(
            A<ArchiveSnapshot>.That.Matches(s => s.RtId == raw), "doubled", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        var job = (await fixture.TenantContext.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Single();
        command.ArchiveFormulaChanges.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new RtImportComputedFormulaChange(raw, Name, "doubled", "amountvalue * 3", job.RtId, null));

        var again = await ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double", "amountvalue * 3")));

        again.ArchiveFormulaChanges.Should().BeEmpty();
        var unchanged = (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled");
        unchanged.PendingFormula.Should().Be("amountvalue * 3");
        unchanged.ComputedVersion.Should().Be(1);
        (await fixture.TenantContext.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Should().ContainSingle();
    }

    // AB#8255: like a new column, a formula change needs the table to be written; a disabled archive that was activated
    // refuses it before anything is written.
    [Fact]
    public async Task ImportRt_AChangedFormulaOnADisabledArchiveThatWasActivated_IsRefused_AndNothingIsWritten()
    {
        var raw = await CreateWithComputedAtVersion1Async("doubled", "amountvalue * 2", CkArchiveStatus.Disabled);

        var act = () => ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), Computed("doubled", "Double", "amountvalue * 3")));

        (await act.Should().ThrowAsync<ArchiveSchemaImmutableException>()).Which.Message.Should()
            .Contain("formula of computed column 'doubled'").And.Contain("Activated");
        var column = (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled");
        column.Formula.Should().Be("amountvalue * 2");
        column.ComputedVersion.Should().Be(1);
    }

    // AB#8255: a seed that drops the formula of a computed column would lose the live formula; refused, nothing written.
    [Fact]
    public async Task ImportRt_ASeedThatDropsTheFormulaOfAComputedColumn_IsRefused_AndNothingIsWritten()
    {
        var raw = await CreateWithComputedAtVersion1Async("doubled", "amountvalue * 2");
        var lines = Computed("doubled", "Double", "amountvalue * 2").Split('\n').ToList();
        lines.RemoveRange(lines.FindIndex(l => l.Contains("CkArchiveColumn.Formula")), 2);
        var withoutFormula = string.Join('\n', lines);
        withoutFormula.Should().NotContain("CkArchiveColumn.Formula");

        var act = () => ImportCommandAsync(Raw(raw, Column("amountvalue_sum"), withoutFormula));

        await act.Should().ThrowAsync<ArchiveSchemaImmutableException>();
        var column = (await ColumnsOfAsync(raw)).Single(c => c.Name == "doubled");
        column.Formula.Should().Be("amountvalue * 2");
        column.ComputedVersion.Should().Be(1);
    }

    // AB#8255 through a blueprint: an update with the live formula keeps the column at version 1; an update with a changed
    // formula queues the versioned change and reports it.
    [Fact]
    public async Task ABlueprintUpdate_KeepsTheVersionOfAComputedColumn_AndTurnsAChangedFormulaIntoAVersionedChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("archver");
        try
        {
            var tenant = await fixture.EnableStreamDataAsync(tenantId);
            (await service.ApplyBlueprintAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.3.0"), force: false, ct)).IsSuccess.Should().BeTrue();
            var raw = new OctoObjectId("6a7000000000000000007997");
            var store = tenant.GetArchiveRuntimeStore();
            await store.SetStatusAsync(raw, CkArchiveStatus.Activated);
            await store.SwapComputedColumnFormulaAsync(raw, "dischargeKw", "dischargingpower / 1000", 1);
            await store.SetComputedColumnStateAsync(raw, "dischargeKw", ComputedColumnState.Active);

            var same = await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.4.0"), BlueprintUpdateMode.Full, null, ct);

            same.Success.Should().BeTrue(string.Join("; ", same.Errors));
            same.ArchiveFormulaChanges.Should().BeEmpty();
            var kept = (await store.GetAsync(raw))!.Columns.Single(c => c.Name == "dischargeKw");
            kept.ComputedVersion.Should().Be(1);
            kept.ComputedState.Should().Be(ComputedColumnState.Active);

            var changed = await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.5.0"), BlueprintUpdateMode.Full, null, ct);

            changed.Success.Should().BeTrue(string.Join("; ", changed.Errors));
            var change = changed.ArchiveFormulaChanges.Should().ContainSingle().Which;
            change.Column.Should().Be("dischargeKw");
            change.Formula.Should().Be("dischargingpower / 1000 * 2");
            change.BackfillJobRtId.Should().NotBeNull();
            changed.Warnings.Should().Contain(w => w.Contains("dischargeKw") && w.Contains("new column version with backfill"));
            var pending = (await store.GetAsync(raw))!.Columns.Single(c => c.Name == "dischargeKw");
            pending.Formula.Should().Be("dischargingpower / 1000");
            pending.ComputedVersion.Should().Be(1);
            pending.PendingFormula.Should().Be("dischargingpower / 1000 * 2");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    // AB#8332 (prod-1 energyiq): the archive lifecycle appends the columns a seed adds, so after the install the tenant holds
    // the columns in another order than the seed. Columns are identified by key: a re-apply with the same columns in another
    // order is no change in the preview, and the update keeps the order, the version and the state of the computed column -
    // no new backfill.
    [Fact]
    public async Task ABlueprintUpdate_WithTheSameColumnsInAnotherOrder_IsNoChange_AndKeepsTheComputedColumn()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("archorder");
        try
        {
            var tenant = await fixture.EnableStreamDataAsync(tenantId);
            (await service.ApplyBlueprintAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.0.0"), force: false, ct)).IsSuccess.Should().BeTrue();
            (await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.2.0"), BlueprintUpdateMode.Full, null, ct))
                .Success.Should().BeTrue();
            var raw = new OctoObjectId("6a7000000000000000007997");
            var store = tenant.GetArchiveRuntimeStore();
            await store.SetStatusAsync(raw, CkArchiveStatus.Activated);
            (await service.ApplyUpdateAsync(tenantId, new BlueprintId("ArchiveGuardBp", "1.3.0"), BlueprintUpdateMode.Full, null, ct))
                .Success.Should().BeTrue();
            await store.SetComputedColumnStateAsync(raw, "dischargeKw", ComputedColumnState.Active);
            var jobsBefore = (await tenant.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Count;
            string?[] TenantOrder = ["amountvalue_sum", "dischargingPower", "dischargeKw"];
            (await store.GetAsync(raw))!.Columns.Select(c => c.Name ?? c.Path).Should().Equal(TenantOrder);

            var reordered = new BlueprintId("ArchiveGuardBp", "1.6.0");
            var preview = await service.PreviewUpdateAsync(tenantId, reordered, BlueprintUpdateMode.Full, ct);

            preview.Changes.Should().NotContain(c => c.EntityId == raw.ToString(),
                "the seed lists the same columns in another order and carries no runtime state of the computed column");

            var updated = await service.ApplyUpdateAsync(tenantId, reordered, BlueprintUpdateMode.Full, null, ct);

            updated.Success.Should().BeTrue(string.Join("; ", updated.Errors));
            updated.ArchiveFormulaChanges.Should().BeEmpty();
            updated.ArchiveColumnsAdded.Should().BeEmpty();
            var columns = (await store.GetAsync(raw))!.Columns;
            columns.Select(c => c.Name ?? c.Path).Should().Equal(TenantOrder);
            var computed = columns.Single(c => c.Name == "dischargeKw");
            computed.ComputedVersion.Should().Be(0);
            computed.ComputedState.Should().Be(ComputedColumnState.Active);
            computed.Formula.Should().Be("dischargingpower / 1000");
            (await tenant.GetRecomputeJobStore().GetForArchiveAsync(raw, 10)).Should().HaveCount(jobsBefore);

            (await service.PreviewUpdateAsync(tenantId, reordered, BlueprintUpdateMode.Full, ct)).Changes
                .Should().NotContain(c => c.EntityId == raw.ToString());
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    /// <summary>
    ///     The lifecycle archives the entity first and drops its queued recompute work afterwards. An archived
    ///     entity takes no update any more, so the recompute state store skips that write instead of failing the delete.
    /// </summary>
    [Fact]
    public async Task DeleteOfAnArchive_EndsItsQueuedRecomputeWork_AndAReImportInheritsNoRange()
    {
        var rollup = await CreateAsync(id => Rollup(id));
        var stateStore = fixture.TenantContext.GetArchiveRecomputeStateStore();
        var jobStore = fixture.TenantContext.GetRecomputeJobStore();
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        await stateStore.EnqueueRecomputeRangesAsync(rollup,
            [new ArchiveRecomputeRange(rollup, from, from.AddDays(1), null, from)]);
        var job = await jobStore.CreateAsync(new RecomputeJobSnapshot(OctoObjectId.Empty, rollup,
            RecomputeJobState.Pending, RecomputeTrigger.Manual, from, from.AddDays(1), null, null, null, null, null, null,
            null, null));

        await fixture.TenantContext.GetArchiveLifecycleService()!.DeleteAsync(rollup);

        (await jobStore.GetAsync(job))!.State.Should().Be(RecomputeJobState.Failed);
        // a recompute that was running when the archive was deleted reports its failure afterwards
        await stateStore.MarkRecomputeFailedAsync(rollup, from, "the table is gone");

        await ImportAsync(Rollup(rollup), ImportStrategy.Insert);
        (await stateStore.GetPendingRecomputeRangesAsync(rollup)).Should().BeEmpty();
    }
}
