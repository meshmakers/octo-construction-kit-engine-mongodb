using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

public interface IModelLoaderService
{
    /// <summary>
    ///     Loads the CK cache of <paramref name="tenantId" /> from the Available CK models the transaction of
    ///     <paramref name="session" /> sees, unless it is loaded already.
    /// </summary>
    /// <param name="tenantId">The tenant whose cache is loaded.</param>
    /// <param name="session">The session; its transaction is the snapshot the models are read from.</param>
    /// <param name="mongoDbRepositoryDataSource">The tenant's data source.</param>
    /// <param name="refuseWhileModelsImport">
    ///     AB#10878: when <c>true</c>, a snapshot that holds a model in state <c>Importing</c> - the moment of an import or
    ///     in-place upgrade between the replacement of the installed row and the state flip - is not loaded: the call
    ///     throws <see cref="CkModelsImportingException" /> and publishes nothing, so the caller can wait for the import
    ///     and load again. When <c>false</c>, such a model is left out of the cache (it has no Available version).
    /// </param>
    Task LoadAsync(string tenantId, IOctoSession session, IMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        bool refuseWhileModelsImport);
}
