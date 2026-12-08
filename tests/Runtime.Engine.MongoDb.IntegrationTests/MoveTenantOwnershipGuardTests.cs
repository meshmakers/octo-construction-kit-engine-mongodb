using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9631, abuse case 5 (ownership guard AB#8672): a tenant whose database another OctoMesh instance owns is never
///     moved. Instance A registers B's tenant database directly (the state a double attach from before the ownership
///     marker left behind); the move in A is refused and A's registry is unchanged.
/// </summary>
[Collection(TwoInstanceCollection.Name)]
public class MoveTenantOwnershipGuardTests(TwoInstanceFixture fixture)
{
    private ISystemContext InstanceA => fixture.GetSystemContext();

    private ISystemContext InstanceB => fixture.Other.GetSystemContext();

    private static string NewName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    [Fact]
    public async Task Move_OfATenantWhoseDatabaseAnotherInstanceOwns_IsRefused_AndWritesNothing()
    {
        var tenantOfB = NewName("mvownb");
        var doubleIdA = NewName("mvowna");
        var newParentA = NewName("mvownp");

        await InTransactionAsync(InstanceB, s => InstanceB.CreateChildTenantAsync(s, tenantOfB, tenantOfB));
        try
        {
            await InTransactionAsync(InstanceA, s => InstanceA.CreateChildTenantAsync(s, newParentA, newParentA));
            await InTransactionAsync(InstanceA, s => InstanceA.GetTenantRepositoryAsAdmin().InsertOneRtEntityAsync(s,
                new RtTenant { TenantId = doubleIdA, ParentTenantId = InstanceA.TenantId, DatabaseName = tenantOfB }));

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                InstanceA.MoveChildTenantAsync(doubleIdA, newParentA, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.OwnedByAnotherInstance, exception.Code);
            using var session = await InstanceA.GetAdminSessionAsync();
            var row = (await InstanceA.GetTenantRepositoryAsAdmin().GetRtEntitiesByTypeAsync<RtTenant>(session,
                RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                    doubleIdA))).Items.Single();
            Assert.Equal(InstanceA.TenantId, row.ParentTenantId);
        }
        finally
        {
            try
            {
                await InTransactionAsync(InstanceA, s => InstanceA.GetTenantRepositoryAsAdmin()
                    .DeleteManyRtEntitiesAsync<RtTenant>(s,
                        FieldFilterCriteria.Create().FieldEquals(nameof(RtTenant.TenantId), doubleIdA),
                        DeleteOptions.Erase));
            }
            catch (Exception)
            {
                // Cleanup only.
            }

            await ThrowawayTenant.DropAsync(InstanceA, newParentA);
            await ThrowawayTenant.DropAsync(InstanceB, tenantOfB);
        }
    }

    private static async Task InTransactionAsync(ITenantContext context, Func<IOctoAdminSession, Task> action)
    {
        using var session = await context.GetAdminSessionAsync();
        session.StartTransaction();
        await action(session);
        await session.CommitTransactionAsync();
    }
}
