using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     AB#8902 AC3, AC5 (Secret), AC6 and the nested association targets of AC2/AC7: countries with one large
///     attribute (<c>ISOCode</c>, 300 KB) below one continent. A query that selects <c>Name</c> returns documents of
///     less than 1 KB BSON each - asserted on the executed pipeline (a trailing exclusion of the large attribute) and
///     on the returned entities - for a paged, an unpaged, a by-id and a cached-ids read and for the direct (standard,
///     sorted and reversed path) and indirect association targets; the same query without a selection returns the
///     same entities with the large attribute.
///     <para>
///         Agreed deviation from the AC wording (Odin): the existing type <c>Test/Country</c> instead of a new CK type.
///         The large value is in <c>ISOCode</c> and the selection is <c>Name</c>, because <c>Name</c> is the display
///         rule of the type (<c>${Name}</c>): a large <c>Name</c> would also be stored as the top-level
///         <c>rtDisplayName</c>, which a projection always keeps. The data is created in the test, in an own fixture.
///     </para>
/// </summary>
[Collection(AttributeSelectionCollection.Name)]
public class AttributeSelectionLargeAttributeTests(ImportTestCkModelFixture fixture)
{
    private const int CountryCount = 4;
    private const int LargeBytes = 300 * 1024;
    private const int SmallDocumentBytes = 1024;

