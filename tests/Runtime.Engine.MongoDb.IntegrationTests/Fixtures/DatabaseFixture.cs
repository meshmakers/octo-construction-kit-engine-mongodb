using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;

using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

public class DatabaseFixture : ConfigurationFixture
{
    protected readonly SystemTestOptions _options;
    private bool _useLocalDatabase;

    /// <summary>
    ///     True when the fixture runs against a local MongoDB instead of the shared Testcontainer.
    /// </summary>
    public bool UsesLocalDatabase => _useLocalDatabase;

    public DatabaseFixture()
    {
        _options = GetOptions<SystemTestOptions>("systemTest");

        // Check environment variable first, then fall back to config
        var envVar = Environment.GetEnvironmentVariable("USE_LOCAL_MONGODB");
        _useLocalDatabase = !string.IsNullOrEmpty(envVar) &&
                            (envVar.Equals("true", StringComparison.OrdinalIgnoreCase) || envVar == "1")
                            || _options.UseLocalDatabase;
    }

    protected override async Task InitializeServicesAsync()
    {
        string databaseHost;

        if (_useLocalDatabase)
        {
            // Use local MongoDB instance
            databaseHost = _options.LocalDatabaseHost;
            RunProgress.Report($"{GetType().Name}: using local MongoDB at {databaseHost}");
        }
        else
        {
            // Every fixture now has its own SystemDatabaseName (GUID-suffixed), so fixtures no
            // longer need a private server to avoid colliding on the same database. Share one
            // MongoDB Testcontainer for the whole test process instead of starting one per fixture.
            databaseHost = await SharedMongoDbContainer.GetHostAsync(_options);
        }

        // Configure services with the connection
        Services.Configure<OctoSystemConfiguration>(t =>
        {
            t.SystemDatabaseName = SystemDatabaseName;
            t.DatabaseHost = databaseHost;
            t.AdminUser = _options.AdminUser;
            t.AdminUserPassword = _options.AdminUserPassword;
            t.DatabaseUserPassword = _options.DatabaseUserPassword;
            t.UseDirectConnection = _useLocalDatabase ? _options.UseDirectConnection : true;
        });

        await base.InitializeServicesAsync();
    }

    /// <summary>
    ///     Drops the fixture's databases: every child tenant database the system registry still names, then the system
    ///     database itself.
    /// </summary>
    /// <remarks>
    ///     All fixtures share one mongod, and a database left behind keeps its WiredTiger data handles, cache pages and
    ///     connections for the rest of the run - with more than a hundred fixtures that dominates the memory of the
    ///     shared container (see <see cref="TestContainerLimits.MongoMemoryLimitBytes" />). Local MongoDB mode has no
    ///     reaper at all, so without the drop repeated runs accumulate orphaned databases. The drop is raw (admin
    ///     client), not a tenant delete: the tenant rules (ownership markers, two-phase delete) are what the tests
    ///     exercise, and a test may have left them in a state a tenant delete refuses on purpose. Best effort: a
    ///     teardown that escalates would turn a finished run into a cleanup failure, and every step reports what it did.
    /// </remarks>
    protected override async Task DisposeServicesAsync()
    {
        try
        {
            await DropRegisteredChildTenantDatabasesAsync();
        }
        catch (Exception ex)
        {
            RunProgress.Report(
                $"{GetType().Name}: dropping the child tenant databases of '{SystemDatabaseName}' failed - " +
                $"{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            await DropSystemDatabaseIfPresentAsync();
        }
        catch (Exception ex)
        {
            RunProgress.Report(
                $"{GetType().Name}: dropping system database '{SystemDatabaseName}' failed - " +
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Drops the fixture's system database if it exists, without the system tenant checks and notifications of
    ///     <see cref="Meshmakers.Octo.Runtime.Contracts.MongoDb.ISystemContext.DeleteSystemTenantAsync" />.
    /// </summary>
    protected async Task DropSystemDatabaseIfPresentAsync()
    {
        var adminClient = GetAdminClient();
        if (!await adminClient.IsRepositoryExistingAsync(SystemDatabaseName))
        {
            return;
        }

        RunProgress.Report($"{GetType().Name}: dropping system database '{SystemDatabaseName}'");
        await adminClient.DropRepositoryAsync(SystemDatabaseName);
    }

    private async Task DropRegisteredChildTenantDatabasesAsync()
    {
        var systemContext = GetSystemContext();
        if (!await systemContext.IsSystemTenantExistingAsync())
        {
            return;
        }

        List<string> databaseNames;
        using (var session = await systemContext.GetAdminSessionAsync())
        {
            var tenants = await systemContext.GetAllTenantsAsync(session);
            databaseNames = tenants.Items
                .Select(t => t.DatabaseName)
                .Where(name => !string.IsNullOrWhiteSpace(name) &&
                               !string.Equals(name, SystemDatabaseName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var adminClient = GetAdminClient();
        foreach (var databaseName in databaseNames)
        {
            if (!await adminClient.IsRepositoryExistingAsync(databaseName))
            {
                continue;
            }

            RunProgress.Report($"{GetType().Name}: dropping child tenant database '{databaseName}'");
            await adminClient.DropRepositoryAsync(databaseName);
        }
    }

    private IAdminRepositoryClient GetAdminClient() =>
        GetService<IAdminRepositoryAccess>().GetRepositoryClient(SystemDatabaseName);
}
