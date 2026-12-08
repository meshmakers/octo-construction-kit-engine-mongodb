using System.Globalization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Client;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Dtos;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StagingCopy;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     AB#8679 against a real CrateDB whose query circuit breaker trips under parallel multi-row writes. CrateDB ends
///     the affected shard requests and answers the statement without an error, so before the fix the rows were lost
///     silently: a guarded write reported them as <see cref="StreamDataSkipReason.LowerPrecedence" />, an unguarded
///     write reported nothing. Now every write either stores what it reports or throws
///     <see cref="StreamDataWriteIncompleteException" />; no row is lost without an error.
/// </summary>
/// <remarks>
///     Each round runs <see cref="Writers" /> parallel writers with <see cref="RowsPerWriter" /> rows each (three
///     multi-row statements per writer), every writer into an archive of its own. A single statement stays far below the
///     breaker limit; the breaker trips only when the writers' statements overlap. So every writer builds its data points
///     before the round starts, all writers are released together (<see cref="StressRounds.ReleaseTogetherAsync" />),
///     and an uncounted warm-up round at the default limits opens the connections and warms both JVM and client first.
///     A test runs at least <see cref="MinimumRounds" /> rounds and goes on until a round tripped the breaker,
///     <see cref="RoundWindow" /> has passed or CrateDB's heap is too full for another round
///     (<see cref="CrateMemoryPressureFixture.HeapShareForAnotherRound" />). The verdict per writer reads the table after
///     <c>REFRESH</c>. A test that saw no breaker trip even then proves nothing and is skipped with that reason instead of
///     passing. A CrateDB that runs out of heap fails the test with that reason; it is not the loud failure the test
///     looks for. Each test runs within
///     its <see cref="StressTestBudget" />: a write that never returns fails the test instead of hanging it.
/// </remarks>
// Stress test: own CrateDB with absolute query breaker limits, minutes of load. Not in the CI integration step
// (filter Category!=Stress); runs in the octo-construction-kit-engine-mongodb-Performance pipeline.
[Trait("Category", "Stress")]
[Trait("Category", "LoadSensitive")]
[Collection(CrateMemoryPressureCollection.Name)]
public class ArchiveWriteUnderMemoryPressureIntegrationTests(CrateMemoryPressureFixture fixture)
{
    private const int Writers = 8;
    private const int RowsPerWriter = 2500;
    private const int MinimumRounds = 3;

    /// <summary>
    ///     How long rounds may go on looking for a breaker trip: half the stress budget, so the last round, its
    ///     verdict and the clean-up still fit into the budget.
    /// </summary>
    private static readonly TimeSpan RoundWindow = StressTestBudget.Default / 2;

    private static readonly RtCkId<CkTypeId> Type = new("Test", new CkTypeId("Meter"));
    private static readonly DateTime Origin = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ArchiveConflictKey[] Precedence =
    [
        new(ArchiveConflictKey.OriginKey, ConflictKeyOrder.HigherWins),
        new("dataquality", ConflictKeyOrder.LowerWins)
    ];

    private static readonly ArchiveColumnDdl[] Columns =
    [
        new("Value", new CrateColumnType.Primitive("DOUBLE PRECISION"), false, false),
        new("DataQuality", new CrateColumnType.Primitive("INTEGER"), false, false),
        new("Note", new CrateColumnType.Primitive("TEXT"), false, false)
    ];

    private static readonly string[] UserColumns = ["value", "dataquality", "note"];

    // A long text per row makes each shard request large enough for the breaker.
    private static readonly string Note = new('x', 2000);

    private sealed record Outcome(int Writer, Exception? Error, IReadOnlyList<SkippedArchiveRow> Skipped);

    /// <summary>
    ///     Absolute query breaker limit of the guarded write, equivalent to 25% of the original 512 MiB heap. One guarded
    ///     upsert request (with RETURNING) is accounted at about 170 MB (CrateDB log 2026-12-08), so the writes trip it.
    ///     Keeping the limit independent of the heap size preserves the pressure while giving normal queries headroom.
    /// </summary>
    private const string GuardedBreakerLimit = "128mb";

    /// <summary>
    ///     Absolute query breaker limit of the unguarded write: 8 MiB, below one request. One unguarded upsert request of
    ///     this test is accounted at about 9 MB against the query breaker (CrateDB log 2026-12-08: 8.9 and 9.0 MB). At
    ///     the former 25.5 MB (5% of the original 512 MiB heap) no request ever tripped once the stress heap was 1 GiB:
    ///     15 rounds with all writers released together, 0 trips. Below one request the trip does not depend on how the
    ///     writers overlap, so the loud-failure path is exercised on every machine: 3 rounds, 167 trips, 23 of 24 writes
    ///     failed loudly.
    /// </summary>
    private const string UnguardedBreakerLimit = "8388608";

