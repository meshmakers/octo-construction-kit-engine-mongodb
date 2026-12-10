using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Options;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9631: a tenant moves under another parent with one call. The platform registry row names the new parent, the
///     old parent's registry loses its child row and the new parent's registry gets one, in one transaction; the
///     tenant's database is not touched. Invariant: only a tenant that administers both parents (each is that tenant
///     or one of its registered children; the system tenant administers all) can move a tenant, and nothing changes on
///     a refusal or a failure. One test per abuse case of the invariant (work item comment of 2026-12-08).
/// </summary>
[Collection(SystemCollection.Name)]
public class MoveTenantTests(SystemFixture systemFixture)
{
    private ISystemContext SystemContext => systemFixture.GetSystemContext();

    private string SystemTenantId =>
        systemFixture.GetService<IOptions<OctoSystemConfiguration>>().Value.SystemTenantId.ToLowerInvariant();

    private static string NewName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    private static async Task CreateTenantAsync(ITenantContext parent, string tenantId)
    {
        using var session = await parent.GetAdminSessionAsync();
        session.StartTransaction();
        await parent.CreateChildTenantAsync(session, tenantId, tenantId);
        await session.CommitTransactionAsync();
    }

    /// <summary>Drops the tenants in the given order (children first), whatever state the test left them in.</summary>
    private async Task DropAllAsync(params string[] tenantIds)
    {
        foreach (var tenantId in tenantIds)
        {
            await ThrowawayTenant.DropAsync(SystemContext, tenantId);
        }
    }

    private async Task<string?> GetPlatformParentAsync(string tenantId)
    {
        using var session = await SystemContext.GetAdminSessionAsync();
        return (await SystemContext.GetAllTenantsAsync(session)).Items.SingleOrDefault(t => t.TenantId == tenantId)
            ?.ParentTenantId;
    }

    private static async Task<List<string>> GetChildIdsAsync(ITenantContext parent)
    {
        using var session = await parent.GetAdminSessionAsync();
        return (await parent.GetChildTenantsAsync(session)).Items.Select(t => t.TenantId).ToList();
    }

