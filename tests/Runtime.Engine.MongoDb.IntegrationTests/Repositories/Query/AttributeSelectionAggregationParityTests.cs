using System.Globalization;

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
///     AB#8902 AC4 for aggregations: a result aggregation and a field aggregation (group by) over attributes that are
///     <b>not</b> selected return the same aggregate values, entities, order and totalCount as the same query without
///     a selection. The measuring points of the sample model are queried with the selection <c>Name</c>; the
///     aggregations read <c>CounterReading</c> and group by <c>CounterNumber</c>, which the selection does not name.
///     The pipelines are the same plus one trailing exclusion (AC7).
/// </summary>
[Collection(SampleRtModelDataCollection.Name)]
public class AttributeSelectionAggregationParityTests(SampleRtModelDataFixture fixture)
{
    public static TheoryData<string, int?, int?> Shapes => new()
    {
        { "Result", null, null },
        { "Result", 0, 1 },
        { "FieldGroupBy", null, null },
        { "FieldGroupBy", 0, 1 },
        { "ResultAndFieldWithFilter", null, null }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Aggregation_OverUnselectedAttributes_HasTheSameValuesAsWithoutSelection(string shape, int? skip,
        int? take)
    {
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var (plain, without) = await RunAsync(repository, session, Options(shape), skip, take);
        var (projected, with) = await RunAsync(repository, session, Options(shape).SelectAttributes("Name"), skip, take);

        await session.CommitTransactionAsync();

        // Name is selected; Tags is neither selected nor named by the query, so there is always something to exclude.
        AttributeSelectionPipelineTests.AssertSameReadsPlusTrailingExclusion(without, with, expectExclusion: true);
        AttributeSelectionPipelineTests.AssertSameEntities(plain.Items.ToList(), plain.TotalCount,
            projected.Items.ToList(), projected.TotalCount, Options(shape).SelectAttributes("Name"));

        Assert.Equal(Describe(plain.AggregationResult), Describe(projected.AggregationResult));
        Assert.Equal(Describe(plain.FieldAggregationResult), Describe(projected.FieldAggregationResult));

        // The comparison must not pass on empty aggregations: the shape aggregates real values.
        if (shape != "FieldGroupBy")
        {
            Assert.NotNull(plain.AggregationResult);
            Assert.Contains(plain.AggregationResult!.SumStatistics, s => s.Value != null);
        }

        if (shape != "Result")
        {
            Assert.NotEmpty(plain.FieldAggregationResult ?? []);
        }

        // The aggregated and grouped attributes are kept in the projected entities, the unselected Tags is not.
        Assert.All(projected.Items, e =>
        {
            Assert.True(HasAttribute(e, "CounterReading"));
            Assert.False(HasAttribute(e, "Tags"));
        });
    }

    private static bool HasAttribute(RtEntity entity, string name) =>
        entity.Attributes.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static RtEntityQueryOptions Options(string shape)
    {
        var options = RtEntityQueryOptions.Create().SortOrder("CounterNumber", SortOrders.Ascending);
        switch (shape)
        {
            case "Result":
                options.AggregateResult().CountAttributePaths("CounterReading").MinAttributePaths("CounterReading")
                    .MaxAttributePaths("CounterReading").AvgAttributePaths("CounterReading")
                    .SumAttributePaths("CounterReading");
                break;
            case "FieldGroupBy":
                options.AggregateFieldGroupBy("CounterNumber").SumAttributePaths("CounterReading")
                    .MaxAttributePaths("CounterReading");
                break;
            case "ResultAndFieldWithFilter":
                options.FieldFilter("CounterReading", FieldFilterOperator.GreaterThan, 14000);
                options.AggregateResult().SumAttributePaths("CounterReading").AvgAttributePaths("CounterReading");
                options.AggregateFieldGroupBy("CounterNumber").CountAttributePaths("CounterReading");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        return options;
    }

    private static async Task<(IResultSet<RtEntity> Result, List<(string Purpose, IReadOnlyList<BsonDocument> Stages,
            int DocumentCount)> Executed)>
        RunAsync(TenantRepository repository, IOctoSession session, RtEntityQueryOptions options, int? skip, int? take)
    {
        var executed = new List<(string, IReadOnlyList<BsonDocument>, int)>();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkMeasuringPointTypeId, options);
        query.PipelineObserver = e => executed.Add((e.Purpose, e.Stages, e.DocumentCount));
        var result = await query.ExecuteQuery(session, skip, take);
        return (result, executed);
    }

    private static string Describe(AggregationResult? result) =>
        result == null
            ? "<none>"
            : string.Join("|", "count=" + result.Count.ToString(CultureInfo.InvariantCulture),
                Describe("count", result.CountStatistics), Describe("min", result.MinStatistics),
                Describe("max", result.MaxStatistics), Describe("avg", result.AvgStatistics),
                Describe("sum", result.SumStatistics));

    private static string Describe(IEnumerable<FieldAggregationResult>? results) =>
        results == null
            ? "<none>"
            : string.Join(" || ", results.Select(r =>
                string.Join(",", r.GroupByAttributePaths) + "=" +
                string.Join(",", r.Keys.Select(k => Convert.ToString(k, CultureInfo.InvariantCulture))) + ":" +
                Describe((AggregationResult)r)));

    private static string Describe(string kind, IEnumerable<StatisticsResult> statistics) =>
        kind + "[" + string.Join(";", statistics.Select(s =>
            s.AttributePath + "=" + Convert.ToString(s.Value, CultureInfo.InvariantCulture))) + "]";
}
