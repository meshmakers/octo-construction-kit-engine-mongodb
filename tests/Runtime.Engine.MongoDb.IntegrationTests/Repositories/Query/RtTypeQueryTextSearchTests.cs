using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     A runtime-entity query by CK type with a text search filters by the text search when the collection of the type
///     has a text index: only matching entities, best match first, and a total count that equals their number, paged or
///     not. Without a text index the query returns what it returned before (unfiltered) and logs a warning. A text search
///     together with a near filter is refused with a coded error. The data is written in the transaction of the test and
///     never committed.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public partial class RtTypeQueryTextSearchTests(ImportTestCkModelFixture fixture)
{
    private const string SearchWord = "Zorblax";
    private const string TextIndexName = "rt_text_search_test";

    private static readonly string[] MatchingNamesBestFirst =
        ["Zorblax", "Zorblax Plain", "Zorblax Plain Lowland", "Zorblax Plain Lowland Coast"];

    private static readonly string[] NonMatchingNames = ["Quiet Plain", "Northern Lowland"];

    [Fact]
    public async Task TextSearch_Unpaged_ReturnsOnlyMatches_BestMatchFirst()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);

            var result = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord));

            Assert.Equal(MatchingNamesBestFirst, NamesOf(result.Items));
            Assert.Equal(MatchingNamesBestFirst.Length, result.TotalCount);
            await session.AbortTransactionAsync();
        });
    }

    [Fact]
    public async Task TextSearch_Paged_PageAndTotalCountAgree()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);
            var options = RtEntityQueryOptions.Create().TextSearch(SearchWord);

            var secondPage = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                options, 1, 2, true);
            var countOnly = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord), 0, 0, true);
            var counted = await repository.CountRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord));

            Assert.Equal(MatchingNamesBestFirst.Skip(1).Take(2), NamesOf(secondPage.Items));
            Assert.Equal(MatchingNamesBestFirst.Length, secondPage.TotalCount);
            Assert.Empty(countOnly.Items);
            Assert.Equal(MatchingNamesBestFirst.Length, countOnly.TotalCount);
            Assert.Equal(MatchingNamesBestFirst.Length, counted);
            await session.AbortTransactionAsync();
        });
    }

    [Fact]
    public async Task TextSearch_WithFieldFilter_ReturnsMatchesOfBoth()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);
            var options = RtEntityQueryOptions.Create().TextSearch(SearchWord)
                .FieldFilter("Name", FieldFilterOperator.Like, "*Lowland*");

            var unpaged = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId, options);
            var firstPage = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord)
                    .FieldFilter("Name", FieldFilterOperator.Like, "*Lowland*"), 0, 1, true);

            string[] expectedNames = ["Zorblax Plain Lowland", "Zorblax Plain Lowland Coast"];
            Assert.Equal(expectedNames, NamesOf(unpaged.Items));
            Assert.Equal(expectedNames.Length, unpaged.TotalCount);
            Assert.Equal(expectedNames.Take(1), NamesOf(firstPage.Items));
            Assert.Equal(expectedNames.Length, firstPage.TotalCount);
            await session.AbortTransactionAsync();
        });
    }

    [Fact]
    public async Task TextSearch_WithAttributeSearchAndSort_ReturnsMatchesOfBothInTheCallerOrder()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);

            var sortedPage = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord).AttributeSearch(["Name"], "Plain")
                    .SortOrder("Name", SortOrders.Descending), 0, 10, true);
            var sortedUnpaged = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord).AttributeSearch(["Name"], "Plain")
                    .SortOrder("Name", SortOrders.Descending));

            string[] expectedNames = ["Zorblax Plain Lowland Coast", "Zorblax Plain Lowland", "Zorblax Plain"];
            Assert.Equal(expectedNames, NamesOf(sortedPage.Items));
            Assert.Equal(expectedNames.Length, sortedPage.TotalCount);
            Assert.Equal(expectedNames, NamesOf(sortedUnpaged.Items));
            await session.AbortTransactionAsync();
        });
    }

    [Fact]
    public async Task TextSearch_GraphQueryWithEnrichment_KeepsBestMatchFirst()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);
            var options = RtEntityQueryOptions.Create().TextSearch(SearchWord)
                .UseNavigationFilterMode(NavigationFilterMode.Include);

            var page = await repository.GetRtEntitiesGraphByTypeAsync(session,
                TestCkIds.RtCkContinentTypeId, options, [CreateChildrenNavigationPair()], 0, 10, true);

            Assert.Equal(MatchingNamesBestFirst, NamesOf(page.Items));
            Assert.Equal(MatchingNamesBestFirst.Length, page.TotalCount);
            await session.AbortTransactionAsync();
        });
    }

    private async Task WithTextIndexAsync(RtCkId<CkTypeId> ckTypeId, Func<TenantRepository, Task> test)
    {
        var systemContext = fixture.GetSystemContext();
        if (!fixture.GetService<ICkCacheService>().IsTenantLoaded(systemContext.TenantId))
        {
            await systemContext.LoadCacheForTenantAsync();
        }

        var repository = (TenantRepository)systemContext.GetTenantRepository();
        var collection = RawCollection(repository, ckTypeId);
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                new BsonDocument("attributes.name", "text"), new CreateIndexOptions { Name = TextIndexName }),
            cancellationToken: TestContext.Current.CancellationToken);
        CollectionIndexCache.Invalidate(collection);
        try
        {
            await test(repository);
        }
        finally
        {
            await collection.Indexes.DropOneAsync(TextIndexName, TestContext.Current.CancellationToken);
            CollectionIndexCache.Invalidate(collection);
        }
    }

    private IMongoCollection<BsonDocument> RawCollection(TenantRepository repository, RtCkId<CkTypeId> ckTypeId)
    {
        var ckTypeGraph = fixture.GetService<ICkCacheService>()
            .GetRtCkType(fixture.GetSystemContext().TenantId, ckTypeId);
        var typedCollection = repository.DataSource.GetRtDatabaseCollection<RtEntity>(ckTypeGraph)
            .GetMongoCollection();
        return typedCollection.Database.GetCollection<BsonDocument>(typedCollection.CollectionNamespace.CollectionName);
    }

    private static async Task SeedContinentsAsync(ITenantRepository repository, IOctoSession session)
    {
        var continents = new List<RtEntity>();
        foreach (var name in MatchingNamesBestFirst.Reverse().Concat(NonMatchingNames))
        {
            var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
            continent.RtId = OctoObjectId.GenerateNewId();
            continent.Name = name;
            continents.Add(continent);
        }

        await repository.InsertManyRtEntityAsync(session, TestCkIds.RtCkContinentTypeId, continents);
    }

    private NavigationPair CreateChildrenNavigationPair()
    {
        var systemContext = fixture.GetSystemContext();
        var ckCacheService = fixture.GetService<ICkCacheService>();
        var continentGraph = ckCacheService.GetRtCkType(systemContext.TenantId, TestCkIds.RtCkContinentTypeId);
        var childrenAssociation = continentGraph.Associations.In.All
            .First(association => association.NavigationPropertyName == "Children");
        var childGraph = ckCacheService.GetCkType(systemContext.TenantId, childrenAssociation.TargetCkTypeId);
        var concreteTargetType = childGraph.GetAllDerivedTypes(true).First();

        return new NavigationPair(
            [
                new PathTerm("Children", PathType.Navigation),
                new PathTerm(concreteTargetType.ToRtCkId().GetTypeName(), PathType.TargetCkTypeId)
            ],
            [],
            childrenAssociation.CkRoleId.ToRtCkId(),
            GraphDirections.Inbound,
            concreteTargetType.ToRtCkId());
    }

    private static List<string> NamesOf(IEnumerable<RtEntity> entities) =>
        entities.Select(entity => entity.GetAttributeStringValue("Name")).ToList();
}
