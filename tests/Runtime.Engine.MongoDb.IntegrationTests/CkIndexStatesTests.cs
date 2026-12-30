using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     <see cref="ITenantContext.GetIndexStatesAsync" />: which index a CK type declares exists, failed or is missing.
///     The indexes in the database decide, the recorded states add the error and the time.
/// </summary>
[Collection(ImportTestCkModelIndexCollection.Name)]
public class CkIndexStatesTests(ImportTestCkModelFixture fixture)
{
    private const string First = "FirstField";
    private const string Second = "SecondField";
    private const string Root = "IndexedRoot";
    private const string Child = "IndexedChild";
    private const string Unstored = "UnstoredBase";

    /// <summary>A value that looks like the end of the server's message.</summary>
    private const string DuplicateValue = "Top\"Secret\" } dup key: { x: 1 }";

    /// <summary>
    ///     A unique index on data with duplicates: the import succeeds and the index is failed, with the error and
    ///     without the duplicate value. After the data is cleaned and the import repeated it is applied.
    /// </summary>
    [Theory]
    [InlineData(IndexTypeDto.Unique, new[] { First })]
    [InlineData(IndexTypeDto.UniqueNotDeleted, new[] { First })]
    [InlineData(IndexTypeDto.Unique, new[] { First, Second })]
    public async Task UniqueIndexOnDuplicates_IsFailed_AndAppliedAfterTheRepeatedImport(IndexTypeDto indexType,
        string[] fields)
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "DupModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: []));
            await InsertAsync(tenant, model, DuplicateValue);
            var second = await InsertAsync(tenant, model, DuplicateValue);

            var before = DateTime.UtcNow.AddSeconds(-1);
            await tenant.ImportCkModelAsync(Model(model, "2.0.0", rootIndexes: [Index(indexType, fields)]));

            var failed = await SingleIndexAsync(tenant, model, Root);
            Assert.Equal(CkDeclaredIndexState.Failed, failed.State);
            Assert.True(failed.IsUnique);
            Assert.Equal(fields, failed.Fields);
            Assert.Equal(BaseName(model, Root), failed.Name);
            Assert.Contains("E11000 duplicate key", failed.ErrorText);
            Assert.EndsWith("dup key: " + IndexErrorText.Removed, failed.ErrorText);
            Assert.DoesNotContain("Secret", failed.ErrorText);
            Assert.InRange(failed.RecordedAt!.Value, before, DateTime.UtcNow.AddSeconds(1));
            var affected = Assert.Single(failed.AffectedCollections);
            Assert.Equal(CkDeclaredIndexState.Failed, affected.State);
            Assert.DoesNotContain("Secret", affected.ErrorText);
            Assert.Equal(1, failed.CollectionCount);

            await SetFirstAsync(tenant, model, second, "Other");
            await tenant.ImportCkModelAsync(Model(model, "3.0.0", rootIndexes: [Index(indexType, fields)]));

