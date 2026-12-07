using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;
using DeleteOptions = Meshmakers.Octo.Runtime.Contracts.Repositories.DeleteOptions;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     A tenant's own <c>System/Tenant</c> rows are an index, never the authority: a child context, a listing entry, a
///     probe, a detach, a clear or a delete follows a row only when the platform registry (the system tenant) holds the
///     same tenant id with the same database and names the resolving tenant as the parent. Each test plants the row a
///     tenant administrator could write into the registry of tenant A and checks that A reaches nothing outside its
///     subtree: another tenant's database, a database registered to nobody, a legacy platform row without a parent id,
///     and the real id of another tenant. The registry reconcile repairs the legacy rows and never adopts a database
///     whose ownership marker does not name the tenant.
/// </summary>
[Collection(TenantNamespaceCollection.Name)]
public class TenantChildRegistryCheckTests(TenantNamespaceFixture fixture)
{
    private ISystemContext SystemContext => fixture.GetSystemContext();

    private OctoSystemConfiguration Configuration =>
        fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;

    private static string NewName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    private static async Task CreateTenantAsync(ITenantContext parent, string databaseName, string tenantId)
    {
        using var session = await parent.GetAdminSessionAsync();
        session.StartTransaction();
        await parent.CreateChildTenantAsync(session, databaseName, tenantId);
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

    private static async Task RunAsync(ITenantContext context, Func<IOctoAdminSession, Task> action)
    {
        using var session = await context.GetAdminSessionAsync();
        session.StartTransaction();
        await action(session);
        await session.CommitTransactionAsync();
    }

    private static async Task<T> ReadAsync<T>(ITenantContext context, Func<IOctoAdminSession, Task<T>> read)
    {
        using var session = await context.GetAdminSessionAsync();
        session.StartTransaction();
        var result = await read(session);
        await session.CommitTransactionAsync();
        return result;
    }

    /// <summary>Writes a row into the parent's own registry directly: what a forged write left behind.</summary>
    private static Task PlantLocalRowAsync(ITenantContext parent, string tenantId, string databaseName) =>
        RunAsync(parent, session => parent.GetTenantRepositoryAsAdmin().InsertOneRtEntityAsync(session,
            new RtTenant { TenantId = tenantId, DatabaseName = databaseName }));

    private static async Task RemoveLocalRowsQuietlyAsync(ITenantContext parent, string tenantId)
    {
        try
        {
            await RunAsync(parent, session => parent.GetTenantRepositoryAsAdmin().DeleteManyRtEntitiesAsync<RtTenant>(
                session, FieldFilterCriteria.Create().FieldEquals(nameof(RtTenant.TenantId), tenantId),
                DeleteOptions.Erase));
        }
        catch (Exception)
        {
            // Cleanup only.
        }
    }

    private Task RemovePlatformRowAsync(string tenantId) =>
        RunAsync(SystemContext, session => SystemContext.GetTenantRepositoryAsAdmin()
            .DeleteOneRtEntityAsync<RtTenant>(session,
                FieldFilterCriteria.Create().FieldEquals(nameof(RtTenant.TenantId), tenantId), DeleteOptions.Erase));

    /// <summary>Removes the platform row of exactly this id and database (cleanup only).</summary>
    private async Task RemovePlatformRowQuietlyAsync(string tenantId, string databaseName)
    {
        try
        {
            await RunAsync(SystemContext, session => SystemContext.GetTenantRepositoryAsAdmin()
                .DeleteManyRtEntitiesAsync<RtTenant>(session, FieldFilterCriteria.Create()
                    .FieldEquals(nameof(RtTenant.TenantId), tenantId)
                    .FieldEquals(nameof(RtTenant.DatabaseName), databaseName), DeleteOptions.Erase));
        }
        catch (Exception)
        {
            // Cleanup only.
        }
    }

    private Task InsertPlatformRowAsync(string tenantId, string databaseName, string? parentTenantId) =>
        RunAsync(SystemContext, session => SystemContext.GetTenantRepositoryAsAdmin().InsertOneRtEntityAsync(session,
            new RtTenant { TenantId = tenantId, DatabaseName = databaseName, ParentTenantId = parentTenantId }));

    private async Task<OctoTenant?> GetPlatformRowAsync(string tenantId)
    {
        using var session = await SystemContext.GetAdminSessionAsync();
        return (await SystemContext.GetAllTenantsAsync(session)).Items.SingleOrDefault(t => t.TenantId == tenantId);
    }

    /// <summary>Sets the platform row's parent id; null gives a row written before the field existed.</summary>
    private Task SetPlatformParentAsync(string tenantId, string? parentTenantId) =>
        RunAsync(SystemContext, async session =>
        {
            var repository = SystemContext.GetTenantRepositoryAsAdmin();
            var row = (await repository.GetRtEntitiesByTypeAsync<RtTenant>(session,
                RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                    tenantId))).Items.SingleOrDefault();
            if (row == null)
            {
                return;
            }

            row.ParentTenantId = parentTenantId;
            await repository.ReplaceOneRtEntityByIdAsync(session, row.RtId, row);
        });

    private Task<TenantRegistryReconcileResult> ReconcileAsync(bool apply) =>
        ReadAsync(SystemContext, session => SystemContext.ReconcileTenantRegistryAsync(session, apply));

