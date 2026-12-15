using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     The order of an indirect association navigation (<c>GetIndirectRtAssociationTargetsAsync</c>, GraphQL
///     <c>includeIndirect: true</c>): the targets of every origin are sorted by the caller's sort keys and then by rtId
///     (in the direction of the last key), or by rtId ascending without a sort, before skip/take cut the page. So the
///     same query returns the same order every time, and paging through all pages returns every target exactly once,
///     with the total of the unpaged form.
/// </summary>
[Collection(ImportTestCkModelQueryCollection.Name)]
public class IndirectAssociationPageOrderTests(ImportTestCkModelFixture fixture)
{
    // Few distinct names over many districts: most sort keys tie, so only the rtId tiebreak makes the order total.
    private const int DistinctNames = 4;
    private const int CountriesPerContinent = 2;
    private const int StatesPerCountry = 2;
    private const int DistrictsPerState = 9;

    public static TheoryData<string> SortShapes => ["None", "NameAscending", "NameDescending", "RtIdDescending"];

    public static TheoryData<string, int> PagedShapes
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (var shape in new[] { "None", "NameAscending", "NameDescending" })
            {
                foreach (var take in new[] { 1, 2, 3 })
                {
                    data.Add(shape, take);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SortShapes))]
    public async Task Unpaged_FollowsTheSortWithTheRtIdTiebreak_AndRepeatsIdentically(string shape)
    {
        var seed = await SeedAsync();

        var first = await RunAsync(seed, shape, null, null);
        var second = await RunAsync(seed, shape, null, null);

        foreach (var origin in seed.Origins)
        {
            var expected = Expected(seed, origin, shape);
            var firstIds = Ids(first, origin);
            Assert.Equal(expected, firstIds);
            Assert.Equal(expected, Ids(second, origin));
            Assert.Equal(expected.Count, first.Single(r => r.Key.RtId == origin.RtId).Value.TotalCount);
        }
    }

    [Theory]
    [MemberData(nameof(PagedShapes))]
    public async Task PagingThroughAllPages_ReturnsEveryTargetExactlyOnce_InTheUnpagedOrder(string shape, int take)
    {
        var seed = await SeedAsync();

        var unpaged = await RunAsync(seed, shape, null, null);

        foreach (var origin in seed.Origins)
        {
            var expected = Expected(seed, origin, shape);
            Assert.Equal(expected, Ids(unpaged, origin));

            var paged = new List<OctoObjectId>();
            for (var skip = 0; skip < expected.Count; skip += take)
            {
                // The first page without skip, as a connection's first page asks for it; the others with skip.
                var page = await RunAsync(seed, shape, skip == 0 ? null : skip, take);
                var originPage = page.Single(r => r.Key.RtId == origin.RtId).Value;
                Assert.Equal(expected.Count, originPage.TotalCount);
                Assert.True(originPage.Items.Count() <= take);
                paged.AddRange(originPage.Items.Select(e => e.RtId));
            }

            Assert.Equal(expected, paged);

            // A page past the end is empty and keeps the total.
            var pastTheEnd = await RunAsync(seed, shape, expected.Count, take);
            var pastTheEndPage = pastTheEnd.Single(r => r.Key.RtId == origin.RtId).Value;
            Assert.Empty(pastTheEndPage.Items);
            Assert.Equal(expected.Count, pastTheEndPage.TotalCount);
        }
    }

    [Fact]
    public async Task CountOnly_KeepsTheTotal()
    {
        var seed = await SeedAsync();

        var countOnly = await RunAsync(seed, "NameAscending", null, 0);

        foreach (var origin in seed.Origins)
        {
            var result = countOnly.Single(r => r.Key.RtId == origin.RtId).Value;
            Assert.Equal(seed.DistrictsBelow[origin].Count, result.TotalCount);
            Assert.Empty(result.Items);
        }
    }

    private static List<OctoObjectId> Ids(IMultipleOriginResultSet<RtEntity> result, RtEntityId origin) =>
        result.Single(r => r.Key.RtId == origin.RtId).Value.Items.Select(e => e.RtId).ToList();

    // MongoDB compares strings and ObjectIds by their bytes, as the ordinal comparison of the names and of the
    // fixed-length hex form of the rtIds does.
    private static List<OctoObjectId> Expected(Seed seed, RtEntityId origin, string shape)
    {
        var districts = seed.DistrictsBelow[origin];
        static int ByRtId(District a, District b) => string.CompareOrdinal(a.RtId.ToString(), b.RtId.ToString());
        Comparison<District> comparison = shape switch
        {
            "NameAscending" => (a, b) =>
            {
                var byName = string.CompareOrdinal(a.Name, b.Name);
                return byName != 0 ? byName : ByRtId(a, b);
            },
            "NameDescending" => (a, b) =>
            {
                var byName = string.CompareOrdinal(b.Name, a.Name);
                return byName != 0 ? byName : ByRtId(b, a);
            },
            "RtIdDescending" => (a, b) => ByRtId(b, a),
            _ => ByRtId
        };

        var sorted = districts.ToList();
        sorted.Sort(comparison);
        return sorted.Select(d => d.RtId).ToList();
    }

    private static RtEntityQueryOptions Options(string shape) => shape switch
    {
        "NameAscending" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending),
        "NameDescending" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Descending),
        "RtIdDescending" => RtEntityQueryOptions.Create().SortOrder("RtId", SortOrders.Descending),
        _ => RtEntityQueryOptions.Create()
    };

    private static async Task<IMultipleOriginResultSet<RtEntity>> RunAsync(Seed seed, string shape, int? skip,
        int? take)
    {
        using var session = await seed.Repository.GetSessionAsync();
        session.StartTransaction();
        var result = await seed.Repository.GetIndirectRtAssociationTargetsAsync(session,
            seed.Origins.Select(o => o.RtId), TestCkIds.RtCkContinentTypeId, SystemCkIds.RtCkParentChildRoleId,
            GraphDirections.Inbound, null, TestCkIds.RtCkDistrictTypeId, Options(shape), skip, take);
        await session.CommitTransactionAsync();
        return result;
    }

    /// <summary>
    ///     Two continents (the origins; a continent type for both keeps one origin CK type): the first with
    ///     <see cref="CountriesPerContinent" /> countries, each with <see cref="StatesPerCountry" /> states of
    ///     <see cref="DistrictsPerState" /> districts each; the second with one country, one state and three districts.
    ///     The districts are the indirect targets (three ParentChild hops below the continent).
    /// </summary>
    private async Task<Seed> SeedAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        var districtsBelow = new Dictionary<RtEntityId, List<District>>();
        var origins = new List<RtEntityId>();
        var districtNumber = 0;
        foreach (var (countries, districtsPerState) in new[]
                     { (CountriesPerContinent, DistrictsPerState), (1, 3) })
        {
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            var entities = new List<IEntityUpdateInfo<RtEntity>>();
            var associations = new List<AssociationUpdateInfo>();

            var continent = await NewAsync<RtContinent>(repository, TestCkIds.RtCkContinentTypeId, entities,
                e => e.Name = $"Order continent {origins.Count}");
            origins.Add(continent);
            var districts = new List<District>();
            districtsBelow[continent] = districts;

            for (var c = 0; c < countries; c++)
            {
                var country = await NewAsync<RtCountry>(repository, TestCkIds.RtCkCountryTypeId, entities,
                    e =>
                    {
                        e.Name = $"Order country {origins.Count}-{c}";
                        e.ISOCode = $"O{origins.Count}{c}";
                    });
                associations.Add(ParentChild(country, continent));
                for (var s = 0; s < StatesPerCountry; s++)
                {
                    var state = await NewAsync<RtStateOrProvince>(repository, TestCkIds.RtCkStateOrProvinceTypeId,
                        entities, e => e.Name = $"Order state {origins.Count}-{c}-{s}");
                    associations.Add(ParentChild(state, country));
                    for (var d = 0; d < districtsPerState; d++)
                    {
                        var name = $"District {districtNumber++ % DistinctNames}";
                        var district = await NewAsync<RtDistrict>(repository, TestCkIds.RtCkDistrictTypeId,
                            entities, e => e.Name = name);
                        associations.Add(ParentChild(district, state));
                        districts.Add(new District(district.RtId, name));
                    }
                }
            }

            var operationResult = new OperationResult();
            await repository.ApplyChangesAsync(session, entities, [.. associations], operationResult);
            await session.CommitTransactionAsync();
            Assert.False(operationResult.HasErrors, operationResult.GetMessages());
        }

        // Ties are the point of the test: every name occurs several times below the first continent.
        Assert.True(districtsBelow[origins[0]].Count >= 3 * DistinctNames);
        return new Seed(repository, origins, districtsBelow);
    }

    private static AssociationUpdateInfo ParentChild(RtEntityId child, RtEntityId parent) =>
        AssociationUpdateInfo.CreateInsert(child, parent, SystemCkIds.RtCkParentChildRoleId);

    private static async Task<RtEntityId> NewAsync<TEntity>(ITenantRepository repository, RtCkId<CkTypeId> ckTypeId,
        List<IEntityUpdateInfo<RtEntity>> entities, Action<TEntity> configure)
        where TEntity : RtEntity, new()
    {
        var entity = await repository.CreateTransientRtEntityAsync<TEntity>();
        entity.RtId = OctoObjectId.GenerateNewId();
        configure(entity);
        entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(entity));
        return new RtEntityId(ckTypeId, entity.RtId);
    }

    private sealed record District(OctoObjectId RtId, string Name);

    private sealed record Seed(
        ITenantRepository Repository,
        IReadOnlyList<RtEntityId> Origins,
        IReadOnlyDictionary<RtEntityId, List<District>> DistrictsBelow);
}
