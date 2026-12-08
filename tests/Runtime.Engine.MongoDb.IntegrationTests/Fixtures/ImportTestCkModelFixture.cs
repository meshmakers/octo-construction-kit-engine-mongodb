using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     A system tenant with the test CK model imported. Its tests reset the tenant before they write
///     (<see cref="ClearCollectionAsync" />), so the fixture captures the bootstrapped state once and resets from that
///     snapshot (see <see cref="SystemFixture" />, "Bootstrap and reset model").
/// </summary>
public class ImportTestCkModelFixture : SystemFixture
{
    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();
        await ImportTestCkModelAsync();
        await CaptureSystemTenantSnapshotAsync();
    }

    /// <summary>
    ///     Returns the system tenant to the state right after the bootstrap: System and test CK model, no runtime data,
    ///     no collection, document or index a test added. Restored from the snapshot; when the snapshot cannot restore it
    ///     (for example a test imported another CK model), the tenant is re-created and the test CK model imported again.
    /// </summary>
    public Task ClearCollectionAsync() => ResetToSnapshotAsync(async () =>
    {
        await ResetSystemTenantAsync();
        await ImportTestCkModelAsync();
    });

    private async Task ImportTestCkModelAsync()
    {
        var systemContext = GetSystemContext();
        OperationResult operationResult = new();
        await systemContext.ImportCkModelAsync(new CkModelId("Test"), operationResult);
    }
}