    private MongoClient CreateAdminClient()
    {
        var config = Configuration;
        var urlBuilder = new MongoUrlBuilder
        {
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };

        return new MongoClient(urlBuilder.ToMongoUrl());
    }

    /// <summary>The tenant id the ownership marker of a database names (null when unmarked).</summary>
    private async Task<string?> GetMarkerTenantIdAsync(string databaseName)
    {
        var marker = await CreateAdminClient().GetDatabase(databaseName).GetCollection<BsonDocument>("tenant_ownership")
            .Find(FilterDefinition<BsonDocument>.Empty).FirstOrDefaultAsync(TestContext.Current.CancellationToken);
        if (marker == null)
        {
            return null;
        }

        // The element name follows the driver's conventions; accept either casing.
        var id = marker.GetValue("TenantId", marker.GetValue("tenantId", BsonNull.Value));
        return id.IsString ? id.AsString : null;
    }

    /// <summary>Every path from tenant A that must not reach <paramref name="childId" />.</summary>
    private static async Task AssertUnreachableFromAsync(ITenantContext parent, string childId)
    {
        Assert.DoesNotContain((await ReadAsync(parent, s => parent.GetChildTenantsAsync(s))).Items,
            t => t.TenantId == childId);
        Assert.DoesNotContain((await ReadAsync(parent, s => parent.GetDirectChildTenantsAsync(s))).Items,
            t => t.TenantId == childId);
        Assert.False(await ReadAsync(parent, s => parent.IsChildTenantExistingAsync(s, childId)));
        Assert.Null(await ReadAsync(parent, s => parent.TryGetChildTenantAsync(s, childId)));
        Assert.Null(await parent.TryGetChildTenantContextAsync(childId));
        Assert.Null(await ReadAsync(parent, s => parent.TryGetChildTenantContextAsync(s, childId)));

        foreach (var operation in new Func<IOctoAdminSession, Task>[]
                 {
                     s => parent.DropChildTenantAsync(s, childId),
                     s => parent.DetachChildTenantAsync(s, childId),
                     s => parent.ClearChildTenantAsync(s, childId),
                     s => parent.DeleteChildTenantMetadataAsync(s, childId, dropStreamData: true)
                 })
        {
            var refused = await Assert.ThrowsAsync<TenantException>(() => RunAsync(parent, operation));
            Assert.True(refused.IsTenantNotFound, refused.Message);
        }
    }

