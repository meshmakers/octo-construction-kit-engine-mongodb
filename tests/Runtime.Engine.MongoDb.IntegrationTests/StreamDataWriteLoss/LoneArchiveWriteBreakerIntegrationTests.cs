using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Client;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StagingCopy;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     The premise of the archive memory-pressure tests, without any other writer: at
///     <see cref="ArchiveStressData.BreakerLimitBelowOneShardRequest" /> the write of one stress writer alone trips CrateDB's
///     query breaker, CrateDB answers it without an error, and the client writes the missing rows once more and then
///     fails with <see cref="StreamDataWriteIncompleteException" />. Once the limit is reset the breaker lets the same
///     write store every row. A trip that needs overlapping writers depends on timing; this one must not.
/// </summary>
[Trait("Category", "Stress")]
[Trait("Category", "LoadSensitive")]
[Collection(CrateMemoryPressureCollection.Name)]
public class LoneArchiveWriteBreakerIntegrationTests(CrateMemoryPressureFixture fixture)
{
    private const int Rows = ArchiveStressData.RowsPerWriter;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LoneWrite_TripsTheBreaker_FailsLoudlyAfterOneRetry_AndStoresEveryRowOnceTheLimitIsReset(bool guarded)
        => StressTestBudget.RunAsync("Lone archive write", ct => fixture.FailNamingHeapExhaustionAsync(async () =>
        {
            var tenant = CrateStagingCopyFixture.NewTenantId();
            try
            {
                var trippedTable = await CreateTableAsync(tenant, guarded, ct);
                var tripsBefore = await fixture.BreakerTripsAsync(ct);
                await fixture.SetQueryBreakerLimitAsync(ArchiveStressData.BreakerLimitBelowOneShardRequest, ct);
                Exception? writeError;
                try
                {
                    writeError = await Record.ExceptionAsync(() => WriteAsync(trippedTable, tenant, guarded));
                }
                finally
                {
                    await fixture.ResetQueryBreakerLimitAsync(ct);
                }

                var trips = await fixture.BreakerTripsAsync(ct) - tripsBefore;
                Assert.True(trips > 0,
                    $"A lone write of {Rows} rows did not trip the query breaker at {ArchiveStressData.BreakerLimitBelowOneShardRequest}.");
                var incomplete = Assert.IsType<StreamDataWriteIncompleteException>(writeError);
                Assert.Contains("also after one retry", incomplete.Message, StringComparison.Ordinal);
                Assert.Equal(trippedTable, incomplete.QualifiedTable);
                Assert.True(incomplete.RowsMissing > 0);

                var recoveredTable = await CreateTableAsync(tenant, guarded, ct);
                var skipped = await WriteAsync(recoveredTable, tenant, guarded);
                Assert.Empty(skipped);
                await fixture.SqlAsync($"REFRESH TABLE {recoveredTable}", ct);
                Assert.Equal(Rows, await fixture.CountAsync($"SELECT count(*) FROM {recoveredTable}", ct));
            }
            finally
            {
                await StressTestBudget.RunCleanupAsync(cleanupToken => fixture.DropTenantTablesAsync(tenant, cleanupToken));
            }
        }), fixture.KillRunningJobsAsync, TestContext.Current.CancellationToken);

    private async Task<string> CreateTableAsync(string tenant, bool guarded, CancellationToken ct)
    {
        var table = TenantSchema.QualifiedArchiveTable(tenant, OctoObjectId.GenerateNewId().ToString());
        await fixture.SqlAsync(ArchiveStressData.CreateTableDdl(table, guarded), ct);
        return table;
    }

    private Task<IReadOnlyList<SkippedArchiveRow>> WriteAsync(string table,
        string tenant, bool guarded)
    {
        var rows = Enumerable.Range(0, Rows).Select(index => new ArchiveStressData.Row(index, index, 2));
        return ArchiveStressData.PrepareWrite(fixture.Client, table, rows, tenant, guarded)();
    }
}
