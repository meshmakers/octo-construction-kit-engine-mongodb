using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#10501 / AB#11221: the default reader rule against real MongoDB. A non-system caller reads entities of a type
///     that no enforced data policy governs only with a role of the type's reader set (broad set, model roles, or a role
///     an AuditOnly policy grants Read); a replacement set narrows a model; enforced policies decide alone; system
///     sessions are not judged. Seed: Continent &lt;- 2 Countries &lt;- 1 StateOrProvince, no data policy.
/// </summary>
[Collection(DataPermissionCollection.Name)]
public class DefaultReaderRuleTests(DataPermissionTestFixture fixture)
{
    private static readonly RtSecurityContext RolelessClient = new RtSecurityContext
    {
        SubjectId = "client-roleless", Roles = [], PrincipalKind = RtPrincipalKind.Client
    }.WithClientId("roleless-client");

    private static readonly RtSecurityContext UnrelatedRole =
        RtSecurityContext.ForUser("user-unrelated", ["AgentSessionReporter"]);

    private static readonly RtSecurityContext TenantReader =
        RtSecurityContext.ForUser("user-reader", ["TenantReader"]);

    private static readonly RtSecurityContext ModelViewer =
        RtSecurityContext.ForUser("user-model-viewer", ["TestViewer"]);

    private static readonly RtSecurityContext Outsider =
        RtSecurityContext.ForUser("user-x", ["TestOther"]);

    private static readonly RtSecurityContext Employee1 =
        RtSecurityContext.ForUser("user-1", ["TestEmployee"]);

    private static string TestModelId => TestCkIds.RtCkContinentTypeId.ModelId;

    private static string CountryTypeId => TestCkIds.RtCkCountryTypeId.SemanticVersionedFullName;

    private static string ContinentTypeId => TestCkIds.RtCkContinentTypeId.SemanticVersionedFullName;

    private static RtDefaultReadPolicy Policy(RtDefaultReadMode mode,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? replacements = null) =>
        new(mode, RtDefaultReadPolicy.DefaultRoles,
            new Dictionary<string, IReadOnlyList<string>>(RtDefaultReadPolicy.DefaultRolesByModel)
            {
                [TestModelId] = ["TestViewer"]
            },
            replacements ?? RtDefaultReadPolicy.DefaultReplacementRolesByModel);

    private sealed record Seed(ITenantRepository Repository, OctoObjectId Continent, OctoObjectId Country1,
        OctoObjectId Country2, OctoObjectId State);

    private async Task<Seed> SeedAsync()
    {
        fixture.Resolver.Table = RtDataPolicyTable.Empty;
        fixture.Resolver.DefaultReadPolicy = RtDefaultReadPolicy.Off;
        try
        {
            return await SeedCoreAsync();
        }
        finally
        {
            // Never leave Off behind for the rest of the collection, also when the seed fails.
            fixture.Resolver.DefaultReadPolicy = null;
        }
    }

    private async Task<Seed> SeedCoreAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();

