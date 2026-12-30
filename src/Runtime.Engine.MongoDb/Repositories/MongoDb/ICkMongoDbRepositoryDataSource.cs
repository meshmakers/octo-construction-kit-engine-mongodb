using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Entities;

// ReSharper disable once RedundantUsingDirective - needed for CollectionCleanupResult
namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

public interface ICkMongoDbRepositoryDataSource
{
    IMongoDbDataSourceCollection<CkModelId, CkModel> CkModels { get; }
    IMongoDbDataSourceCollection<CkId<CkTypeId>, CkType> CkTypes { get; }
    IMongoDbDataSourceCollection<CkId<CkAttributeId>, CkAttribute> CkAttributes { get; }
    IMongoDbDataSourceCollection<CkId<CkEnumId>, CkEnum> CkEnums { get; }
    IMongoDbDataSourceCollection<CkId<CkRecordId>, CkRecord> CkRecords { get; }
    IMongoDbDataSourceCollection<CkId<CkAssociationRoleId>, CkAssociationRole> CkAssociationRoles { get; }
    IMongoDbDataSourceCollection<OctoObjectId, CkTypeAssociation> CkTypeAssociations { get; }
    IMongoDbDataSourceCollection<OctoObjectId, CkTypeInheritance> CkTypeInheritances { get; }
    IMongoDbDataSourceCollection<OctoObjectId, CkRecordInheritance> CkRecordInheritances { get; }

    /// <summary>CK v2 (AB#5667): the interfaces of all installed models.</summary>
    IMongoDbDataSourceCollection<CkId<CkInterfaceId>, CkInterface> CkInterfaces { get; }

    /// <summary>CK v2 (AB#5667): one row per declared <c>implements</c> entry of a type.</summary>
    IMongoDbDataSourceCollection<OctoObjectId, CkTypeInterfaceImplementation> CkTypeInterfaceImplementations { get; }

    Task UpdateCollectionsAsync(IOctoSession session, bool includeModelsInStateImporting = false, bool skipCleanup = false);
    Task UpdateIndexAsync(IOctoSession session, bool includeModelsInStateImporting,
        CkModelId? scopeToModelId = null, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Updates the indexes of every collection root like <see cref="UpdateIndexAsync" /> and rebuilds each CK
    ///     Ascending index that is still in the legacy shape in the paging tiebreak shape (AB#8960): the new index is
    ///     built first, the legacy one dropped after it. Idempotent. AB#9302: the index update lock is held per
    ///     collection, not for the whole tenant; each collection is upgraded from freshly read CK metadata.
    /// </summary>
    Task UpgradeTiebreakIndexesAsync(IOctoSession session, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This data source does not support the tiebreak index upgrade.");

    /// <inheritdoc cref="ITenantContext.GetIndexStatesAsync" />
    Task<IReadOnlyList<CkTypeIndexStates>> GetIndexStatesAsync(CkIndexStateFilter? filter = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This data source does not support reading the index states.");

    /// <summary>
    ///     Removes the surplus copies of every association (origin, role, target) stored more than once - the oldest
    ///     document is kept - and builds the unique association index. <paramref name="dryRun" /> only counts.
    ///     Idempotent.
    /// </summary>
    Task<RtAssociationDeduplicationResult> DeduplicateRtAssociationsAsync(bool dryRun,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This data source does not support the association deduplication.");

    Task<IOctoSession> CreateSessionAsync();

    /// <summary>
    /// Acquires a distributed lock for importing a CK model.
    /// The lock prevents multiple services from importing the same model simultaneously.
    /// </summary>
    /// <param name="modelName">The name of the model to lock (without version)</param>
    /// <param name="cancellationToken">Token to cancel the polling loop while waiting for the lock.</param>
    /// <returns>An <see cref="IDistributedLockHandle"/> whose <see cref="IDistributedLockHandle.LockLostToken"/>
    /// fires if ownership is lost (e.g. due to TTL expiry under load) and which releases the lock when disposed.</returns>
    Task<IDistributedLockHandle> AcquireModelImportLockAsync(string modelName,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     AB#8677: the names of the CK models whose import lock (<see cref="AcquireModelImportLockAsync" />) is held
    ///     right now, i.e. whose in-place import or upgrade is running in some service. An expired lock (its holder
    ///     crashed) does not count. Read without a transaction, so it sees the current state.
    /// </summary>
    Task<IReadOnlyList<string>> GetModelsBeingImportedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cleans up empty collections that do not belong to a collection root.
    /// Only deletes collections that:
    /// 1. Start with "RtEntity_" prefix
    /// 2. Do not correspond to a collection root
    /// 3. Contain no documents
    /// </summary>
    /// <param name="session">The session to use for database operations</param>
    /// <returns>A result containing information about the cleanup operation</returns>
    Task<CollectionCleanupResult> CleanupEmptyAbstractTypeCollectionsAsync(IOctoSession session);
}
