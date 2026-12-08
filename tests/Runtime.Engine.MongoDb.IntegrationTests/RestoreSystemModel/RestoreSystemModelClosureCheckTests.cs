using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.CkModelImportGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

using static Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSystemModel.RestoreSystemModelFixture;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSystemModel;

/// <summary>
///     The restore check of service-managed models for the resolved dependency closure and the compiler-stamped
///     members: a genuine closure of another build restores or is raised, a manipulated one is refused. Split from
///     <see cref="RestoreSystemModelCheckTests" /> by measured duration, on a collection and fixture of its own.
/// </summary>
[Collection(RestoreSystemModelClosureCollection.Name)]
public sealed class RestoreSystemModelClosureCheckTests(RestoreSystemModelFixture fixture) : RestoreSystemModelCheckTestBase(fixture)
{
    /// <summary>
    ///     Regression test of AB#10061: a genuine dump of a fresh tenant with every service-managed model this repository
    ///     can install - System, the engine's embedded System.StreamData, System.Identity, and the published System.UI,
    ///     System.Notification and System.Files files - restores unchanged although each model's resolved dependency
    ///     closure (the services' build: the tenant's System) differs from the catalog's (its first publish: System-2.8.0,
    ///     System.Files System-2.5.0), exactly the skew of the published catalog. Fails at ac936506 (content_differs for
    ///     every one of them).
    ///     <para>
    ///         The models also carry the <c>minEngineVersion</c> the compiler stamps for that closure (the
    ///         tenant's System restricts writers, 3.5.71, while the catalog's files carry the 3.5.1 of their first
    ///         publish), as platform-services embeds them. Fails at 6cd9ea14 (content_differs for System.UI and
    ///         System.Files).
    ///     </para>
    /// </summary>
    [Fact]
    public async Task GenuineDumpOfAFreshTenant_ClosuresOfAnotherBuildThanThePublishedOnes_RestoresUnchanged()
    {
        await WithPublishedClosureSkewAsync(async (source, names) =>
        {
            var archive = await DumpAsync(source);
            var target = NewTenantId("skewrt");

            var result = await Sys.RestoreTenantAsync(target, target, archive);

            Assert.True(result.Success, result.Error);
            Assert.Equal((await ModelIdsAsync(source)).Order(), (await ModelIdsAsync(target)).Order());
            foreach (var name in names)
            {
                Assert.Equal(await SnapshotAsync(source, name), await SnapshotAsync(target, name));
            }

            await AssertGenericUserWriteRefusedAsync(await ResolveAsync(target));
        });
    }

    public static TheoryData<string, string> ClosureManipulations => new()
    {
        { "closure entry of an unpublished version inside the range", "dependency_unpublished" },
        { "closure entry of another major", "content_differs" },
        { "closure entry added", "content_differs" },
        { "declared floor lowered", "content_differs" },
        { "writeAccess removed next to a moved closure", "content_differs" },
        // The minEngineVersion must be exactly the compiler's stamp for the restored closure.
        { "minEngineVersion raised above the compiler's stamp", "content_differs" },
        { "minEngineVersion lowered to the published one next to a moved closure", "content_differs" },
        { "minEngineVersion removed", "content_differs" }
    };

