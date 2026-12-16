using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.InterfaceQuery;

/// <summary>
///     AB#8902: the interface query (AB#7019) applies the attribute selection over the attributes of every implementer
///     (AB#10604 maps the GraphQL selection of interface fragments onto it). Every collection fetch - the page and the
///     tie completion - ends with an exclusion after its <c>$limit</c>, the window and its order stay the same, and
///     the entities carry the selected attributes plus the sort keys.
/// </summary>
[Collection(InterfaceQueryCollection.Name)]
public class InterfaceQueryAttributeSelectionTests(InterfaceQueryFixture fixture)
{
    private static readonly RtCkId<CkInterfaceId> Named = new("InterfaceQuery/Named");

    [Theory]
    [InlineData(0, 4)]
    [InlineData(2, 3)]
    [InlineData(0, 20)]
    public async Task Selection_KeepsTheWindow_AndNarrowsTheAttributes(int skip, int take)
    {
        await fixture.ResetAsync();
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        foreach (var (type, number, name, rank) in new[]
                 {
                     ("Asset", 1, "alpha", 5), ("Pump", 2, "bravo", 3), ("Sensor", 3, "alpha", 2),
                     ("Gauge", 4, "charlie", 7), ("Valve", 5, "bravo", 8), ("Vault", 6, "delta", 1)
                 })
        {
            await InterfaceQuerySeed.InsertAsync(repository, type, number, name, rank, tags: ["t" + number, "x"]);
        }

        var (full, fetchesWithout) = await QueryAsync(repository,
            RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending), skip, take);
        var (projected, fetches) = await QueryAsync(repository,
            RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending).SelectAttributes("Rank"), skip,
            take);

        // The same window in the same global order, the same total.
        Assert.Equal(InterfaceQuerySeed.Numbers(full.Items), InterfaceQuerySeed.Numbers(projected.Items));
        Assert.Equal(full.TotalCount, projected.TotalCount);
        Assert.NotEmpty(projected.Items);

        // Selected (Rank) and sort key (Name) are kept with their values; Tags is not read.
        for (var i = 0; i < full.Items.Count; i++)
        {
            Assert.Contains(full.Items[i].Attributes.Keys, k => k == "Tags");
            Assert.Equal(full.Items[i].Attributes["Rank"], projected.Items[i].Attributes["Rank"]);
            Assert.Equal(full.Items[i].Attributes["Name"], projected.Items[i].Attributes["Name"]);
            Assert.False(projected.Items[i].Attributes.ContainsKey("Tags"));
            Assert.Equal(full.Items[i].CkTypeId, projected.Items[i].CkTypeId);
            Assert.Equal(full.Items[i].RtVersion, projected.Items[i].RtVersion);
            // Every implementer has an unselected attribute (Tags): each projected row refuses a replace.
            AttributeSelectionLargeAttributeTests.AssertOnlyTheProjectionRefusesAFullWrite(full.Items[i],
                projected.Items[i]);
        }

        // AC7: the same fetches with the same stages; with a selection each one ends with exactly one more stage,
        // the exclusion, after its $limit.
        Assert.Equal(fetchesWithout.Select(f => f.Purpose).Order(), fetches.Select(f => f.Purpose).Order());
        Assert.All(fetchesWithout, f => Assert.DoesNotContain(f.Stages, s => s.Contains("$project")));
        foreach (var fetch in fetches)
        {
            Assert.Contains(fetchesWithout, f => f.Purpose == fetch.Purpose && f.Stages.Count + 1 ==
                fetch.Stages.Count && f.Stages.SequenceEqual(fetch.Stages.Take(f.Stages.Count)));
            Assert.Equal("$limit", fetch.Stages[^2].GetElement(0).Name);
            AttributeSelectionPipelineTests.AssertExclusionStage(fetch.Stages[^1]);
            Assert.Contains(fetch.Stages[^1]["$project"].AsBsonDocument.Names, n => n == "attributes.tags");
        }
    }

    private static async Task<(RtInterfaceQueryResult Result, List<(string Purpose, IReadOnlyList<BsonDocument> Stages)>
        Fetches)> QueryAsync(TenantRepository repository, RtEntityQueryOptions options, int skip, int take)
    {
        var fetches = new List<(string, IReadOnlyList<BsonDocument>)>();
        repository.InterfacePipelineObserver = (purpose, stages) =>
        {
            lock (fetches)
            {
                fetches.Add((purpose, stages));
            }
        };
        try
        {
            using var session = await repository.GetSessionAsync();
            var result = await repository.GetRtEntitiesByInterfaceAsync(session, Named, options, skip, take, true);
            return (result, fetches);
        }
        finally
        {
            repository.InterfacePipelineObserver = null;
        }
    }
}
