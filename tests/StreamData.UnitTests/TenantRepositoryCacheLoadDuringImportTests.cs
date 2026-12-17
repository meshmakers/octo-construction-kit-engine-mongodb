using FakeItEasy;
using Meshmakers.Common.Metrics.Context;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests;

/// <summary>
///     AB#10878: the CK cache load refuses a snapshot with models in state Importing. While their import runs the load
///     waits and loads again (still refusing); when the import is still running after the wait, or the running imports
///     cannot be read, the load throws instead of publishing a cache without the model; only a leftover Importing row
///     confirmed to have no running import is looked at once more and then loaded without the model.
/// </summary>
public class TenantRepositoryCacheLoadDuringImportTests
{
    private readonly IMongoDbRepositoryDataSource _dataSource = A.Fake<IMongoDbRepositoryDataSource>();
    private readonly IModelLoaderService _modelLoader = A.Fake<IModelLoaderService>();
    private readonly List<bool> _refusals = [];

    private Task LoadAsync()
    {
        var repository = new TenantRepository(
            "tenant-x", A.Fake<IMetricsContext>(), A.Fake<ICkCacheService>(), _modelLoader, _dataSource,
            A.Fake<IBulkRtMutation>());
        return repository.LoadCacheForTenantAsync(A.Fake<ICkCacheService>());
    }

    private void LoaderRefusesWhileImporting(int refusals)
    {
        var calls = 0;
        A.CallTo(() => _modelLoader.LoadAsync(A<string>._, A<IOctoSession>._, A<IMongoDbRepositoryDataSource>._,
                A<bool>._))
            .ReturnsLazily((string _, IOctoSession _, IMongoDbRepositoryDataSource _, bool refuse) =>
            {
                _refusals.Add(refuse);
                return refuse && calls++ < refusals
                    ? Task.FromException(new CkModelsImportingException(["Leaf"]))
                    : Task.CompletedTask;
            });
    }

    [Fact]
    public async Task ImportOfTheModelRuns_TheLoadWaitsForIt_AndLoadsAgainStillRefusing()
    {
        LoaderRefusesWhileImporting(refusals: 1);
        A.CallTo(() => _dataSource.GetModelsBeingImportedAsync(A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<string>>(["Leaf"])).NumberOfTimes(2)
            .Then.Returns(Task.FromResult<IReadOnlyList<string>>([]));

        await LoadAsync();

        Assert.Equal([true, true], _refusals);
    }

    [Fact]
    public async Task OnlyAnotherModelIsBeingImported_ALeftoverImportingRowIsLoadedWithoutTheModel()
    {
        LoaderRefusesWhileImporting(refusals: int.MaxValue);
        A.CallTo(() => _dataSource.GetModelsBeingImportedAsync(A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<string>>(["Other"]));

        await LoadAsync();

        Assert.Equal([true, true, false], _refusals);
    }

    [Fact]
    public async Task RunningImportsCannotBeRead_TheLoadThrowsInsteadOfPublishingWithoutTheModel()
    {
        LoaderRefusesWhileImporting(refusals: int.MaxValue);
        A.CallTo(() => _dataSource.GetModelsBeingImportedAsync(A<CancellationToken>._))
            .ThrowsAsync(new InvalidOperationException("MongoDB is not reachable."));

        var ex = await Assert.ThrowsAsync<CkModelsImportingException>(LoadAsync);

        Assert.Equal([true, true], _refusals);
        Assert.False(CkModelImportInProgress.IsMarked(ex));
    }

    [Fact]
    public async Task ImportOfTheModelStillRunsWhenTheWaitEnds_TheLoadThrowsMarked_AndNeverLoadsWithoutTheModel()
    {
        LoaderRefusesWhileImporting(refusals: int.MaxValue);
        // The first read classifies the refusal (the import of Leaf runs); the wait then fails, as a wait that runs out
        // of its budget with the import still running does.
        A.CallTo(() => _dataSource.GetModelsBeingImportedAsync(A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<string>>(["Leaf"])).Once()
            .Then.ThrowsAsync(new InvalidOperationException("MongoDB is not reachable."));

        var ex = await Assert.ThrowsAsync<CkModelsImportingException>(LoadAsync);

        Assert.Equal([true], _refusals);
        Assert.True(CkModelImportInProgress.IsMarked(ex));
    }
}