    [Theory]
    [MemberData(nameof(ClosureManipulations))]
    public async Task DumpWithAManipulatedClosureOrContent_IsRefused_AndLeavesNothingBehind(string manipulation,
        string reason)
    {
        await WithPublishedClosureSkewAsync(async (source, _) =>
        {
            await ManipulateClosureAsync(source, manipulation);
            var archive = await DumpAsync(source);
            var target = NewTenantId("skewbad");

            var result = await Sys.RestoreTenantAsync(target, target, archive);

            await AssertRefusedAndNothingLeftAsync(result, target, reason);
            if (reason == "dependency_unpublished")
            {
                Assert.Contains("'System-2.99.0'", result.Error, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public async Task GenuineOlderDump_WithTheClosureOfAnotherBuild_IsRaisedToThePlatformsVersion()
    {
        var older = await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess);
        var source = NewTenantId("skewold");
        await CreateTenantAsync(source);
        var systemModel = await Fixture.GetService<ICatalogService>()
            .GetAsync(await SystemIdAsync(source), new OperationResult());
        Assert.NotNull(systemModel);
        await InstallAsync(source, AsServiceBuild(older, systemModel));
        var archive = await DumpAsync(source);
        var target = NewTenantId("skewoldrt");

        var result = await Sys.RestoreTenantAsync(target, target, archive);

        Assert.True(result.Success, result.Error);
        var models = await ModelIdsAsync(target);
        Assert.Contains(Identity380.FullName, models);
        Assert.DoesNotContain(Identity370.FullName, models);
        await AssertGenericUserWriteRefusedAsync(await ResolveAsync(target));
    }

    [Fact]
    public async Task GenuineOlderDump_WhenThePlatformsVersionHasAnUnpublishedClosureEntry_IsRefused_NotRaised()
    {
        var source = await SourceTenantAsync("skewtgt", await Fixture.Catalog.LoadAsync(Identity370, WithoutWriteAccess));
        var archive = await DumpAsync(source);
        var target = NewTenantId("skewtgtrt");
        var systemModels = Database(Sys.DatabaseName).GetCollection<BsonDocument>("CkModel");
        var platformRow = Builders<BsonDocument>.Filter.Eq("_id", Identity380.FullName);
        var closure = (await systemModels.Find(platformRow).FirstAsync(TestContext.Current.CancellationToken))["dependencies"];
        CommandResult result;
        await systemModels.UpdateOneAsync(platformRow,
            Builders<BsonDocument>.Update.Set("dependencies", new BsonArray { "System-2.99.0" }),
            cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            result = await Sys.RestoreTenantAsync(target, target, archive);
        }
        finally
        {
            await systemModels.UpdateOneAsync(platformRow, Builders<BsonDocument>.Update.Set("dependencies", closure),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        await AssertRefusedAndNothingLeftAsync(result, target, "target_not_published");
    }

    /// <summary>
    ///     Runs <paramref name="test" /> with a source tenant whose service-managed models carry the closure of a service
    ///     build (the tenant's own System), while the test catalog publishes them with the closures of the real catalog;
    ///     the catalog is put back afterwards. Passes the names of the service-managed models of the source tenant.
    /// </summary>
    private async Task WithPublishedClosureSkewAsync(Func<string, IReadOnlyList<string>, Task> test)
    {
        var withdraw = new List<CkModelId>();
        try
        {
            var source = NewTenantId("skew");
            await CreateTenantAsync(source);
            var system = await SystemIdAsync(source);
            var catalogService = Fixture.GetService<ICatalogService>();
            var systemModel = await catalogService.GetAsync(system, new OperationResult());
            Assert.NotNull(systemModel);

            // The engine's embedded System.StreamData, installed as the service embeds it (built against the tenant's
            // System) and published with the closure of the real catalog.
            var found = await catalogService.IsExistingAsync(new CkModelIdVersionRange("System.StreamData", "0.0.1"));
            Assert.True(found is { Exists: true, ModelId: not null }, "the engine embeds System.StreamData");
            var streamData = await catalogService.GetAsync(found.ModelId!, new OperationResult());
            Assert.NotNull(streamData);
            Assert.True(streamData.IsRangeRetaining, "System.StreamData must be range-retaining like the published one");
            Assert.Equal([system], streamData.Dependencies);
            Fixture.Catalog.PublishFile(streamData.ModelId, await JsonOfAsync(streamData),
                m => m.Dependencies = [new CkModelId("System-2.8.0")]);
            withdraw.Add(streamData.ModelId);
            await InstallAsync(source, streamData);

            // The published files of System.UI, System.Notification and System.Files (and System.Identity), installed
            // as a service build of today would: with the tenant's System in the closure.
            foreach (var (file, closure) in new[]
                     {
                         ("ck-system.ui-2.12.0.json", "System-2.8.0"), ("ck-system.notification-2.7.0.json", "System-2.8.0"),
                         ("ck-system.files-1.1.0.json", "System-2.5.0")
                     })
            {
                var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "testData",
                    "publishedSystemModels", file));
                var published = await DeserializeAsync(json);
                Assert.Equal([new CkModelId(closure)], published.Dependencies);
                Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, published.MinEngineVersion);
                Fixture.Catalog.PublishFile(published.ModelId, json);
                withdraw.Add(published.ModelId);
                var built = AsServiceBuild(published, systemModel);
                // The stamp skew: the stamp of the service build is above the catalog's.
                Assert.NotEqual(CkEngineVersion.CkV2MinEngineVersion, built.MinEngineVersion);
                await InstallAsync(source, built);
            }

            await InstallAsync(source, AsServiceBuild(await Fixture.Catalog.LoadAsync(Identity380), systemModel));

            var names = (await ModelIdsAsync(source)).Select(i => new CkModelId(i).Name).ToList();
            Assert.Equal(["System", "System.Files", IdentityName, "System.Notification", "System.StreamData", "System.UI"],
                names.Order(StringComparer.Ordinal));
            await test(source, names);
        }
        finally
        {
            foreach (var id in withdraw)
            {
                Fixture.Catalog.Withdraw(id);
            }
        }
    }

    /// <summary>
    ///     <paramref name="model" /> as a service build against <paramref name="system" /> writes it: the closure names
    ///     that System and the <c>minEngineVersion</c> is the compiler's stamp for it (CatalogModelResolver).
    /// </summary>
    private static CkCompiledModelRoot AsServiceBuild(CkCompiledModelRoot model, CkCompiledModelRoot system)
    {
        WithClosureOf(model, system.ModelId);
        model.MinEngineVersion = CkEngineVersion.Max([
            model.MinEngineVersion, system.MinEngineVersion ?? CkEngineVersion.GetRequiredMinEngineVersion(system)
        ]);
        return model;
    }

    private static CkCompiledModelRoot WithClosureOf(CkCompiledModelRoot model, CkModelId system)
    {
        Assert.NotEqual([system], model.Dependencies);
        model.Dependencies = [system];
        return model;
    }

    private async Task ManipulateClosureAsync(string tenantId, string manipulation)
    {
        var ct = TestContext.Current.CancellationToken;
        var database = Database(tenantId);
        var models = database.GetCollection<BsonDocument>("CkModel");
        var ui = Builders<BsonDocument>.Filter.Eq("_id", "System.UI-2.12.0");
        var row = await models.Find(ui).FirstAsync(ct);
        Assert.Equal((await SystemIdAsync(tenantId)).FullName, Assert.Single(row["dependencies"].AsBsonArray).AsString);
        UpdateDefinition<BsonDocument> update;
        switch (manipulation)
        {
            case "closure entry of an unpublished version inside the range":
                update = Builders<BsonDocument>.Update.Set("dependencies", new BsonArray { "System-2.99.0" });
                break;
            case "closure entry of another major":
                update = Builders<BsonDocument>.Update.Set("dependencies", new BsonArray { "System-3.0.0" });
                break;
            case "closure entry added":
                update = Builders<BsonDocument>.Update.Push("dependencies", "System.Identity-3.8.0");
                break;
            case "declared floor lowered":
                Assert.Equal("2.5.0", row["dependencyRanges"].AsBsonArray.Single()["floor"].AsString);
                update = Builders<BsonDocument>.Update.Set("dependencyRanges.0.floor", "2.0.0");
                break;
            case "minEngineVersion raised above the compiler's stamp":
                Assert.NotEqual(CkEngineVersion.CkV2MinEngineVersion, row["minEngineVersion"].AsString);
                update = Builders<BsonDocument>.Update.Set("minEngineVersion", "999.0.0");
                break;
            case "minEngineVersion lowered to the published one next to a moved closure":
                Assert.NotEqual(CkEngineVersion.CkV2MinEngineVersion, row["minEngineVersion"].AsString);
                update = Builders<BsonDocument>.Update.Set("minEngineVersion", CkEngineVersion.CkV2MinEngineVersion);
                break;
            case "minEngineVersion removed":
                update = Builders<BsonDocument>.Update.Unset("minEngineVersion");
                break;
            case "writeAccess removed next to a moved closure":
                var types = await database.GetCollection<BsonDocument>("CkType").UpdateManyAsync(
                    Builders<BsonDocument>.Filter.Eq("ckModelId", Identity380.FullName),
                    Builders<BsonDocument>.Update.Unset("writeAccess"), cancellationToken: ct);
                Assert.True(types.ModifiedCount > 0, "the dump must hold restricted identity types");
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(manipulation), manipulation, null);
        }

        Assert.Equal(1, (await models.UpdateOneAsync(ui, update, cancellationToken: ct)).ModifiedCount);
    }

    private async Task<string> JsonOfAsync(CkCompiledModelRoot model)
    {
        using var stream = new MemoryStream();
        await using (var writer = new StreamWriter(stream, leaveOpen: true))
        {
            await Fixture.GetService<ICkJsonSerializer>().SerializeAsync(writer, model);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task<CkCompiledModelRoot> DeserializeAsync(string json)
    {
        var result = new OperationResult();
        var model = await Fixture.GetService<ICkJsonSerializer>().DeserializeCompiledModelRootAsync(json, "test", result);
        Assert.False(result.HasErrors, string.Join("; ", result.Messages));
        return model;
    }
}
