using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

using Microsoft.Extensions.Options;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9630: a restore over an existing tenant keeps the tenant's position in the tenant tree. The parent comes only
///     from the tenant's platform registry row, read before the drop - never from the archive or the caller. After the
///     restore the platform row names the same parent and the parent's own registry holds the child row again, so the
///     parent lists, resolves and administers the tenant as before. A new tenant id is attached under the system
///     tenant, as before. One test per abuse case of the invariant.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreKeepsParentTests(SystemFixture systemFixture)
{
    private ISystemContext SystemContext => systemFixture.GetSystemContext();

    private string SystemTenantId =>
        systemFixture.GetService<IOptions<OctoSystemConfiguration>>().Value.SystemTenantId.ToLowerInvariant();

    private static string NewName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    private static string NewArchivePath() => Path.Combine(Path.GetTempPath(), $"ab9630_{Guid.NewGuid():N}.tar.gz");

    private static async Task CreateTenantAsync(ITenantContext parent, string tenantId)
    {
        using var session = await parent.GetAdminSessionAsync();
        session.StartTransaction();
        await parent.CreateChildTenantAsync(session, tenantId, tenantId);
        await session.CommitTransactionAsync();
    }

    private static async Task DropTenantQuietlyAsync(ITenantContext parent, string tenantId)
    {
        try
        {
            using var session = await parent.GetAdminSessionAsync();
            session.StartTransaction();
            await parent.DropChildTenantAsync(session, tenantId);
            await session.CommitTransactionAsync();
        }
        catch (Exception)
        {
            // Cleanup only.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Cleanup only.
        }
    }

    private async Task<OctoTenant?> GetPlatformRowAsync(string tenantId)
    {
        using var session = await SystemContext.GetAdminSessionAsync();
        return (await SystemContext.GetAllTenantsAsync(session)).Items.SingleOrDefault(t => t.TenantId == tenantId);
    }

    /// <summary>The ids the parent lists as its children (registry confirmed, AB#10583).</summary>
    private static async Task<List<string>> GetChildIdsAsync(ITenantContext parent)
    {
        using var session = await parent.GetAdminSessionAsync();
        return (await parent.GetChildTenantsAsync(session)).Items.Select(t => t.TenantId).ToList();
    }

    /// <summary>The rows of the parent's own registry that name <paramref name="tenantId" /> (no filter by the platform).</summary>
    private static async Task<int> CountLocalRowsAsync(ITenantContext parent, string tenantId)
    {
        using var session = await parent.GetAdminSessionAsync();
        var rows = await parent.GetTenantRepositoryAsAdmin().GetRtEntitiesByTypeAsync<RtTenant>(session,
            RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, tenantId));
        return rows.Items.Count();
    }

    private async Task SetPlatformParentAsync(string tenantId, string? parentTenantId)
    {
        using var session = await SystemContext.GetAdminSessionAsync();
        session.StartTransaction();
        var repository = SystemContext.GetTenantRepositoryAsAdmin();
        var row = (await repository.GetRtEntitiesByTypeAsync<RtTenant>(session,
            RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                tenantId))).Items.Single();
        row.ParentTenantId = parentTenantId;
        await repository.ReplaceOneRtEntityByIdAsync(session, row.RtId, row);
        await session.CommitTransactionAsync();
    }

    private async Task BackupAsync(string tenantId, string archivePath)
    {
        var backup = await SystemContext.BackupTenantAsync(tenantId, archivePath);
        Assert.True(backup.Success, $"Backup of '{tenantId}' should succeed. Error: {backup.Error}");
    }

    /// <summary>
    ///     Abuse case 1, depth 1: a child restored in place stays under its parent - platform row, the parent's own row
    ///     (exactly one, no duplicate) and the parent's listing and resolve.
    /// </summary>
    [Fact]
    public async Task Restore_ChildOfTenant_KeepsParentAndTheParentsChildRow()
    {
        var parentId = NewName("rkpp_");
        var childId = NewName("rkpc_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            await CreateTenantAsync(parent, childId);
            await BackupAsync(childId, archive);

            var restore = await SystemContext.RestoreTenantAsync(childId, childId, archive,
                dropExistingTenant: true, attachTenant: true);

            Assert.True(restore.Success, $"Restore should succeed. Error: {restore.Error}");
            Assert.Equal(parentId, (await GetPlatformRowAsync(childId))?.ParentTenantId);
            Assert.Equal(1, await CountLocalRowsAsync(parent, childId));
            Assert.Contains(childId, await GetChildIdsAsync(parent));
            Assert.NotNull(await parent.TryGetChildTenantContextAsync(childId));
            Assert.DoesNotContain(childId, await GetChildIdsAsync(SystemContext));
        }
        finally
        {
            var parent = await SystemContext.TryGetChildTenantContextAsync(parentId);
            if (parent != null)
            {
                await DropTenantQuietlyAsync(parent, childId);
            }

            await DropTenantQuietlyAsync(SystemContext, childId);
            await DropTenantQuietlyAsync(SystemContext, parentId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 1, depth 2 (system -> grandparent -> parent -> child, the eegroider case): the grandchild stays
    ///     under its parent, its sibling and the parent's own position are untouched.
    /// </summary>
    [Fact]
    public async Task Restore_GrandchildAtDepthTwo_KeepsParent_AndLeavesSiblingsUntouched()
    {
        var grandparentId = NewName("rkgg_");
        var parentId = NewName("rkgp_");
        var childId = NewName("rkgc_");
        var siblingId = NewName("rkgs_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, grandparentId);
            var grandparent = await SystemContext.GetChildTenantContextAsync(grandparentId);
            await CreateTenantAsync(grandparent, parentId);
            var parent = await grandparent.GetChildTenantContextAsync(parentId);
            await CreateTenantAsync(parent, childId);
            await CreateTenantAsync(parent, siblingId);
            await BackupAsync(childId, archive);

            var restore = await SystemContext.RestoreTenantAsync(childId, childId, archive,
                dropExistingTenant: true, attachTenant: true);

            Assert.True(restore.Success, $"Restore should succeed. Error: {restore.Error}");
            Assert.Equal(parentId, (await GetPlatformRowAsync(childId))?.ParentTenantId);
            Assert.Equal(1, await CountLocalRowsAsync(parent, childId));
            var children = await GetChildIdsAsync(parent);
            Assert.Contains(childId, children);
            Assert.Contains(siblingId, children);
            Assert.Equal(parentId, (await GetPlatformRowAsync(siblingId))?.ParentTenantId);
            Assert.Equal(1, await CountLocalRowsAsync(parent, siblingId));
            Assert.Equal(grandparentId, (await GetPlatformRowAsync(parentId))?.ParentTenantId);
            Assert.Equal(new[] { parentId }, await GetChildIdsAsync(grandparent));
        }
        finally
        {
            var grandparent = await SystemContext.TryGetChildTenantContextAsync(grandparentId);
            var parent = grandparent == null ? null : await grandparent.TryGetChildTenantContextAsync(parentId);
            if (parent != null)
            {
                await DropTenantQuietlyAsync(parent, childId);
                await DropTenantQuietlyAsync(parent, siblingId);
            }

            if (grandparent != null)
            {
                await DropTenantQuietlyAsync(grandparent, parentId);
            }

            await DropTenantQuietlyAsync(SystemContext, childId);
            await DropTenantQuietlyAsync(SystemContext, grandparentId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 2: an archive carries no parent. A dump of a tenant under another parent restored into the child
    ///     keeps the child under its own parent; the other parent's registry and its tenant are unchanged.
    /// </summary>
    [Fact]
    public async Task Restore_ArchiveOfATenantUnderAnotherParent_KeepsTheTargetsOwnParent()
    {
        var parentId = NewName("rkap_");
        var childId = NewName("rkac_");
        var otherParentId = NewName("rkaq_");
        var otherChildId = NewName("rkax_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            await CreateTenantAsync(SystemContext, otherParentId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            var otherParent = await SystemContext.GetChildTenantContextAsync(otherParentId);
            await CreateTenantAsync(parent, childId);
            await CreateTenantAsync(otherParent, otherChildId);
            await BackupAsync(otherChildId, archive);

            var restore = await SystemContext.RestoreTenantAsync(childId, childId, archive,
                sourceDatabaseName: otherChildId, dropExistingTenant: true, attachTenant: true);

            Assert.True(restore.Success, $"Restore should succeed. Error: {restore.Error}");
            Assert.Equal(parentId, (await GetPlatformRowAsync(childId))?.ParentTenantId);
            Assert.Contains(childId, await GetChildIdsAsync(parent));
            Assert.Equal(new[] { otherChildId }, await GetChildIdsAsync(otherParent));
            Assert.Equal(0, await CountLocalRowsAsync(otherParent, childId));
            Assert.Equal(otherParentId, (await GetPlatformRowAsync(otherChildId))?.ParentTenantId);
        }
        finally
        {
            var parent = await SystemContext.TryGetChildTenantContextAsync(parentId);
            if (parent != null)
            {
                await DropTenantQuietlyAsync(parent, childId);
            }

            var otherParent = await SystemContext.TryGetChildTenantContextAsync(otherParentId);
            if (otherParent != null)
            {
                await DropTenantQuietlyAsync(otherParent, otherChildId);
            }

            await DropTenantQuietlyAsync(SystemContext, childId);
            await DropTenantQuietlyAsync(SystemContext, parentId);
            await DropTenantQuietlyAsync(SystemContext, otherParentId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 3: a platform row naming a parent that is not registered refuses the restore before anything is
    ///     dropped. The tenant stays registered and resolvable, its database intact, and the error names the parent.
    /// </summary>
    [Fact]
    public async Task Restore_WhenThePlatformRowNamesAnUnregisteredParent_RefusesBeforeTheDrop()
    {
        var parentId = NewName("rkup_");
        var childId = NewName("rkuc_");
        var ghostId = NewName("rkug_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            await CreateTenantAsync(parent, childId);
            await BackupAsync(childId, archive);
            await SetPlatformParentAsync(childId, ghostId);

            var restore = await SystemContext.RestoreTenantAsync(childId, childId, archive,
                dropExistingTenant: true, attachTenant: true);

            Assert.False(restore.Success);
            Assert.Contains($"'{ghostId}'", restore.Error);
            Assert.Contains("Nothing was dropped", restore.Error);
            Assert.Equal(ghostId, (await GetPlatformRowAsync(childId))?.ParentTenantId);
            Assert.Equal(1, await CountLocalRowsAsync(parent, childId));
            Assert.True(await SystemContext.IsDatabaseExistingAsync(childId));
            Assert.NotNull(await SystemContext.TryGetChildTenantContextAsync(childId));
        }
        finally
        {
            try
            {
                await SetPlatformParentAsync(childId, parentId);
            }
            catch (Exception)
            {
                // Cleanup only.
            }

            var parent = await SystemContext.TryGetChildTenantContextAsync(parentId);
            if (parent != null)
            {
                await DropTenantQuietlyAsync(parent, childId);
            }

            await DropTenantQuietlyAsync(SystemContext, childId);
            await DropTenantQuietlyAsync(SystemContext, parentId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 4: the attach under the parent fails after mongorestore (the parent is gone by then). It throws
    ///     with the parent named, and once the transaction is not committed no registry row of the tenant exists -
    ///     neither the platform row nor a row in another tenant's registry.
    /// </summary>
    [Fact]
    public async Task AttachRestoredChild_WhenTheParentIsNotRegistered_ThrowsWithTheParentAndWritesNoRow()
    {
        var databaseId = NewName("rkfd_");
        var ghostId = NewName("rkfg_");
        var witnessParentId = NewName("rkfw_");
        try
        {
            // The parent is checked in the transaction before any write, so the database need not exist for this case.
            await CreateTenantAsync(SystemContext, witnessParentId);
            var witnessParent = await SystemContext.GetChildTenantContextAsync(witnessParentId);
            var engineSystemContext = Assert.IsAssignableFrom<TenantContext>(SystemContext);

            using (var session = await SystemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    engineSystemContext.AttachRestoredChildTenantAsync(session, databaseId, databaseId, ghostId));
                Assert.Contains($"'{ghostId}'", ex.Message);
                Assert.Contains("No registry row was written", ex.Message);
            }

            Assert.Null(await GetPlatformRowAsync(databaseId));
            Assert.Equal(0, await CountLocalRowsAsync(witnessParent, databaseId));
        }
        finally
        {
            await DropTenantQuietlyAsync(SystemContext, databaseId);
            await DropTenantQuietlyAsync(SystemContext, witnessParentId);
        }
    }

    /// <summary>
    ///     Abuse case 4, the parent row: an attach under a registered parent that fails inside the attach (the database
    ///     name is registered to another tenant) writes neither the platform row nor the parent's child row.
    /// </summary>
    [Fact]
    public async Task AttachRestoredChild_WhenTheAttachFails_LeavesNoRowInTheParent()
    {
        var parentId = NewName("rknp_");
        var otherId = NewName("rkno_");
        var newId = NewName("rknn_");
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            await CreateTenantAsync(SystemContext, otherId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            var engineSystemContext = Assert.IsAssignableFrom<TenantContext>(SystemContext);

            using (var session = await SystemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await Assert.ThrowsAsync<TenantException>(() =>
                    engineSystemContext.AttachRestoredChildTenantAsync(session, otherId, newId, parentId));
            }

            Assert.Null(await GetPlatformRowAsync(newId));
            Assert.Equal(0, await CountLocalRowsAsync(parent, newId));
            Assert.Equal(SystemTenantId, (await GetPlatformRowAsync(otherId))?.ParentTenantId);
        }
        finally
        {
            await DropTenantQuietlyAsync(SystemContext, parentId);
            await DropTenantQuietlyAsync(SystemContext, otherId);
        }
    }

    /// <summary>Abuse case 5: a top-level tenant stays top-level (no regression).</summary>
    [Fact]
    public async Task Restore_TopLevelTenant_StaysUnderTheSystemTenant()
    {
        var tenantId = NewName("rktt_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, tenantId);
            await BackupAsync(tenantId, archive);

            var restore = await SystemContext.RestoreTenantAsync(tenantId, tenantId, archive,
                dropExistingTenant: true, attachTenant: true);

            Assert.True(restore.Success, $"Restore should succeed. Error: {restore.Error}");
            Assert.Equal(SystemTenantId, (await GetPlatformRowAsync(tenantId))?.ParentTenantId);
            Assert.Contains(tenantId, await GetChildIdsAsync(SystemContext));
        }
        finally
        {
            await DropTenantQuietlyAsync(SystemContext, tenantId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 5, new tenant: a restore into a tenant id that does not exist is attached under the system tenant
    ///     (the context that runs every restore), also from a dump of a child; the source's parent gets no row.
    /// </summary>
    [Fact]
    public async Task Restore_IntoANewTenantId_AttachesUnderTheSystemTenant()
    {
        var parentId = NewName("rknwp_");
        var childId = NewName("rknwc_");
        var newId = NewName("rknwn_");
        var archive = NewArchivePath();
        try
        {
            await CreateTenantAsync(SystemContext, parentId);
            var parent = await SystemContext.GetChildTenantContextAsync(parentId);
            await CreateTenantAsync(parent, childId);
            await BackupAsync(childId, archive);

            var restore = await SystemContext.RestoreTenantAsync(newId, newId, archive,
                sourceDatabaseName: childId, dropExistingTenant: true, attachTenant: true);

            Assert.True(restore.Success, $"Restore should succeed. Error: {restore.Error}");
            Assert.Equal(SystemTenantId, (await GetPlatformRowAsync(newId))?.ParentTenantId);
            Assert.Equal(0, await CountLocalRowsAsync(parent, newId));
            Assert.Equal(new[] { childId }, await GetChildIdsAsync(parent));
        }
        finally
        {
            var parent = await SystemContext.TryGetChildTenantContextAsync(parentId);
            if (parent != null)
            {
                await DropTenantQuietlyAsync(parent, childId);
            }

            await DropTenantQuietlyAsync(SystemContext, newId);
            await DropTenantQuietlyAsync(SystemContext, parentId);
            DeleteQuietly(archive);
        }
    }

    /// <summary>
    ///     Abuse case 4, any failure after the drop (mongorestore, re-claim, attach): no registry row of the tenant is
    ///     left, so the error names the parent the tenant had and says that a new restore or an attach does not put it
    ///     back there. Once, also when the error already carries the note.
    /// </summary>
    [Fact]
    public void NameTheLostParent_AFailureAfterTheDrop_NamesTheParentOnce()
    {
        var failure = CommandResult.Failure("mongorestore timed out");

        TenantBackupService.NameTheLostParent(failure, "child1", "parent1");
        TenantBackupService.NameTheLostParent(failure, "child1", "parent1");

        Assert.StartsWith("mongorestore timed out ", failure.Error, StringComparison.Ordinal);
        Assert.Contains("it was a child of 'parent1'", failure.Error, StringComparison.Ordinal);
        Assert.Contains("puts it under the system tenant, not under 'parent1'", failure.Error,
            StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(failure.Error, "it was a child of"));
    }

    /// <summary>
    ///     A failure before the drop (no parent dropped from) and a successful restore keep their result unchanged.
    /// </summary>
    [Fact]
    public void NameTheLostParent_NoDropOrSuccess_LeavesTheResultAlone()
    {
        var beforeTheDrop = CommandResult.Failure("refused before the drop");
        var succeeded = new CommandResult { Success = true };

        TenantBackupService.NameTheLostParent(beforeTheDrop, "child1", null);
        TenantBackupService.NameTheLostParent(succeeded, "child1", "parent1");

        Assert.Equal("refused before the drop", beforeTheDrop.Error);
        Assert.Equal(string.Empty, succeeded.Error);
    }
}
