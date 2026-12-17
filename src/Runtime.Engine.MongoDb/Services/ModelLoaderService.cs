using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers.Repository;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

internal class ModelLoaderService(
    ICkCacheService cacheService,
    IRepositoryModelResolver modelResolver)
    : IModelLoaderService
{
    private readonly SemaphoreSlim _loadSemaphore = new(1, 1);

    public Task LoadAsync(string tenantId, IOctoSession session, IMongoDbRepositoryDataSource mongoDbRepositoryDataSource)
        => LoadAsync(tenantId, session, mongoDbRepositoryDataSource, refuseWhileModelsImport: false);

    public async Task LoadAsync(string tenantId, IOctoSession session, IMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        bool refuseWhileModelsImport)
    {
        // This ensures that a tenant is only loaded once - not in parallel.
        if (cacheService.IsTenantLoaded(tenantId))
        {
            return;
        }

        await _loadSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            if (cacheService.IsTenantLoaded(tenantId))
            {
                return;
            }
            
            var sourceIdentifier = new TenantDatabaseSourceIdentifier(session, mongoDbRepositoryDataSource);
            OperationResult operationResult = new();
            var snapshot = await mongoDbRepositoryDataSource.CkModels.FindManyAsync(session,
                m => m.ModelState == ModelState.Available || m.ModelState == ModelState.Importing);

            // AB#10878: an import or in-place upgrade replaces the installed row of a model with an Importing row in
            // one transaction and flips it to Available only after the element import and the index update. A snapshot
            // taken in between has no Available version of that model; a model no other Available model depends on (a
            // leaf such as System.Identity) would then silently be missing from the cache, and every lookup of its
            // types fails until the cache is loaded again. Refuse such a snapshot before anything is published.
            var importing = snapshot.Where(m => m.ModelState == ModelState.Importing)
                .Select(m => m.ModelId).Distinct(StringComparer.Ordinal).ToList();
            if (refuseWhileModelsImport && importing.Count > 0)
            {
                throw new CkModelsImportingException(importing);
            }

            var ckModels = snapshot.Where(m => m.ModelState == ModelState.Available);
            var originFileResolver = new OriginFileResolver("-");
            var ckModelGraph = await modelResolver.HardResolveAsync(ckModels.Select(x => x.Id).ToList(), originFileResolver, operationResult, sourceIdentifier);

            if (operationResult.HasErrors || operationResult.HasFatalErrors)
            {
                throw TenantException.FailedLoadingTenant(tenantId, operationResult);
            }

            cacheService.CreateTenant(tenantId);
            cacheService.LoadCkModelGraph(tenantId, ckModelGraph);
        }
        finally
        {
            _loadSemaphore.Release();
        }
    }
}
