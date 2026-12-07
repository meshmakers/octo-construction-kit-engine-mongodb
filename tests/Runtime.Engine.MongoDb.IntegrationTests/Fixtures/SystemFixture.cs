using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;

using Microsoft.Extensions.Options;

using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

public class SystemFixture : DatabaseFixture
{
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

        await systemContext.CreateSystemTenantAsync();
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
    ///     again. A reset that fails still fails its own test; the next reset starts over.
    /// </remarks>
    public async Task ResetSystemTenantAsync()
    {
        var systemContext = GetSystemContext();
        string reason;
        try
        {
            if (await systemContext.IsSystemTenantExistingAsync())
            {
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
        await systemContext.CreateSystemTenantAsync();
    }
}
