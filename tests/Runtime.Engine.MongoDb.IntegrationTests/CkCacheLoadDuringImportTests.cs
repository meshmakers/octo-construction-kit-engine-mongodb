using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#10878: a CK cache load that runs while another service imports or upgrades a model in place. The import
///     replaces the installed row of the model with an <c>Importing</c> row in one transaction and flips it to
///     <c>Available</c> only after the element import and the index update; a model no other Available model depends on
///     (a leaf such as System.Identity) is then simply missing from the loaded graph, and every lookup of one of its types
///     fails with "RtCkTypeId '...' not found in CkCache" until the cache is loaded again (the self-heal reloads at most
///     once a minute). The load must wait for the running import instead.
/// </summary>
[Collection(CkModelImportMigrationCollection.Name)]
public class CkCacheLoadDuringImportTests(CkModelImportMigrationFixture fixture)
{
    private const string LeafModelName = "CacheLeaf";
    private static readonly RtCkId<CkTypeId> LeafTypeId = new($"{LeafModelName}/Thing");

    /// <summary>
    ///     Deterministic: the committed state of a running in-place import (import lock held, the model's row
    ///     <c>Importing</c>) is set up by hand, the tenant's cache is dropped (as the PreTenantUpdate notification does)
    ///     and loaded again. The load must not publish a cache without the leaf model; it finishes with the leaf's types
    ///     once the import flipped the row to <c>Available</c> and released its lock.
    /// </summary>
    [Fact]
    public async Task CacheLoad_WhileALeafModelIsImportedInPlace_WaitsForTheImport_AndHoldsItsTypes()
    {
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"cldwait{Guid.NewGuid():N}"[..20];
        try
        {
            var tenant = await CreateChildWithLeafAsync(tenantId, "1.0.0");
            var cacheService = fixture.GetService<ICkCacheService>();
            var dataSource = NewDataSource(tenantId);
            var models = GetTenantDatabase(tenantId).GetCollection<BsonDocument>("CkModel");
            var leafFilter = new BsonDocument("modelId", LeafModelName);

            Task load;
            await using (await dataSource.AcquireModelImportLockAsync(LeafModelName,
                             TestContext.Current.CancellationToken))
            {
                await SetStateAsync(models, leafFilter, ModelState.Importing);
                cacheService.TryUnloadTenant(tenantId);

                load = tenant.LoadCacheForTenantAsync();
                var finishedEarly = await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(3),
                    TestContext.Current.CancellationToken)) == load;
                Assert.False(finishedEarly,
                    "the cache load finished while the leaf model was being imported: " +
                    DescribeLookup(cacheService, tenantId));

                await SetStateAsync(models, leafFilter, ModelState.Available);
            }

