using System.Globalization;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     AB#8917: the aggregation bound of the engine (<see cref="RuntimeAggregationBound" />). Six countries below one
///     continent, grouped by <c>ISOCode</c> (three distinct values). The proof that the load is bounded is the number of
///     documents the engine read (pipeline observer), never wall-clock.
/// </summary>
[Collection(AttributeSelectionCollection.Name)]
public class RuntimeAggregationBoundTests(ImportTestCkModelFixture fixture)
{
    private const int CountryCount = 6;
    private const int GroupCount = 3;

    [Fact]
    public async Task NoScope_IsUnbounded_AndTheQueryCarriesNoLimits()
    {
        var (repository, _) = await SeedAsync();
        Assert.Null(RuntimeAggregationBound.Current);

        using var session = await repository.GetSessionAsync();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, TestCkIds.RtCkCountryTypeId,
            GroupByIsoCode());

        Assert.Null(query.AggregationLimits);
        var result = await query.ExecuteQuery(session);
        Assert.Equal(CountryCount, result.TotalCount);
        Assert.Equal(GroupCount, result.FieldAggregationResult!.Count());
    }

    [Fact]
    public async Task BelowTheLimits_ResultsAreIdenticalToUnbounded()
    {
        var (repository, _) = await SeedAsync();

        var (plain, _) = await RunByTypeAsync(repository, GroupByIsoCodeWithSum(), null);
        var reports = new List<RuntimeAggregationLimitExceeded>();
        var (bounded, executed) = await RunByTypeAsync(repository, GroupByIsoCodeWithSum(),
            new RuntimeAggregationLimits(CountryCount, GroupCount, true) { OnExceeded = reports.Add });

        Assert.Empty(reports);
        Assert.Equal(plain.TotalCount, bounded.TotalCount);
        Assert.Equal(Describe(plain.FieldAggregationResult), Describe(bounded.FieldAggregationResult));
        Assert.Equal(Describe(plain.AggregationResult), Describe(bounded.AggregationResult));
        Assert.Equal(GroupCount, bounded.FieldAggregationResult!.Count());
        // The load limit is the bound + 1 and still covers every matching entity.
        Assert.Equal(CountryCount, executed.Single(e => e.Purpose == "items").DocumentCount);
    }

    [Fact]
    public async Task Enforce_MoreEntitiesThanTheLimit_IsRefused_AndLoadsAtMostLimitPlusOne()
    {
        var (repository, _) = await SeedAsync();
        const int maxEntities = 2;
        var reports = new List<RuntimeAggregationLimitExceeded>();

        var executed = new List<(string Purpose, int DocumentCount)>();
        var exception = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
            RunByTypeAsync(repository, GroupByIsoCodeWithSum(),
                new RuntimeAggregationLimits(maxEntities, null, true) { OnExceeded = reports.Add }, executed));

        Assert.Equal(RuntimeAggregationLimitKind.Entities, exception.Kind);
        Assert.Equal(maxEntities, exception.Limit);
        Assert.Contains("/Country", exception.CkTypeId, StringComparison.Ordinal);
        // More matching entities (6) than the limit (2): the engine read only limit + 1 documents.
        Assert.Equal(maxEntities + 1, executed.Single(e => e.Purpose == "items").DocumentCount);
        Assert.True(CountryCount > maxEntities + 1);
        var report = Assert.Single(reports);
        Assert.True(report.Refused);
        Assert.Equal(maxEntities + 1, report.Found);
    }

    [Fact]
    public async Task Enforce_ScalarAggregation_AboveTheEntityLimit_IsRefused()
    {
        var (repository, _) = await SeedAsync();
        var options = RtEntityQueryOptions.Create();
        options.AggregateResult().CountAttributePaths("Name");

        var exception = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
            RunByTypeAsync(repository, options, new RuntimeAggregationLimits(1, null, true)));
        Assert.Equal(RuntimeAggregationLimitKind.Entities, exception.Kind);
    }

    [Fact]
    public async Task Warn_MoreEntitiesThanTheLimit_RunsUnchanged_AndIsReported()
    {
        var (repository, _) = await SeedAsync();
        var (plain, _) = await RunByTypeAsync(repository, GroupByIsoCodeWithSum(), null);
        var reports = new List<RuntimeAggregationLimitExceeded>();

        var (warned, executed) = await RunByTypeAsync(repository, GroupByIsoCodeWithSum(),
            new RuntimeAggregationLimits(2, null, false) { OnExceeded = reports.Add });

        Assert.Equal(Describe(plain.FieldAggregationResult), Describe(warned.FieldAggregationResult));
        Assert.Equal(CountryCount, executed.Single(e => e.Purpose == "items").DocumentCount);
        var report = Assert.Single(reports);
        Assert.False(report.Refused);
        Assert.Equal(RuntimeAggregationLimitKind.Entities, report.Kind);
        Assert.Equal(CountryCount, report.Found);
    }

    [Fact]
    public async Task Enforce_MoreGroupsThanTheLimit_IsRefused_Warn_IsReported()
    {
        var (repository, _) = await SeedAsync();
        var reports = new List<RuntimeAggregationLimitExceeded>();

        var exception = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
            RunByTypeAsync(repository, GroupByIsoCode(),
                new RuntimeAggregationLimits(null, GroupCount - 1, true) { OnExceeded = reports.Add }));
        Assert.Equal(RuntimeAggregationLimitKind.Groups, exception.Kind);
        Assert.Equal(GroupCount - 1, exception.Limit);
        // Counting stops at the limit + 1: no more keys than that are held.
        Assert.Equal(GroupCount, Assert.Single(reports).Found);

        reports.Clear();
        var (warned, _) = await RunByTypeAsync(repository, GroupByIsoCode(),
            new RuntimeAggregationLimits(null, GroupCount - 1, false) { OnExceeded = reports.Add });
        Assert.Equal(GroupCount, warned.FieldAggregationResult!.Count());
        Assert.False(Assert.Single(reports).Refused);
    }

    [Fact]
    public async Task AssociationConnection_Aggregation_IsBounded_LoadsAtMostLimitPlusOne_AndUnchangedBelowTheLimit()
    {
        var (repository, continentRtId) = await SeedAsync();

        var plain = await RunAssociationAsync(repository, continentRtId, null);
        var below = await RunAssociationAsync(repository, continentRtId,
            new RuntimeAggregationLimits(CountryCount, GroupCount, true));
        Assert.Equal(Describe(plain.FieldAggregationResult), Describe(below.FieldAggregationResult));
        Assert.Equal(plain.TotalCount, below.TotalCount);
        Assert.Equal(GroupCount, below.FieldAggregationResult!.Count());

        // The unpaged navigation loads at most limit + 1 targets per origin ($limit in its target sub-pipeline):
        // with 6 countries and a limit of 2 the bound sees 3 loaded entities, not 6.
        const int maxEntities = 2;
        var reports = new List<RuntimeAggregationLimitExceeded>();
        var entities = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
            RunAssociationAsync(repository, continentRtId,
                new RuntimeAggregationLimits(maxEntities, null, true) { OnExceeded = reports.Add }));
        Assert.Equal(RuntimeAggregationLimitKind.Entities, entities.Kind);
        Assert.Contains("/Country", entities.CkTypeId, StringComparison.Ordinal);
        Assert.True(CountryCount > maxEntities + 1);
        Assert.Equal(maxEntities + 1, Assert.Single(reports).Found);

        // Warn loads everything and reports the real number.
        reports.Clear();
        var warned = await RunAssociationAsync(repository, continentRtId,
            new RuntimeAggregationLimits(maxEntities, null, false) { OnExceeded = reports.Add });
        Assert.Equal(Describe(plain.FieldAggregationResult), Describe(warned.FieldAggregationResult));
        Assert.Equal(CountryCount, Assert.Single(reports).Found);

        var groups = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
            RunAssociationAsync(repository, continentRtId, new RuntimeAggregationLimits(null, GroupCount - 1, true)));
        Assert.Equal(RuntimeAggregationLimitKind.Groups, groups.Kind);
    }

    [Fact]
    public async Task ReadGuard_IsTheFallback_OfEngineDirectCallers()
    {
        var (repository, _) = await SeedAsync();
        using var probe = new ReadGuardProbe(new RuntimeReadGuardOptions
        {
            Mode = nameof(RuntimeReadGuardMode.Enforce),
            MaxResultTake = 2,
            MaxGroups = 5
        }, repository);

        using var session = await repository.GetSessionAsync();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, TestCkIds.RtCkCountryTypeId,
            GroupByIsoCode());
        Assert.Equal(2, query.AggregationLimits!.MaxEntities);
        Assert.Equal(5, query.AggregationLimits.MaxGroups);
        Assert.True(query.AggregationLimits.Enforce);
        await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() => query.ExecuteQuery(session));
        Assert.Equal(1, probe.WarningCount);

        // A caller's scope wins over the guard; Off returns no bound.
        using (RuntimeAggregationBound.Use(new RuntimeAggregationLimits(100, 100, false)))
        {
            var scoped = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
                TestCkIds.RtCkCountryTypeId, GroupByIsoCode());
            Assert.Equal(100, scoped.AggregationLimits!.MaxEntities);
        }

        using var off = new ReadGuardProbe(new RuntimeReadGuardOptions { Mode = nameof(RuntimeReadGuardMode.Off) },
            repository);
        var unbounded = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
            TestCkIds.RtCkCountryTypeId, GroupByIsoCode());
        Assert.Null(unbounded.AggregationLimits);
    }

    [Fact]
    public async Task Scope_DoesNotLeakBetweenParallelFlows_AndChildTasksInheritTheirOwn()
    {
        var (repository, _) = await SeedAsync();
        var inside = 0;
        var bothInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(int? Own, int? Child)> FlowAsync(int limit)
        {
            using (RuntimeAggregationBound.Use(new RuntimeAggregationLimits(limit, limit, true)))
            {
                // Both flows hold their scope at the same time before they build their queries.
                if (Interlocked.Increment(ref inside) == 2)
                {
                    bothInside.SetResult();
                }

                await bothInside.Task.WaitAsync(TimeSpan.FromSeconds(30));
                using var session = await repository.GetSessionAsync();
                var own = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session,
                    TestCkIds.RtCkCountryTypeId, GroupByIsoCode());
                var child = await Task.Run(async () =>
                {
                    using var childSession = await repository.GetSessionAsync();
                    return await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(childSession,
                        TestCkIds.RtCkCountryTypeId, GroupByIsoCode());
                });
                return (own.AggregationLimits?.MaxEntities, child.AggregationLimits?.MaxEntities);
            }
        }

        var results = await Task.WhenAll(Task.Run(() => FlowAsync(11)), Task.Run(() => FlowAsync(22)));

        Assert.Equal((11, 11), results[0]);
        Assert.Equal((22, 22), results[1]);
        Assert.Null(RuntimeAggregationBound.Current);
    }

    /// <summary>
    ///     AB#11308, abuse case (Tyr, #345, (a)): a host with a read guard and no <c>MaxResultTake</c> bounds every
    ///     aggregation by the default of 10000 entities. Exactly 10000 runs unchanged in both modes; 10001 is refused in
    ///     Enforce and runs unchanged but reported (event 41006) in Warn, for a scalar and a grouping aggregation.
    /// </summary>
    [Fact]
    public async Task DefaultBound_ScalarAndGrouping_InsideAndAboveTenThousand_BothModes()
    {
        const int bound = RuntimeReadGuardOptions.DefaultMaxAggregationEntities;
        var (repository, continentRtId) = await SeedManyAsync(bound);
        var shapes = new (string Name, Func<RtEntityQueryOptions> Options)[]
        {
            ("scalar", ScalarCount), ("grouping", GroupByIsoCode)
        };

        foreach (var mode in new[] { RuntimeReadGuardMode.Warn, RuntimeReadGuardMode.Enforce })
        {
            using var probe = new ReadGuardProbe(new RuntimeReadGuardOptions { Mode = mode.ToString() }, repository);
            foreach (var (name, options) in shapes)
            {
                var (limits, result) = await RunGuardedAsync(repository, options());
                Assert.Equal(bound, limits!.MaxEntities);
                Assert.Equal(mode == RuntimeReadGuardMode.Enforce, limits.Enforce);
                Assert.Equal(bound, Counted(name, result));
            }

            Assert.Empty(probe.WarningsOf(RuntimeReadGuardEvents.AggregationAboveLimit));
        }

        await InsertCountriesAsync(repository, continentRtId, bound, 1);

        foreach (var mode in new[] { RuntimeReadGuardMode.Warn, RuntimeReadGuardMode.Enforce })
        {
            using var probe = new ReadGuardProbe(new RuntimeReadGuardOptions { Mode = mode.ToString() }, repository);
            foreach (var (name, options) in shapes)
            {
                if (mode == RuntimeReadGuardMode.Enforce)
                {
                    var refused = await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
                        RunGuardedAsync(repository, options()));
                    Assert.Equal(RuntimeAggregationLimitKind.Entities, refused.Kind);
                    Assert.Equal(bound, refused.Limit);
                }
                else
                {
                    var (_, result) = await RunGuardedAsync(repository, options());
                    Assert.Equal(bound + 1, Counted(name, result));
                }
            }

            var warnings = probe.WarningsOf(RuntimeReadGuardEvents.AggregationAboveLimit);
            Assert.Equal(shapes.Length, warnings.Count);
            Assert.All(warnings, w =>
            {
                Assert.Equal(bound, Convert.ToInt32(w["Limit"], CultureInfo.InvariantCulture));
                Assert.Equal(mode == RuntimeReadGuardMode.Enforce, w["Refused"]);
            });
        }
    }

    /// <summary>
    ///     An aggregation has no take, but its own bound: within it the read is not reported as unbounded, although it
    ///     loads more entities than <c>MaxTake</c>. Above it the aggregation reports its own signal, and in Warn the read
    ///     is still reported as unbounded.
    /// </summary>
    [Theory]
    [InlineData(RuntimeReadGuardMode.Warn, false)]
    [InlineData(RuntimeReadGuardMode.Warn, true)]
    [InlineData(RuntimeReadGuardMode.Enforce, false)]
    [InlineData(RuntimeReadGuardMode.Enforce, true)]
    public async Task ReadGuard_AggregationWithinItsBound_IsNoUnboundedRead_AboveItIsReported(
        RuntimeReadGuardMode mode, bool grouping)
    {
        var (repository, _) = await SeedAsync();
        Func<RtEntityQueryOptions> aggregation = grouping ? GroupByIsoCode : ScalarCount;

        // Exactly at both bounds.
        using (var within = Probe(CountryCount, GroupCount))
        {
            await ReadGraphAsync(aggregation());

            Assert.Equal(0, within.WarningCount);
            Assert.Equal(0, within.UnboundedReads());
        }

        await AssertAboveAsync(CountryCount - 1, GroupCount);
        if (grouping)
        {
            await AssertAboveAsync(CountryCount, GroupCount - 1);
        }

        // Positive control: the same read without an aggregation is unbounded.
        using var control = Probe(CountryCount, GroupCount);
        await ReadGraphAsync(RtEntityQueryOptions.Create());
        Assert.Single(control.UnboundedWarnings);
        Assert.Equal(1, control.UnboundedReads());

        async Task AssertAboveAsync(int maxEntities, int maxGroups)
        {
            using var above = Probe(maxEntities, maxGroups);
            if (mode == RuntimeReadGuardMode.Enforce)
            {
                await Assert.ThrowsAsync<RuntimeAggregationLimitExceededException>(() =>
                    ReadGraphAsync(aggregation()));
            }
            else
            {
                await ReadGraphAsync(aggregation());
            }

            Assert.Single(above.WarningsOf(RuntimeReadGuardEvents.AggregationAboveLimit));
            var unbounded = mode == RuntimeReadGuardMode.Warn ? 1 : 0;
            Assert.Equal(unbounded, above.UnboundedWarnings.Count);
            Assert.Equal(unbounded, above.UnboundedReads());
        }

        ReadGuardProbe Probe(int maxEntities, int maxGroups) => new(new RuntimeReadGuardOptions
        {
            Mode = mode.ToString(), MaxTake = 2, MaxResultTake = maxEntities, MaxGroups = maxGroups
        }, repository);

        async Task ReadGraphAsync(RtEntityQueryOptions options)
        {
            using var session = await repository.GetSessionAsync();
            await repository.GetRtEntitiesGraphByTypeAsync(session, TestCkIds.RtCkCountryTypeId, options, []);
        }
    }

    [Fact]
    public async Task ReadGuard_AggregationWithoutAnEntityBound_IsStillAnUnboundedRead()
    {
        var (repository, _) = await SeedAsync();
        using var probe = new ReadGuardProbe(new RuntimeReadGuardOptions
        {
            Mode = nameof(RuntimeReadGuardMode.Warn), MaxTake = 2
        }, repository);
        using var scope = RuntimeAggregationBound.Use(new RuntimeAggregationLimits(null, GroupCount, false));
        using var session = await repository.GetSessionAsync();

        await repository.GetRtEntitiesGraphByTypeAsync(session, TestCkIds.RtCkCountryTypeId, GroupByIsoCode(), []);

        Assert.Single(probe.UnboundedWarnings);
    }

    private static RtEntityQueryOptions ScalarCount()
    {
        var options = RtEntityQueryOptions.Create();
        options.AggregateResult().CountAttributePaths("Name");
        return options;
    }

    private static long Counted(string shape, IResultSet<RtEntity> result) => shape == "scalar"
        ? Convert.ToInt64(result.AggregationResult!.Count, CultureInfo.InvariantCulture)
        : result.FieldAggregationResult!.Sum(g => Convert.ToInt64(g.Count, CultureInfo.InvariantCulture));

    private static async Task<(RuntimeAggregationLimits? Limits, IResultSet<RtEntity> Result)> RunGuardedAsync(
        TenantRepository repository, RtEntityQueryOptions options)
    {
        using var session = await repository.GetSessionAsync();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, TestCkIds.RtCkCountryTypeId,
            options);
        return (query.AggregationLimits, await query.ExecuteQuery(session));
    }

    private async Task<(TenantRepository Repository, OctoObjectId ContinentRtId)> SeedManyAsync(int count)
    {
        await fixture.ClearCollectionAsync();
        var repository = (TenantRepository)fixture.GetSystemContext().GetTenantRepository();
        var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        continent.RtId = OctoObjectId.GenerateNewId();
        continent.Name = "Default bound continent";
        await ApplyAsync(repository, continent, null);
        await InsertCountriesAsync(repository, continent.RtId, 0, count);
        return (repository, continent.RtId);
    }

    // A country needs its continent (ParentChild, multiplicity One).
    private static async Task InsertCountriesAsync(TenantRepository repository, OctoObjectId continentRtId, int first,
        int count)
    {
        const int batch = 1000;
        for (var start = first; start < first + count; start += batch)
        {
            var updates = new List<IEntityUpdateInfo<RtEntity>>();
            var edges = new List<AssociationUpdateInfo>();
            for (var i = start; i < Math.Min(start + batch, first + count); i++)
            {
                var country = await repository.CreateTransientRtEntityAsync<RtCountry>();
                country.RtId = OctoObjectId.GenerateNewId();
                country.Name = $"Country-{i:D5}";
                country.ISOCode = "C" + (i % GroupCount).ToString(CultureInfo.InvariantCulture);
                updates.Add(EntityUpdateInfo<RtEntity>.CreateInsert(country));
                edges.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(TestCkIds.RtCkCountryTypeId, country.RtId),
                    new RtEntityId(TestCkIds.RtCkContinentTypeId, continentRtId), SystemCkIds.RtCkParentChildRoleId));
            }

            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            var operationResult = new OperationResult();
            await repository.ApplyChangesAsync(session, updates, edges, operationResult);
            await session.CommitTransactionAsync();
            Assert.False(operationResult.HasErrors);
        }
    }

    private static RtEntityQueryOptions GroupByIsoCode()
    {
        var options = RtEntityQueryOptions.Create();
        options.AggregateFieldGroupBy("ISOCode").CountAttributePaths("Name");
        return options;
    }

    private static RtEntityQueryOptions GroupByIsoCodeWithSum()
    {
        var options = GroupByIsoCode();
        options.AggregateResult().CountAttributePaths("Name");
        return options;
    }

    private static async Task<(IResultSet<RtEntity> Result, List<(string Purpose, int DocumentCount)> Executed)>
        RunByTypeAsync(TenantRepository repository, RtEntityQueryOptions options, RuntimeAggregationLimits? limits,
            List<(string Purpose, int DocumentCount)>? executed = null)
    {
        executed ??= [];
        var observed = executed;
        using var scope = RuntimeAggregationBound.Use(limits);
        using var session = await repository.GetSessionAsync();
        var query = await repository.CreateRtEntitiesByTypeQueryAsync<RtEntity>(session, TestCkIds.RtCkCountryTypeId,
            options);
        query.PipelineObserver = e => observed.Add((e.Purpose, e.DocumentCount));
        var result = await query.ExecuteQuery(session);
        return (result, observed);
    }

    private static async Task<IResultSet<RtEntity>> RunAssociationAsync(TenantRepository repository,
        OctoObjectId continentRtId, RuntimeAggregationLimits? limits)
    {
        using var scope = RuntimeAggregationBound.Use(limits);
        using var session = await repository.GetSessionAsync();
        var query = await repository.CreateRtAssociationTargetsQueryAsync<RtEntity>(session, [continentRtId],
            TestCkIds.RtCkContinentTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null,
            [TestCkIds.RtCkCountryTypeId], GroupByIsoCode());
        return (await query.ExecuteQuery(session, null, null)).Single().Value;
    }

    private async Task<(TenantRepository Repository, OctoObjectId ContinentRtId)> SeedAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        continent.RtId = OctoObjectId.GenerateNewId();
        continent.Name = "Aggregation bound continent";
        await ApplyAsync(repository, continent, null);

        for (var i = 0; i < CountryCount; i++)
        {
            var country = await repository.CreateTransientRtEntityAsync<RtCountry>();
            country.RtId = OctoObjectId.GenerateNewId();
            country.Name = $"Country-{i:D2}";
            country.ISOCode = "C" + (i % GroupCount).ToString(CultureInfo.InvariantCulture);
            await ApplyAsync(repository, country, AssociationUpdateInfo.CreateInsert(
                new RtEntityId(TestCkIds.RtCkCountryTypeId, country.RtId),
                new RtEntityId(TestCkIds.RtCkContinentTypeId, continent.RtId),
                SystemCkIds.RtCkParentChildRoleId));
        }

        return ((TenantRepository)repository, continent.RtId);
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

    private static string Describe(AggregationResult? result) =>
        result == null
            ? "<none>"
            : "count=" + result.Count.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(";",
                result.CountStatistics.Select(s => s.AttributePath + "=" +
                                                   Convert.ToString(s.Value, CultureInfo.InvariantCulture)));

    private static string Describe(IEnumerable<FieldAggregationResult>? results) =>
        results == null
            ? "<none>"
            : string.Join(" || ", results.Select(r =>
                string.Join(",", r.Keys.Select(k => Convert.ToString(k, CultureInfo.InvariantCulture))) + ":" +
                Describe((AggregationResult)r)));
}
