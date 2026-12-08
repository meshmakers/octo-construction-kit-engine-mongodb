using System.Diagnostics;

using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;

using Microsoft.Extensions.Options;

using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     A fixture with its own system tenant in the shared MongoDB server (its own database, see
///     <see cref="ConfigurationFixture.SystemDatabaseName" />).
/// </summary>
/// <remarks>
///     <para>
///         <b>Bootstrap and reset model.</b> Every fixture bootstraps its system tenant once, in
///         <see cref="InitializeServicesAsync" />. Fixtures run in parallel, each on its own database, so a bootstrap
///         cannot be shared between them; it costs a few seconds per fixture and is not where the run's time goes. What
///         used to cost the minutes was the reset between tests (drop, create, System CK model import, the fixture's
///         own imports - about one second each, several hundred times per run). A fixture whose tests reset often
///         captures its freshly bootstrapped database once (<see cref="CaptureSystemTenantSnapshotAsync" />) and resets
///         through <see cref="ResetToSnapshotAsync" />, which restores collections, documents and indexes in place and
///         falls back to the full re-create only when the snapshot cannot restore the state (a CK model change and the
///         other cases <see cref="SystemTenantSnapshot" /> names). <see cref="ResetSystemTenantAsync" /> stays the full
///         re-create for fixtures that need it. Bootstraps, snapshot restores and fallbacks are counted for the whole run
///         (<see cref="SystemTenantResetCounters" />).
///     </para>
///     <para>
///         Fixtures that deliberately break their system tenant (<see cref="SystemTenantBootstrapFixture" />) or start
///         without one (<see cref="VirginSystemFixture" />) keep their own bootstrap and take no snapshot.
///     </para>
/// </remarks>
public class SystemFixture : DatabaseFixture
{
    private MongoClient? _rawClient;
    private SystemTenantSnapshot? _snapshot;

    /// <summary>Resets of this fixture that the snapshot served.</summary>
    internal int SnapshotRestoreCount { get; private set; }

    /// <summary>Resets of this fixture that fell back from the snapshot to the full re-create.</summary>
    internal int SnapshotFallbackCount { get; private set; }

    /// <summary>The reason of this fixture's last fallback, or null.</summary>
    internal string? LastSnapshotFallbackReason { get; private set; }

    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();

        // Initialize system tenant
        var systemContext = GetSystemContext();
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (i == 0 && await systemContext.IsSystemTenantExistingAsync())
                {
                    await systemContext.DeleteSystemTenantAsync();
                }

                if (await systemContext.IsSystemTenantExistingAsync())
                {
                    await Task.Delay(1000);
                    continue;
                }

                break;
            }
            catch (TenantException)
            {
                // do nothing here
            }
        }

        SystemTenantResetCounters.CountBootstrap();
        await systemContext.CreateSystemTenantAsync();
    }

    protected override async Task DisposeServicesAsync()
    {
        await base.DisposeServicesAsync();
        _rawClient?.Dispose();
        _rawClient = null;
    }

    /// <summary>
    ///     Resets the system tenant to a clean state (no imported CK models), and re-creates it when it is missing.
    /// </summary>
    /// <remarks>
    ///     <see cref="ISystemContext.ClearSystemTenantAsync" /> drops the system tenant and creates it again. When the
    ///     re-creation fails (a short MongoDB stall is enough), its rollback removes the database and the database user.
    ///     Two things then broke every later test of the fixture: the clear refuses a missing system tenant ("system
    ///     tenant database does not exist"), and the cached repository clients keep connections whose user was dropped,
    ///     which mongod answers with "requires authentication" (the driver never re-authenticates an open connection,
    ///     not even after the user exists again). This reset therefore clears an existing system tenant as before, and
    ///     when the tenant is missing or the check itself fails it drops the cached clients of the system database,
    ///     drops what a failed attempt left of the fixture's own database (an existing database without the System CK
    ///     model is refused by <see cref="ISystemContext.CreateSystemTenantAsync" />) and creates the system tenant
    ///     again. A reset that fails still fails its own test; the next reset starts over. This is the full re-create:
    ///     a fixture that resets between tests uses <see cref="ResetToSnapshotAsync" /> instead.
    /// </remarks>
    public async Task ResetSystemTenantAsync()
    {
        var systemContext = GetSystemContext();
        string reason;
        try
        {
            if (await systemContext.IsSystemTenantExistingAsync())
            {
                SystemTenantResetCounters.CountBootstrap();
                await systemContext.ClearSystemTenantAsync();
                return;
            }

            reason = "it is missing";
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException)
        {
            reason = $"checking it failed with {ex.GetType().Name}: {ex.Message}";
        }

        RunProgress.Report(
            $"{GetType().Name}: re-creating system tenant '{SystemDatabaseName}' after an earlier reset failed - {reason}");
        var systemTenantId = GetService<IOptions<OctoSystemConfiguration>>().Value.SystemTenantId;
        await systemContext.InvalidateTenantRepositoryClientsAsync(systemTenantId, SystemDatabaseName);
        await DropSystemDatabaseIfPresentAsync();
        SystemTenantResetCounters.CountBootstrap();
        await systemContext.CreateSystemTenantAsync();
    }

    /// <summary>
    ///     Captures the current state of the system database as the state <see cref="ResetToSnapshotAsync" /> returns to.
    ///     Called once the fixture's bootstrap (and its own CK imports) is complete.
    /// </summary>
    protected async Task CaptureSystemTenantSnapshotAsync()
    {
        _snapshot = await SystemTenantSnapshot.CaptureAsync(OpenRawSystemDatabase());
    }

    /// <summary>
    ///     Returns the system tenant to the captured snapshot. When the snapshot cannot restore it (or none was taken),
    ///     runs <paramref name="fullReset" /> - which must leave the same state a fresh bootstrap does - and captures the
    ///     snapshot again. The fallback is reported with its reason and counted.
    /// </summary>
    protected async Task ResetToSnapshotAsync(Func<Task> fullReset)
    {
        string reason;
        if (_snapshot is null)
        {
            reason = "no snapshot was captured";
        }
        else
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var refusal = await _snapshot.TryRestoreAsync(OpenRawSystemDatabase());
                if (refusal is null)
                {
                    SnapshotRestoreCount++;
                    SystemTenantResetCounters.CountSnapshotRestore();
                    return;
                }

                reason = refusal;
            }
            catch (Exception ex) when (ex is MongoException or TimeoutException)
            {
                reason = $"the restore failed after {RunProgress.Seconds(watch.Elapsed)}s with {ex.GetType().Name}: {ex.Message}";
            }
        }

        SnapshotFallbackCount++;
        LastSnapshotFallbackReason = reason;
        SystemTenantResetCounters.CountFallback();
        RunProgress.Report($"{GetType().Name}: full system tenant reset instead of the snapshot - {reason}");
        _snapshot = null;
        await fullReset();
        await CaptureSystemTenantSnapshotAsync();
    }

    /// <summary>
    ///     The fixture's system database through a plain admin client (no repository layer), for the snapshot and for
    ///     tests that inspect the raw state. The client is created once per fixture and disposed on teardown.
    /// </summary>
    internal IMongoDatabase OpenRawSystemDatabase()
    {
        _rawClient ??= CreateRawClient(GetService<IOptions<OctoSystemConfiguration>>().Value);

        // Majority like the repository clients, so a test reads what the restore wrote.
        return _rawClient.GetDatabase(SystemDatabaseName,
            new MongoDatabaseSettings { WriteConcern = WriteConcern.WMajority, ReadConcern = ReadConcern.Majority });
    }

    /// <summary>
    ///     A plain admin client (no repository layer) for the MongoDB server of <paramref name="config" />. The caller
    ///     disposes it.
    /// </summary>
    internal static MongoClient CreateRawClient(OctoSystemConfiguration config)
    {
        var urlBuilder = new MongoUrlBuilder
        {
            // Parse, not the string ctor: DatabaseHost is "host:port" (same as the other raw-access tests).
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };
        return new MongoClient(urlBuilder.ToMongoUrl());
    }
}