            var applied = await SingleIndexAsync(tenant, model, Root);
            Assert.Equal(CkDeclaredIndexState.Applied, applied.State);
            Assert.Null(applied.ErrorText);
            Assert.NotNull(applied.RecordedAt);
            Assert.Empty(applied.AffectedCollections);
        });
    }

    /// <summary>
    ///     The read and the index update agree: right after an import every declared index of every type is applied - the
    ///     System types, an owner attribute, a text index of a derived type, a unique index over derived types and two
    ///     types that share one index. A read that looks for another shape than the update builds fails here.
    /// </summary>
    [Fact]
    public async Task RightAfterTheImport_EveryDeclaredIndexIsApplied()
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "AllKinds";
            await tenant.ImportCkModelAsync(AllKinds(model, "1.0.0"));

            var types = await tenant.GetIndexStatesAsync();

            Assert.Contains(types, t => t.CkModelId.Name == "System" && t.Indexes.Count > 0);
            Assert.All(types.SelectMany(t => t.Indexes).Where(i => i.CollectionCount > 0),
                i => Assert.Equal(CkDeclaredIndexState.Applied, i.State));

            var root = Assert.Single(types, t => t.CkTypeId.FullName == $"{model}-1.0.0/{Root}-1");
            Assert.Equal([IndexTypes.Ascending, IndexTypes.Unique, IndexTypes.Ascending, IndexTypes.Text],
                root.Indexes.Select(i => i.IndexType));
            Assert.Equal([false, true, false, false], root.Indexes.Select(i => i.IsUnique));
            var child = Assert.Single(types, t => t.CkTypeId.FullName == $"{model}-1.0.0/{Child}-1");
            Assert.Equal([IndexTypes.Ascending, IndexTypes.Text], child.Indexes.Select(i => i.IndexType));
            // One index in the database serves both types.
            Assert.Equal(root.Indexes[0].Name, child.Indexes[0].Name);
        });
    }

    /// <summary>
    ///     An index the database does not hold is missing: when a stale state says applied, and when no state was ever
    ///     recorded. The other indexes stay applied.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DroppedIndex_IsMissing(bool withoutRecordedState)
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "MissModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0",
                rootIndexes: [Index(IndexTypeDto.Ascending, First), Index(IndexTypeDto.Unique, Second)]));
            var name = BaseName(model, Root) + TiebreakIndexShape.NameSuffix;
            await Collection(tenant, model).Indexes.DropOneAsync(name);
            if (withoutRecordedState)
            {
                await SetIndexStatesAsync(tenant, $"{model}-1.0.0/{Root}", null);
            }

            var indexes = await IndexesAsync(tenant, model, Root);

            Assert.Equal(2, indexes.Count);
            Assert.Equal((name, CkDeclaredIndexState.Missing, null, null),
                (indexes[0].Name, indexes[0].State, indexes[0].ErrorText, indexes[0].RecordedAt));
            Assert.Equal(name, Assert.Single(indexes[0].AffectedCollections).IndexName);
            Assert.Equal(CkDeclaredIndexState.Applied, indexes[1].State);
            Assert.Equal(withoutRecordedState, indexes[1].RecordedAt == null);
        });
    }

    /// <summary>
    ///     An index that protects or covers less than the declared one is never applied, whatever its name says: missing,
    ///     and failed with the error when a rebuild failed.
    /// </summary>
    [Theory]
    [InlineData(IndexTypeDto.Unique, "not unique")]
    [InlineData(IndexTypeDto.Unique, "not unique, same filter")]
    [InlineData(IndexTypeDto.Unique, "without a derived type")]
    [InlineData(IndexTypeDto.Unique, "not for deleted entities")]
    [InlineData(IndexTypeDto.Unique, "additional key")]
    [InlineData(IndexTypeDto.Unique, "sparse")]
    [InlineData(IndexTypeDto.UniqueNotDeleted, "not unique")]
    [InlineData(IndexTypeDto.UniqueNotDeleted, "additional key")]
    [InlineData(IndexTypeDto.Ascending, "other field")]
    [InlineData(IndexTypeDto.Ascending, "partial")]
    public async Task IndexThatDoesLessThanTheDeclaredOne_IsNotApplied(IndexTypeDto declared, string difference)
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "OtherDef";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: [Index(declared, First)]));
            var built = await SingleIndexAsync(tenant, model, Root);
            Assert.Equal(CkDeclaredIndexState.Applied, built.State);
            var name = built.Name!;
            var collection = Collection(tenant, model);
            await ReplaceIndexAsync(collection, name, difference, model);

            Assert.Equal(CkDeclaredIndexState.Missing, (await SingleIndexAsync(tenant, model, Root)).State);

            await SetIndexStatesAsync(tenant, $"{model}-1.0.0/{Root}",
            [
                new CkIndexState
                {
                    Name = name, CollectionName = collection.CollectionNamespace.CollectionName,
                    State = IndexState.Failed, ErrorMessage = "The build was stopped", AppliedAt = DateTime.UtcNow
                }
            ]);

            var failed = await SingleIndexAsync(tenant, model, Root);
            Assert.Equal((CkDeclaredIndexState.Failed, "The build was stopped"), (failed.State, failed.ErrorText));
            Assert.Single(failed.AffectedCollections);
        });
    }

    /// <summary>
    ///     A model update that tightens an index the tenant's data violates: the build fails and the engine keeps the
    ///     index of the earlier version. That one does not protect as declared, so the index is failed and not applied.
    /// </summary>
    [Theory]
    [InlineData(IndexTypeDto.Ascending, new[] { First })]
    [InlineData(IndexTypeDto.Unique, new[] { First, Second })]
    public async Task TightenedIndexThatCannotBeBuilt_IsFailed_ThoughTheEarlierIndexStays(IndexTypeDto earlierType,
        string[] earlierFields)
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "TightModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: [Index(earlierType, earlierFields)]));
            var earlierName = (await SingleIndexAsync(tenant, model, Root)).Name;
            await InsertAsync(tenant, model, "Same");
            var second = await InsertAsync(tenant, model, "Same", "Other");

            await tenant.ImportCkModelAsync(Model(model, "2.0.0", rootIndexes: [Index(IndexTypeDto.Unique, First)]));

            var failed = await SingleIndexAsync(tenant, model, Root);
            Assert.Equal(CkDeclaredIndexState.Failed, failed.State);
            Assert.Contains("E11000 duplicate key", failed.ErrorText);
            if (earlierType == IndexTypeDto.Unique)
            {
                // The scenario holds: the weaker unique index is still there.
                using var cursor = await Collection(tenant, model).Indexes.ListAsync();
                Assert.Contains(await cursor.ToListAsync(), i => i["name"] == earlierName);
            }

            await SetFirstAsync(tenant, model, second, "Different");
            await tenant.ImportCkModelAsync(Model(model, "3.0.0", rootIndexes: [Index(IndexTypeDto.Unique, First)]));
            Assert.Equal(CkDeclaredIndexState.Applied, (await SingleIndexAsync(tenant, model, Root)).State);
        });
    }

    /// <summary>
    ///     The one harmless difference: an Ascending index without the paging tiebreak <c>_id</c> covers the same entities
    ///     and fields. It is applied, and a failed rebuild is told by the error text.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexInTheEarlierShape_IsApplied(bool rebuildFailed)
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "LegacyModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: [Index(IndexTypeDto.Ascending, First)]));
            var collection = Collection(tenant, model);
            var legacyName = BaseName(model, Root);
            await collection.Indexes.DropOneAsync(legacyName + TiebreakIndexShape.NameSuffix);
            await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                new BsonDocument { { "ckTypeId", 1 }, { "attributes.firstField", 1 }, { "rtState", 1 } },
                new CreateIndexOptions { Name = legacyName }));
            await SetIndexStatesAsync(tenant, $"{model}-1.0.0/{Root}", rebuildFailed
                ?
                [
                    new CkIndexState
                    {
                        Name = legacyName + TiebreakIndexShape.NameSuffix,
                        CollectionName = collection.CollectionNamespace.CollectionName,
                        State = IndexState.Failed,
                        ErrorMessage = "The build was stopped",
                        AppliedAt = DateTime.UtcNow
                    }
                ]
                : null);

            var index = await SingleIndexAsync(tenant, model, Root);

            Assert.Equal((legacyName, CkDeclaredIndexState.Applied), (index.Name, index.State));
            Assert.Equal(rebuildFailed ? "The build was stopped" : null, index.ErrorText);
            Assert.Empty(index.AffectedCollections);
        });
    }

    /// <summary>
    ///     An index of a base type exists once per collection. The type shows the worst state and names only the
    ///     collections without it. An abstract base type no collection stores has no state.
    /// </summary>
    [Fact]
    public async Task IndexOfABaseType_NamesTheCollectionsWithoutIt()
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "BaseModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: [],
                unstoredIndexes: [Index(IndexTypeDto.Ascending, First)]));
            var entity = Assert.Single(await tenant.GetIndexStatesAsync(
                new CkIndexStateFilter { RtCkTypeId = SystemCkIds.CkEntityTypeId.ToRtCkId() }));
            var index = entity.Indexes[0];
            Assert.True(index.CollectionCount > 1);
            Assert.Equal(CkDeclaredIndexState.Applied, index.State);

            var collection = Collection(tenant, model);
            await collection.Indexes.DropOneAsync(index.Name);

            var after = Assert.Single(await tenant.GetIndexStatesAsync(
                new CkIndexStateFilter { CkTypeIds = [entity.CkTypeId] })).Indexes[0];
            Assert.Equal(CkDeclaredIndexState.Missing, after.State);
            Assert.Equal(index.CollectionCount, after.CollectionCount);
            Assert.Equal(collection.CollectionNamespace.CollectionName,
                Assert.Single(after.AffectedCollections).CollectionName);

            var unstored = await SingleIndexAsync(tenant, model, Unstored);
            Assert.Null(unstored.State);
            Assert.Null(unstored.Name);
            Assert.Equal(0, unstored.CollectionCount);
        });
    }

    /// <summary>A filter selects by model, type and ids; a type without a declared index has an empty list.</summary>
    [Fact]
    public async Task Filter_SelectsTheTypes()
    {
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "FilterModel";
            await tenant.ImportCkModelAsync(Model(model, "1.0.0", rootIndexes: [Index(IndexTypeDto.Ascending, First)]));

            var ofModel = await tenant.GetIndexStatesAsync(new CkIndexStateFilter { ModelName = model });
            Assert.Equal([$"{model}-1.0.0/{Child}-1", $"{model}-1.0.0/{Root}-1", $"{model}-1.0.0/{Unstored}-1"],
                ofModel.Select(t => t.CkTypeId.FullName));
            Assert.Empty(ofModel[0].Indexes);

            Assert.Empty(await tenant.GetIndexStatesAsync(new CkIndexStateFilter { ModelName = "NoSuchModel" }));
            Assert.Empty(await tenant.GetIndexStatesAsync(new CkIndexStateFilter { CkTypeIds = [] }));
            Assert.Empty(await tenant.GetIndexStatesAsync(new CkIndexStateFilter
            {
                ModelName = "System", RtCkTypeId = new RtCkId<CkTypeId>($"{model}/{Root}")
            }));
        });
    }

    /// <summary>The number of queries does not grow with the number of types.</summary>
    [Fact]
    public async Task NumberOfQueries_DoesNotDependOnTheNumberOfTypes()
    {
        var small = await QueriesOfAReadAsync(2);
        var large = await QueriesOfAReadAsync(60);

        Assert.NotEqual(0, small);
        Assert.Equal(small, large);
    }

    private async Task<int> QueriesOfAReadAsync(int derivedTypes)
    {
        var queries = 0;
        await WithTenantAsync(async (tenant, _) =>
        {
            const string model = "ManyTypes";
            var compiled = Model(model, "1.0.0", rootIndexes: [Index(IndexTypeDto.Ascending, First)]);
            compiled.Types!.AddRange(Enumerable.Range(0, derivedTypes).Select(i => new CkCompiledTypeDto
            {
                TypeId = new CkTypeId($"Derived{i}"),
                DerivedFromCkTypeId = new CkId<CkTypeId>($"{model}-1.0.0/{Root}"),
                Indexes = [Index(IndexTypeDto.Ascending, First)]
            }));
            await tenant.ImportCkModelAsync(compiled);

            var database = AdminDatabase(Collection(tenant, model).Database.DatabaseNamespace.DatabaseName);
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
            var types = await tenant.GetIndexStatesAsync(new CkIndexStateFilter { ModelName = model });
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));

            Assert.Equal(derivedTypes + 1, types.Count(t => t.Indexes.Count == 1));
            Assert.All(types.SelectMany(t => t.Indexes), i => Assert.Equal(CkDeclaredIndexState.Applied, i.State));
            queries = (int)await database.GetCollection<BsonDocument>("system.profile").CountDocumentsAsync(
                new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("command.find", new BsonDocument("$regex", "^Ck")),
                    new BsonDocument("command.aggregate", new BsonDocument("$regex", "^Ck"))
                }));
        });
        return queries;
    }

    private IMongoDatabase AdminDatabase(string databaseName)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var url = new MongoUrlBuilder
        {
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };
        return new MongoClient(url.ToMongoUrl()).GetDatabase(databaseName);
    }

    private static CkTypeIndexDto Index(IndexTypeDto type, params string[] fields) => new()
    {
        IndexType = type,
        Language = type == IndexTypeDto.Text ? "en" : null,
        Fields = [new() { AttributePaths = [.. fields], Weight = type == IndexTypeDto.Text ? 5 : null }]
    };

    /// <summary>
    ///     A collection root with two string attributes, a derived type stored in its collection and an abstract type no
    ///     collection stores.
    /// </summary>
    private static CkCompiledModelRoot Model(string model, string version, List<CkTypeIndexDto> rootIndexes,
        List<CkTypeIndexDto>? childIndexes = null, List<CkTypeIndexDto>? unstoredIndexes = null)
    {
        var modelVersion = $"{model}-{version}";
        List<CkTypeAttributeDto> Attributes() =>
        [
            new() { CkAttributeId = new CkId<CkAttributeId>($"{modelVersion}/{First}"), AttributeName = First },
            new()
            {
                CkAttributeId = new CkId<CkAttributeId>($"{modelVersion}/{Second}"), AttributeName = Second,
                IsOptional = true
            }
        ];

        return new CkCompiledModelRoot
        {
            ModelId = new CkModelId(modelVersion),
            Dependencies = [SystemCkIds.CkModelId],
            Attributes =
            [
                new CkAttributeDto { AttributeId = new CkAttributeId(First), ValueType = AttributeValueTypesDto.String },
                new CkAttributeDto { AttributeId = new CkAttributeId(Second), ValueType = AttributeValueTypesDto.String }
            ],
            Types =
            [
                new()
                {
                    TypeId = new CkTypeId(Root), DerivedFromCkTypeId = SystemCkIds.CkEntityTypeId,
                    IsCollectionRoot = true, Attributes = Attributes(), Indexes = rootIndexes
                },
                new()
                {
                    TypeId = new CkTypeId(Child), DerivedFromCkTypeId = new CkId<CkTypeId>($"{modelVersion}/{Root}"),
                    Indexes = childIndexes ?? []
                },
                new()
                {
                    TypeId = new CkTypeId(Unstored), DerivedFromCkTypeId = SystemCkIds.CkEntityTypeId,
                    IsAbstract = true, Attributes = Attributes(), Indexes = unstoredIndexes ?? []
                }
            ]
        };
    }

    private static CkCompiledModelRoot AllKinds(string model, string version)
    {
        var compiled = Model(model, version,
            rootIndexes:
            [
                Index(IndexTypeDto.Text, First), Index(IndexTypeDto.Ascending, First),
                Index(IndexTypeDto.Unique, First, Second)
            ],
            childIndexes: [Index(IndexTypeDto.Ascending, First), Index(IndexTypeDto.Text, Second)]);
        compiled.Types![0].OwnerAttributePath = Second;
        return compiled;
    }

    private static async Task<IReadOnlyList<CkDeclaredIndex>> IndexesAsync(ITenantContext tenant, string model,
        string type) =>
        Assert.Single(await tenant.GetIndexStatesAsync(
            new CkIndexStateFilter { RtCkTypeId = new RtCkId<CkTypeId>($"{model}/{type}") })).Indexes;

    private static async Task<CkDeclaredIndex> SingleIndexAsync(ITenantContext tenant, string model, string type) =>
        Assert.Single(await IndexesAsync(tenant, model, type));

    private static string BaseName(string model, string type, int number = 0) =>
        new RtCkId<CkTypeId>($"{model}/{type}").GetCkTypeCollectionName() + "_" + number;

    /// <summary>Replaces an index the engine built by one of the same name that differs in one point.</summary>
    private static async Task ReplaceIndexAsync(IMongoCollection<BsonDocument> collection, string name,
        string difference, string model)
    {
        BsonDocument existing;
        using (var cursor = await collection.Indexes.ListAsync())
        {
            existing = (await cursor.ToListAsync()).Single(i => i["name"] == name);
        }

        var keys = existing["key"].AsBsonDocument.DeepClone().AsBsonDocument;
        var filter = existing.GetValue("partialFilterExpression", BsonNull.Value) as BsonDocument;
        var options = new CreateIndexOptions<BsonDocument>
        {
            Name = name, Unique = filter != null, PartialFilterExpression = filter
        };
        switch (difference)
        {
            case "not unique":
                options.Unique = false;
                options.PartialFilterExpression = null;
                break;
            case "not unique, same filter":
                options.Unique = false;
                break;
            case "without a derived type":
                options.PartialFilterExpression =
                    new BsonDocument("ckTypeId", new BsonDocument("$in", new BsonArray { $"{model}/{Root}" }));
                break;
            case "not for deleted entities":
                options.PartialFilterExpression = new BsonDocument(filter!)
                {
                    { "rtState", new BsonDocument("$in", new BsonArray { BsonNull.Value, 0 }) }
                };
                break;
            case "additional key":
                keys.Add("attributes.secondField", 1);
                break;
            case "sparse":
                options.Sparse = true;
                options.PartialFilterExpression = null;
                break;
            case "other field":
                keys = new BsonDocument(keys.Select(k =>
                    new BsonElement(k.Name == "attributes.firstField" ? "attributes.secondField" : k.Name, k.Value)));
                break;
            case "partial":
                options.PartialFilterExpression =
                    new BsonDocument("ckTypeId", new BsonDocument("$in", new BsonArray { $"{model}/{Root}" }));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(difference), difference, null);
        }

        await collection.Indexes.DropOneAsync(name);
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, options));
    }

    private static async Task<OctoObjectId> InsertAsync(ITenantContext tenant, string model, string first,
        string? secondField = null)
    {
        var repository = tenant.GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var entity = await repository.CreateTransientRtEntityAsync(new CkId<CkTypeId>($"{model}/{Root}"));
        entity.SetAttributeValue(First, AttributeValueTypesDto.String, first);
        if (secondField != null)
        {
            entity.SetAttributeValue(Second, AttributeValueTypesDto.String, secondField);
        }

        await repository.InsertOneRtEntityAsync(session, entity);
        await session.CommitTransactionAsync();
        return entity.RtId;
    }

    private static Task SetFirstAsync(ITenantContext tenant, string model, OctoObjectId rtId, string value) =>
        Collection(tenant, model).UpdateOneAsync(new BsonDocument("_id", new ObjectId(rtId.ToString())),
            new BsonDocument("$set", new BsonDocument("attributes.firstField", value)));

    private static async Task SetIndexStatesAsync(ITenantContext tenant, string ckTypeId, List<CkIndexState>? states)
    {
        var dataSource = ((TenantRepository)tenant.GetTenantRepository()).DataSource;
        using var session = await dataSource.GetSessionAsync();
        await ((ICkMongoDbRepositoryDataSource)dataSource).CkTypes.UpdateOneAsync(session, new CkId<CkTypeId>(ckTypeId),
            Builders<CkType>.Update.Set(t => t.IndexStates, states));
    }

    private static IMongoCollection<BsonDocument> Collection(ITenantContext tenant, string model)
    {
        var collection = ((TenantRepository)tenant.GetTenantRepository()).DataSource
            .GetRtDatabaseCollectionByTypeId<RtEntity>(new RtCkId<CkTypeId>($"{model}/{Root}"))
            .GetMongoCollection();
        return collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
    }

    private async Task WithTenantAsync(Func<ITenantContext, ISystemContext, Task> test)
    {
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"IS_{Guid.NewGuid():N}"[..20];
        using (var adminSession = await systemContext.GetAdminSessionAsync())
        {
            adminSession.StartTransaction();
            await systemContext.CreateChildTenantAsync(adminSession, tenantId, tenantId);
            await adminSession.CommitTransactionAsync();
        }

        try
        {
            await test(await systemContext.GetChildTenantContextAsync(tenantId), systemContext);
        }
        finally
        {
            using var cleanupSession = await systemContext.GetAdminSessionAsync();
            cleanupSession.StartTransaction();
            await systemContext.DropChildTenantAsync(cleanupSession, tenantId);
            await cleanupSession.CommitTransactionAsync();
        }
    }
}
