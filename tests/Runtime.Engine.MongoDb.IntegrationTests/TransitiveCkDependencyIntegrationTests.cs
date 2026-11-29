using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#10065: a blueprint whose CK model needs a model the blueprint does not declare (System.Ai needs
///     System.Communication) is applied in the one-call create: the missing dependency is installed from the catalogs
///     first. Before AB#10065 the import of the declared model was skipped and the create rolled back.
/// </summary>
[Collection(TransitiveCkDependencyCollection.Name)]
public class TransitiveCkDependencyIntegrationTests(TransitiveCkDependencyFixture fixture)
{
    private static readonly BlueprintId TestChainBp = new("TestChainBp", "1.0.0");

    [Fact]
    public async Task CreateChildTenantWithBlueprint_InstallsTheTransitiveCkDependencyFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"ctr-{Guid.NewGuid().ToString("N")[..8]}";

        try
        {
            BlueprintApplicationResult? result;
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                result = await systemContext.CreateChildTenantAsync(session, tenantId, tenantId, TestChainBp);
                await session.CommitTransactionAsync();
            }

            result.Should().NotBeNull();
            var messages = string.Join("; ",
                result!.OperationResult.Messages.Select(m => $"[{m.MessageLevel}] {m.MessageText}"));
            result.IsSuccess.Should().BeTrue(messages);

            var models = await AvailableModelsAsync(tenantId);
            models.Should().Contain(TransitiveCkDependencyFixture.ChainTop.FullName);
            models.Should().Contain(m => m.StartsWith("Test-1.", StringComparison.Ordinal),
                "ChainTop needs Test-[1.0,2.0), which TestChainBp does not declare");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }

        (await systemContext.TryFindTenantContextAsync(tenantId)).Should().BeNull();
    }

    [Fact]
    public async Task ApplyBlueprint_TransitiveDependencyInNoCatalog_FailsAndTheOneCallCreateRollsBack()
    {
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"ctf-{Guid.NewGuid().ToString("N")[..8]}";
        var orphan = new CkModelId("ChainOrphan-1.0.0");
        fixture.Catalog.Publish(orphan, "NoSuchModel-[1.0,2.0)");
        var blueprintId = new BlueprintId("TestChainOrphanBp", "1.0.0");

        try
        {
            using var session = await systemContext.GetAdminSessionAsync();
            session.StartTransaction();
            var act = () => systemContext.CreateChildTenantAsync(session, tenantId, tenantId, blueprintId);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain("NoSuchModel-[1.0,2.0)").And.Contain("rolled back");
            await session.AbortTransactionAsync();
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }

        (await systemContext.TryFindTenantContextAsync(tenantId)).Should().BeNull();
    }

    private async Task<List<string>> AvailableModelsAsync(string tenantId)
    {
        var tenant = await fixture.GetSystemContext().TryFindTenantContextAsync(tenantId);
        tenant.Should().NotBeNull();
        var repository = tenant!.GetTenantRepository();
        var session = await repository.GetSessionAsync();
        var models = await repository.GetCkModelsAsync(session, null, RtEntityQueryOptions.Create());
        return models.Items.Where(m => m.ModelState == ModelState.Available).Select(m => m.Id.FullName).ToList();
    }
}