    /// <summary>The rows of the tenant's own registry that name <paramref name="tenantId" /> (unfiltered).</summary>
    private static async Task<int> CountLocalRowsAsync(ITenantContext parent, string tenantId)
    {
        using var session = await parent.GetAdminSessionAsync();
        var rows = await parent.GetTenantRepositoryAsAdmin().GetRtEntitiesByTypeAsync<RtTenant>(session,
            RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, tenantId));
        return rows.Items.Count();
    }

    private static async Task<int> CountTenantRowsInOwnDatabaseAsync(ITenantContext tenant)
    {
        using var session = await tenant.GetAdminSessionAsync();
        var rows = await tenant.GetTenantRepositoryAsAdmin()
            .GetRtEntitiesByTypeAsync<RtTenant>(session, RtEntityQueryOptions.Create());
        return rows.Items.Count();
    }

    private async Task AssertUnchangedAsync(string tenantId, string expectedParentId, ITenantContext? expectedParent,
        ITenantContext? otherParent)
    {
        Assert.Equal(expectedParentId, await GetPlatformParentAsync(tenantId));
        if (expectedParent != null)
        {
            Assert.Equal(1, await CountLocalRowsAsync(expectedParent, tenantId));
        }

        if (otherParent != null)
        {
            Assert.Equal(0, await CountLocalRowsAsync(otherParent, tenantId));
        }
    }

    /// <summary>
    ///     Move, data preserved: a top-level tenant moves under another tenant. The platform row names the new parent,
    ///     the new parent lists and resolves it, the system tenant no longer lists it as its child, and its own child
    ///     (and that child's registry row in the moved tenant's database) moves with it untouched.
    /// </summary>
    [Fact]
    public async Task Move_TopLevelTenant_UnderAnotherTenant_MovesRegistryAndKeepsTheTenantsData()
    {
        var tenantId = NewName("mvt_");
        var grandChildId = NewName("mvg_");
        var newParentId = NewName("mvn_");
        try
        {
            await CreateTenantAsync(SystemContext, tenantId);
            await CreateTenantAsync(SystemContext, newParentId);
            var tenant = await SystemContext.GetChildTenantContextAsync(tenantId);
            await CreateTenantAsync(tenant, grandChildId);
            var rowsInTenantBefore = await CountTenantRowsInOwnDatabaseAsync(tenant);

            var result = await SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false);

            Assert.True(result.Moved);
            Assert.False(result.DryRun);
            Assert.Equal(SystemTenantId, result.OldParentTenantId);
            Assert.Equal(newParentId, result.NewParentTenantId);
            Assert.Equal(new[] { tenantId, grandChildId }, result.MovedTenantIds);
            Assert.Empty(result.FormerAncestors);

            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            Assert.Equal(newParentId, await GetPlatformParentAsync(tenantId));
            Assert.Equal(1, await CountLocalRowsAsync(newParent, tenantId));
            Assert.Contains(tenantId, await GetChildIdsAsync(newParent));
            Assert.DoesNotContain(tenantId, await GetChildIdsAsync(SystemContext));
            Assert.NotNull(await newParent.TryGetChildTenantContextAsync(tenantId));

            // The tenant's own database is not touched: its registry (the grandchild row) is as before, and the
            // grandchild still resolves under it.
            var movedTenant = await SystemContext.GetChildTenantContextAsync(tenantId);
            Assert.Equal(rowsInTenantBefore, await CountTenantRowsInOwnDatabaseAsync(movedTenant));
            Assert.Equal(tenantId, await GetPlatformParentAsync(grandChildId));
            Assert.Contains(grandChildId, await GetChildIdsAsync(movedTenant));
        }
        finally
        {
            await DropAllAsync(grandChildId, tenantId, newParentId);
        }
    }

    /// <summary>
    ///     Move back to top level, and the former ancestors: a tenant under A moves under the system tenant; the old
    ///     parent's row is gone, the system tenant lists it, and A is reported as a former ancestor.
    /// </summary>
    [Fact]
    public async Task Move_ChildTenant_UnderSystemTenant_RemovesTheOldParentsRowAndReportsTheFormerAncestor()
    {
        var oldParentId = NewName("mvo_");
        var tenantId = NewName("mvt_");
        try
        {
            await CreateTenantAsync(SystemContext, oldParentId);
            var oldParent = await SystemContext.GetChildTenantContextAsync(oldParentId);
            await CreateTenantAsync(oldParent, tenantId);

            var result = await SystemContext.MoveChildTenantAsync(tenantId, SystemTenantId, dryRun: false);

            Assert.True(result.Moved);
            Assert.Equal(oldParentId, result.OldParentTenantId);
            Assert.Equal(new[] { oldParentId }, result.FormerAncestors);
            Assert.Equal(SystemTenantId, await GetPlatformParentAsync(tenantId));
            Assert.Equal(0, await CountLocalRowsAsync(oldParent, tenantId));
            Assert.DoesNotContain(tenantId, await GetChildIdsAsync(oldParent));
            Assert.Contains(tenantId, await GetChildIdsAsync(SystemContext));
        }
        finally
        {
            await DropAllAsync(tenantId, oldParentId);
        }
    }

    /// <summary>Dry run: the plan names every registry write and the former ancestors, and nothing is written.</summary>
    [Fact]
    public async Task Move_DryRun_ReturnsThePlan_AndWritesNothing()
    {
        var oldParentId = NewName("mvo_");
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        try
        {
            await CreateTenantAsync(SystemContext, oldParentId);
            await CreateTenantAsync(SystemContext, newParentId);
            var oldParent = await SystemContext.GetChildTenantContextAsync(oldParentId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            await CreateTenantAsync(oldParent, tenantId);

            var plan = await SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: true);

            Assert.True(plan.DryRun);
            Assert.False(plan.Moved);
            Assert.Equal(new[] { "update", "delete", "insert" }, plan.RegistryChanges.Select(c => c.Change));
            Assert.Equal(new[] { SystemTenantId, oldParentId, newParentId },
                plan.RegistryChanges.Select(c => c.RegistryTenantId));
            Assert.Equal(new[] { oldParentId }, plan.FormerAncestors);
            await AssertUnchangedAsync(tenantId, oldParentId, oldParent, newParent);
        }
        finally
        {
            await DropAllAsync(tenantId, oldParentId, newParentId);
        }
    }

    /// <summary>Abuse case 1: the new parent is a descendant of the tenant - refused as a cycle, nothing written.</summary>
    [Fact]
    public async Task Move_UnderOwnDescendant_IsRefusedAsCycle_AndWritesNothing()
    {
        var tenantId = NewName("mvt_");
        var childId = NewName("mvc_");
        var grandChildId = NewName("mvg_");
        try
        {
            await CreateTenantAsync(SystemContext, tenantId);
            var tenant = await SystemContext.GetChildTenantContextAsync(tenantId);
            await CreateTenantAsync(tenant, childId);
            var child = await SystemContext.GetChildTenantContextAsync(childId);
            await CreateTenantAsync(child, grandChildId);

            var direct = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, childId, dryRun: false));
            var deep = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, grandChildId, dryRun: false));
            var self = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, tenantId, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.Cycle, direct.Code);
            Assert.Equal(TenantMoveErrorCodes.Cycle, deep.Code);
            Assert.Equal(TenantMoveErrorCodes.TargetIsTenant, self.Code);
            Assert.Equal(TenantMoveSteps.Check, deep.Step);
            await AssertUnchangedAsync(tenantId, SystemTenantId, null, child);
            Assert.Equal(childId, await GetPlatformParentAsync(grandChildId));
        }
        finally
        {
            await DropAllAsync(grandChildId, childId, tenantId);
        }
    }

    /// <summary>
    ///     Abuse case 2: a tenant that administers only one of the two parents cannot move. Tenant A administers itself
    ///     and its children; moving its child under a tenant outside A is refused, and so is moving a tenant outside A
    ///     under A, with the same code - and a tenant id that does not exist gets the very same answer (no oracle).
    /// </summary>
    [Fact]
    public async Task Move_ByATenantThatAdministersOnlyOneParent_IsRefused_AndWritesNothing()
    {
        var callerId = NewName("mva_");
        var childOfCallerId = NewName("mvc_");
        var outsideId = NewName("mvx_");
        try
        {
            await CreateTenantAsync(SystemContext, callerId);
            await CreateTenantAsync(SystemContext, outsideId);
            var caller = await SystemContext.GetChildTenantContextAsync(callerId);
            var outside = await SystemContext.GetChildTenantContextAsync(outsideId);
            await CreateTenantAsync(caller, childOfCallerId);

            var toOutside = await Assert.ThrowsAsync<TenantMoveException>(() =>
                caller.MoveChildTenantAsync(childOfCallerId, outsideId, dryRun: false));
            var fromOutside = await Assert.ThrowsAsync<TenantMoveException>(() =>
                caller.MoveChildTenantAsync(outsideId, callerId, dryRun: false));
            var toMissing = await Assert.ThrowsAsync<TenantMoveException>(() =>
                caller.MoveChildTenantAsync(childOfCallerId, NewName("mvmissing_"), dryRun: false));
            var missingTenant = await Assert.ThrowsAsync<TenantMoveException>(() =>
                caller.MoveChildTenantAsync(NewName("mvmissing_"), callerId, dryRun: false));

            Assert.All(new[] { toOutside, fromOutside, toMissing, missingTenant },
                e => Assert.Equal(TenantMoveErrorCodes.TenantManagementRequired, e.Code));
            Assert.Equal(StripIds(toOutside.Message), StripIds(toMissing.Message));
            await AssertUnchangedAsync(childOfCallerId, callerId, caller, outside);
            await AssertUnchangedAsync(outsideId, SystemTenantId, null, caller);
        }
        finally
        {
            await DropAllAsync(childOfCallerId, callerId, outsideId);
        }
    }

    /// <summary>
    ///     The counterpart of abuse case 2: a tenant that administers both parents (its two children) moves a grandchild
    ///     between them.
    /// </summary>
    [Fact]
    public async Task Move_ByATenantThatAdministersBothParents_Moves()
    {
        var callerId = NewName("mva_");
        var oldParentId = NewName("mvo_");
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        try
        {
            await CreateTenantAsync(SystemContext, callerId);
            var caller = await SystemContext.GetChildTenantContextAsync(callerId);
            await CreateTenantAsync(caller, oldParentId);
            await CreateTenantAsync(caller, newParentId);
            var oldParent = await SystemContext.GetChildTenantContextAsync(oldParentId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            await CreateTenantAsync(oldParent, tenantId);

            var result = await caller.MoveChildTenantAsync(tenantId, newParentId, dryRun: false);

            Assert.True(result.Moved);
            Assert.Equal(new[] { oldParentId }, result.FormerAncestors);
            await AssertUnchangedAsync(tenantId, newParentId, newParent, oldParent);
            Assert.Contains(tenantId, await GetChildIdsAsync(newParent));
        }
        finally
        {
            await DropAllAsync(tenantId, oldParentId, newParentId, callerId);
        }
    }

    /// <summary>
    ///     Abuse case 3 (comment 6732211, the race of AB#9630): the new parent's registry row changes between the checks
    ///     and the writes (here: replaced by another session, as a detach and re-create under the same id would) - the
    ///     move is refused as a concurrent change and nothing is written.
    /// </summary>
    [Fact]
    public async Task Move_WhenTheNewParentChangesConcurrently_IsRefused_AndWritesNothing()
    {
        var oldParentId = NewName("mvo_");
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        var systemContext = (TenantContext)SystemContext;
        try
        {
            await CreateTenantAsync(SystemContext, oldParentId);
            await CreateTenantAsync(SystemContext, newParentId);
            var oldParent = await SystemContext.GetChildTenantContextAsync(oldParentId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            await CreateTenantAsync(oldParent, tenantId);

            systemContext.BeforeMoveWriteForTests = async _ =>
            {
                using var other = await SystemContext.GetAdminSessionAsync();
                other.StartTransaction();
                var repository = SystemContext.GetTenantRepositoryAsAdmin();
                var row = (await repository.GetRtEntitiesByTypeAsync<RtTenant>(other,
                    RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                        newParentId))).Items.Single();
                await repository.ReplaceOneRtEntityByIdAsync(other, row.RtId, row, row.RtVersion);
                await other.CommitTransactionAsync();
            };

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.ConcurrentChange, exception.Code);
            Assert.Equal(TenantMoveSteps.NewParentConfirm, exception.Step);
            await AssertUnchangedAsync(tenantId, oldParentId, oldParent, newParent);
        }
        finally
        {
            systemContext.BeforeMoveWriteForTests = null;
            await DropAllAsync(tenantId, oldParentId, newParentId);
        }
    }

    /// <summary>Replaces the platform row of <paramref name="tenantId" /> with itself in another session (bumps its version).</summary>
    private async Task TouchPlatformRowAsync(string tenantId)
    {
        using var other = await SystemContext.GetAdminSessionAsync();
        other.StartTransaction();
        var repository = SystemContext.GetTenantRepositoryAsAdmin();
        var row = (await repository.GetRtEntitiesByTypeAsync<RtTenant>(other,
            RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                tenantId))).Items.Single();
        await repository.ReplaceOneRtEntityByIdAsync(other, row.RtId, row, row.RtVersion);
        await other.CommitTransactionAsync();
    }

    /// <summary>
    ///     Abuse case 3, the ancestor chain: a concurrent change of an ancestor of the new parent (as a concurrent move of
    ///     that ancestor under a descendant of the tenant would make, closing a cycle with this move) aborts the move.
    ///     MongoDB sees only write-write conflicts, so the move confirms every row of the new parent's ancestor chain.
    /// </summary>
    [Fact]
    public async Task Move_WhenAnAncestorOfTheNewParentChangesConcurrently_IsRefused_AndWritesNothing()
    {
        var ancestorId = NewName("mva_");
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        var systemContext = (TenantContext)SystemContext;
        try
        {
            await CreateTenantAsync(SystemContext, ancestorId);
            var ancestor = await SystemContext.GetChildTenantContextAsync(ancestorId);
            await CreateTenantAsync(ancestor, newParentId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            await CreateTenantAsync(SystemContext, tenantId);
            systemContext.BeforeMoveWriteForTests = _ => TouchPlatformRowAsync(ancestorId);

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.ConcurrentChange, exception.Code);
            Assert.Equal(TenantMoveSteps.NewParentConfirm, exception.Step);
            await AssertUnchangedAsync(tenantId, SystemTenantId, null, newParent);
        }
        finally
        {
            systemContext.BeforeMoveWriteForTests = null;
            await DropAllAsync(tenantId, newParentId, ancestorId);
        }
    }

    /// <summary>
    ///     Abuse case 3, the tenant itself: a concurrent change of the tenant's own row aborts the move at the write of
    ///     that row, after the confirm step already wrote - the move's own abort takes those writes back.
    /// </summary>
    [Fact]
    public async Task Move_WhenTheTenantChangesConcurrently_IsRefused_AndRollsBackItsEarlierWrites()
    {
        var oldParentId = NewName("mvo_");
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        var systemContext = (TenantContext)SystemContext;
        try
        {
            await CreateTenantAsync(SystemContext, oldParentId);
            await CreateTenantAsync(SystemContext, newParentId);
            var oldParent = await SystemContext.GetChildTenantContextAsync(oldParentId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            await CreateTenantAsync(oldParent, tenantId);
            systemContext.BeforeMoveWriteForTests = _ => TouchPlatformRowAsync(tenantId);

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.ConcurrentChange, exception.Code);
            Assert.Equal(TenantMoveSteps.PlatformRow, exception.Step);
            await AssertUnchangedAsync(tenantId, oldParentId, oldParent, newParent);
        }
        finally
        {
            systemContext.BeforeMoveWriteForTests = null;
            await DropAllAsync(tenantId, oldParentId, newParentId);
        }
    }

    /// <summary>Duplicate platform rows of the tenant fail closed: no arbitrary row decides reach, cycle check or write.</summary>
    [Fact]
    public async Task Move_OfATenantWithDuplicatePlatformRows_IsRefused_AndWritesNothing()
    {
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        try
        {
            await CreateTenantAsync(SystemContext, newParentId);
            await CreateTenantAsync(SystemContext, tenantId);
            using (var session = await SystemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await SystemContext.GetTenantRepositoryAsAdmin().InsertOneRtEntityAsync(session,
                    new RtTenant { TenantId = tenantId, ParentTenantId = newParentId, DatabaseName = tenantId + "_dup" });
                await session.CommitTransactionAsync();
            }

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: true));

            Assert.Equal(TenantMoveErrorCodes.Failed, exception.Code);
            Assert.Equal(TenantMoveSteps.Check, exception.Step);
            Assert.Contains("more than one row", exception.Message);
        }
        finally
        {
            using (var session = await SystemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await SystemContext.GetTenantRepositoryAsAdmin().DeleteManyRtEntitiesAsync<RtTenant>(session,
                    FieldFilterCriteria.Create().FieldEquals(nameof(RtTenant.DatabaseName), tenantId + "_dup"),
                    DeleteOptions.Erase);
                await session.CommitTransactionAsync();
            }

            await DropAllAsync(tenantId, newParentId);
        }
    }

    /// <summary>
    ///     Abuse case 4 (CodeRabbit on #319): a commit that throws although it committed is reported as moved, because
    ///     the registry shows the tenant under the new parent.
    /// </summary>
    [Fact]
    public async Task Move_CommitThrowsAfterCommitting_IsDecidedFromTheRegistry_AsMoved()
    {
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        var systemContext = (TenantContext)SystemContext;
        try
        {
            await CreateTenantAsync(SystemContext, newParentId);
            await CreateTenantAsync(SystemContext, tenantId);
            systemContext.CommitMoveForTests = async session =>
            {
                await session.CommitTransactionAsync();
                throw new TimeoutException("simulated lost commit reply");
            };

            var result = await SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false);

            Assert.True(result.Moved);
            Assert.Equal(newParentId, await GetPlatformParentAsync(tenantId));
        }
        finally
        {
            systemContext.CommitMoveForTests = null;
            await DropAllAsync(tenantId, newParentId);
        }
    }

    /// <summary>
    ///     Abuse case 4, the other outcome: a commit that throws and did not commit is reported as not moved, with the
    ///     commit named as the step, and the registry is unchanged.
    /// </summary>
    [Fact]
    public async Task Move_CommitThrowsWithoutCommitting_IsDecidedFromTheRegistry_AsNotMoved()
    {
        var newParentId = NewName("mvn_");
        var tenantId = NewName("mvt_");
        var systemContext = (TenantContext)SystemContext;
        try
        {
            await CreateTenantAsync(SystemContext, newParentId);
            await CreateTenantAsync(SystemContext, tenantId);
            var newParent = await SystemContext.GetChildTenantContextAsync(newParentId);
            systemContext.CommitMoveForTests = async session =>
            {
                await session.AbortTransactionAsync();
                throw new TimeoutException("simulated lost commit reply");
            };

            var exception = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, newParentId, dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.Failed, exception.Code);
            Assert.Equal(TenantMoveSteps.Commit, exception.Step);
            await AssertUnchangedAsync(tenantId, SystemTenantId, null, newParent);
        }
        finally
        {
            systemContext.CommitMoveForTests = null;
            await DropAllAsync(tenantId, newParentId);
        }
    }

    /// <summary>Abuse case 5: the remaining refusals, each with its code and nothing written.</summary>
    [Fact]
    public async Task Move_Refusals_NameTheirCode_AndWriteNothing()
    {
        var parentId = NewName("mvp_");
        var tenantId = NewName("mvt_");
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            await CreateTenantAsync(parent, tenantId);

            var system = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(SystemTenantId, parentId, dryRun: false));
            var already = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, parentId, dryRun: false));
            var missingTenant = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(NewName("mvmissing_"), parentId, dryRun: false));
            var missingParent = await Assert.ThrowsAsync<TenantMoveException>(() =>
                SystemContext.MoveChildTenantAsync(tenantId, NewName("mvmissing_"), dryRun: false));

            Assert.Equal(TenantMoveErrorCodes.SystemTenant, system.Code);
            Assert.Equal(TenantMoveErrorCodes.AlreadyChild, already.Code);
            Assert.Equal(TenantMoveErrorCodes.TenantNotFound, missingTenant.Code);
            Assert.Equal(TenantMoveErrorCodes.NewParentNotFound, missingParent.Code);
            await AssertUnchangedAsync(tenantId, parentId, parent, null);
        }
        finally
        {
            await DropAllAsync(tenantId, parentId);
        }
    }

    /// <summary>The message with every tenant id of this test class removed, to compare two answers' wording.</summary>
    private static string StripIds(string message) =>
        System.Text.RegularExpressions.Regex.Replace(message, "'mv[a-z0-9_]*'", "'*'");
}