    private static RtEntityQueryOptions Options(bool select, bool sorted = false)
    {
        var options = RtEntityQueryOptions.Create();
        if (sorted)
        {
            options.SortOrder("Name", SortOrders.Ascending);
        }

        return select ? options.SelectAttributes("Name") : options;
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(null, null)]
    public async Task ByType_WithSelection_ReturnsSmallDocuments(int? skip, int? take)
    {
        var (repository, _, _) = await SeedAsync();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var executed = new List<SingleOriginQuery<OctoObjectId, RtEntity>.ExecutedPipeline>();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkCountryTypeId, Options(true));
        query.PipelineObserver = executed.Add;
        var projected = await query.ExecuteQuery(session, skip, take);
        var full = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkCountryTypeId, Options(false),
            skip, take);

        await session.CommitTransactionAsync();

        AssertSmallProjection(full.Items.ToList(), projected.Items.ToList(), take ?? CountryCount);
        Assert.Equal(full.TotalCount, projected.TotalCount);
        AssertEntityPipelinesEndWithTheExclusion(executed.Select(e => (e.Purpose, e.Stages)));
    }

    [Fact]
    public async Task ById_WithSelection_ReturnsSmallDocuments()
    {
        var (repository, _, countryRtIds) = await SeedAsync();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var projected = await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkCountryTypeId, countryRtIds,
            Options(true));
        var full = await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkCountryTypeId, countryRtIds,
            Options(false));

        await session.CommitTransactionAsync();

        AssertSmallProjection(full.Items.OrderBy(e => e.RtId).ToList(), projected.Items.OrderBy(e => e.RtId).ToList(),
            CountryCount);
    }

    [Fact]
    public async Task CachedIds_WithSelection_ReturnsSmallDocuments()
    {
        // The query-result-cache path (a graph query in navigation filter mode) reads the page by its cached ids.
        var (repository, _, _) = await SeedAsync();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var (projected, executed) = await RunCachedAsync(repository, session, Options(true));
        var (full, _) = await RunCachedAsync(repository, session, Options(false));

        await session.CommitTransactionAsync();

        AssertSmallProjection(full.Items.Cast<RtEntity>().ToList(), projected.Items.Cast<RtEntity>().ToList(), 2);
        Assert.Contains(executed, e => e.Purpose == "cached enrichment");
        AssertEntityPipelinesEndWithTheExclusion(executed.Select(e => (e.Purpose, e.Stages)));
    }

    public static TheoryData<string, bool, int?, int?> DirectPaths => new()
    {
        { "standard", false, 0, 2 },
        { "standard", false, null, null },
        { "sorted", true, 0, 2 },
        { "reversed", true, 1, 2 }
    };

    [Theory]
    [MemberData(nameof(DirectPaths))]
    public async Task DirectAssociationTargets_WithSelection_ReturnSmallDocuments(string path, bool sorted, int? skip,
        int? take)
    {
        var (repository, continentRtId, _) = await SeedAsync();
        var originalThreshold = ReverseNavigationOptions.EdgeThreshold;
        if (path == "reversed")
        {
            // Every origin counts as dense: the entity-driven path of AB#4369 answers the page.
            ReverseNavigationOptions.EdgeThreshold = 0;
        }

        try
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();

            var (projected, observed, exclusion) =
                await RunDirectAsync(repository, session, continentRtId, Options(true, sorted), skip, take);
            var (full, observedWithout, exclusionWithout) =
                await RunDirectAsync(repository, session, continentRtId, Options(false, sorted), skip, take);

            await session.CommitTransactionAsync();

            Assert.Null(exclusionWithout);
            Assert.NotNull(exclusion);
            Assert.Equal(full.TotalCount, projected.TotalCount);
            AssertSmallProjection(full.Items.ToList(), projected.Items.ToList(), take ?? CountryCount);

            // AC7: the same pipelines; with a selection the target reads end with the exclusion and nothing else
            // changes. Without a selection no stage carries an exclusion (AC1).
            Assert.Equal(observedWithout.Select(o => o.Purpose), observed.Select(o => o.Purpose));
            var expectedPurpose = path == "reversed" ? "reversed" : "edge-driven";
            Assert.Contains(observed, o => o.Purpose == expectedPurpose);
            for (var i = 0; i < observed.Count; i++)
            {
                AssertDirectStages(observedWithout[i].Stages, observed[i].Stages,
                    path == "standard" ? "standard" : observed[i].Purpose);
            }
        }
        finally
        {
            ReverseNavigationOptions.EdgeThreshold = originalThreshold;
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(null, null)]
    public async Task IndirectAssociationTargets_WithSelection_ReturnSmallDocuments(int? skip, int? take)
    {
        var (repository, continentRtId, _) = await SeedAsync();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var (projected, stages) = await RunIndirectAsync(repository, session, continentRtId, Options(true), skip, take);
        var (full, stagesWithout) =
            await RunIndirectAsync(repository, session, continentRtId, Options(false), skip, take);

        await session.CommitTransactionAsync();

        Assert.Equal(full.TotalCount, projected.TotalCount);
        AssertSmallProjection(full.Items.ToList(), projected.Items.ToList(), take ?? CountryCount);

        // AC1/AC7: without a selection the lookup sub-pipeline has no projection; with one it gains exactly the
        // trailing exclusion.
        Assert.DoesNotContain(stagesWithout, s => s.Contains("$project"));
        Assert.Equal(stagesWithout.Count + 1, stages.Count);
        Assert.Equal(stagesWithout, stages.Take(stagesWithout.Count));
        AttributeSelectionPipelineTests.AssertExclusionStage(stages[^1]);
    }

    [Fact]
    public async Task UpdateAfterProjectedRead_KeepsTheUnselectedAttributes()
    {
        // AC6: a projected entity is a read model. Saved again as an update, the attributes it does not carry stay as
        // they are stored.
        var (repository, _, countryRtIds) = await SeedAsync();
        var rtId = countryRtIds[0];

        RtEntity projected;
        using (var readSession = await repository.GetSessionAsync())
        {
            projected = Assert.Single((await repository.GetRtEntitiesByIdAsync(readSession,
                TestCkIds.RtCkCountryTypeId, [rtId], Options(true))).Items);
        }

        Assert.False(projected.Attributes.ContainsKey("ISOCode"));
        projected.SetAttributeValue("Name", AttributeValueTypesDto.String, "renamed");

        using (var writeSession = await repository.GetSessionAsync())
        {
            writeSession.StartTransaction();
            var operationResult = new OperationResult();
            await repository.ApplyChangesAsync(writeSession,
                new List<IEntityUpdateInfo<RtEntity>>
                {
                    EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(TestCkIds.RtCkCountryTypeId, rtId),
                        projected)
                }, [], operationResult);
            await writeSession.CommitTransactionAsync();
            Assert.False(operationResult.HasErrors);
        }

        using var session = await repository.GetSessionAsync();
        var stored = Assert.Single((await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkCountryTypeId,
            [rtId], Options(false))).Items);
        Assert.Equal("renamed", stored.Attributes["Name"]);
        Assert.Equal(LargeValue(0), stored.Attributes["ISOCode"]);
    }

    [Theory]
    [InlineData("byId")]
    [InlineData("byIdWithExpectedVersion")]
    [InlineData("byFilter")]
    public async Task ReplaceAfterProjectedRead_IsRefused_AndWritesNothing(string replace)
    {
        // AC6 (fail closed): a replace writes the whole entity, so a projected entity would drop ISOCode. Every
        // replace of the engine is refused before anything is written.
        var (repository, _, countryRtIds) = await SeedAsync();
        var rtId = countryRtIds[0];
        var projected = await ReadOneAsync(repository, rtId, select: true);
        Assert.False(projected.Attributes.ContainsKey("ISOCode"));
        projected.SetAttributeValue("Name", AttributeValueTypesDto.String, "renamed");

        using (var writeSession = await repository.GetSessionAsync())
        {
            await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ReplaceAsync(repository, writeSession,
                replace, rtId, projected));
        }

        var stored = await ReadOneAsync(repository, rtId, select: false);
        Assert.Equal("Country-00", stored.Attributes["Name"]);
        Assert.Equal(LargeValue(0), stored.Attributes["ISOCode"]);
        Assert.Equal(projected.RtVersion, stored.RtVersion);
    }

    [Theory]
    [InlineData("byId")]
    [InlineData("byIdWithExpectedVersion")]
    [InlineData("byFilter")]
    public async Task ReplaceAfterUnprojectedRead_Writes(string replace)
    {
        // The guard refuses only projected entities: an entity read without a selection is replaced as before.
        var (repository, _, countryRtIds) = await SeedAsync();
        var rtId = countryRtIds[0];
        var full = await ReadOneAsync(repository, rtId, select: false);
        full.SetAttributeValue("Name", AttributeValueTypesDto.String, "renamed");

        using (var writeSession = await repository.GetSessionAsync())
        {
            await ReplaceAsync(repository, writeSession, replace, rtId, full);
        }

        var stored = await ReadOneAsync(repository, rtId, select: false);
        Assert.Equal("renamed", stored.Attributes["Name"]);
        Assert.Equal(LargeValue(0), stored.Attributes["ISOCode"]);
    }

    private static async Task<RtEntity> ReadOneAsync(ITenantRepository repository, OctoObjectId rtId, bool select)
    {
        using var session = await repository.GetSessionAsync();
        return Assert.Single((await repository.GetRtEntitiesByIdAsync(session, TestCkIds.RtCkCountryTypeId, [rtId],
            Options(select))).Items);
    }

    private static Task ReplaceAsync(ITenantRepository repository, IOctoSession session, string replace,
        OctoObjectId rtId, RtEntity entity)
    {
        return replace switch
        {
            "byId" => repository.ReplaceOneRtEntityByIdAsync(session, TestCkIds.RtCkCountryTypeId, rtId, entity),
            "byIdWithExpectedVersion" => repository.ReplaceOneRtEntityByIdAsync(session, TestCkIds.RtCkCountryTypeId,
                rtId, entity, entity.RtVersion),
            // Seeded names are unique: the filter matches exactly the stored country.
            "byFilter" => repository.ReplaceOneRtEntityAsync(session,
                FieldFilterCriteria.Create().FieldEquals("Name", "Country-00"), entity),
            _ => throw new ArgumentOutOfRangeException(nameof(replace), replace, null)
        };
    }

    [Fact]
    public async Task SelectedSecret_KeepsItsState_AndAnUnselectedSecretIsNotRead()
    {
        // AC5: a selected Secret attribute is read with its stored value, so the AB#5533 normaliser hands out the
        // same RtSecretValue as without a selection; an unselected one is not read at all.
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var secretHolderTypeId = new RtCkId<CkTypeId>("Test/SecretHolder");
        var rtId = OctoObjectId.GenerateNewId();
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.InsertOneRtEntityAsync(session, new RtEntity(secretHolderTypeId, rtId,
                new Dictionary<string, object?> { ["Name"] = "holder" }));
            await session.CommitTransactionAsync();
        }

        // A legacy plaintext in the Secret slot, as a database holds it before the encrypt sweep.
        await SetRawAttributeAsync(rtId, "attributes.apiKey", "legacy-" + Guid.NewGuid().ToString("N"));

        using var readSession = await repository.GetSessionAsync();
        var full = Assert.Single((await repository.GetRtEntitiesByTypeAsync(readSession, secretHolderTypeId,
            RtEntityQueryOptions.Create())).Items);
        var secretSelected = Assert.Single((await repository.GetRtEntitiesByTypeAsync(readSession, secretHolderTypeId,
            RtEntityQueryOptions.Create().SelectAttributes("ApiKey"))).Items);
        var nameSelected = Assert.Single((await repository.GetRtEntitiesByTypeAsync(readSession, secretHolderTypeId,
            RtEntityQueryOptions.Create().SelectAttributes("Name"))).Items);

        var expected = Assert.IsType<RtSecretValue>(full.Attributes["ApiKey"]);
        var actual = Assert.IsType<RtSecretValue>(secretSelected.Attributes["ApiKey"]);
        Assert.True(expected.IsLegacyPlaintext);
        Assert.Equal(expected.IsLegacyPlaintext, actual.IsLegacyPlaintext);
        Assert.Equal(expected.ToString(), actual.ToString());
        Assert.Equal(expected, actual);
        Assert.False(secretSelected.Attributes.ContainsKey("Name"));

        Assert.False(nameSelected.Attributes.ContainsKey("ApiKey"));
        Assert.Equal("holder", nameSelected.Attributes["Name"]);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static string LargeValue(int index) => $"{index:D2}-" + new string((char)('a' + index), LargeBytes);

    private static int BsonSize(RtEntity entity) => entity.ToBson(entity.GetType()).Length;

    /// <summary>
    ///     AC3: the same entities in the same order; every full document carries the large attribute, every projected
    ///     one is below 1 KB BSON and carries <c>Name</c> but not <c>ISOCode</c>.
    /// </summary>
    private static void AssertSmallProjection(IReadOnlyList<RtEntity> full, IReadOnlyList<RtEntity> projected,
        int expectedCount)
    {
        Assert.Equal(expectedCount, projected.Count);
        Assert.Equal(full.Select(e => e.RtId), projected.Select(e => e.RtId));
        for (var i = 0; i < full.Count; i++)
        {
            Assert.True(BsonSize(full[i]) > LargeBytes, $"full document {i}: {BsonSize(full[i])} bytes");
            Assert.True(BsonSize(projected[i]) < SmallDocumentBytes,
                $"projected document {i}: {BsonSize(projected[i])} bytes");
            Assert.Equal(full[i].Attributes["Name"], projected[i].Attributes["Name"]);
            Assert.False(projected[i].Attributes.ContainsKey("ISOCode"));
            Assert.Equal(full[i].RtDisplayName, projected[i].RtDisplayName);
            Assert.Equal(full[i].RtVersion, projected[i].RtVersion);
            Assert.Equal(full[i].RtCreatedBy, projected[i].RtCreatedBy);
            AssertOnlyTheProjectionRefusesAFullWrite(full[i], projected[i]);
        }
    }

    /// <summary>
    ///     AC6 (fail closed) on every read path: the projected entity is marked and its replace is refused where the
    ///     write is created; the same entity read without a selection is not.
    /// </summary>
    internal static void AssertOnlyTheProjectionRefusesAFullWrite(RtEntity full, RtEntity projected)
    {
        Assert.Throws<RuntimeRepositoryException>(() =>
            EntityUpdateInfo<RtEntity>.CreateReplace(projected.ToRtEntityId(), projected));
        Assert.Same(full, EntityUpdateInfo<RtEntity>.CreateReplace(full.ToRtEntityId(), full).RtEntity);
    }

    /// <summary>Every pipeline that returns entities ends with an exclusion of the large attribute, never of Name.</summary>
    private static void AssertEntityPipelinesEndWithTheExclusion(
        IEnumerable<(string Purpose, IReadOnlyList<BsonDocument> Stages)> executed)
    {
        var entityReads = executed.Where(e => e.Purpose is not ("count" or "capped count" or "ids")).ToList();
        Assert.NotEmpty(entityReads);
        Assert.All(entityReads, e => AssertLargeAttributeExclusion(e.Stages[^1]));
    }

    private static void AssertLargeAttributeExclusion(BsonDocument stage)
    {
        AttributeSelectionPipelineTests.AssertExclusionStage(stage);
        var names = stage["$project"].AsBsonDocument.Names.ToList();
        Assert.Contains(names, n => string.Equals(n, "attributes.isoCode", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => string.Equals(n, "attributes.name", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     AC7 for the direct association targets: the stages are those without a selection except that every target
    ///     read ends with the exclusion - the reversed pipeline after its <c>$limit</c>, the sorted per-collection
    ///     lookup after its inner <c>$limit</c>, the standard path as its last stage (after the outer filters, the
    ///     data-permission filter included, its sort and its <c>$limit</c>).
    /// </summary>
    private static void AssertDirectStages(IReadOnlyList<BsonDocument> without, IReadOnlyList<BsonDocument> with,
        string purpose)
    {
        if (purpose is "reversed" or "standard")
        {
            Assert.Equal(without.Count + 1, with.Count);
            Assert.Equal(without, with.Take(without.Count));
            AssertLargeAttributeExclusion(with[^1]);
            return;
        }

        Assert.Equal(without.Count, with.Count);
        var targetLookups = 0;
        for (var i = 0; i < without.Count; i++)
        {
            if (!with[i].Contains("$lookup"))
            {
                Assert.Equal(without[i], with[i]);
                continue;
            }

            targetLookups++;
            var lookupWithout = without[i]["$lookup"].AsBsonDocument;
            var lookupWith = (BsonDocument)with[i]["$lookup"].AsBsonDocument.DeepClone();
            var pipeline = lookupWith["pipeline"].AsBsonArray;
            AssertLargeAttributeExclusion(pipeline[^1].AsBsonDocument);
            pipeline.RemoveAt(pipeline.Count - 1);
            if (pipeline.Count == 0)
            {
                lookupWith.Remove("pipeline");
            }

            Assert.Equal(lookupWithout, lookupWith);
        }

        Assert.True(targetLookups > 0);
    }

    private async Task<(IResultSet<RtEntityGraphItem> Result,
        List<SingleOriginQuery<OctoObjectId, RtEntityGraphItem>.ExecutedPipeline> Executed)> RunCachedAsync(
        TenantRepository repository, IOctoSession session, RtEntityQueryOptions options)
    {
        var executed = new List<SingleOriginQuery<OctoObjectId, RtEntityGraphItem>.ExecutedPipeline>();
        var (query, _) = await repository.CreateRtEntitiesGraphByTypeQueryAsync(session, TestCkIds.RtCkCountryTypeId,
            options, [ParentNavigation()]);
        query.PipelineObserver = executed.Add;
        var ids = await query.CollectMatchingEntityIds(session);
        Assert.Equal(CountryCount, ids.Count);
        var result = await query.ExecuteEnrichmentForIds(session, ids.Take(2).ToList(), ids.Count);
        return (result, executed);
    }

    private static async Task<(IResultSet<RtEntity> Result, List<(string Purpose, IReadOnlyList<BsonDocument> Stages)>
        Observed, BsonDocument? Exclusion)> RunDirectAsync(TenantRepository repository, IOctoSession session,
        OctoObjectId continentRtId, RtEntityQueryOptions options, int? skip, int? take)
    {
        var observed = new List<(string, IReadOnlyList<BsonDocument>)>();
        var query = await repository.CreateRtAssociationTargetsQueryAsync<RtEntity>(session, [continentRtId],
            TestCkIds.RtCkContinentTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            [TestCkIds.RtCkCountryTypeId], options);
        query.TargetPipelineObserver = (purpose, stages) =>
            observed.Add((purpose, stages.Select(s => (BsonDocument)s.DeepClone()).ToList()));
        var result = (await query.ExecuteQuery(session, skip, take)).Single().Value;
        return (result, observed, query.AttributeExclusion);
    }

    private static async Task<(IResultSet<RtEntity> Result, IReadOnlyList<BsonDocument> Stages)> RunIndirectAsync(
        TenantRepository repository, IOctoSession session, OctoObjectId continentRtId, RtEntityQueryOptions options,
        int? skip, int? take)
    {
        IReadOnlyList<BsonDocument> stages = [];
        var query = await repository.CreateIndirectRtAssociationTargetsQueryAsync(session, [continentRtId],
            TestCkIds.RtCkContinentTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            TestCkIds.RtCkCountryTypeId, options);
        query.LookupPipelineObserver = s => stages = s;
        var result = (await query.ExecuteQuery(session, skip, take)).Single().Value;
        return (result, stages);
    }

    /// <summary>The outbound ParentChild navigation of a country to its continent.</summary>
    private NavigationPair ParentNavigation()
    {
        var tenantId = fixture.GetSystemContext().TenantId;
        var ckCacheService = fixture.GetService<ICkCacheService>();
        var countryGraph = ckCacheService.GetRtCkType(tenantId, TestCkIds.RtCkCountryTypeId);
        var parent = countryGraph.Associations.Out.All
            .First(a => a.CkRoleId.ToRtCkId() == SystemCkIds.RtCkParentChildRoleId);
        var continentGraph = ckCacheService.GetCkType(tenantId, parent.TargetCkTypeId);
        var target = continentGraph.GetAllDerivedTypes(true).First();

        return new NavigationPair(
            [
                new PathTerm(parent.NavigationPropertyName, PathType.Navigation),
                new PathTerm(target.ToRtCkId().GetTypeName(), PathType.TargetCkTypeId)
            ],
            [],
            parent.CkRoleId.ToRtCkId(),
            GraphDirections.Outbound,
            target.ToRtCkId());
    }

    private async Task<(TenantRepository Repository, OctoObjectId ContinentRtId, List<OctoObjectId> CountryRtIds)>
        SeedAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        continent.RtId = OctoObjectId.GenerateNewId();
        continent.Name = "Large-attribute continent";
        await ApplyAsync(repository, continent, null);

        var countryRtIds = new List<OctoObjectId>();
        for (var i = 0; i < CountryCount; i++)
        {
            // The country and its mandatory parent edge go into one change set (the multiplicity is checked per set).
            var country = await repository.CreateTransientRtEntityAsync<RtCountry>();
            country.RtId = OctoObjectId.GenerateNewId();
            country.Name = $"Country-{i:D2}";
            country.ISOCode = LargeValue(i);
            await ApplyAsync(repository, country, AssociationUpdateInfo.CreateInsert(
                new RtEntityId(TestCkIds.RtCkCountryTypeId, country.RtId),
                new RtEntityId(TestCkIds.RtCkContinentTypeId, continent.RtId),
                SystemCkIds.RtCkParentChildRoleId));
            countryRtIds.Add(country.RtId);
        }

        return ((TenantRepository)repository, continent.RtId, countryRtIds);
    }

    private static async Task ApplyAsync(ITenantRepository repository, RtEntity entity,
        AssociationUpdateInfo? parentEdge)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session,
            new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(entity) },
            parentEdge == null ? [] : [parentEdge], operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors);
    }

    private async Task SetRawAttributeAsync(OctoObjectId rtId, string path, string value)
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
        var database = new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(config.SystemDatabaseName);

        var id = new ObjectId(rtId.ToString());
        var filter = new BsonDocument("name", new BsonDocument("$regex", "^RtEntity_"));
        using var cursor = await database.ListCollectionsAsync(new ListCollectionsOptions { Filter = filter });
        foreach (var info in await cursor.ToListAsync())
        {
            var collection = database.GetCollection<BsonDocument>(info["name"].AsString);
            var result = await collection.UpdateOneAsync(new BsonDocument("_id", id),
                new BsonDocument("$set", new BsonDocument(path, value)));
            if (result.MatchedCount == 1)
            {
                return;
            }
        }

        Assert.Fail($"No entity document {rtId}.");
    }
}
