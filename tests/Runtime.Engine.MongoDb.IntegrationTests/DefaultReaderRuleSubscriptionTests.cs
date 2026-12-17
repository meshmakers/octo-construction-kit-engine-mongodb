using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#10501 / AB#11227: the read paths outside the query filter honour the default reader rule too: change-stream
///     subscriptions (judged at subscribe time, the events bypass the filter) and the autocomplete values of an
///     attribute (filtered row by row). Per path: a role-less client and an unrelated role get nothing (refused / no
///     value), a reader role gets everything. Seed: Continent &lt;- 2 Countries, no data policy.
/// </summary>
[Collection(DataPermissionCollection.Name)]
public class DefaultReaderRuleSubscriptionTests(DataPermissionTestFixture fixture)
{
    private static readonly RtSecurityContext RolelessClient = new RtSecurityContext
    {
        SubjectId = "client-roleless", Roles = [], PrincipalKind = RtPrincipalKind.Client
    }.WithClientId("roleless-client");

    private static readonly RtSecurityContext UnrelatedRole =
        RtSecurityContext.ForUser("user-unrelated", ["AgentSessionReporter"]);

    private static readonly RtSecurityContext TenantReader =
        RtSecurityContext.ForUser("user-reader", ["TenantReader"]);

    private static string CountryTypeId => TestCkIds.RtCkCountryTypeId.SemanticVersionedFullName;

    private static RtDefaultReadPolicy Policy(RtDefaultReadMode mode) =>
        new(mode, RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
            RtDefaultReadPolicy.DefaultReplacementRolesByModel);

    private static WatchStreamFilter AllUpdates => new() { UpdateTypes = UpdateTypes.All };

    private static UpdateAssociationStreamFilter AllAssociationUpdates => new() { UpdateTypes = UpdateTypes.All };