        var continent = OctoObjectId.GenerateNewId();
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var rtContinent = await repository.CreateTransientRtEntityAsync<RtContinent>();
            rtContinent.RtId = continent;
            rtContinent.Name = "Europe";
            await repository.InsertOneRtEntityAsync(session, rtContinent);
            await session.CommitTransactionAsync();
        }

        var rtCountry1 = await repository.CreateTransientRtEntityAsync<RtCountry>();
        rtCountry1.Name = "Country-AT";
        rtCountry1.ISOCode = "AT";
        var country1 = await InsertChildAsync(repository, Employee1, rtCountry1, TestCkIds.RtCkCountryTypeId,
            TestCkIds.RtCkContinentTypeId, continent);
        var rtCountry2 = await repository.CreateTransientRtEntityAsync<RtCountry>();
        rtCountry2.Name = "Country-DE";
        rtCountry2.ISOCode = "DE";
        var country2 = await InsertChildAsync(repository, null, rtCountry2, TestCkIds.RtCkCountryTypeId,
            TestCkIds.RtCkContinentTypeId, continent);
        var rtState = await repository.CreateTransientRtEntityAsync<RtStateOrProvince>();
        rtState.Name = "Salzburg";
        var state = await InsertChildAsync(repository, null, rtState, TestCkIds.RtCkStateOrProvinceTypeId,
            TestCkIds.RtCkCountryTypeId, country1);
        return new Seed(repository, continent, country1, country2, state);
    }

    private static async Task<OctoObjectId> InsertChildAsync(ITenantRepository repository,
        RtSecurityContext? creator, RtEntity entity, RtCkId<CkTypeId> ckTypeId, RtCkId<CkTypeId> parentCkTypeId,
        OctoObjectId parentRtId)
    {
        using var session = creator == null
            ? await repository.GetSessionAsync()
            : await repository.GetSessionAsync(creator);
        session.StartTransaction();
        entity.RtId = OctoObjectId.GenerateNewId();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session,
            new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(entity) },
        [
            AssociationUpdateInfo.CreateInsert(new RtEntityId(ckTypeId, entity.RtId),
                new RtEntityId(parentCkTypeId, parentRtId), SystemCkIds.RtCkParentChildRoleId)
        ], operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors);
        return entity.RtId;
    }

    private async Task<T> AsAsync<T>(Seed seed, RtSecurityContext? caller,
        Func<IOctoSession, Task<T>> read)
    {
        using var session = caller == null
            ? await seed.Repository.GetSessionAsync()
            : await seed.Repository.GetSessionAsync(caller);
        session.StartTransaction();
        var result = await read(session);
        await session.CommitTransactionAsync();
        return result;
    }

    /// <summary>Every read path of the repository, as row counts: typed, generic, by id, count, association targets, deep graph.</summary>
    private async Task<ReadCounts> ReadEverythingAsync(Seed seed, RtSecurityContext? caller)
    {
        var typed = await AsAsync(seed, caller, s =>
            seed.Repository.GetRtEntitiesByTypeAsync<RtContinent>(s, RtEntityQueryOptions.Create()));
        var generic = await AsAsync(seed, caller, s =>
            seed.Repository.GetRtEntitiesByTypeAsync(s, TestCkIds.RtCkCountryTypeId, RtEntityQueryOptions.Create()));
        var byId = await AsAsync(seed, caller, s =>
            seed.Repository.GetRtEntitiesByIdAsync(s, TestCkIds.RtCkCountryTypeId, [seed.Country1, seed.Country2],
                RtEntityQueryOptions.Create()));
        var count = await AsAsync(seed, caller, s =>
            seed.Repository.CountRtEntitiesByTypeAsync(s, TestCkIds.RtCkCountryTypeId, RtEntityQueryOptions.Create()));
        var targets = await AsAsync(seed, caller, s =>
            seed.Repository.GetRtAssociationTargetsAsync<RtCountry>(s, seed.Continent, TestCkIds.RtCkContinentTypeId,
                SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, null, RtEntityQueryOptions.Create()));
        var deepGraph = await AsAsync(seed, caller, s =>
            seed.Repository.GetRtDeepGraphAsync(s, [seed.Continent], TestCkIds.RtCkContinentTypeId,
                RtEntityQueryOptions.Create()));
        return new ReadCounts(typed.Items.Count(), typed.TotalCount, generic.Items.Count(), generic.TotalCount,
            byId.Items.Count(), count, targets.Items.Count(), deepGraph.Items.Count());
    }

    private sealed record ReadCounts(int Typed, long TypedTotal, int Generic, long GenericTotal, int ById,
        long Count, int AssociationTargets, int DeepGraphRows)
    {
        public static readonly ReadCounts Nothing = new(0, 0, 0, 0, 0, 0, 0, 0);
    }

    private async Task WithAsync(RtDefaultReadPolicy policy, RtDataPolicyTable table, Func<Task> body)
    {
        fixture.Resolver.DefaultReadPolicy = policy;
        fixture.Resolver.Table = table;
        try
        {
            await body();
        }
        finally
        {
            fixture.Resolver.DefaultReadPolicy = null;
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Enforce_RolelessClient_ReadsNoRowOnAnyPath()
    {
        var seed = await SeedAsync();
        var everything = await ReadEverythingAsync(seed, null);
        Assert.Equal(new ReadCounts(1, 1, 2, 2, 2, 2, 2, everything.DeepGraphRows), everything);
        Assert.True(everything.DeepGraphRows >= 4);

        await WithAsync(Policy(RtDefaultReadMode.Enforce), RtDataPolicyTable.Empty, async () =>
        {
            // A reader first, then the role-less caller through the same repository (the query result cache key and
            // the scope cache are covered by the engine's DefaultReadRuleTests).
            Assert.Equal(everything, await ReadEverythingAsync(seed, TenantReader));
            Assert.Equal(ReadCounts.Nothing, await ReadEverythingAsync(seed, RolelessClient));
        });
    }

    [Fact]
    public async Task Enforce_UnrelatedRole_ReadsNoRow()
    {
        var seed = await SeedAsync();
        await WithAsync(Policy(RtDefaultReadMode.Enforce), RtDataPolicyTable.Empty, async () =>
            Assert.Equal(ReadCounts.Nothing, await ReadEverythingAsync(seed, UnrelatedRole)));
    }

    [Fact]
    public async Task Enforce_ReaderRole_OrModelRole_ReadsAllRows()
    {
        var seed = await SeedAsync();
        var everything = await ReadEverythingAsync(seed, null);
        await WithAsync(Policy(RtDefaultReadMode.Enforce), RtDataPolicyTable.Empty, async () =>
        {
            Assert.Equal(everything, await ReadEverythingAsync(seed, TenantReader));
            Assert.Equal(everything, await ReadEverythingAsync(seed, ModelViewer));
            // System sessions are not judged.
            Assert.Equal(everything, await ReadEverythingAsync(seed, null));
        });
    }

    [Fact]
    public async Task Enforce_AuditOnlyPolicyGrant_AdmitsOnlyTheGrantedType()
    {
        var seed = await SeedAsync();
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("test.countries.audit", new HashSet<string> { CountryTypeId }, [RtDataAction.Read],
                OwnedOnly: false, AuditOnly: true, new HashSet<string> { "TestOther" })
        ]);
        await WithAsync(Policy(RtDefaultReadMode.Enforce), table, async () =>
        {
            var counts = await ReadEverythingAsync(seed, Outsider);
            // Countries are granted by the AuditOnly policy; the Continent is not, so its query is empty and the
            // association targets (Countries) stay readable.
            Assert.Equal(0, counts.Typed);
            Assert.Equal(2, counts.Generic);
            Assert.Equal(2, counts.ById);
            Assert.Equal(2, counts.Count);
            Assert.Equal(2, counts.AssociationTargets);
        });
    }

    [Fact]
    public async Task Enforce_EnforcedPolicyDecidesAlone()
    {
        var seed = await SeedAsync();
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("test.countries", new HashSet<string> { CountryTypeId }, [RtDataAction.Read],
                OwnedOnly: true, AuditOnly: false, new HashSet<string> { "TestEmployee" })
        ]);
        await WithAsync(Policy(RtDefaultReadMode.Enforce), table, async () =>
        {
            // Without a reader role: the owned Country through the enforced policy, nothing of the open Continent.
            var employee = await ReadEverythingAsync(seed, Employee1);
            Assert.Equal(0, employee.Typed);
            Assert.Equal(1, employee.Generic);

            // With a reader role but no grant of the enforced policy: the Continent, but no Country.
            var reader = await ReadEverythingAsync(seed, TenantReader);
            Assert.Equal(1, reader.Typed);
            Assert.Equal(0, reader.Generic);
            Assert.Equal(0, reader.AssociationTargets);
        });
    }

    [Fact]
    public async Task Enforce_ReplacementSet_IsTheOnlyWayIn_EvenWithAnAuditOnlyGrant()
    {
        var seed = await SeedAsync();
        var everything = await ReadEverythingAsync(seed, null);
        var replacements = new Dictionary<string, IReadOnlyList<string>> { [TestModelId] = ["TestUserManagement"] };
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("test.continents.audit", new HashSet<string> { ContinentTypeId, CountryTypeId },
                [RtDataAction.Read], OwnedOnly: false, AuditOnly: true, new HashSet<string> { "TestOther" })
        ]);
        await WithAsync(Policy(RtDefaultReadMode.Enforce, replacements), table, async () =>
        {
            Assert.Equal(ReadCounts.Nothing, await ReadEverythingAsync(seed, TenantReader));
            Assert.Equal(ReadCounts.Nothing, await ReadEverythingAsync(seed, ModelViewer));
            Assert.Equal(ReadCounts.Nothing, await ReadEverythingAsync(seed, Outsider));
            Assert.Equal(everything,
                await ReadEverythingAsync(seed,
                    RtSecurityContext.ForUser("user-identity-admin", ["TestUserManagement"])));
        });
    }

    [Fact]
    public async Task AuditOnly_ReturnsAllRows_AndPublishesOneAggregatedEventWithoutToken()
    {
        var seed = await SeedAsync();
        var everything = await ReadEverythingAsync(seed, null);
        var caller = new RtSecurityContext
        {
            SubjectId = "client-audit-" + Guid.NewGuid().ToString("N"), Roles = [],
            PrincipalKind = RtPrincipalKind.Client
        }.WithClientId("audit-client");

        await WithAsync(Policy(RtDefaultReadMode.AuditOnly), RtDataPolicyTable.Empty, async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(everything, await ReadEverythingAsync(seed, caller));
            }
        });

        var events = fixture.AuditSink.Events
            .Where(e => e.Category == "DataPermissions.DefaultReadViolation" &&
                        Equals(e.Metadata?["SubjectId"], caller.SubjectId))
            .ToList();
        // Three rounds of reads: per (type, path) the first is published at once, the repetitions wait for the
        // window summary.
        var continentRead = Assert.Single(events, e => Equals(e.Metadata!["CkTypeId"], ContinentTypeId));
        Assert.Equal("read", continentRead.Metadata!["Path"]);
        Assert.Equal("Client", continentRead.Metadata["PrincipalKind"]);
        Assert.Equal("none", continentRead.Metadata["Roles"]);
        Assert.Single(events, e => Equals(e.Metadata!["CkTypeId"], CountryTypeId));
        Assert.All(events, e =>
        {
            Assert.Contains("default reader rule AuditOnly", e.Message, StringComparison.Ordinal);
            Assert.NotNull(e.LogMessage);
            Assert.StartsWith("Client 'audit-client' (Client, roles: none)", e.LogMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(caller.SubjectId!, e.LogMessage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AuditOnly_ReaderRole_PublishesNothing()
    {
        var seed = await SeedAsync();
        var reader = RtSecurityContext.ForUser("user-reader-" + Guid.NewGuid().ToString("N"), ["TenantReader"]);
        await WithAsync(Policy(RtDefaultReadMode.AuditOnly), RtDataPolicyTable.Empty,
            async () => await ReadEverythingAsync(seed, reader));
        Assert.DoesNotContain(fixture.AuditSink.Events, e => e.Category == "DataPermissions.DefaultReadViolation" &&
                                                            Equals(e.Metadata?["SubjectId"], reader.SubjectId));
    }

    [Fact]
    public async Task Off_NeitherFiltersNorAudits()
    {
        var seed = await SeedAsync();
        var everything = await ReadEverythingAsync(seed, null);
        var caller = RtSecurityContext.ForUser("user-off-" + Guid.NewGuid().ToString("N"), []);
        await WithAsync(RtDefaultReadPolicy.Off, RtDataPolicyTable.Empty,
            async () => Assert.Equal(everything, await ReadEverythingAsync(seed, caller)));
        Assert.DoesNotContain(fixture.AuditSink.Events, e => Equals(e.Metadata?["SubjectId"], caller.SubjectId));
    }

    private static readonly RtDataPolicyTable ContinentOnlyGrant = new(
    [
        new RtDataPolicyRule("test.continents.audit", new HashSet<string> { ContinentTypeId }, [RtDataAction.Read],
            OwnedOnly: false, AuditOnly: true, new HashSet<string> { "TestOther" })
    ]);

    // The same grant plus an enforced policy on StateOrProvince that grants the Outsider nothing: any enforced policy
    // makes the deep graph take its prune branch.
    private static readonly RtDataPolicyTable ContinentOnlyGrantWithEnforcedPolicy = new(
    [
        ContinentOnlyGrant.Rules[0],
        new RtDataPolicyRule("test.states", new HashSet<string>
            {
                TestCkIds.RtCkStateOrProvinceTypeId.SemanticVersionedFullName
            }, [RtDataAction.Read], OwnedOnly: false, AuditOnly: false, new HashSet<string> { "TestEmployee" })
    ]);

    /// <summary>
    ///     Continents with a navigation to their child Countries (graph by type, or graph by id of the seeded Continent),
    ///     optionally with a count criterion. <paramref name="keepRoots" /> uses <see cref="NavigationFilterMode.Include" />,
    ///     so a Continent without readable children stays in the result (the default mode drops it).
    /// </summary>
    private async Task<IResultSet<RtEntityGraphItem>> ContinentsWithChildrenAsync(Seed seed, RtSecurityContext caller,
        AssociationCountFilter? countFilter, bool byId = false, bool keepRoots = false)
    {
        var options = RtEntityQueryOptions.Create();
        if (keepRoots)
        {
            options.UseNavigationFilterMode(NavigationFilterMode.Include);
        }

        var ckCacheService = fixture.GetService<ICkCacheService>();
        var continentGraph = ckCacheService.GetRtCkType(seed.Repository.TenantId, TestCkIds.RtCkContinentTypeId);
        var children = continentGraph.Associations.In.All.First(a => a.NavigationPropertyName == "Children");
        var pair = new NavigationPair(
            [
                new PathTerm("Children", PathType.Navigation),
                new PathTerm(TestCkIds.RtCkCountryTypeId.GetTypeName(), PathType.TargetCkTypeId)
            ],
            [],
            children.CkRoleId.ToRtCkId(),
            GraphDirections.Inbound,
            TestCkIds.RtCkCountryTypeId)
        {
            AssociationCountFilter = countFilter
        };
        return byId
            ? await AsAsync(seed, caller, s => seed.Repository.GetRtEntitiesGraphByIdAsync(s,
                TestCkIds.RtCkContinentTypeId, [seed.Continent], options, [pair]))
            : await AsAsync(seed, caller, s => seed.Repository.GetRtEntitiesGraphByTypeAsync(s,
                TestCkIds.RtCkContinentTypeId, options, [pair]));
    }

    private static int ChildrenOf(IResultSet<RtEntityGraphItem> result) =>
        result.Items.SelectMany(i => i.Associations.Where(a => a.NavigationPropertyName == "Children"))
            .SelectMany(a => a.Targets).Count();

    // AC1: a ::totalCount count criterion counts only association targets the caller may read. The Outsider reads the
    // Continent (AuditOnly grant) but no Country, so "at least one child" matches no Continent.
    [Fact]
    public async Task Enforce_CountCriterion_CountsOnlyReadableTargets()
    {
        var seed = await SeedAsync();
        await WithAsync(Policy(RtDefaultReadMode.Enforce), ContinentOnlyGrant, async () =>
        {
            var atLeastOne = new AssociationCountFilter(FieldFilterOperator.GreaterEqualThan, 1);
            Assert.Single((await ContinentsWithChildrenAsync(seed, TenantReader, atLeastOne)).Items);
            // Positive control: the Outsider reads the Continent itself (the grant works) ...
            var continent = Assert.Single(
                (await ContinentsWithChildrenAsync(seed, Outsider, null, keepRoots: true)).Items);
            Assert.Equal(seed.Continent, continent.RtId);
            // ... but none of its Countries count.
            Assert.Empty((await ContinentsWithChildrenAsync(seed, Outsider, atLeastOne)).Items);
        });
    }

    // AC1: graph by type with a navigation returns no navigated row of a denied type.
    [Fact]
    public async Task Enforce_GraphByTypeNavigation_ReturnsNoDeniedTarget()
    {
        var seed = await SeedAsync();
        await WithAsync(Policy(RtDefaultReadMode.Enforce), ContinentOnlyGrant, async () =>
        {
            Assert.Equal(2, ChildrenOf(await ContinentsWithChildrenAsync(seed, TenantReader, null)));
            // Positive control: the Outsider gets the Continent row, only its navigated Countries are cut.
            var outsider = await ContinentsWithChildrenAsync(seed, Outsider, null, keepRoots: true);
            Assert.Equal(seed.Continent, Assert.Single(outsider.Items).RtId);
            Assert.Equal(0, ChildrenOf(outsider));
            // Default mode: a Continent without readable children is dropped.
            Assert.Empty((await ContinentsWithChildrenAsync(seed, Outsider, null)).Items);
            // Graph by id: the reader sees both Countries, the Outsider none.
            Assert.Equal(2, ChildrenOf(await ContinentsWithChildrenAsync(seed, TenantReader, null, byId: true)));
            Assert.Equal(0, ChildrenOf(await ContinentsWithChildrenAsync(seed, Outsider, null, byId: true)));
        });
    }

    // AC4: in AuditOnly the would-deny reads of reached types are published too, not only of the queried root: the
    // Outsider may read the Continent (AuditOnly grant), the Countries and the State it reaches would be denied.
    [Theory]
    [InlineData("targets")]
    [InlineData("deepGraph")]
    [InlineData("deepGraphPruned")]
    [InlineData("navigation")]
    [InlineData("navigationById")]
    public async Task AuditOnly_PublishesTheReachedTypesItWouldDeny(string path)
    {
        var seed = await SeedAsync();
        var caller = RtSecurityContext.ForUser("user-reach-" + Guid.NewGuid().ToString("N"), ["TestOther"]);
        var table = path == "deepGraphPruned" ? ContinentOnlyGrantWithEnforcedPolicy : ContinentOnlyGrant;
        await WithAsync(Policy(RtDefaultReadMode.AuditOnly), table, async () =>
        {
            switch (path)
            {
                case "targets":
                    Assert.Equal(2, (await AsAsync(seed, caller, s =>
                        seed.Repository.GetRtAssociationTargetsAsync<RtCountry>(s, seed.Continent,
                            TestCkIds.RtCkContinentTypeId, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
                            null, RtEntityQueryOptions.Create()))).Items.Count());
                    break;
                case "deepGraph":
                    Assert.True((await AsAsync(seed, caller, s => seed.Repository.GetRtDeepGraphAsync(s,
                        [seed.Continent], TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create()))).Items
                        .Count() >= 4);
                    break;
                case "deepGraphPruned":
                    // The enforced policy prunes the State; the Countries stay (AuditOnly of the default rule).
                    var pruned = await AsAsync(seed, caller, s => seed.Repository.GetRtDeepGraphAsync(s,
                        [seed.Continent], TestCkIds.RtCkContinentTypeId, RtEntityQueryOptions.Create()));
                    Assert.Equal(2, pruned.Items.Count(r => r.Id.CkTypeId.SemanticVersionedFullName == CountryTypeId));
                    break;
                case "navigationById":
                    Assert.Equal(2, ChildrenOf(await ContinentsWithChildrenAsync(seed, caller, null, byId: true)));
                    break;
                default:
                    Assert.Equal(2, ChildrenOf(await ContinentsWithChildrenAsync(seed, caller, null)));
                    break;
            }
        });

        var reported = fixture.AuditSink.Events
            .Where(e => e.Category == "DataPermissions.DefaultReadViolation" &&
                        Equals(e.Metadata?["SubjectId"], caller.SubjectId))
            .Select(e => e.Metadata!["CkTypeId"])
            .ToList();
        Assert.Contains(CountryTypeId, reported);
        Assert.DoesNotContain(ContinentTypeId, reported);
    }
}
