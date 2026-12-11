using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantLifecycle;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     A <see cref="TenantLifecycleStore" /> on a database of its own instead of the shared system database, so a
///     reconcile claim can only ever hand out the records the test wrote. Disposing drops the database, also after a
///     failed test. The tests of one collection run one after the other, so they can share the database name and
///     its cached client.
/// </summary>
internal sealed class IsolatedTenantLifecycleStore : IAsyncDisposable
{
    private readonly IAdminRepositoryAccess _adminRepositoryAccess;
    private static readonly string IsolatedDatabaseName = $"tenantlifecyclestore{Guid.NewGuid():N}";

    public IsolatedTenantLifecycleStore(SystemFixture fixture)
    {
        _adminRepositoryAccess = fixture.GetService<IAdminRepositoryAccess>();
        var isolatedSystemContext = A.Fake<ISystemContext>();
        A.CallTo(() => isolatedSystemContext.DatabaseName).Returns(IsolatedDatabaseName);
        Store = new TenantLifecycleStore(isolatedSystemContext, _adminRepositoryAccess,
            NullLogger<TenantLifecycleStore>.Instance);
    }

    public ITenantLifecycleStore Store { get; }

    public Task MakeOlderAsync(string tenantId, TimeSpan age, CancellationToken cancellationToken)
        => SetTimestampAsync(tenantId, TenantLifecycleStore.Fields.CreatedUtc, DateTime.UtcNow - age,
            cancellationToken);

    public Task ExpireLeaseAsync(string tenantId, CancellationToken cancellationToken)
        => SetTimestampAsync(tenantId, TenantLifecycleStore.Fields.LeaseUntil,
            DateTime.UtcNow - TimeSpan.FromHours(1), cancellationToken);

    public async ValueTask DisposeAsync()
    {
        var adminClient = _adminRepositoryAccess.GetRepositoryClient(IsolatedDatabaseName);
        await adminClient.DropRepositoryAsync(IsolatedDatabaseName);
    }

    private async Task SetTimestampAsync(string tenantId, string fieldName, DateTime value,
        CancellationToken cancellationToken)
    {
        var tenantFilter = Builders<BsonDocument>.Filter.Eq(TenantLifecycleStore.Fields.TenantId, tenantId);
        var timestampUpdate = Builders<BsonDocument>.Update.Set(fieldName, value);
        var result = await RawCollection().UpdateOneAsync(tenantFilter, timestampUpdate,
            cancellationToken: cancellationToken);
        if (result.MatchedCount != 1)
        {
            throw new InvalidOperationException($"Tenant '{tenantId}' has no lifecycle record to update.");
        }
    }

    private IMongoCollection<BsonDocument> RawCollection()
    {
        var repository = (MongoRepository)_adminRepositoryAccess.GetRepositoryClient(IsolatedDatabaseName)
            .GetRepository(IsolatedDatabaseName);
        return repository.Database.GetCollection<BsonDocument>(InfrastructureCollections.TenantLifecycle);
    }
}
