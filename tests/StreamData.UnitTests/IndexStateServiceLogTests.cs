using FakeItEasy;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests;

/// <summary>A failed index build is logged as a warning that names index, type, collection and error.</summary>
public class IndexStateServiceLogTests
{
    private static readonly CkId<CkTypeId> TypeId = new("Model-1.0.0/Type");

    [Fact]
    public void FailedBuild_IsLoggedAsWarning()
    {
        var logger = new RecordingLogger();
        var service = new IndexStateService(
            A.Fake<IMongoDbDataSourceCollection<CkId<CkTypeId>, CkType>>(), logger);
        service.BeginTracking("RtEntity_ModelType", [TypeId]);

        service.TrackFailure(TypeId, "ModelType_0", "ModelType_0_abcdef", "RtEntity_ModelType", "E11000 duplicate key");
        service.ResolveFailures();

        var (level, message, _) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal("Index 'ModelType_0' failed for type 'Model-1.0.0/Type-1' on collection 'RtEntity_ModelType': " +
                     "E11000 duplicate key", message);
    }

    [Fact]
    public void SuccessfulBuild_IsNotLoggedAsWarning()
    {
        var logger = new RecordingLogger();
        var service = new IndexStateService(
            A.Fake<IMongoDbDataSourceCollection<CkId<CkTypeId>, CkType>>(), logger);
        service.BeginTracking("RtEntity_ModelType", [TypeId]);

        service.TrackIndexOperation(TypeId, "ModelType_0", "RtEntity_ModelType", IndexState.Applied);

        Assert.Empty(logger.Entries);
    }
}