    private async Task<ITenantRepository> SeedAsync()
    {
        fixture.Resolver.Table = RtDataPolicyTable.Empty;
        fixture.Resolver.DefaultReadPolicy = RtDefaultReadPolicy.Off;
        try
        {
            await fixture.ClearCollectionAsync();
            var repository = fixture.GetSystemContext().GetTenantRepository();
            var continent = OctoObjectId.GenerateNewId();
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            var rtContinent = await repository.CreateTransientRtEntityAsync<RtContinent>();
            rtContinent.RtId = continent;
            rtContinent.Name = "Europe";
            var countries = new List<IEntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(rtContinent) };
            var associations = new List<AssociationUpdateInfo>();
            foreach (var name in new[] { "Country-AT", "Country-AU" })
            {
                var rtCountry = await repository.CreateTransientRtEntityAsync<RtCountry>();
                rtCountry.RtId = OctoObjectId.GenerateNewId();
                rtCountry.Name = name;
                rtCountry.ISOCode = name[^2..];
                countries.Add(EntityUpdateInfo<RtEntity>.CreateInsert(rtCountry));
                associations.Add(AssociationUpdateInfo.CreateInsert(
                    new RtEntityId(TestCkIds.RtCkCountryTypeId, rtCountry.RtId),
                    new RtEntityId(TestCkIds.RtCkContinentTypeId, continent), SystemCkIds.RtCkParentChildRoleId));
            }

            var operationResult = new OperationResult();
            await repository.ApplyChangesAsync(session, countries, associations, operationResult);
            await session.CommitTransactionAsync();
            Assert.False(operationResult.HasErrors);
            return repository;
        }
        finally
        {
            fixture.Resolver.DefaultReadPolicy = null;
        }
    }

    private async Task WithAsync(RtDefaultReadMode mode, Func<Task> body)
    {
        fixture.Resolver.DefaultReadPolicy = Policy(mode);
        fixture.Resolver.Table = RtDataPolicyTable.Empty;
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

    private static async Task<IOctoSession> SessionAsync(ITenantRepository repository, RtSecurityContext? caller) =>
        caller == null ? await repository.GetSessionAsync() : await repository.GetSessionAsync(caller);

    private static async Task<IReadOnlyList<AutoCompleteText>> AutoCompleteAsync(ITenantRepository repository,
        RtSecurityContext? caller)
    {
        using var session = await SessionAsync(repository, caller);
        return (await repository.ExtractAutoCompleteValuesAsync(session, TestCkIds.RtCkCountryTypeId, "Name",
            "^Country-", 10)).ToList();
    }

    private static async Task WatchEntitiesAsync(ITenantRepository repository, RtSecurityContext? caller)
    {
        using var session = await SessionAsync(repository, caller);
        using var stream = await repository.WatchRtEntitiesAsync(session, TestCkIds.RtCkCountryTypeId, AllUpdates);
        Assert.NotNull(stream);
    }

    private static async Task WatchAssociationsAsync(ITenantRepository repository, RtSecurityContext? caller)
    {
        using var session = await SessionAsync(repository, caller);
        using var stream = await repository.WatchToRtAssociationsAsync(session, TestCkIds.RtCkCountryTypeId,
            TestCkIds.RtCkContinentTypeId, AllAssociationUpdates);
        Assert.NotNull(stream);
    }

    [Theory]
    [InlineData("roleless")]
    [InlineData("unrelated")]
    public async Task Enforce_CallerWithoutReaderRole_IsRefusedEverySubscription(string callerName)
    {
        var repository = await SeedAsync();
        var caller = callerName == "roleless" ? RolelessClient : UnrelatedRole;
        await WithAsync(RtDefaultReadMode.Enforce, async () =>
        {
            var entities = await Assert.ThrowsAsync<ReadAccessDeniedException>(() =>
                WatchEntitiesAsync(repository, caller));
            Assert.Equal(CountryTypeId, entities.DeniedCkTypeId);
            await Assert.ThrowsAsync<ReadAccessDeniedException>(() => WatchAssociationsAsync(repository, caller));
        });
    }

    [Fact]
    public async Task Enforce_ReaderRole_AndSystem_Subscribe()
    {
        var repository = await SeedAsync();
        await WithAsync(RtDefaultReadMode.Enforce, async () =>
        {
            await WatchEntitiesAsync(repository, TenantReader);
            await WatchAssociationsAsync(repository, TenantReader);
            await WatchEntitiesAsync(repository, null);
            await WatchAssociationsAsync(repository, null);
        });
    }

    [Fact]
    public async Task AuditOnly_RolelessClient_SubscribesAndIsReported()
    {
        var repository = await SeedAsync();
        var caller = new RtSecurityContext
        {
            SubjectId = "client-watch-audit-" + Guid.NewGuid().ToString("N"), Roles = [],
            PrincipalKind = RtPrincipalKind.Client
        }.WithClientId("watch-audit-client");

        await WithAsync(RtDefaultReadMode.AuditOnly, () => WatchEntitiesAsync(repository, caller));

        Assert.Contains(fixture.AuditSink.Events, e => e.Category == "DataPermissions.DefaultReadViolation" &&
                                                       Equals(e.Metadata?["SubjectId"], caller.SubjectId) &&
                                                       Equals(e.Metadata?["CkTypeId"], CountryTypeId));
    }

    [Theory]
    [InlineData("roleless")]
    [InlineData("unrelated")]
    public async Task Enforce_CallerWithoutReaderRole_GetsNoAutoCompleteValue(string callerName)
    {
        var repository = await SeedAsync();
        var caller = callerName == "roleless" ? RolelessClient : UnrelatedRole;
        Assert.Equal(2, (await AutoCompleteAsync(repository, null)).Count);
        await WithAsync(RtDefaultReadMode.Enforce, async () =>
            Assert.Empty(await AutoCompleteAsync(repository, caller)));
    }

    [Fact]
    public async Task Enforce_ReaderRole_GetsEveryAutoCompleteValue()
    {
        var repository = await SeedAsync();
        await WithAsync(RtDefaultReadMode.Enforce, async () =>
        {
            var values = await AutoCompleteAsync(repository, TenantReader);
            Assert.Equal(["Country-AT", "Country-AU"], values.Select(v => v.Text).Order().ToArray());
            Assert.All(values, v => Assert.Equal(1, v.OccurrenceCount));
            Assert.Equal(2, (await AutoCompleteAsync(repository, null)).Count);
        });
    }

    [Fact]
    public async Task AuditOnly_RolelessClient_GetsEveryAutoCompleteValue()
    {
        var repository = await SeedAsync();
        await WithAsync(RtDefaultReadMode.AuditOnly, async () =>
            Assert.Equal(2, (await AutoCompleteAsync(repository, RolelessClient)).Count));
    }
}
