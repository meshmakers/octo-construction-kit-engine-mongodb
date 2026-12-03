using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

using MongoDB.Bson;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     The count-only form (take 0) of an indirect association navigation (<c>includeIndirect: true</c>):
///     the asset repository asks for it when a connection selects <c>totalCount</c> and/or <c>pageInfo</c> alone. It
///     returns the same total as the item query, no target, and reduces every matched target to its id inside the
///     lookup, so no target document is carried through the group or returned. Mongo rejects
///     <c>$slice: [x, skip, 0]</c>, which take 0 used to run into.
/// </summary>
[Collection(SampleRtModelDataCollection.Name)]
public class IndirectAssociationCountOnlyTests(SampleRtModelDataFixture fixture)
{
    private static readonly OctoObjectId SalzburgRtId = OctoObjectId.Parse(KnownRtIds.SalzburgStateOrProvince);
    private static readonly OctoObjectId TirolRtId = OctoObjectId.Parse("68fded922b85e5d74c05a560");

    // A municipality of a district below Salzburg (testData/sampleRtModel.yaml).
    private const string FilteredOutMunicipality = "Fusch";

    public static TheoryData<string> OptionShapes => ["Plain", "Sorted", "FieldFilter", "IncludeArchived"];

    [Theory]
    [MemberData(nameof(OptionShapes))]
    public async Task CountOnly_EqualsTheTotalOfTheItemQuery_AndReturnsNoTarget(string shape)
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var unpaged = await RunAsync(repository, session, Options(shape), null, null);
        var countOnly = await RunAsync(repository, session, Options(shape), null, 0);
        var countOnlyWithSkip = await RunAsync(repository, session, Options(shape), 1, 0);
        var plainCountOnly = await RunAsync(repository, session, Options("Plain"), null, 0);

        await session.CommitTransactionAsync();

        Assert.Equal(2, unpaged.Count);
        foreach (var origin in new[] { SalzburgRtId, TirolRtId })
        {
            var items = unpaged.Single(r => r.Key.RtId == origin).Value;
            Assert.Equal(items.TotalCount, items.Items.Count());
            foreach (var result in new[] { countOnly, countOnlyWithSkip })
            {
                var counted = result.Single(r => r.Key.RtId == origin).Value;
                Assert.Equal(items.TotalCount, counted.TotalCount);
                Assert.Empty(counted.Items);
            }
        }

        // The fixture has indirect municipalities below Salzburg; a total of 0 would prove nothing.
        var salzburgTotal = unpaged.Single(r => r.Key.RtId == SalzburgRtId).Value.TotalCount;
        Assert.True(salzburgTotal > 0);

        // The field filter leaves out one municipality below Salzburg: a count-only form that ignored the filter
        // would report the plain total.
        if (shape == "FieldFilter")
        {
            var plainSalzburgTotal = plainCountOnly.Single(r => r.Key.RtId == SalzburgRtId).Value.TotalCount;
            Assert.Equal(plainSalzburgTotal - 1, salzburgTotal);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task TakeZero_ReducesEveryTargetToItsId_InTheLookup(int? skip)
    {
        var lookupStages = await ObserveLookupStagesAsync(skip, 0);

        var last = lookupStages[^1];
        Assert.Equal(new BsonDocument("$project", new BsonDocument("_id", 1)), last);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, 2)]
    public async Task OtherTakes_KeepTheTargetDocuments(int? skip, int? take)
    {
        var lookupStages = await ObserveLookupStagesAsync(skip, take);

        Assert.DoesNotContain(lookupStages, s => s.Contains("$project"));
    }

    [Fact]
    public async Task SkipWithoutTake_IsRefusedOnTheItemPath_ButNotInTheCountOnlyForm()
    {
        // The documented difference (docs/runtime-query-guard.md of the asset repository): the item
        // path needs 'first' with 'after', the count-only form answers the total whatever the paging arguments say.
        var repository = fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(repository, session, RtEntityQueryOptions.Create(), 1,
            null));
        var countOnly = await RunAsync(repository, session, RtEntityQueryOptions.Create(), 1, 0);

        await session.CommitTransactionAsync();

        Assert.All(countOnly, r => Assert.Empty(r.Value.Items));
    }

    private async Task<IReadOnlyList<BsonDocument>> ObserveLookupStagesAsync(int? skip, int? take)
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var observed = new List<IReadOnlyList<BsonDocument>>();
        var query = await repository.CreateIndirectRtAssociationTargetsQueryAsync(session, [SalzburgRtId],
            TestCkIds.RtCkStateOrProvinceTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            TestCkIds.RtCkMunicipalityTypeId, Options("Sorted"));
        query.LookupPipelineObserver = observed.Add;

        await query.ExecuteQuery(session, skip, take);

        await session.CommitTransactionAsync();

        return Assert.Single(observed);
    }

    private static Task<IMultipleOriginResultSet<RtEntity>> RunAsync(Contracts.MongoDb.Repositories.ITenantRepository repository,
        IOctoSession session, RtEntityQueryOptions options, int? skip, int? take) =>
        repository.GetIndirectRtAssociationTargetsAsync(session, [SalzburgRtId, TirolRtId],
            TestCkIds.RtCkStateOrProvinceTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            TestCkIds.RtCkMunicipalityTypeId, options, skip, take);

    private static RtEntityQueryOptions Options(string shape) => shape switch
    {
        "Sorted" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending),
        "FieldFilter" => RtEntityQueryOptions.Create()
            .FieldFilter("Name", FieldFilterOperator.NotEquals, FilteredOutMunicipality),
        "IncludeArchived" => RtEntityQueryOptions.Create().Global(true),
        _ => RtEntityQueryOptions.Create()
    };
}
