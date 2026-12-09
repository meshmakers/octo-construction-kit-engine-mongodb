using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     Indexes that cannot be listed are unknown, not missing: outside a transaction the text search runs as asked and
///     the server decides (a refusal for want of a text index is answered unfiltered); inside a transaction, where no
///     read can be repeated, the text search is dropped with a warning that says the indexes could not be read.
/// </summary>
public partial class RtTypeQueryTextSearchTests
{
    [Fact]
    public async Task TextSearch_IndexesUnreadable_RunsTheTextSearch()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
            await WithCommittedContinentsAsync(repository, async session =>
            {
                CollectionIndexCache.RememberFailure(RawCollection(repository, TestCkIds.RtCkContinentTypeId));

                var result = await repository.GetRtEntitiesByTypeAsync(session, TestCkIds.RtCkContinentTypeId,
                    RtEntityQueryOptions.Create().TextSearch(SearchWord));

                Assert.Equal(MatchingNamesBestFirst, NamesOf(result.Items));
                Assert.Equal(MatchingNamesBestFirst.Length, result.TotalCount);
            }));
    }

    [Fact]
    public async Task TextSearch_IndexesUnreadable_WithoutTextIndex_KeepsTheUnfilteredResultThroughTheServer()
    {
        var systemContext = fixture.GetSystemContext();
        if (!fixture.GetService<ICkCacheService>().IsTenantLoaded(systemContext.TenantId))
        {
            await systemContext.LoadCacheForTenantAsync();
        }

        var repository = (TenantRepository)systemContext.GetTenantRepository();
        var collection = RawCollection(repository, TestCkIds.RtCkContinentTypeId);
        try
        {
            await WithCommittedContinentsAsync(repository, async session =>
            {
                CollectionIndexCache.RememberFailure(collection);
                var logs = new CapturingLoggerProvider();
                TextSearchIndexCheck.ForgetWarnings();

                var result = await CreateTextSearchQuery(repository, logs.CreateLogger("test")).ExecuteQuery(session);

                var returnedNames = NamesOf(result.Items);
                Assert.All(MatchingNamesBestFirst.Concat(NonMatchingNames),
                    seededName => Assert.Contains(seededName, returnedNames));
                var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
                Assert.Contains("has no text index", warning.Message);
            });
        }
        finally
        {
            CollectionIndexCache.Invalidate(collection);
        }
    }

    [Fact]
    public async Task TextSearch_IndexesUnreadableInATransaction_KeepsTheUnfilteredResult_AndSaysWhy()
    {
        await WithTextIndexAsync(TestCkIds.RtCkContinentTypeId, async repository =>
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await SeedContinentsAsync(repository, session);
            CollectionIndexCache.RememberFailure(RawCollection(repository, TestCkIds.RtCkContinentTypeId));
            var logs = new CapturingLoggerProvider();
            TextSearchIndexCheck.ForgetWarnings();

            var result = await CreateTextSearchQuery(repository, logs.CreateLogger("test")).ExecuteQuery(session);

            var returnedNames = NamesOf(result.Items);
            Assert.All(MatchingNamesBestFirst.Concat(NonMatchingNames),
                seededName => Assert.Contains(seededName, returnedNames));
            var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
            Assert.Contains("could not be read", warning.Message);
            await session.AbortTransactionAsync();
        });
    }

    private async Task WithCommittedContinentsAsync(TenantRepository repository, Func<IOctoSession, Task> test)
    {
        using var session = await repository.GetSessionAsync();
        var seededRtIds = await SeedCommittedContinentsAsync(repository, session);
        try
        {
            await test(session);
        }
        finally
        {
            var seededIds = seededRtIds.Select(rtId => rtId.ToObjectId()).ToList();
            await RawCollection(repository, TestCkIds.RtCkContinentTypeId).DeleteManyAsync(
                Builders<BsonDocument>.Filter.In("_id", seededIds), TestContext.Current.CancellationToken);
        }
    }
}