            await load.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            Assert.True(cacheService.TryGetRtCkType(tenantId, LeafTypeId, out _), DescribeLookup(cacheService, tenantId));
        }
        finally
        {
            await ThrowawayTenant.DropAsync(systemContext, tenantId);
        }
    }

    /// <summary>
    ///     A real in-place upgrade of a leaf model, three times, while a loop drops and loads the tenant's cache and
    ///     looks the leaf's type up after every load, through the repository path every service uses
    ///     (<c>GetCkTypeGraphAsync</c>, the path of the identity key-ring read). An observer proves that the window
    ///     without an Available leaf really occurred; no lookup may fail.
    /// </summary>
    [Fact]
    public async Task InPlaceUpgradeOfALeafModel_WhileTheCacheIsReloaded_NoLookupOfItsTypeFails()
    {
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"cldupg{Guid.NewGuid():N}"[..20];
        try
        {
            var tenant = await CreateChildWithLeafAsync(tenantId, "1.0.0");
            var system = await GetInstalledSystemIdAsync(tenant);
            var cacheService = fixture.GetService<ICkCacheService>();
            var models = GetTenantDatabase(tenantId).GetCollection<BsonDocument>("CkModel");

            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            long loads = 0, windows = 0;
            using var stop = new CancellationTokenSource();

            var readerLoop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        cacheService.TryUnloadTenant(tenantId);
                        await tenant.LoadCacheForTenantAsync();
                        Interlocked.Increment(ref loads);
                        await tenant.GetTenantRepository().GetCkTypeGraphAsync(LeafTypeId);
                    }
                    catch (Exception e)
                    {
                        failures.Enqueue(e);
                    }
                }
            }, CancellationToken.None);

            var observer = Task.Run(async () =>
            {
                var filter = new BsonDocument { { "modelId", LeafModelName }, { "modelState", 1 } };
                while (!stop.IsCancellationRequested)
                {
                    if (await models.CountDocumentsAsync(filter, cancellationToken: CancellationToken.None) == 0)
                    {
                        Interlocked.Increment(ref windows);
                    }
                }
            }, CancellationToken.None);

            try
            {
                for (var minor = 1; minor <= 3; minor++)
                {
                    await tenant.ImportCkModelAsync(BuildLeaf($"{LeafModelName}-1.{minor}.0", system));
                }
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(readerLoop, observer);
            }

            Assert.True(windows > 0, "the test never observed the upgrade window");
            Assert.True(loads > 0, "the reader never loaded the cache");
            Assert.Empty(failures.Select(f => $"{f.GetType().Name}: {f.Message}").Distinct());
        }
        finally
        {
            await ThrowawayTenant.DropAsync(systemContext, tenantId);
        }
    }

    private static string DescribeLookup(ICkCacheService cacheService, string tenantId)
    {
        if (!cacheService.IsTenantLoaded(tenantId))
        {
            return "cache not loaded";
        }

        try
        {
            cacheService.GetRtCkType(tenantId, LeafTypeId);
            return $"{LeafTypeId} found";
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private static Task SetStateAsync(IMongoCollection<BsonDocument> models, BsonDocument filter, ModelState state)
    {
        return models.UpdateManyAsync(filter, new BsonDocument("$set", new BsonDocument("modelState", (int)state)),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private async Task<ITenantContext> CreateChildWithLeafAsync(string tenantId, string version)
    {
        var systemContext = fixture.GetSystemContext();
        using (var session = await systemContext.GetAdminSessionAsync())
        {
            session.StartTransaction();
            await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
            await session.CommitTransactionAsync();
        }

        ITenantContext tenant;
        using (var session = await systemContext.GetAdminSessionAsync())
        {
            session.StartTransaction();
            tenant = await systemContext.GetChildTenantContextAsync(session, tenantId);
            await session.CommitTransactionAsync();
        }

        var system = await GetInstalledSystemIdAsync(tenant);
        await tenant.ImportCkModelAsync(BuildLeaf($"{LeafModelName}-{version}", system));
        await tenant.LoadCacheForTenantAsync();
        Assert.True(fixture.GetService<ICkCacheService>().TryGetRtCkType(tenantId, LeafTypeId, out _),
            "the leaf type must be in the cache before the test starts");
        return tenant;
    }

    /// <summary>A leaf model: one collection root type derived from System/Entity, nothing depends on it.</summary>
    private static CkCompiledModelRoot BuildLeaf(string modelId, CkModelId system)
    {
        var id = new CkModelId(modelId);
        var systemMajor = system.ToMajorQualified();
        return new CkCompiledModelRoot
        {
            ModelId = id,
            Description = "AB#10878 leaf model",
            Dependencies = [system],
            DependencyRanges =
            [
                new CkModelDependencyDto
                {
                    Range = new CkModelIdVersionRange(system.Name,
                        $"[{system.Version.Major}.0,{system.Version.Major + 1}.0)"),
                    Floor = system.Version.ToString()
                }
            ],
            Attributes = [new CkAttributeDto { AttributeId = new CkAttributeId("Code-1"), ValueType = AttributeValueTypesDto.String }],
            Types =
            [
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("Thing-1"),
                    IsCollectionRoot = true,
                    DerivedFromCkTypeId = new CkId<CkTypeId>(systemMajor, new CkTypeId("Entity-1")),
                    Attributes =
                    [
                        new CkTypeAttributeDto
                        {
                            CkAttributeId = new CkId<CkAttributeId>(id, new CkAttributeId("Code-1")),
                            AttributeName = "Code",
                            IsOptional = true
                        }
                    ]
                }
            ]
        };
    }

    private async Task<CkModelId> GetInstalledSystemIdAsync(ITenantContext tenant)
    {
        var catalogService = fixture.GetService<ICatalogService>();
        foreach (var version in (await catalogService.ListVersionsAsync("System")).OrderByDescending(v => v.ModelId))
        {
            if (await tenant.IsCkModelExistingAsync(version.ModelId))
            {
                return version.ModelId;
            }
        }

        throw new InvalidOperationException("No installed System model found in the catalogs.");
    }

    private MongoDbRepositoryDataSource NewDataSource(string tenantId)
    {
        var databaseName = tenantId.ToLowerInvariant();
        return new MongoDbRepositoryDataSource(NullLogger<MongoDbRepositoryDataSource>.Instance,
            fixture.GetService<IAdminRepositoryAccess>().GetRepositoryClient(databaseName), databaseName, tenantId);
    }

    private IMongoDatabase GetTenantDatabase(string tenantId)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var urlBuilder = new MongoUrlBuilder
        {
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };
        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(tenantId.ToLowerInvariant());
    }
}