    [Fact]
    public Task GuardedWrites_StoreWhatTheyReport_OrFailLoudly()
        => StressTestBudget.RunAsync("Guarded archive write stress", ct => fixture.FailNamingHeapExhaustionAsync(async () =>
        {
            await WarmUpAsync(guarded: true, ct);
            await fixture.SetQueryBreakerLimitAsync(GuardedBreakerLimit, ct);
            try
            {
                await GuardedWritesAsync(ct);
            }
            finally
            {
                await fixture.ResetQueryBreakerLimitAsync(ct);
            }
        }), fixture.KillRunningJobsAsync, TestContext.Current.CancellationToken);

    [Fact]
    public Task UnguardedWrites_StoreEveryRow_OrFailLoudly()
        => StressTestBudget.RunAsync("Unguarded archive write stress", ct => fixture.FailNamingHeapExhaustionAsync(async () =>
        {
            await WarmUpAsync(guarded: false, ct);
            await fixture.SetQueryBreakerLimitAsync(UnguardedBreakerLimit, ct);
            try
            {
                await UnguardedWritesAsync(ct);
            }
            finally
            {
                await fixture.ResetQueryBreakerLimitAsync(ct);
            }
        }), fixture.KillRunningJobsAsync, TestContext.Current.CancellationToken);

