using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     A text index that another process dropped while this process still has it in its index cache: the text search
///     fails on the server, and the query answers as for a collection without a text index (unfiltered) instead of
///     failing. The data is committed, so the test removes it afterwards.
/// </summary>
public partial class RtTypeQueryTextSearchTests
{
    [Fact]
    public async Task TextSearch_TextIndexDroppedBehindTheIndexCache_KeepsTheUnfilteredResult()
    {
        var systemContext = fixture.GetSystemContext();
        if (!fixture.GetService<ICkCacheService>().IsTenantLoaded(systemContext.TenantId))
        {
            await systemContext.LoadCacheForTenantAsync();
        }

        var repository = (TenantRepository)systemContext.GetTenantRepository();
        var collection = RawCollection(repository, TestCkIds.RtCkContinentTypeId);
        var seededRtIds = new List<OctoObjectId>();
        await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                new BsonDocument("attributes.name", "text"), new CreateIndexOptions { Name = TextIndexName }),
            cancellationToken: TestContext.Current.CancellationToken);
        CollectionIndexCache.Invalidate(collection);
        try
        {
            using var session = await repository.GetSessionAsync();
            seededRtIds.AddRange(await SeedCommittedContinentsAsync(repository, session));
            await CollectionIndexCache.GetAsync(collection, TestContext.Current.CancellationToken);
            await collection.Indexes.DropOneAsync(TextIndexName, TestContext.Current.CancellationToken);

            var unpaged = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord));
            await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                    new BsonDocument("attributes.name", "text"), new CreateIndexOptions { Name = TextIndexName }),
                cancellationToken: TestContext.Current.CancellationToken);
            await CollectionIndexCache.GetAsync(collection, TestContext.Current.CancellationToken);
            await collection.Indexes.DropOneAsync(TextIndexName, TestContext.Current.CancellationToken);
            var counted = await repository.CountRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create().TextSearch(SearchWord));

            var returnedNames = NamesOf(unpaged.Items);
            Assert.All(MatchingNamesBestFirst.Concat(NonMatchingNames),
                seededName => Assert.Contains(seededName, returnedNames));
            Assert.Equal(unpaged.TotalCount, counted);
        }
        finally
        {
            var seededIds = seededRtIds.Select(rtId => rtId.ToObjectId()).ToList();
            await collection.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", seededIds),
                TestContext.Current.CancellationToken);
            var remainingIndexes = await (await collection.Indexes.ListAsync(TestContext.Current.CancellationToken))
                .ToListAsync(TestContext.Current.CancellationToken);
            if (remainingIndexes.Any(index => index["name"] == TextIndexName))
            {
                await collection.Indexes.DropOneAsync(TextIndexName, TestContext.Current.CancellationToken);
            }

            CollectionIndexCache.Invalidate(collection);
        }
    }

    private static async Task<List<OctoObjectId>> SeedCommittedContinentsAsync(TenantRepository repository,
        IOctoSession session)
    {
        var continents = new List<RtEntity>();
        foreach (var name in MatchingNamesBestFirst.Concat(NonMatchingNames))
        {
            var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
            continent.RtId = OctoObjectId.GenerateNewId();
            continent.Name = name;
            continents.Add(continent);
        }

        await repository.InsertManyRtEntityAsync(session, TestCkIds.RtCkContinentTypeId, continents);
        return continents.Select(continent => continent.RtId).ToList();
    }
}
