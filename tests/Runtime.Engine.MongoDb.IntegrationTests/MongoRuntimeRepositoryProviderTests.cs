using FakeItEasy;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Logging;

using Xunit;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
/// Integration tests for <see cref="MongoRuntimeRepositoryProvider"/>.
/// These tests verify the provider's ability to access tenant repositories
/// using the MongoDB-based system context.
/// </summary>
[Collection(SystemCollection.Name)]
public class MongoRuntimeRepositoryProviderTests(SystemFixture fixture)
{
    [Fact]
    public async Task GetRepositoryAsync_NonExistentTenant_ShouldReturnNull()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var provider = CreateProvider();

        // Act
        var result = await provider.GetRepositoryAsync("non-existent-tenant", ct);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetRepositoryAsync_ExistingTenant_ShouldReturnRepository()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"t-{Guid.NewGuid():N}"[..20];

        try
        {
            // Create tenant using the proper API
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
                await session.CommitTransactionAsync();
            }

            var provider = CreateProvider();

            // Act
            var result = await provider.GetRepositoryAsync(tenantId, ct);

            // Assert
            Assert.NotNull(result);
        }
        finally
        {
            // Cleanup
            try
            {
                using var session = await systemContext.GetAdminSessionAsync();
                session.StartTransaction();
                await systemContext.DropChildTenantAsync(session, tenantId);
                await session.CommitTransactionAsync();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public void IsRepositoryAvailable_NonExistentTenant_ShouldReturnFalse()
    {
        // Arrange
        var provider = CreateProvider();

        // Act
        var result = provider.IsRepositoryAvailable("non-existent-tenant");

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task IsRepositoryAvailable_ExistingTenant_ShouldReturnTrue()
    {
        // Arrange
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"t-{Guid.NewGuid():N}"[..20];

        try
        {
            // Create tenant using the proper API
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
                await session.CommitTransactionAsync();
            }

            var provider = CreateProvider();

            // Act
            var result = provider.IsRepositoryAvailable(tenantId);

            // Assert
            Assert.True(result);
        }
        finally
        {
            // Cleanup
            try
            {
                using var session = await systemContext.GetAdminSessionAsync();
                session.StartTransaction();
                await systemContext.DropChildTenantAsync(session, tenantId);
                await session.CommitTransactionAsync();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public async Task GetRepositoryAsync_MultipleCalls_ShouldReturnConsistentRepository()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"t-{Guid.NewGuid():N}"[..20];

        try
        {
            // Create tenant using the proper API
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
                await session.CommitTransactionAsync();
            }

            var provider = CreateProvider();

            // Act
            var result1 = await provider.GetRepositoryAsync(tenantId, ct);
            var result2 = await provider.GetRepositoryAsync(tenantId, ct);

            // Assert
            Assert.NotNull(result1);
            Assert.NotNull(result2);
            // Both calls should return valid repositories
            Assert.Equal(result1.GetType(), result2.GetType());
        }
        finally
        {
            // Cleanup
            try
            {
                using var session = await systemContext.GetAdminSessionAsync();
                session.StartTransaction();
                await systemContext.DropChildTenantAsync(session, tenantId);
                await session.CommitTransactionAsync();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public async Task EnsureCkModelInstalledAsync_NonExistentTenant_AddsErrorToOperationResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = CreateProvider();
        var operationResult = new OperationResult();

        await provider.EnsureCkModelInstalledAsync(
            "non-existent-tenant-xyz",
            new CkModelId("Test"),
            operationResult,
            ct);

        Assert.True(operationResult.HasErrors);
        Assert.Contains(operationResult.Messages,
            m => m.MessageNumber == 24 && m.MessageText!.Contains("non-existent-tenant-xyz"));
    }

    /// <summary>
    /// Verifies the "Ensure" contract: if <c>ImportCkModelAsync</c> completes without
    /// installing the model (the <c>ModelValidationException</c> swallow path inside
    /// the CkModelId overload of ImportCkModelAsync), <c>EnsureCkModelInstalledAsync</c>
    /// surfaces an error to the caller via <see cref="OperationResult"/>.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_ImportLeavesModelMissing_AddsErrorToOperationResult()
    {
        var ct = TestContext.Current.CancellationToken;
        const string tenantId = "fake-tenant";
        var modelId = new CkModelId("MissingDep-1.0.0");

        var session = A.Fake<IOctoSession>();
        var emptyResultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => emptyResultSet.Items).Returns(Array.Empty<CkModel>());

        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetSessionAsync()).Returns(session);
        A.CallTo(() => repository.GetCkModelsAsync(
                A<IOctoSession>._, A<List<CkModelId>?>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Returns(Task.FromResult(emptyResultSet));

        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.GetTenantRepository()).Returns(repository);
        // ImportCkModelAsync is left unconfigured — FakeItEasy returns Task.CompletedTask,
        // mimicking the silent swallow of ModelValidationException inside the real implementation.

        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantContextAsync(tenantId)).Returns(tenantContext);

        var logger = A.Fake<ILogger<MongoRuntimeRepositoryProvider>>();
        var provider = new MongoRuntimeRepositoryProvider(systemContext, logger, []);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(tenantId, modelId, operationResult, ct);

        Assert.True(operationResult.HasErrors);
        Assert.Contains(operationResult.Messages,
            m => m.MessageNumber == 25 && m.MessageText!.Contains("MissingDep"));
    }

    /// <summary>
    /// Pins the version-aware idempotency fix. Before the fix the provider skipped the
    /// import whenever ANY version of the model name was already installed; for an
    /// additive-only CK bump (no migration script) the older version stayed in the DB,
    /// <see cref="ICkModelUpgradeService"/> ran a no-op migration that only recorded
    /// history, and downstream <c>ValidateCkModels</c> failed because the new version
    /// was never materialised. The current contract: skip only when the installed
    /// version is greater than OR equal to the requested one; otherwise fall through
    /// to ImportCkModelAsync so the schema actually gets upgraded.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_OlderVersionInstalled_TriggersImportForNewerVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        const string tenantId = "fake-tenant";
        var requested = new CkModelId("System.Communication-3.21.0");

        // Installed = 3.20.0 (older than requested 3.21.0).
        var olderInstalled = new CkModel
        {
            Id = new CkModelId("System.Communication-3.20.0"),
            ModelState = ModelState.Available,
        };
        var newerInstalled = new CkModel
        {
            Id = new CkModelId("System.Communication-3.21.0"),
            ModelState = ModelState.Available,
        };
        var session = A.Fake<IOctoSession>();
        var olderOnlyResultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => olderOnlyResultSet.Items).Returns(new[] { olderInstalled });
        var bothResultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => bothResultSet.Items).Returns(new[] { olderInstalled, newerInstalled });

        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetSessionAsync()).Returns(session);
        // First GetCkModelsAsync call (the version-aware pre-check) returns the older
        // installation only; the post-import verification call returns both so the
        // provider does not flag a missing model after the simulated import.
        A.CallTo(() => repository.GetCkModelsAsync(
                A<IOctoSession>._, A<List<CkModelId>?>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsNextFromSequence(
                Task.FromResult(olderOnlyResultSet),
                Task.FromResult(bothResultSet));

        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.GetTenantRepository()).Returns(repository);

        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantContextAsync(tenantId)).Returns(tenantContext);

        var logger = A.Fake<ILogger<MongoRuntimeRepositoryProvider>>();
        var provider = new MongoRuntimeRepositoryProvider(systemContext, logger, []);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(tenantId, requested, operationResult, ct);

        // ImportCkModelAsync must have been called exactly once with the requested id.
        A.CallTo(() => tenantContext.ImportCkModelAsync(requested, operationResult))
            .MustHaveHappenedOnceExactly();
        Assert.False(operationResult.HasErrors);
    }

    /// <summary>
    /// Downgrade-protection: when the installed version is strictly greater than the
    /// requested one (the historic regression — blueprint engine passing the lower
    /// bound of a version range), the provider must NOT trigger ImportCkModelAsync,
    /// because the real import path would `InsertModelWithImportingState` and wipe
    /// every CkModel row sharing the name, silently downgrading the schema.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_NewerVersionInstalled_SkipsImport()
    {
        var ct = TestContext.Current.CancellationToken;
        const string tenantId = "fake-tenant";
        var requested = new CkModelId("System-2.0.0"); // lower bound of [2.0,3.0)

        var newerInstalled = new CkModel
        {
            Id = new CkModelId("System-2.2.0"),
            ModelState = ModelState.Available,
        };
        var session = A.Fake<IOctoSession>();
        var resultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => resultSet.Items).Returns(new[] { newerInstalled });

        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetSessionAsync()).Returns(session);
        A.CallTo(() => repository.GetCkModelsAsync(
                A<IOctoSession>._, A<List<CkModelId>?>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Returns(Task.FromResult(resultSet));

        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.GetTenantRepository()).Returns(repository);

        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantContextAsync(tenantId)).Returns(tenantContext);

        var logger = A.Fake<ILogger<MongoRuntimeRepositoryProvider>>();
        var provider = new MongoRuntimeRepositoryProvider(systemContext, logger, []);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(tenantId, requested, operationResult, ct);

        A.CallTo(() => tenantContext.ImportCkModelAsync(A<CkModelId>._, A<OperationResult>._))
            .MustNotHaveHappened();
        Assert.False(operationResult.HasErrors);
    }

    /// <summary>
    /// Bug 2 (AB#4294): a service-managed CK model is owned by an
    /// <see cref="IServiceManagedCkModelDescriptor"/>, not by the blueprint's ckModelDependencies floor.
    /// The blueprint engine passes the range's lower bound (e.g. "System.UI-2.2.0" for "[2.2.0,3.0)"),
    /// which may no longer be published — only the descriptor's embedded version (2.3.0) is. The provider
    /// must redirect the install target to the descriptor version so the floor stays a pure
    /// satisfiability floor and the import does not fail with "Model not found in catalogs".
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_ServiceManagedModel_RedirectsFloorToDescriptorVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        const string tenantId = "fake-tenant";
        var requestedFloor = new CkModelId("System.UI-2.2.0");   // blueprint floor lower bound
        var descriptorVersion = new CkModelId("System.UI-2.3.0"); // embedded / descriptor version

        var session = A.Fake<IOctoSession>();
        var emptyResultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => emptyResultSet.Items).Returns(Array.Empty<CkModel>());
        var installedResultSet = A.Fake<IResultSet<CkModel>>();
        A.CallTo(() => installedResultSet.Items).Returns(new[]
        {
            new CkModel { Id = descriptorVersion, ModelState = ModelState.Available },
        });

        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetSessionAsync()).Returns(session);
        // Fresh tenant: pre-check finds nothing, post-import verification finds the descriptor version.
        A.CallTo(() => repository.GetCkModelsAsync(
                A<IOctoSession>._, A<List<CkModelId>?>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsNextFromSequence(
                Task.FromResult(emptyResultSet),
                Task.FromResult(installedResultSet));

        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.GetTenantRepository()).Returns(repository);

        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantContextAsync(tenantId)).Returns(tenantContext);

        var logger = A.Fake<ILogger<MongoRuntimeRepositoryProvider>>();
        var provider = new MongoRuntimeRepositoryProvider(
            systemContext, logger, [new ServiceManagedCkModelDescriptor(descriptorVersion)]);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(tenantId, requestedFloor, operationResult, ct);

        // The import must target the descriptor version, not the requested floor.
        A.CallTo(() => tenantContext.ImportCkModelAsync(descriptorVersion, operationResult))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => tenantContext.ImportCkModelAsync(requestedFloor, A<OperationResult>._))
            .MustNotHaveHappened();
        Assert.False(operationResult.HasErrors);
    }

    // ---- AB#10065: missing transitive CK model dependencies are installed first ----

    /// <summary>
    /// The live case of AB#10065: the blueprint declares only A (System.Ai), A needs B (System.Communication), which the
    /// fresh tenant does not have. B is installed from the catalog first - its highest version inside A's range - then A.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_TransitiveDependencyMissing_InstallsItFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.0.0")
            .Add("B-1.2.0")
            .Add("B-2.0.0");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["B-1.2.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// A chain A -> B -> C where only A is requested: C, then B, then A (dependency order); a diamond (A -> C as well)
    /// installs C once.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_TransitiveChainAndDiamond_InstallsInDependencyOrderOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)", "C-[1.0,2.0)")
            .Add("B-1.0.0", "C-[1.0,2.0)")
            .Add("C-1.0.0");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["C-1.0.0", "B-1.0.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// A cycle in the catalog (A -> B -> A) does not recurse: A is visited once, B installed before it.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_DependencyCycle_DoesNotRecurse()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.0.0", "A-[1.0,2.0)");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.Equal(["B-1.0.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// A service-managed transitive dependency of this host is installed at the descriptor version (AB#4294 rule),
    /// not at the highest catalog version.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_ServiceManagedTransitiveDependency_UsesDescriptorVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.1.0")
            .Add("B-1.5.0")
            .Add("B-1.9.0");
        var provider = tenant.CreateProvider(catalog.Service,
            new ServiceManagedCkModelDescriptor(new CkModelId("B-1.5.0")));

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["B-1.5.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// The highest catalog version of a dependency that needs a newer installed model than the tenant runs is passed
    /// over for the highest one the tenant can take (the import would only skip the other).
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_HighestVersionNeedsNewerInstalledModel_TakesHighestCompatible()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant("S-2.8.0");
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.0.0", "S-[2.0,3.0)")
            .Add("B-1.1.0", "S-[2.9,3.0)");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["B-1.0.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// Existing tenants are unchanged: a dependency the tenant has in a version outside the range is never upgraded or
    /// replaced by this step; the import of A is left to report it, as before AB#10065.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_DependencyInstalledOutOfRange_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant("B-0.9.0");
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.0.0");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.Equal(["A-1.0.0"], tenant.Imports);
        A.CallTo(() => catalog.Service.ListVersionsAsync("B", A<object?>._, A<CancellationToken?>._))
            .MustNotHaveHappened();
    }

    /// <summary>
    /// A model the tenant already has at a satisfying version needs no catalog read and no import (no double install).
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_ModelAlreadySatisfied_ReadsNoCatalogAndImportsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant("A-1.2.0");
        var catalog = new FakeCatalog().Add("A-1.0.0", "B-[1.0,2.0)");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors);
        Assert.Empty(tenant.Imports);
        A.CallTo(catalog.Service).MustNotHaveHappened();
    }

    /// <summary>
    /// A real failure stays a failure: a dependency no catalog offers fails the apply with an error naming it, and
    /// nothing is imported.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_TransitiveDependencyInNoCatalog_FailsNamingIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog().Add("A-1.0.0", "Missing-[1.0,2.0)");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.True(operationResult.HasErrors);
        Assert.Contains(operationResult.Messages,
            m => m.MessageNumber == 25 && m.MessageText!.Contains("Missing-[1.0,2.0)") && m.MessageText.Contains("A-1.0.0"));
        Assert.Empty(tenant.Imports);
    }

    /// <summary>
    /// The stream-data model is owned by EnableStreamData (AB#7991) and never installed as a transitive dependency.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_StreamDataTransitiveDependency_IsNotInstalled()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "System.StreamData-[1.0,2.0)")
            .Add("System.StreamData-1.30.0");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.Equal(["A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// Review of AB#10065 (finding 1): when the import skips the model because a dependency the tenant has is out of
    /// range, message 25 names that dependency, its requirement, installed version and state.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_DependencyInstalledOutOfRange_ErrorNamesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant("B-0.9.0") { RefusesImportOf = "A" };
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.0.0");
        var provider = tenant.CreateProvider(catalog.Service);

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.True(operationResult.HasErrors);
        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 25
                                                       && m.MessageText!.Contains("B-[1.0,2.0)")
                                                       && m.MessageText.Contains("B-0.9.0")
                                                       && m.MessageText.Contains("Available"));
    }

    /// <summary>
    /// Review of AB#10065 (finding 3): a service-managed descriptor version outside the requirement does not override
    /// the catalog version the walk chose.
    /// </summary>
    [Fact]
    public async Task EnsureCkModelInstalledAsync_DescriptorOutsideRequirement_KeepsCatalogVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = new FakeTenant();
        var catalog = new FakeCatalog()
            .Add("A-1.0.0", "B-[1.0,2.0)")
            .Add("B-1.4.0")
            .Add("B-2.3.0");
        var provider = tenant.CreateProvider(catalog.Service,
            new ServiceManagedCkModelDescriptor(new CkModelId("B-2.3.0")));

        var operationResult = new OperationResult();
        await provider.EnsureCkModelInstalledAsync(FakeTenant.Id, new CkModelId("A-1.0.0"), operationResult, ct);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["B-1.4.0", "A-1.0.0"], tenant.Imports);
    }

    /// <summary>
    /// A tenant whose models import as the fake catalog says: every import adds the model as Available.
    /// </summary>
    private sealed class FakeTenant
    {
        public const string Id = "fake-tenant";
        private readonly List<CkModel> _installed;

        public FakeTenant(params string[] installed)
        {
            _installed = installed.Select(i => new CkModel { Id = new CkModelId(i), ModelState = ModelState.Available })
                .ToList();
            var session = A.Fake<IOctoSession>();
            var repository = A.Fake<ITenantRepository>();
            A.CallTo(() => repository.GetSessionAsync()).Returns(session);
            A.CallTo(() => repository.GetCkModelsAsync(
                    A<IOctoSession>._, A<List<CkModelId>?>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
                .ReturnsLazily(() =>
                {
                    var resultSet = A.Fake<IResultSet<CkModel>>();
                    A.CallTo(() => resultSet.Items).Returns(_installed.ToArray());
                    return Task.FromResult(resultSet);
                });

            Context = A.Fake<ITenantContext>();
            A.CallTo(() => Context.GetTenantRepository()).Returns(repository);
            A.CallTo(() => Context.ImportCkModelAsync(A<CkModelId>._, A<OperationResult>._))
                .ReturnsLazily((CkModelId id, OperationResult _) =>
                {
                    Imports.Add(id.FullName);
                    if (id.Name == RefusesImportOf)
                    {
                        // The real import skips a model whose dependencies are not satisfied.
                        return Task.CompletedTask;
                    }

                    _installed.RemoveAll(m => m.Id.Name == id.Name);
                    _installed.Add(new CkModel { Id = id, ModelState = ModelState.Available });
                    return Task.CompletedTask;
                });
        }

        public ITenantContext Context { get; }

        /// <summary>Name of a model whose import installs nothing (its dependencies are not satisfied).</summary>
        public string? RefusesImportOf { get; init; }

        public List<string> Imports { get; } = [];

        public MongoRuntimeRepositoryProvider CreateProvider(ICatalogService catalogService,
            params IServiceManagedCkModelDescriptor[] descriptors)
        {
            var systemContext = A.Fake<ISystemContext>();
            A.CallTo(() => systemContext.TryFindTenantContextAsync(Id)).Returns(Context);
            return new MongoRuntimeRepositoryProvider(systemContext,
                A.Fake<ILogger<MongoRuntimeRepositoryProvider>>(), descriptors, catalogService);
        }
    }

    /// <summary>A catalog of compiled models with range-retaining dependencies.</summary>
    private sealed class FakeCatalog
    {
        private readonly Dictionary<string, CkCompiledModelRoot> _models = new(StringComparer.Ordinal);

        public FakeCatalog()
        {
            Service = A.Fake<ICatalogService>();
            A.CallTo(() => Service.GetAsync(A<CkModelId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
                .ReturnsLazily((CkModelId id, OperationResult _, object? _, CancellationToken? _) =>
                    _models.TryGetValue(id.FullName, out var model)
                        ? Task.FromResult<CkCompiledModelRoot?>(model)
                        : throw new InvalidOperationException($"Model {id} not found in catalogs"));
            A.CallTo(() => Service.ListVersionsAsync(A<string>._, A<object?>._, A<CancellationToken?>._))
                .ReturnsLazily((string name, object? _, CancellationToken? _) =>
                    Task.FromResult<IReadOnlyList<CatalogResultItem>>(_models.Values
                        .Where(m => m.ModelId.Name == name)
                        .OrderBy(m => m.ModelId.Version)
                        .Select(m => new CatalogResultItem { CatalogName = "fake", ModelId = m.ModelId })
                        .ToList()));
        }

        public ICatalogService Service { get; }

        public FakeCatalog Add(string modelId, params string[] dependencyRanges)
        {
            var id = new CkModelId(modelId);
            _models[id.FullName] = new CkCompiledModelRoot
            {
                ModelId = id,
                DependencyRanges = dependencyRanges.Select(r =>
                {
                    var range = new CkModelIdVersionRange(r);
                    return new CkModelDependencyDto
                    {
                        Range = range, Floor = range.ModelVersionRange.MinVersion!.Value.ToString()
                    };
                }).ToList()
            };
            return this;
        }
    }

    private IRuntimeRepositoryProvider CreateProvider()
    {
        fixture.EnsureInitialized();
        var systemContext = fixture.GetSystemContext();
        var logger = fixture.GetService<ILogger<MongoRuntimeRepositoryProvider>>();
        return new MongoRuntimeRepositoryProvider(systemContext, logger, []);
    }
}