    private async Task GuardedWritesAsync(CancellationToken ct)
    {
        var failures = new List<string>();
        var loud = 0;

        var rounds = await StressRounds.RunUntilTrippedAsync(MinimumRounds, RoundWindow, async (round, roundToken) =>
        {
            var tripsBefore = await fixture.BreakerTripsAsync(roundToken);
            var tenant = CrateStagingCopyFixture.NewTenantId();
            try
            {
                var tables = Enumerable.Range(0, Writers)
                    .Select(_ => TenantSchema.QualifiedArchiveTable(tenant, OctoObjectId.GenerateNewId().ToString())).ToArray();
                foreach (var table in tables)
                {
                    await fixture.SqlAsync(ArchiveDdlGenerator.GenerateCreateWindowedTable(table, Columns, 2, 0), roundToken);
                }

                // First write: every key is new, so every row must be stored — the guard has nothing to decide.
                var first = await WriteInParallelAsync(tables, (w, i) => Window(i, value: i, quality: 2), tenant, guarded: true, roundToken);
                foreach (var outcome in first)
                {
                    if (outcome.Error is not null)
                    {
                        loud += AssertLoud(outcome, failures);
                        continue;
                    }

                    if (outcome.Skipped.Count > 0)
                    {
                        failures.Add($"round {round} writer {outcome.Writer}: first write reported {outcome.Skipped.Count} " +
                                     $"rows as skipped ({outcome.Skipped[0].Reason}) although every key was new");
                    }

                    var stored = await fixture.CountAsync($"SELECT count(*) FROM {tables[outcome.Writer]}", roundToken);
                    if (stored != RowsPerWriter)
                    {
                        failures.Add($"round {round} writer {outcome.Writer}: first write succeeded, {stored} of {RowsPerWriter} rows stored");
                    }
                }

                // Second write: even rows bring a better quality (1, they win), odd rows a worse one (3, they lose).
                var second = await WriteInParallelAsync(tables,
                    (w, i) => Window(i, value: -1 - i, quality: i % 2 == 0 ? 1 : 3), tenant, guarded: true, roundToken);
                foreach (var outcome in second)
                {
                    if (outcome.Error is not null)
                    {
                        loud += AssertLoud(outcome, failures);
                        continue;
                    }

                    if (first[outcome.Writer].Error is not null)
                    {
                        continue; // the stored state of a failed first write is unknown; only its loudness is checked
                    }

                    var skipped = outcome.Skipped.Select(s => s.Index).ToHashSet();
                    var rows = await fixture.QueryAsync($"SELECT \"window_start\", \"value\" FROM {tables[outcome.Writer]}", roundToken);
                    var valueByRow = rows.ToDictionary(
                        r => (int)(((DateTime)r["window_start"]!).ToUniversalTime() - Origin).TotalMinutes / 15,
                        r => Convert.ToDouble(r["value"], CultureInfo.InvariantCulture));
                    var wrong = Enumerable.Range(0, RowsPerWriter).Count(i =>
                    {
                        var expectStored = i % 2 == 0;
                        var reportedStored = !skipped.Contains(i);
                        var holdsNew = valueByRow.TryGetValue(i, out var v) && v.Equals(-1d - i);
                        return reportedStored != expectStored || holdsNew != expectStored;
                    });
                    if (wrong > 0)
                    {
                        failures.Add($"round {round} writer {outcome.Writer}: second write succeeded, {wrong} rows reported or stored wrongly " +
                                     $"(skipped {skipped.Count}, expected {RowsPerWriter / 2})");
                    }
                }
            }
            finally
            {
                // Release the tables' heap usage before the next round or test, also when a check above failed.
                await StressTestBudget.RunCleanupAsync(t => fixture.DropTenantTablesAsync(tenant, t));
            }

            var roundTrips = await fixture.BreakerTripsAsync(roundToken) - tripsBefore;
            await ReportRoundAsync(round, roundTrips, loud, roundToken);
            return roundTrips;
        }, MayStartAnotherRoundAsync, TimeProvider.System, ct);

        SkipUnlessTheBreakerTripped(rounds, loud);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private async Task UnguardedWritesAsync(CancellationToken ct)
    {
        var failures = new List<string>();
        var loud = 0;

        var rounds = await StressRounds.RunUntilTrippedAsync(MinimumRounds, RoundWindow, async (round, roundToken) =>
        {
            var tripsBefore = await fixture.BreakerTripsAsync(roundToken);
            var tenant = CrateStagingCopyFixture.NewTenantId();
            try
            {
                var tables = Enumerable.Range(0, Writers)
                    .Select(_ => TenantSchema.QualifiedArchiveTable(tenant, OctoObjectId.GenerateNewId().ToString())).ToArray();
                foreach (var table in tables)
                {
                    await fixture.SqlAsync(ArchiveDdlGenerator.GenerateCreateTable(table, Columns, 2, 0), roundToken);
                }

                var outcomes = await WriteInParallelAsync(tables, (w, i) => Window(i, value: i, quality: 2), tenant, guarded: false, roundToken);
                foreach (var outcome in outcomes)
                {
                    if (outcome.Error is not null)
                    {
                        loud += AssertLoud(outcome, failures);
                        continue;
                    }

                    var stored = await fixture.CountAsync($"SELECT count(*) FROM {tables[outcome.Writer]}", roundToken);
                    if (stored != RowsPerWriter)
                    {
                        failures.Add($"round {round} writer {outcome.Writer}: write succeeded, {stored} of {RowsPerWriter} rows stored");
                    }
                }
            }
            finally
            {
                // Release the tables' heap usage before the next round or test, also when a check above failed.
                await StressTestBudget.RunCleanupAsync(t => fixture.DropTenantTablesAsync(tenant, t));
            }

            var roundTrips = await fixture.BreakerTripsAsync(roundToken) - tripsBefore;
            await ReportRoundAsync(round, roundTrips, loud, roundToken);
            return roundTrips;
        }, MayStartAnotherRoundAsync, TimeProvider.System, ct);

        SkipUnlessTheBreakerTripped(rounds, loud);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private async Task ReportRoundAsync(int round, int roundTrips, int loudSoFar, CancellationToken ct)
    {
        const long bytesPerMegabyte = 1024 * 1024;
        var (usedBytes, maxBytes) = await fixture.HeapAsync(ct);
        TestContext.Current.SendDiagnosticMessage(
            $"Archive write stress round {round}: {roundTrips} breaker trips, {loudSoFar} loud writes so far, " +
            $"CrateDB heap {usedBytes / bytesPerMegabyte} of {maxBytes / bytesPerMegabyte} MB");
    }

    /// <summary>
    ///     Rounds without a trip leave CrateDB's heap fuller each time; a further round starts only while it is below
    ///     <see cref="CrateMemoryPressureFixture.HeapShareForAnotherRound" />, so the test skips instead of running
    ///     CrateDB out of heap.
    /// </summary>
    private async Task<bool> MayStartAnotherRoundAsync(CancellationToken ct)
    {
        var (usedBytes, maxBytes) = await fixture.HeapAsync(ct);
        var heapAllowsAnotherRound = usedBytes < maxBytes * CrateMemoryPressureFixture.HeapShareForAnotherRound;
        if (!heapAllowsAnotherRound)
        {
            TestContext.Current.SendDiagnosticMessage(
                $"Archive write stress: no further round, CrateDB heap {usedBytes} of {maxBytes} bytes in use");
        }

        return heapAllowsAnotherRound;
    }

    private static int AssertLoud(Outcome outcome, List<string> failures)
    {
        if (outcome.Error is StreamDataWriteIncompleteException incomplete)
        {
            Assert.Contains("archive table", incomplete.Message, StringComparison.Ordinal);
            Assert.True(incomplete.RowsMissing > 0);
            return 1;
        }

        // Any other error is loud as well, but not the one this test is about: name it.
        failures.Add($"writer {outcome.Writer}: {outcome.Error!.GetType().Name}: {outcome.Error.Message}");
        return 1;
    }

    private static void SkipUnlessTheBreakerTripped(StressRounds.RoundsResult rounds, int loud)
    {
        TestContext.Current.SendDiagnosticMessage(
            $"Archive write stress: {rounds.Trips} breaker trips in {rounds.Rounds} rounds, {loud} writes failed loudly");
        if (rounds.Trips == 0)
        {
            Assert.Skip($"The CrateDB memory breaker never tripped in {rounds.Rounds} rounds within {RoundWindow}; " +
                        "the test proves nothing on this machine.");
        }
    }

    /// <summary>
    ///     One round at the default limits before the counted ones: it opens a connection per writer and warms CrateDB's
    ///     JVM and the client, so the counted rounds' writers do not wait on them one after the other. Its result counts
    ///     for nothing; a writer that failed is only named.
    /// </summary>
    private async Task WarmUpAsync(bool guarded, CancellationToken ct)
    {
        var tenant = CrateStagingCopyFixture.NewTenantId();
        try
        {
            var tables = Enumerable.Range(0, Writers)
                .Select(_ => TenantSchema.QualifiedArchiveTable(tenant, OctoObjectId.GenerateNewId().ToString())).ToArray();
            foreach (var table in tables)
            {
                var ddl = guarded
                    ? ArchiveDdlGenerator.GenerateCreateWindowedTable(table, Columns, 2, 0)
                    : ArchiveDdlGenerator.GenerateCreateTable(table, Columns, 2, 0);
                await fixture.SqlAsync(ddl, ct);
            }

            var outcomes = await WriteInParallelAsync(tables, (_, i) => Window(i, value: i, quality: 2), tenant, guarded, ct);
            foreach (var failed in outcomes.Where(outcome => outcome.Error is not null))
            {
                TestContext.Current.SendDiagnosticMessage(
                    $"Warm-up writer {failed.Writer} failed: {failed.Error!.GetType().Name}: {failed.Error.Message}");
            }
        }
        finally
        {
            await StressTestBudget.RunCleanupAsync(t => fixture.DropTenantTablesAsync(tenant, t));
        }
    }

    private async Task<Outcome[]> WriteInParallelAsync(string[] tables, Func<int, int, Row> row, string tenant, bool guarded,
        CancellationToken ct)
    {
        var outcomes = await StressRounds.ReleaseTogetherAsync(tables.Length,
            writer => PrepareWrite(tables[writer], Enumerable.Range(0, RowsPerWriter).Select(i => row(writer, i)), tenant, guarded),
            async (writer, write) =>
            {
                try
                {
                    return new Outcome(writer, null, await write());
                }
                catch (Exception ex)
                {
                    return new Outcome(writer, ex, []);
                }
            });
        foreach (var table in tables)
        {
            await fixture.SqlAsync($"REFRESH TABLE {table}", ct);
        }

        return outcomes;
    }

    /// <summary>
    ///     Builds a writer's data points now and returns the write that sends them, so that nothing but the write itself
    ///     runs once the writers are released.
    /// </summary>
    private Func<Task<IReadOnlyList<SkippedArchiveRow>>> PrepareWrite(string table, IEnumerable<Row> rows, string tenant,
        bool guarded)
    {
        if (guarded)
        {
            var timeRangePoints = rows.Select(row => row.ToTimeRange()).ToList();
            return () => fixture.Client.InsertTimeRangeDataAsync(tenant, table, UserColumns, timeRangePoints,
                conflictPrecedence: Precedence);
        }

        var rawPoints = rows.Select(row => row.ToRaw()).ToList();
        return () => fixture.Client.InsertDataAsync(tenant, table, UserColumns, rawPoints);
    }

    private static readonly OctoObjectId Meter = new("65f000000000000000000001");

    private sealed record Row(int Index, double Value, int Quality)
    {
        private Dictionary<string, object?> Attributes() => new()
        {
            ["value"] = Value, ["dataquality"] = Quality, ["note"] = Note
        };

        public TimeRangeDataPointDto ToTimeRange() => new(Attributes())
        {
            RtId = Meter,
            CkTypeId = Type,
            From = Origin.AddMinutes(15 * Index),
            To = Origin.AddMinutes(15 * (Index + 1))
        };

        public DataPointDto ToRaw() => new(Attributes())
        {
            RtId = Meter,
            CkTypeId = Type,
            Timestamp = Origin.AddMinutes(15 * Index)
        };
    }

    private static Row Window(int index, double value, int quality) => new(index, value, quality);
}
