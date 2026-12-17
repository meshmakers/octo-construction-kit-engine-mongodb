using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests;

/// <summary>
///     AB#10878: the overload with <c>refuseWhileModelsImport</c> is a default interface member, so an implementation of
///     <see cref="IModelLoaderService" /> written before it (only the three-parameter <c>LoadAsync</c>) still compiles
///     and is called by the cache load, which never refuses then.
/// </summary>
public class ModelLoaderServiceCompatibilityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyImplementation_FourParameterCall_DelegatesToThreeParameterLoad(bool refuse)
    {
        var legacy = new LegacyModelLoaderService();
        IModelLoaderService loader = legacy;
        var session = A.Fake<IOctoSession>();
        var dataSource = A.Fake<IMongoDbRepositoryDataSource>();

        await loader.LoadAsync("tenant-x", session, dataSource, refuse);

        var call = Assert.Single(legacy.Calls);
        Assert.Equal("tenant-x", call.TenantId);
        Assert.Same(session, call.Session);
        Assert.Same(dataSource, call.DataSource);
    }

    private sealed class LegacyModelLoaderService : IModelLoaderService
    {
        public List<(string TenantId, IOctoSession Session, IMongoDbRepositoryDataSource DataSource)> Calls { get; } = [];

        public Task LoadAsync(string tenantId, IOctoSession session,
            IMongoDbRepositoryDataSource mongoDbRepositoryDataSource)
        {
            Calls.Add((tenantId, session, mongoDbRepositoryDataSource));
            return Task.CompletedTask;
        }
    }
}