    [Fact]
    public async Task AForgedRowNamingAnotherTenantsDatabase_IsNeitherListedNorResolvedNorDetachedNorDeleted()
    {
        var aId = NewName("fra");
        var bId = NewName("frb");
        var forgedId = NewName("frx");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, bId, bId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await PlantLocalRowAsync(a, forgedId, bId);

            await AssertUnreachableFromAsync(a, forgedId);

            // Tenant B is untouched: database, platform row, ownership marker (no stamp for the forged id).
            Assert.True(await SystemContext.IsDatabaseExistingAsync(bId));
            Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(bId))?.ParentTenantId);
            Assert.Equal(bId, await GetMarkerTenantIdAsync(bId));
            Assert.NotNull(await SystemContext.TryFindTenantContextAsync(bId));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, forgedId);
            await DropTenantQuietlyAsync(SystemContext, bId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task AForgedRowNamingTheRealIdOfAnotherTenant_IsRefused_BecauseThePlatformNamesAnotherParent()
    {
        var aId = NewName("fia");
        var bId = NewName("fib");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, bId, bId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            // Same id and database as the platform row of B; only the parent differs.
            await PlantLocalRowAsync(a, bId, bId);

            await AssertUnreachableFromAsync(a, bId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(bId));
            Assert.NotNull(await GetPlatformRowAsync(bId));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, bId);
            await DropTenantQuietlyAsync(SystemContext, bId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task AForgedRowNamingTheRealIdOfAnotherTenantWithAThirdDatabase_IsRefused_AndNoDatabaseIsTouched()
    {
        // Abuse case 7, second variant: B's real id paired with a database the platform registers under another id.
        var aId = NewName("fja");
        var bId = NewName("fjb");
        var cId = NewName("fjc");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, bId, bId);
        await CreateTenantAsync(SystemContext, cId, cId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await PlantLocalRowAsync(a, bId, cId);

            await AssertUnreachableFromAsync(a, bId);
            foreach (var id in new[] { bId, cId })
            {
                Assert.True(await SystemContext.IsDatabaseExistingAsync(id));
                Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(id))?.ParentTenantId);
                Assert.Equal(id, await GetMarkerTenantIdAsync(id));
            }
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, bId);
            await DropTenantQuietlyAsync(SystemContext, cId);
            await DropTenantQuietlyAsync(SystemContext, bId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task AForgedRowNamingADatabaseRegisteredToNobody_IsRefused_AndTheReconcileDoesNotAdoptIt()
    {
        // The state of a database whose tenant lost its platform row: it exists, carries its ownership marker and no
        // platform row names it. Before, a delete through any tenant's forged row passed the live-child check.
        var aId = NewName("fua");
        var orphanId = NewName("fuo");
        var forgedId = NewName("fux");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, orphanId, orphanId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await RemovePlatformRowAsync(orphanId);
            await PlantLocalRowAsync(a, forgedId, orphanId);

            await AssertUnreachableFromAsync(a, forgedId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(orphanId));

            // The row is kept by the stale cleanup (it may be a live tenant waiting for the reconcile) ...
            Assert.False(await ReadAsync(a, s => a.RemoveStaleChildTenantEntryAsync(s, forgedId)));

            // ... and the reconcile does not adopt the database for the forged id: its marker names another tenant.
            var applied = await ReconcileAsync(apply: true);
            var conflict = Assert.Single(applied.Conflicts, c => c.TenantId == forgedId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnverifiedEntryReasonPrefix, conflict.Reason);
            Assert.DoesNotContain(applied.Inserted, e => e.TenantId == forgedId);
            Assert.Null(await GetPlatformRowAsync(forgedId));
            await AssertUnreachableFromAsync(a, forgedId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(orphanId));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, forgedId);
            if (await GetPlatformRowAsync(orphanId) == null)
            {
                await InsertPlatformRowAsync(orphanId, orphanId, SystemContext.TenantId);
            }

            await DropTenantQuietlyAsync(SystemContext, orphanId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task ANonSystemTenant_CannotAttachADatabaseNoTenantClaims_WhileTheSystemTenantCan()
    {
        // Abuse case 11 (AB#10583): an attach makes an existing database a registered child of the caller, which may
        // then delete it. Two databases no tenant claims: one detached by the system tenant (no registry row, no
        // ownership marker) and one whose tenant lost its platform row (the staging-1 eegroider case: marker of this
        // instance, no platform row). Tenant A's attach is refused for both, under the database's own id and under
        // a new id, and leaves no row and no marker change behind; the operator re-attaches through the system tenant.
        var aId = NewName("ata");
        var detachedId = NewName("atd");
        var lostId = NewName("atl");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, detachedId, detachedId);
        await CreateTenantAsync(SystemContext, lostId, lostId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await RunAsync(SystemContext, s => SystemContext.DetachChildTenantAsync(s, detachedId));
            Assert.Null(await GetMarkerTenantIdAsync(detachedId));
            await RemovePlatformRowAsync(lostId);
            Assert.Equal(lostId, await GetMarkerTenantIdAsync(lostId));

            foreach (var (databaseName, tenantId) in new[]
                     {
                         (detachedId, detachedId), (detachedId, NewName("atx")), (lostId, lostId),
                         (lostId, NewName("aty"))
                     })
            {
                var refused = await Assert.ThrowsAsync<TenantException>(() =>
                    RunAsync(a, s => a.AttachChildTenantAsync(s, databaseName, tenantId)));
                Assert.True(refused.IsConflict, refused.Message);
                Assert.Null(await GetPlatformRowAsync(tenantId));
                await AssertUnreachableFromAsync(a, tenantId);
            }

            Assert.Null(await GetMarkerTenantIdAsync(detachedId));
            Assert.Equal(lostId, await GetMarkerTenantIdAsync(lostId));
            Assert.True(await SystemContext.IsDatabaseExistingAsync(detachedId));
            Assert.True(await SystemContext.IsDatabaseExistingAsync(lostId));

            // The operator path: the system tenant attaches the detached database; it becomes a system child.
            await RunAsync(SystemContext, s => SystemContext.AttachChildTenantAsync(s, detachedId, detachedId));
            Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(detachedId))?.ParentTenantId);
            Assert.Equal(detachedId, await GetMarkerTenantIdAsync(detachedId));
        }
        finally
        {
            if (await GetPlatformRowAsync(lostId) == null)
            {
                await InsertPlatformRowAsync(lostId, lostId, SystemContext.TenantId);
            }

            if (await GetPlatformRowAsync(detachedId) == null)
            {
                try
                {
                    await RunAsync(SystemContext, s => SystemContext.AttachChildTenantAsync(s, detachedId, detachedId));
                }
                catch (Exception)
                {
                    // Cleanup only.
                }
            }

            await DropTenantQuietlyAsync(SystemContext, detachedId);
            await DropTenantQuietlyAsync(SystemContext, lostId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_NeverAdoptsAnUnmarkedDatabase_FromAParentRow()
    {
        var aId = NewName("fma");
        var forgedId = NewName("fmx");
        var rawDatabase = NewName("fmraw");
        await CreateTenantAsync(SystemContext, aId, aId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await CreateAdminClient().GetDatabase(rawDatabase)
                .CreateCollectionAsync("data", cancellationToken: TestContext.Current.CancellationToken);
            await PlantLocalRowAsync(a, forgedId, rawDatabase);

            var dryRun = await ReconcileAsync(apply: false);
            var conflict = Assert.Single(dryRun.Conflicts, c => c.TenantId == forgedId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnverifiedEntryReasonPrefix, conflict.Reason);
            Assert.DoesNotContain(dryRun.Inserted, e => e.TenantId == forgedId);

            await ReconcileAsync(apply: true);
            Assert.Null(await GetPlatformRowAsync(forgedId));
            Assert.Null(await GetMarkerTenantIdAsync(rawDatabase));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, forgedId);
            await CreateAdminClient().DropDatabaseAsync(rawDatabase, TestContext.Current.CancellationToken);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task ALegacyPlatformRowWithoutParent_IsNotFollowed_AndAParentClaimIsNeverAdoptedByTheReconcile()
    {
        // The parent's own row is the only "evidence" that the child is A's, and a tenant administrator could have
        // written it. The reconcile reports the claim and leaves the row unchanged; the child stays out of A's reach.
        var aId = NewName("lga");
        var childId = NewName("lgc");
        await CreateTenantAsync(SystemContext, aId, aId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await CreateTenantAsync(a, childId, childId);
            await SetPlatformParentAsync(childId, null);

            await AssertUnreachableFromAsync(a, childId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(childId));

            var applied = await ReconcileAsync(apply: true);
            var conflict = Assert.Single(applied.Conflicts, c => c.TenantId == childId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnconfirmedParentReasonPrefix, conflict.Reason);
            Assert.Equal(aId, conflict.ParentTenantId);
            Assert.DoesNotContain(applied.ParentBackfilled, e => e.TenantId == childId);
            Assert.Null((await GetPlatformRowAsync(childId))?.ParentTenantId);
            await AssertUnreachableFromAsync(a, childId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(childId));
        }
        finally
        {
            await SetPlatformParentAsync(childId, aId);
            await DropTenantQuietlyAsync(a, childId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task AForgedRowNamingALegacyChildOfTheSystemTenant_IsNotBackfilledToTheForger()
    {
        // Tenant v is a legacy direct child of the system tenant (platform row without a parent id). Before the System
        // model closed the type, tenant A planted a row {v, v's database} in its own registry. The reconcile must not
        // turn that planted claim into A's ownership of v.
        var aId = NewName("lfa");
        var victimId = NewName("lfv");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, victimId, victimId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await SetPlatformParentAsync(victimId, null);
            await PlantLocalRowAsync(a, victimId, victimId);

            var applied = await ReconcileAsync(apply: true);

            Assert.DoesNotContain(applied.ParentBackfilled, e => e.TenantId == victimId);
            var conflict = Assert.Single(applied.Conflicts, c => c.TenantId == victimId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnconfirmedParentReasonPrefix, conflict.Reason);
            Assert.NotEqual(aId, (await GetPlatformRowAsync(victimId))?.ParentTenantId);
            await AssertUnreachableFromAsync(a, victimId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(victimId));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, victimId);
            await SetPlatformParentAsync(victimId, SystemContext.TenantId);
            await DropTenantQuietlyAsync(SystemContext, victimId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task ALegacyPlatformRowThatNoParentRegistryNames_IsBackfilledAsAChildOfTheSystemTenant()
    {
        var childId = NewName("lgs");
        await CreateTenantAsync(SystemContext, childId, childId);

        try
        {
            await SetPlatformParentAsync(childId, null);

            var applied = await ReconcileAsync(apply: true);

            Assert.Contains(applied.ParentBackfilled, e => e.TenantId == childId && e.ParentTenantId == SystemContext.TenantId);
            Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(childId))?.ParentTenantId);
        }
        finally
        {
            await DropTenantQuietlyAsync(SystemContext, childId);
        }
    }

    [Fact]
    public async Task TheReconcile_InsertsNoLostTenant_ThatTwoParentRegistriesClaim_AndASingleClaimGoesUnderTheSystemTenant()
    {
        // Tenant b is a child of p and lost its platform row; its database keeps its ownership marker. Before System
        // 2.11.0 tenant A planted a copy of p's row {b, b's database} in its own registry. The copy passes the marker
        // check (the marker names b, not the parent), so a first-claim-wins insert would have made b A's child
        // whenever the walk reached A first. Two claims mean no insert at all.
        var aId = NewName("ama");
        var pId = NewName("amp");
        var bId = NewName("amb");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, pId, pId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);
        var p = await SystemContext.GetChildTenantContextAsync(pId);

        try
        {
            await CreateTenantAsync(p, bId, bId);
            await RemovePlatformRowAsync(bId);
            await PlantLocalRowAsync(a, bId, bId);
            Assert.Equal(bId, await GetMarkerTenantIdAsync(bId));

            var dryRun = await ReconcileAsync(apply: false);
            var dryConflicts = dryRun.Conflicts.Where(c => c.TenantId == bId).ToList();
            Assert.Equal(2, dryConflicts.Count);
            Assert.All(dryConflicts, c =>
                Assert.StartsWith(Engine.MongoDb.SystemContext.AmbiguousClaimReasonPrefix, c.Reason));
            Assert.Equal(new[] { aId, pId }.Order(), dryConflicts.Select(c => c.ParentTenantId).Order());
            Assert.DoesNotContain(dryRun.Inserted, e => e.TenantId == bId);

            var applied = await ReconcileAsync(apply: true);
            Assert.DoesNotContain(applied.Inserted, e => e.TenantId == bId);
            Assert.Equal(2, applied.Conflicts.Count(c => c.TenantId == bId &&
                                                         c.Reason.StartsWith(Engine.MongoDb.SystemContext
                                                             .AmbiguousClaimReasonPrefix, StringComparison.Ordinal)));
            Assert.Null(await GetPlatformRowAsync(bId));
            await AssertUnreachableFromAsync(a, bId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(bId));
            Assert.Equal(bId, await GetMarkerTenantIdAsync(bId));

            // With the planted copy gone, p's row is the only claim. A single claim is no proof either: b is restored
            // under the system tenant and p's claim is reported for an operator to confirm.
            await RemoveLocalRowsQuietlyAsync(a, bId);
            var restored = await ReconcileAsync(apply: true);
            Assert.Contains(restored.Inserted, e => e.TenantId == bId && e.ParentTenantId == SystemContext.TenantId &&
                                                    e.DatabaseName == bId);
            var claim = Assert.Single(restored.Conflicts, c => c.TenantId == bId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnprovenParentClaimReasonPrefix, claim.Reason);
            Assert.Equal(pId, claim.ParentTenantId);
            Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(bId))?.ParentTenantId);
            await AssertUnreachableFromAsync(p, bId);
            await AssertUnreachableFromAsync(a, bId);
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, bId);
            if (await GetPlatformRowAsync(bId) == null)
            {
                await InsertPlatformRowAsync(bId, bId, pId);
            }

            await DropTenantQuietlyAsync(p, bId);
            await DropTenantQuietlyAsync(SystemContext, bId);
            await DropTenantQuietlyAsync(SystemContext, pId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_RestoresALostTenantWhosePlantedCopyIsTheOnlyClaim_UnderTheSystemTenant_NotThePlanter()
    {
        // The review bot's scenario on 6dde5ab8: orphan o lost its platform row and its real parent's row is gone too
        // (the state seen on a customer cluster), so the only claim left is a copy {o, o's database} that tenant A
        // planted in its own registry before System 2.11.0. The marker names o, not the parent, so the copy passes it.
        // The reconcile must not hand o to A: it restores o under the system tenant and reports A's claim.
        var aId = NewName("ora");
        var oId = NewName("oro");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, oId, oId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await RemovePlatformRowAsync(oId);
            await PlantLocalRowAsync(a, oId, oId);
            Assert.Equal(oId, await GetMarkerTenantIdAsync(oId));

            var dryRun = await ReconcileAsync(apply: false);
            var planned = Assert.Single(dryRun.Inserted, e => e.TenantId == oId);
            Assert.Equal(SystemContext.TenantId, planned.ParentTenantId);
            var dryClaim = Assert.Single(dryRun.Conflicts, c => c.TenantId == oId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.UnprovenParentClaimReasonPrefix, dryClaim.Reason);
            Assert.Equal(aId, dryClaim.ParentTenantId);
            Assert.Null(await GetPlatformRowAsync(oId));

            var applied = await ReconcileAsync(apply: true);
            Assert.Contains(applied.Inserted, e => e.TenantId == oId && e.ParentTenantId == SystemContext.TenantId);
            Assert.Contains(applied.Conflicts, c => c.TenantId == oId && c.ParentTenantId == aId &&
                                                    c.Reason.StartsWith(Engine.MongoDb.SystemContext.UnprovenParentClaimReasonPrefix,
                                                        StringComparison.Ordinal));
            var row = await GetPlatformRowAsync(oId);
            Assert.NotNull(row);
            Assert.Equal(SystemContext.TenantId, row.ParentTenantId);
            Assert.Equal(oId, row.DatabaseName);
            await AssertUnreachableFromAsync(a, oId);
            Assert.NotNull(await ReadAsync(SystemContext, s => SystemContext.TryGetChildTenantAsync(s, oId)));

            // A later run changes nothing: A's row now conflicts with the platform row's parent.
            var again = await ReconcileAsync(apply: true);
            Assert.DoesNotContain(again.Inserted, e => e.TenantId == oId);
            Assert.Equal(SystemContext.TenantId, (await GetPlatformRowAsync(oId))?.ParentTenantId);
            await AssertUnreachableFromAsync(a, oId);
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, oId);
            if (await GetPlatformRowAsync(oId) == null)
            {
                await InsertPlatformRowAsync(oId, oId, SystemContext.TenantId);
            }

            await DropTenantQuietlyAsync(SystemContext, oId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_CountsTheClaimOfARegisteredParentThatNoParentRowLeadsTo()
    {
        // p is registered (platform row, parent q) but q's own registry lost its row for p, so the tree walk never
        // reaches p. b is p's child and lost its platform row; A planted a copy of p's row. Walking only the tree would
        // see A's copy as the only claim and insert b under A.
        var aId = NewName("ura");
        var qId = NewName("urq");
        var pId = NewName("urp");
        var bId = NewName("urb");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, qId, qId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);
        var q = await SystemContext.GetChildTenantContextAsync(qId);
        ITenantContext? p = null;

        try
        {
            await CreateTenantAsync(q, pId, pId);
            p = await q.GetChildTenantContextAsync(pId);
            await CreateTenantAsync(p, bId, bId);
            await RemoveLocalRowsQuietlyAsync(q, pId);
            await RemovePlatformRowAsync(bId);
            await PlantLocalRowAsync(a, bId, bId);
            Assert.Equal(qId, (await GetPlatformRowAsync(pId))?.ParentTenantId);

            var applied = await ReconcileAsync(apply: true);

            Assert.DoesNotContain(applied.Inserted, e => e.TenantId == bId);
            var claims = applied.Conflicts.Where(c => c.TenantId == bId).ToList();
            Assert.Equal(new[] { aId, pId }.Order(), claims.Select(c => c.ParentTenantId).Order());
            Assert.All(claims, c =>
                Assert.StartsWith(Engine.MongoDb.SystemContext.AmbiguousClaimReasonPrefix, c.Reason));
            Assert.Null(await GetPlatformRowAsync(bId));
            await AssertUnreachableFromAsync(a, bId);
            Assert.True(await SystemContext.IsDatabaseExistingAsync(bId));
        }
        finally
        {
            await RemoveLocalRowsQuietlyAsync(a, bId);
            if (await GetPlatformRowAsync(bId) == null)
            {
                await InsertPlatformRowAsync(bId, bId, pId);
            }

            if (p != null)
            {
                await DropTenantQuietlyAsync(p, bId);
            }

            await RemoveLocalRowsQuietlyAsync(q, pId);
            await PlantLocalRowAsync(q, pId, pId);
            await DropTenantQuietlyAsync(q, pId);
            await DropTenantQuietlyAsync(SystemContext, qId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_InsertsNothing_WhenARegistryCannotBeRead()
    {
        // The registry of registered tenant p cannot be read (here: its platform row names a database name MongoDB
        // refuses, which the walk rejects before any call to the server; in production also a timeout or a
        // failover), so p's competing claim for b may be missing. A's planted copy must not become the only claim:
        // the run inserts nothing and says why.
        var aId = NewName("rfa");
        var pId = NewName("rfp");
        var bId = NewName("rfb");
        var unreadableDatabase = $"{NewName("rfx")}/x";
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, bId, bId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await InsertPlatformRowAsync(pId, unreadableDatabase, SystemContext.TenantId);
            await RemovePlatformRowAsync(bId);
            await PlantLocalRowAsync(a, bId, bId);

            var dryRun = await ReconcileAsync(apply: false);
            Assert.Contains(dryRun.Conflicts, c => c.TenantId == pId && c.Reason.Contains("could not be read") &&
                                                   c.Reason.Contains(Engine.MongoDb.SystemContext
                                                       .InvalidDatabaseNameReason));
            var conflict = Assert.Single(dryRun.Conflicts, c => c.TenantId == bId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.IncompleteWalkReasonPrefix, conflict.Reason);
            Assert.Equal(aId, conflict.ParentTenantId);
            Assert.Empty(dryRun.Inserted);

            var applied = await ReconcileAsync(apply: true);
            Assert.Empty(applied.Inserted);
            Assert.Null(await GetPlatformRowAsync(bId));
            await AssertUnreachableFromAsync(a, bId);

            // Once every registry reads again, A's copy is the only claim left: b is planned under the system
            // tenant, never A, and A's claim is reported. The test stops before that apply.
            await RemovePlatformRowQuietlyAsync(pId, unreadableDatabase);
            var readable = await ReconcileAsync(apply: false);
            Assert.DoesNotContain(readable.Conflicts, c => c.TenantId == bId &&
                                                           c.Reason.StartsWith(Engine.MongoDb.SystemContext
                                                               .IncompleteWalkReasonPrefix, StringComparison.Ordinal));
            Assert.Contains(readable.Inserted, e => e.TenantId == bId && e.ParentTenantId == SystemContext.TenantId);
            Assert.Contains(readable.Conflicts, c => c.TenantId == bId && c.ParentTenantId == aId &&
                                                     c.Reason.StartsWith(Engine.MongoDb.SystemContext.UnprovenParentClaimReasonPrefix,
                                                         StringComparison.Ordinal));
        }
        finally
        {
            await RemovePlatformRowQuietlyAsync(pId, unreadableDatabase);
            await RemoveLocalRowsQuietlyAsync(a, bId);
            if (await GetPlatformRowAsync(bId) == null)
            {
                await InsertPlatformRowAsync(bId, bId, SystemContext.TenantId);
            }

            await DropTenantQuietlyAsync(SystemContext, bId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_ReadsEveryDatabaseOfAParentWithDuplicatePlatformRows()
    {
        // p has two platform rows: a stray one (another database, parent: the system tenant) that the tree walk reaches,
        // and its real one (parent q, whose own row for p is gone), whose database holds p's row for the lost child b.
        // Reading p only once by id would read the stray database, miss p's claim and leave A's copy as the only one.
        var aId = NewName("dva");
        var qId = NewName("dvq");
        var pId = NewName("dvp");
        var bId = NewName("dvb");
        var strayDatabase = NewName("dvs");
        await CreateTenantAsync(SystemContext, aId, aId);
        await CreateTenantAsync(SystemContext, qId, qId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);
        var q = await SystemContext.GetChildTenantContextAsync(qId);
        ITenantContext? p = null;

        try
        {
            await CreateTenantAsync(q, pId, pId);
            p = await q.GetChildTenantContextAsync(pId);
            await CreateTenantAsync(p, bId, bId);
            await RemoveLocalRowsQuietlyAsync(q, pId);
            await InsertPlatformRowAsync(pId, strayDatabase, SystemContext.TenantId);
            await RemovePlatformRowAsync(bId);
            await PlantLocalRowAsync(a, bId, bId);

            var applied = await ReconcileAsync(apply: true);

            Assert.DoesNotContain(applied.Inserted, e => e.TenantId == bId);
            var claims = applied.Conflicts.Where(c => c.TenantId == bId).ToList();
            Assert.Equal(new[] { aId, pId }.Order(), claims.Select(c => c.ParentTenantId).Order());
            Assert.All(claims, c =>
                Assert.StartsWith(Engine.MongoDb.SystemContext.AmbiguousClaimReasonPrefix, c.Reason));
            Assert.Contains(applied.Conflicts, c => c.TenantId == pId &&
                                                    c.Reason.StartsWith(Engine.MongoDb.SystemContext
                                                        .DuplicatePlatformRowReasonPrefix, StringComparison.Ordinal));
            Assert.Null(await GetPlatformRowAsync(bId));
            await AssertUnreachableFromAsync(a, bId);
        }
        finally
        {
            await RemovePlatformRowQuietlyAsync(pId, strayDatabase);
            await CreateAdminClient().DropDatabaseAsync(strayDatabase, TestContext.Current.CancellationToken);
            await RemoveLocalRowsQuietlyAsync(a, bId);
            if (await GetPlatformRowAsync(bId) == null)
            {
                await InsertPlatformRowAsync(bId, bId, pId);
            }

            if (p != null)
            {
                await DropTenantQuietlyAsync(p, bId);
            }

            await RemoveLocalRowsQuietlyAsync(q, pId);
            await PlantLocalRowAsync(q, pId, pId);
            await DropTenantQuietlyAsync(q, pId);
            await DropTenantQuietlyAsync(SystemContext, qId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_BackfillsNoLegacyRow_WhenARegistryCannotBeRead()
    {
        // l is a legacy platform row without a parent id that no registry the run could read names. Its real parent's
        // registry may be the unreadable one (here: x's platform row names a database name MongoDB refuses, rejected
        // before any call to the server), so the backfill to the system tenant waits like the inserts do.
        var lId = NewName("bfl");
        var xId = NewName("bfx");
        var unreadableDatabase = $"{NewName("bfu")}/x";
        await CreateTenantAsync(SystemContext, lId, lId);

        try
        {
            await SetPlatformParentAsync(lId, null);
            await InsertPlatformRowAsync(xId, unreadableDatabase, SystemContext.TenantId);

            var applied = await ReconcileAsync(apply: true);

            Assert.Contains(applied.Conflicts, c => c.TenantId == xId &&
                                                    c.Reason.Contains(Engine.MongoDb.SystemContext
                                                        .InvalidDatabaseNameReason));
            Assert.DoesNotContain(applied.ParentBackfilled, e => e.TenantId == lId);
            var conflict = Assert.Single(applied.Conflicts, c => c.TenantId == lId);
            Assert.StartsWith(Engine.MongoDb.SystemContext.IncompleteWalkReasonPrefix, conflict.Reason);
            Assert.Null((await GetPlatformRowAsync(lId))?.ParentTenantId);

            // Once every registry reads again, the row is backfilled as before.
            await RemovePlatformRowQuietlyAsync(xId, unreadableDatabase);
            var readable = await ReconcileAsync(apply: true);
            Assert.Contains(readable.ParentBackfilled, e => e.TenantId == lId && e.ParentTenantId == SystemContext.TenantId);
        }
        finally
        {
            await RemovePlatformRowQuietlyAsync(xId, unreadableDatabase);
            await SetPlatformParentAsync(lId, SystemContext.TenantId);
            await DropTenantQuietlyAsync(SystemContext, lId);
        }
    }

    [Fact]
    public async Task ACreate_SkipsAPlatformRowWithAnInvalidDatabaseName_AndAbortsNoOpenTransaction()
    {
        // The stale-entry purge of a create reads the registry of every platform row. A row whose database name
        // MongoDB refuses must not be opened: opening one made mongod abort the open transactions of other sessions
        // (AB#10583). A transaction that is open while the create runs must still commit.
        var xId = NewName("ivx");
        var cId = NewName("ivc");
        var aId = NewName("iva");
        var invalidDatabase = $"{NewName("ivd")}/x";
        await CreateTenantAsync(SystemContext, aId, aId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);
        var pendingId = NewName("ivp");

        try
        {
            await InsertPlatformRowAsync(xId, invalidDatabase, SystemContext.TenantId);

            using (var pending = await a.GetAdminSessionAsync())
            {
                pending.StartTransaction();
                await a.GetTenantRepositoryAsAdmin().InsertOneRtEntityAsync(pending,
                    new RtTenant { TenantId = pendingId, DatabaseName = pendingId });

                await CreateTenantAsync(SystemContext, cId, cId);

                await pending.CommitTransactionAsync();
            }

            Assert.NotNull(await GetPlatformRowAsync(cId));
            // The purge skipped the row by its name, before any call to the server (the old code only skipped it after
            // the read had failed, which is what aborted the other transactions).
            Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Warning &&
                                                       e.Message.Contains(xId) &&
                                                       e.Message.Contains(cId) &&
                                                       e.Message.Contains(
                                                           Engine.MongoDb.SystemContext.InvalidDatabaseNameReason));
            var committed = await ReadAsync(a, s => a.GetTenantRepositoryAsAdmin().GetRtEntitiesByTypeAsync<RtTenant>(s,
                RtEntityQueryOptions.Create().FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals,
                    pendingId)));
            Assert.Single(committed.Items);
            var databases = await CreateAdminClient().ListDatabaseNamesAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain(invalidDatabase, await databases.ToListAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await RemovePlatformRowQuietlyAsync(xId, invalidDatabase);
            await RemoveLocalRowsQuietlyAsync(a, pendingId);
            await DropTenantQuietlyAsync(SystemContext, cId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task TheReconcile_ReportsDuplicatePlatformRowsOnce_AndBackfillsNoneOfThem()
    {
        // Two platform rows of one id without a parent id (duplicates from before the global uniqueness check). The
        // reconcile must neither throw nor pick one of them: one conflict, both rows unchanged, on every run.
        var dId = NewName("dpd");
        var otherDatabase = NewName("dpx");
        await CreateTenantAsync(SystemContext, dId, dId);

        try
        {
            await SetPlatformParentAsync(dId, null);
            await InsertPlatformRowAsync(dId, otherDatabase, null);

            for (var run = 0; run < 2; run++)
            {
                var applied = await ReconcileAsync(apply: true);
                var conflict = Assert.Single(applied.Conflicts, c => c.TenantId == dId);
                Assert.StartsWith(Engine.MongoDb.SystemContext.DuplicatePlatformRowReasonPrefix, conflict.Reason);
                Assert.Contains(dId, conflict.Reason);
                Assert.Contains(otherDatabase, conflict.Reason);
                Assert.DoesNotContain(applied.ParentBackfilled, e => e.TenantId == dId);
            }

            var rows = await ReadAsync(SystemContext, s => SystemContext.GetTenantRepositoryAsAdmin()
                .GetRtEntitiesByTypeAsync<RtTenant>(s, RtEntityQueryOptions.Create()
                    .FieldFilter(nameof(RtTenant.TenantId), FieldFilterOperator.Equals, dId)));
            Assert.Equal(2, rows.Items.Count());
            Assert.All(rows.Items, r => Assert.Null(r.ParentTenantId));
        }
        finally
        {
            await RemovePlatformRowQuietlyAsync(dId, otherDatabase);
            await SetPlatformParentAsync(dId, SystemContext.TenantId);
            await DropTenantQuietlyAsync(SystemContext, dId);
        }
    }

    [Fact]
    public async Task ATenantOwnerWrite_OfSystemTenant_IsRefusedWith144_WhileTheTenantConfigurationStaysWritable()
    {
        // System 2.11.0 closes System/Tenant to caller writes, so the forged row of the tests above cannot be written
        // through the generic write path in the first place. TenantConfiguration stays writable (Studio writes it).
        var aId = NewName("wra");
        await CreateTenantAsync(SystemContext, aId, aId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);
        var owner = RtSecurityContext.ForUser("tenant-owner", ["TenantManagement"], RtPrincipalKind.Interactive);
        var repository = a.GetTenantRepository();
        var forgedId = NewName("wrx");

        try
        {
            var tenantType = new RtCkId<CkTypeId>("System/Tenant");
            var forged = new RtEntity(tenantType, OctoObjectId.GenerateNewId(),
                new Dictionary<string, object?> { { "TenantId", forgedId }, { "DatabaseName", aId } });
            var refused = await Assert.ThrowsAsync<RuntimeRepositoryException>(async () =>
            {
                using var session = await repository.GetSessionAsync(owner);
                session.StartTransaction();
                await repository.ApplyChangesAsync(session, [EntityUpdateInfo<RtEntity>.CreateInsert(tenantType, forged)],
                    new OperationResult());
                await session.CommitTransactionAsync();
            });
            var message = Assert.Single(refused.OperationResult.Messages, m => m.MessageNumber == 144);
            Assert.Equal("System/Tenant", message.Parameters["ckTypeId"]);
            Assert.Null(await ReadAsync(a, s => a.TryGetChildTenantAsync(s, forgedId)));
            Assert.DoesNotContain((await ReadAsync(a, s => a.GetTenantRepositoryAsAdmin()
                    .GetRtEntitiesByTypeAsync<RtTenant>(s, RtEntityQueryOptions.Create()))).Items,
                t => t.TenantId == forgedId);

            var configurationType = new RtCkId<CkTypeId>("System/TenantConfiguration");
            var configuration = new RtEntity(configurationType, OctoObjectId.GenerateNewId(),
                new Dictionary<string, object?> { { "ConfigurationValue", "on" } });
            using (var session = await repository.GetSessionAsync(owner))
            {
                session.StartTransaction();
                await repository.ApplyChangesAsync(session,
                    [EntityUpdateInfo<RtEntity>.CreateInsert(configurationType, configuration)], new OperationResult());
                await session.CommitTransactionAsync();
            }

            using var readSession = await repository.GetSessionAsync();
            var stored = await repository.GetRtEntitiesByIdAsync(readSession, configurationType, [configuration.RtId],
                RtEntityQueryOptions.Create());
            Assert.Single(stored.Items);
        }
        finally
        {
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }

    [Fact]
    public async Task AConfirmedChild_IsStillListedResolvedAndDeleted()
    {
        // Regression: the check must not lock a parent out of its real children.
        var aId = NewName("oka");
        var childId = NewName("okc");
        await CreateTenantAsync(SystemContext, aId, aId);
        var a = await SystemContext.GetChildTenantContextAsync(aId);

        try
        {
            await CreateTenantAsync(a, childId, childId);

            Assert.Contains((await ReadAsync(a, s => a.GetChildTenantsAsync(s))).Items, t => t.TenantId == childId);
            Assert.Contains((await ReadAsync(a, s => a.GetDirectChildTenantsAsync(s))).Items, t => t.TenantId == childId);
            Assert.True(await ReadAsync(a, s => a.IsChildTenantExistingAsync(s, childId)));
            Assert.NotNull(await ReadAsync(a, s => a.TryGetChildTenantAsync(s, childId)));
            Assert.NotNull(await a.TryGetChildTenantContextAsync(childId));

            await RunAsync(a, s => a.DropChildTenantAsync(s, childId));
            Assert.False(await SystemContext.IsDatabaseExistingAsync(childId));
        }
        finally
        {
            await DropTenantQuietlyAsync(a, childId);
            await DropTenantQuietlyAsync(SystemContext, aId);
        }
    }
}
