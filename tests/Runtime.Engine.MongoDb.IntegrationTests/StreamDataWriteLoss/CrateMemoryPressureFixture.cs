using System.Globalization;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Client;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     A CrateDB whose query circuit breaker the tests tighten, so that parallel multi-row archive
///     writes trip the breaker. CrateDB then ends the affected shard requests and answers the statement without an
///     error; the tests prove the client notices it. A container of its own: the setting would make every other test
///     of a shared CrateDB lose rows. Only the stress tests (trait <c>Category=Stress</c>) use it, so the CI integration step
///     (<c>Category!=Stress</c>) never starts the container.
/// </summary>
public sealed class CrateMemoryPressureFixture : IAsyncLifetime
{
    private static readonly string Image = Environment.GetEnvironmentVariable("OCTO_TEST_CRATEDB_IMAGE") is { Length: > 0 } image
        ? image
        : "crate:6.4.6";

    /// <summary>
    ///     JVM heap (<c>CRATE_HEAP_SIZE</c>) of this CrateDB, set here and not taken from the other CrateDB fixtures. The
    ///     tests set absolute query breaker limits, so the heap does not change the pressure under the breaker; it is the
    ///     room CrateDB has for what the breaker does not account. With 1 GiB the baseline writes keep their headroom under
    ///     the default parent breaker. The heap is no bound on rounds: 15 rounds of unguarded writes without a single
    ///     breaker trip filled it until CrateDB stopped with <c>OutOfMemoryError</c> (2026-12-08), which is why the tests
    ///     stop adding rounds once the heap is above <see cref="HeapShareForAnotherRound" />.
    /// </summary>
    internal const string HeapSize = "1g";

    /// <summary>
    ///     Container memory limit: the heap plus off-heap memory and Lucene's file cache. The container peaked at 1.36 GiB
    ///     with a full heap (2026-12-08). The value equals the other CrateDB fixtures' limit, which the memory sums of
    ///     <see cref="TestContainerLimits" /> count for every CrateDB container.
    /// </summary>
    internal const long MemoryLimitBytes = TestContainerLimits.CrateMemoryLimitBytes;

    /// <summary>The share of the heap above which a stress test starts no round beyond its minimum.</summary>
    internal const double HeapShareForAnotherRound = 0.75;

    private IContainer? _container;

    internal CrateDatabaseClient Client { get; private set; } = null!;

    /// <summary>The stream-data configuration of <see cref="Client" />, for a repository over this CrateDB (AB#8680).</summary>
    internal IOptions<StreamDataConfiguration> Configuration { get; private set; } = null!;

    private string PlainConnectionString { get; set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var container = new ContainerBuilder(Image)
            .WithName($"cratedb-breaker-test-{Guid.NewGuid():N}")
            .WithPortBinding(5432, true)
            // Give baseline writes headroom under the default parent breaker. The tests set absolute query budgets.
            .WithEnvironment("CRATE_HEAP_SIZE", HeapSize)
            .WithCreateParameterModifier(TestContainerLimits.Resources(MemoryLimitBytes, TestContainerLimits.CrateCpuLimit))
            .WithCommand("-Cdiscovery.type=single-node")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("started"))
            .Build();

        try
        {
            await container.StartAsync();
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }

        _container = container;
        var connectionString = $"Host={container.Hostname};Port={container.GetMappedPublicPort(5432)};Username=crate;SSL Mode=Prefer";
        PlainConnectionString = connectionString + ";Pooling=false";
        var configuration = Options.Create(new StreamDataConfiguration { ConnectionString = connectionString });
        Configuration = configuration;
        Client = new CrateDatabaseClient(
            NullLogger<CrateDatabaseClient>.Instance,
            new CrateDbConnectionAccess(configuration, NullLogger<CrateDbConnectionAccess>.Instance),
            configuration,
            Options.Create(new CrateResilienceOptions()),
            Options.Create(new StreamDataInstanceConfiguration()),
            Options.Create(new CrateRecomputeOptions()));
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is null)
        {
            return;
        }

        try
        {
            await _container.StopAsync();
        }
        finally
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>
    ///     Sets the query circuit breaker limit (bytes or share of the heap; a runtime cluster setting). The tests of the
    ///     collection run one after the other, so each sets the limit its writes need to trip the breaker.
    /// </summary>
    public Task SetQueryBreakerLimitAsync(string limit, CancellationToken cancellationToken = default)
        => SqlAsync($"SET GLOBAL TRANSIENT \"indices.breaker.query.limit\" = '{limit}'", cancellationToken);

    /// <summary>Back to CrateDB's default limit.</summary>
    public Task ResetQueryBreakerLimitAsync(CancellationToken cancellationToken = default)
        => SqlAsync("RESET GLOBAL \"indices.breaker.query.limit\"", cancellationToken);

    /// <summary>
    ///     The clean-up after a stress test ran out of its <see cref="StressTestBudget" />: names the statements still
    ///     running in CrateDB, kills them and resets the query breaker, so the next test of the collection starts on a
    ///     quiet CrateDB. Returns the statements for the failure message.
    /// </summary>
    /// <remarks>
    ///     <c>KILL ALL</c> ends every job of the CrateDB it reaches, so it only ever reaches this fixture's own container:
    ///     the connection is built here from the container this fixture started (its host name and mapped port, see
    ///     <see cref="KillTargetConnectionString" />), never from a configured connection string, and nothing is sent
    ///     without a started container or while that container does not report itself running (a dead container's
    ///     ephemeral port may already belong to another CrateDB on this machine).
    /// </remarks>
    public async Task<string> KillRunningJobsAsync()
    {
        var container = _container
                        ?? throw new InvalidOperationException("The stress CrateDB container was never started; KILL ALL is not sent.");
        var ownContainer = KillTargetConnectionString(container.State, container.Hostname, container.GetMappedPublicPort(5432));
        using var cts = new CancellationTokenSource(StressTestBudget.CleanupBudget);
        await using var connection = new NpgsqlConnection(ownContainer);
        await connection.OpenAsync(cts.Token);

        var jobs = new List<string>();
        await using (var list = new NpgsqlCommand(
                         "SELECT stmt FROM sys.jobs WHERE stmt NOT LIKE '%sys.jobs%' ORDER BY started", connection)
                     { CommandTimeout = 30 })
        await using (var reader = await list.ExecuteReaderAsync(cts.Token))
        {
            while (await reader.ReadAsync(cts.Token))
            {
                var stmt = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                jobs.Add(stmt.Length > 160 ? stmt[..160] + "..." : stmt);
            }
        }

        foreach (var sql in new[] { "KILL ALL", "RESET GLOBAL \"indices.breaker.query.limit\"" })
        {
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 30 };
            await command.ExecuteNonQueryAsync(cts.Token);
        }

        var running = string.Join("; ", jobs);
        return jobs.Count == 0
            ? "No CrateDB statement was running."
            : $"{jobs.Count} CrateDB statement(s) were still running and were killed: {running}";
    }

    /// <summary>
    ///     The connection of <see cref="KillRunningJobsAsync" />: the fixture's own container by its host name and mapped
    ///     port, and only while the container reports <see cref="TestcontainersStates.Running" />; any other state refuses.
    /// </summary>
    internal static string KillTargetConnectionString(TestcontainersStates state, string hostname, ushort mappedPort)
    {
        if (state != TestcontainersStates.Running)
        {
            throw new InvalidOperationException(
                $"The stress CrateDB container is {state}, not running; KILL ALL is not sent, its port may belong to another CrateDB.");
        }

        return $"Host={hostname};Port={mappedPort};Username=crate;SSL Mode=Prefer;Pooling=false";
    }

    /// <summary>The used and the maximum JVM heap of this CrateDB, in bytes (<c>sys.nodes</c>).</summary>
    public async Task<(long UsedBytes, long MaxBytes)> HeapAsync(CancellationToken cancellationToken = default)
    {
        var heap = (await QueryAsync("SELECT heap['used'] AS used, heap['max'] AS max FROM sys.nodes", cancellationToken)).Single();
        return (Convert.ToInt64(heap["used"], CultureInfo.InvariantCulture),
            Convert.ToInt64(heap["max"], CultureInfo.InvariantCulture));
    }

    /// <summary>
    ///     Whether this CrateDB ran out of JVM heap, read from its log. Its JVM then stops (exit code 127), and every
    ///     later statement fails with a refused connection that does not say why.
    /// </summary>
    public async Task<bool> RanOutOfHeapAsync(CancellationToken cancellationToken = default)
    {
        var (stdout, stderr) = await _container!.GetLogsAsync(ct: cancellationToken);
        const string outOfHeap = "java.lang.OutOfMemoryError";
        return stdout.Contains(outOfHeap, StringComparison.Ordinal) || stderr.Contains(outOfHeap, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Runs a stress test's body and, when it fails while this CrateDB ran out of heap, fails it with that reason
    ///     instead of the refused connection that follows. Such a failure is the rig's, not the write path's.
    /// </summary>
    public async Task FailNamingHeapExhaustionAsync(Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception error)
        {
            bool outOfHeap;
            using (var logRead = new CancellationTokenSource(StressTestBudget.CleanupBudget))
            {
                outOfHeap = await RanOutOfHeapAsync(logRead.Token);
            }

            if (outOfHeap)
            {
                throw new InvalidOperationException(
                    $"CrateDB ran out of Java heap ({HeapSize}) during the stress test and stopped; this is not the failure " +
                    "the test is about, the run proves nothing.", error);
            }

            throw;
        }
    }

    /// <summary>How often the CrateDB log says a breaker broke a request so far.</summary>
    public async Task<int> BreakerTripsAsync(CancellationToken cancellationToken = default)
    {
        var (stdout, stderr) = await _container!.GetLogsAsync(ct: cancellationToken);
        return CountOccurrences(stdout) + CountOccurrences(stderr);

        static int CountOccurrences(string log)
        {
            var count = 0;
            var at = 0;
            while ((at = log.IndexOf("would be larger than configured breaker", at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at++;
            }

            return count;
        }
    }

    /// <summary>
    ///     Drops every table of a test tenant's schema. Tables left behind keep heap in use between rounds and tests.
    ///     This previously caused later statements to hit CrateDB's parent breaker at the default limits.
    /// </summary>
    public async Task DropTenantTablesAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var schema = TenantSchema.SchemaName(tenantId);
        var tables = await QueryAsync(
            $"SELECT table_name FROM information_schema.tables WHERE table_schema = '{schema}'", cancellationToken);
        foreach (var row in tables)
        {
            await SqlAsync($"DROP TABLE IF EXISTS \"{schema}\".\"{row["table_name"]}\"", cancellationToken);
        }
    }

    /// <summary>
    ///     Every statement of the fixture is bounded twice: by its command timeout and by the token, which the stress
    ///     tests take from their <see cref="StressTestBudget" />.
    /// </summary>
    public async Task SqlAsync(string sql, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(PlainConnectionString);
        await connection.OpenAsync(cancellationToken);
        // The setup statements of the rollup stress (AB#8680) seed 240,000 rows into a CrateDB that may still be busy with the
        // previous test's load; the driver's 30 s default ended them.
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<List<Dictionary<string, object?>>> QueryAsync(string sql, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(PlainConnectionString);
        await connection.OpenAsync(cancellationToken);
        // The driver's default command timeout (30 s) bounds the reads.
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public async Task<long> CountAsync(string sql, CancellationToken cancellationToken = default)
        => Convert.ToInt64((await QueryAsync(sql, cancellationToken)).Single().Values.Single(), CultureInfo.InvariantCulture);
}

[CollectionDefinition(Name)]
public class CrateMemoryPressureCollection : ICollectionFixture<CrateMemoryPressureFixture>
{
    public const string Name = "CrateMemoryPressure";
}
