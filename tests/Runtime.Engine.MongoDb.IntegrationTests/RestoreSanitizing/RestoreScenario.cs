using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     Tenants, archives and raw reads for the restore sanitizing tests. An archive is a full <c>mongodump</c> of the tenant
///     database (also the collections a tenant backup leaves out), as an edited archive would be. Everything it creates is
///     removed on dispose.
/// </summary>
internal sealed class RestoreScenario(SystemFixture fixture) : IAsyncDisposable
{
    private readonly List<string> _tenantIds = [];
    private readonly List<string> _archivePaths = [];

    internal ISystemContext SystemContext => fixture.GetSystemContext();

    internal static string NewTenantId(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    internal async Task<string> CreateTenantAsync(string tenantId)
    {
        using var session = await SystemContext.GetAdminSessionAsync();
        session.StartTransaction();
        await SystemContext.CreateChildTenantAsync(session, tenantId, tenantId);
        await session.CommitTransactionAsync();
        _tenantIds.Add(tenantId);
        return await DatabaseNameOfAsync(tenantId);
    }

    internal async Task CreateChildTenantAsync(string parentTenantId, string childTenantId)
    {
        var parent = await SystemContext.GetChildTenantContextAsync(parentTenantId);
        using var session = await parent.GetAdminSessionAsync();
        session.StartTransaction();
        await parent.CreateChildTenantAsync(session, childTenantId, childTenantId);
        await session.CommitTransactionAsync();
        _tenantIds.Insert(0, childTenantId);
    }

    internal void Track(string tenantId) => _tenantIds.Add(tenantId);

    internal async Task<string> DatabaseNameOfAsync(string tenantId)
    {
        var tenantContext = await SystemContext.TryFindTenantContextAsync(tenantId);
        Assert.NotNull(tenantContext);
        return tenantContext.DatabaseName;
    }

    internal async Task<string> DumpWholeDatabaseAsync(string databaseName)
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"restoresanitize_{Guid.NewGuid():N}.archive");
        _archivePaths.Add(archivePath);
        var repositoryOps = fixture.Provider!.GetRequiredService<IRepositoryOpsService>();
        var dump = await repositoryOps.ExecuteMongoDumpAsync(MongoDumpOptions.ForArchive(databaseName, archivePath),
            null, TestContext.Current.CancellationToken);
        Assert.True(dump.Success, $"The dump of '{databaseName}' should succeed. Error: {dump.Error}");
        return archivePath;
    }

    internal IMongoDatabase Database(string databaseName)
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

        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(databaseName);
    }

    internal async Task<long> CountAsync(string databaseName, string collectionName,
        FilterDefinition<BsonDocument>? filter = null) =>
        await Database(databaseName).GetCollection<BsonDocument>(collectionName)
            .CountDocumentsAsync(filter ?? FilterDefinition<BsonDocument>.Empty,
                cancellationToken: TestContext.Current.CancellationToken);

    internal Task<long> CountByIdAsync(string databaseName, string collectionName, ObjectId id) =>
        CountAsync(databaseName, collectionName, Builders<BsonDocument>.Filter.Eq("_id", id));

    internal Task<long> CountAssociationsOfAsync(string databaseName, ObjectId entityId) =>
        CountAsync(databaseName, PlantedTenantData.AssociationCollection,
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("originRtId", entityId),
                Builders<BsonDocument>.Filter.Eq("targetRtId", entityId)));

    internal Task<long> CountUsersNamedAsync(string databaseName, string userName) =>
        CountAsync(databaseName, PlantedTenantData.UserCollection,
            Builders<BsonDocument>.Filter.Eq("attributes.userName", userName));

    internal Task<long> CountDataMarkedAsync(string databaseName, string dataMarker) =>
        CountAsync(databaseName, PlantedTenantData.DataCollection,
            Builders<BsonDocument>.Filter.Eq("attributes.name", dataMarker));

    internal async Task<BsonDocument> ExecutionAsync(string databaseName, ObjectId executionId) =>
        await Database(databaseName).GetCollection<BsonDocument>(PlantedTenantData.PipelineExecutionCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", executionId))
            .SingleAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        foreach (var tenantId in _tenantIds)
        {
            await DropTenantQuietlyAsync(tenantId);
        }

        foreach (var archivePath in _archivePaths.Where(File.Exists))
        {
            File.Delete(archivePath);
        }
    }

    private async Task DropTenantQuietlyAsync(string tenantId)
    {
        try
        {
            using var session = await SystemContext.GetAdminSessionAsync();
            session.StartTransaction();
            await SystemContext.DropChildTenantAsync(session, tenantId);
            await session.CommitTransactionAsync();
        }
        catch (Exception cleanupException)
        {
            TestContext.Current.SendDiagnosticMessage(
                $"Cleanup of tenant '{tenantId}' failed: {cleanupException.Message}");
        }
    }
}
