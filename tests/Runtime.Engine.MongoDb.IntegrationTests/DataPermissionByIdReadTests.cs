using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#11227 (Tyr's by-id finding on AB#10501): <c>GetRtEntityByRtIdAsync</c> (both overloads) applies the caller's
///     read filter like every query - the default reader rule in Enforce and enforced data policies. An entity the
///     caller may not read reads as <c>null</c>, exactly as a missing one; system sessions read unfiltered. The write
///     guard, which must judge the stored entity whatever the caller may read, keeps working.
/// </summary>
[Collection(DataPermissionCollection.Name)]
public class DataPermissionByIdReadTests(DataPermissionTestFixture fixture)
{
    private static readonly RtSecurityContext RolelessClient = new RtSecurityContext
    {
        SubjectId = "client-roleless", Roles = [], PrincipalKind = RtPrincipalKind.Client
    }.WithClientId("roleless-client");

    private static readonly RtSecurityContext UnrelatedRole =
        RtSecurityContext.ForUser("user-unrelated", ["AgentSessionReporter"]);

    private static readonly RtSecurityContext TenantReader =
        RtSecurityContext.ForUser("user-reader", ["TenantReader"]);

    private static readonly RtSecurityContext Management = RtSecurityContext.ForUser("user-m", ["TestManagement"]);
    private static readonly RtSecurityContext Employee1 = RtSecurityContext.ForUser("user-1", ["TestEmployee"]);
    private static readonly RtSecurityContext Employee2 = RtSecurityContext.ForUser("user-2", ["TestEmployee"]);
    private static readonly RtSecurityContext Outsider = RtSecurityContext.ForUser("user-x", ["TestOther"]);

    private static string ContinentTypeId => TestCkIds.RtCkContinentTypeId.SemanticVersionedFullName;
    private static string CountryTypeId => TestCkIds.RtCkCountryTypeId.SemanticVersionedFullName;

    private static RtDefaultReadPolicy Policy(RtDefaultReadMode mode) =>
        new(mode, RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
            RtDefaultReadPolicy.DefaultReplacementRolesByModel);

    // Continents: Management reads and writes all, employees read and write their own (enforced).
    private static readonly RtDataPolicyTable ContinentPolicies = new(
    [
        new RtDataPolicyRule("test.continents", new HashSet<string> { ContinentTypeId },
            [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete],
            OwnedOnly: false, AuditOnly: false, new HashSet<string> { "TestManagement" }),
        new RtDataPolicyRule("test.continents", new HashSet<string> { ContinentTypeId },
            [RtDataAction.Read, RtDataAction.Write],
            OwnedOnly: true, AuditOnly: false, new HashSet<string> { "TestEmployee" })
    ]);

    private sealed record Seed(ITenantRepository Repository, OctoObjectId Country, OctoObjectId Emp1Continent,
        OctoObjectId Emp2Continent);

    private async Task<Seed> SeedAsync()
    {
        fixture.Resolver.Table = RtDataPolicyTable.Empty;
        fixture.Resolver.DefaultReadPolicy = RtDefaultReadPolicy.Off;
        try
        {
            await fixture.ClearCollectionAsync();
            var repository = fixture.GetSystemContext().GetTenantRepository();

            var emp1 = await InsertContinentAsync(repository, Employee1, "Emp1-A");
            var emp2 = await InsertContinentAsync(repository, Employee2, "Emp2-C");

            // A Country needs its parent Continent.
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            var rtCountry = await repository.CreateTransientRtEntityAsync<RtCountry>();
            rtCountry.RtId = OctoObjectId.GenerateNewId();
            rtCountry.Name = "Country-AT";
            rtCountry.ISOCode = "AT";
            var operationResult = new OperationResult();
            await repository.ApplyChangesAsync(session, [EntityUpdateInfo<RtEntity>.CreateInsert(rtCountry)],
            [
                AssociationUpdateInfo.CreateInsert(new RtEntityId(TestCkIds.RtCkCountryTypeId, rtCountry.RtId),
                    new RtEntityId(TestCkIds.RtCkContinentTypeId, emp1), SystemCkIds.RtCkParentChildRoleId)
            ], operationResult);
            await session.CommitTransactionAsync();
            Assert.False(operationResult.HasErrors);
            return new Seed(repository, rtCountry.RtId, emp1, emp2);
        }
        finally
        {
            fixture.Resolver.DefaultReadPolicy = null;
        }
    }

    private static async Task<OctoObjectId> InsertContinentAsync(ITenantRepository repository,
        RtSecurityContext creator, string name)
    {
        using var session = await repository.GetSessionAsync(creator);
        session.StartTransaction();
        var rtContinent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        rtContinent.RtId = OctoObjectId.GenerateNewId();
        rtContinent.Name = name;
        await repository.InsertOneRtEntityAsync(session, rtContinent);
        await session.CommitTransactionAsync();
        return rtContinent.RtId;
    }

    private async Task WithAsync(RtDefaultReadPolicy? defaultRead, RtDataPolicyTable table, Func<Task> body)
    {
        fixture.Resolver.DefaultReadPolicy = defaultRead;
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

    private static async Task<IOctoSession> SessionAsync(ITenantRepository repository, RtSecurityContext? caller) =>
        caller == null ? await repository.GetSessionAsync() : await repository.GetSessionAsync(caller);

    /// <summary>Both overloads; returns what each found (the name, or null).</summary>
    private static async Task<(string? Untyped, string? Typed)> ReadCountryAsync(Seed seed,
        RtSecurityContext? caller)
    {
        using var session = await SessionAsync(seed.Repository, caller);
        var untyped = await seed.Repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkCountryTypeId, seed.Country));
        var typed = await seed.Repository.GetRtEntityByRtIdAsync<RtCountry>(session, seed.Country);
        return (untyped?.GetAttributeStringValueOrDefault("Name"), typed?.Name);
    }

    private static async Task<(string? Untyped, string? Typed)> ReadContinentAsync(Seed seed,
        RtSecurityContext? caller, OctoObjectId rtId)
    {
        using var session = await SessionAsync(seed.Repository, caller);
        var untyped = await seed.Repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkContinentTypeId, rtId));
        var typed = await seed.Repository.GetRtEntityByRtIdAsync<RtContinent>(session, rtId);
        return (untyped?.GetAttributeStringValueOrDefault("Name"), typed?.Name);
    }

    private static async Task UpdateContinentNameAsync(Seed seed, RtSecurityContext caller, OctoObjectId rtId,
        string name)
    {
        using var session = await seed.Repository.GetSessionAsync(caller);
        session.StartTransaction();
        var operationResult = new OperationResult();
        var update = new RtEntity(TestCkIds.RtCkContinentTypeId, rtId,
            new Dictionary<string, object?> { { "Name", name } });
        await seed.Repository.ApplyChangesAsync(session,
        [
            EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(TestCkIds.RtCkContinentTypeId, rtId), update)
        ], operationResult);
        await session.CommitTransactionAsync();
    }

    [Theory]
    [InlineData("roleless")]
    [InlineData("unrelated")]
    public async Task DefaultRuleEnforce_CallerWithoutReaderRole_ReadsNothingById(string callerName)
    {
        var seed = await SeedAsync();
        var caller = callerName == "roleless" ? RolelessClient : UnrelatedRole;
        Assert.Equal(("Country-AT", "Country-AT"), await ReadCountryAsync(seed, caller)); // Off: unchanged

        await WithAsync(Policy(RtDefaultReadMode.Enforce), RtDataPolicyTable.Empty, async () =>
        {
            Assert.Equal((null, null), await ReadCountryAsync(seed, caller));
            // A missing id answers the same.
            using var session = await SessionAsync(seed.Repository, caller);
            Assert.Null(await seed.Repository.GetRtEntityByRtIdAsync<RtCountry>(session,
                OctoObjectId.GenerateNewId()));
        });
    }

    [Fact]
    public async Task DefaultRuleEnforce_ReaderRole_AndSystem_ReadById()
    {
        var seed = await SeedAsync();
        await WithAsync(Policy(RtDefaultReadMode.Enforce), RtDataPolicyTable.Empty, async () =>
        {
            Assert.Equal(("Country-AT", "Country-AT"), await ReadCountryAsync(seed, TenantReader));
            Assert.Equal(("Country-AT", "Country-AT"), await ReadCountryAsync(seed, null));
        });
    }

    [Fact]
    public async Task DefaultRuleAuditOnly_RolelessClient_ReadsById_AndIsReported()
    {
        var seed = await SeedAsync();
        var caller = new RtSecurityContext
        {
            SubjectId = "client-byid-audit-" + Guid.NewGuid().ToString("N"), Roles = [],
            PrincipalKind = RtPrincipalKind.Client
        }.WithClientId("byid-audit-client");

        await WithAsync(Policy(RtDefaultReadMode.AuditOnly), RtDataPolicyTable.Empty, async () =>
            Assert.Equal(("Country-AT", "Country-AT"), await ReadCountryAsync(seed, caller)));

        Assert.Contains(fixture.AuditSink.Events, e => e.Category == "DataPermissions.DefaultReadViolation" &&
                                                       Equals(e.Metadata?["SubjectId"], caller.SubjectId) &&
                                                       Equals(e.Metadata?["CkTypeId"], CountryTypeId));
    }

    [Theory]
    [InlineData("defaultRuleOff")]
    [InlineData("defaultRuleEnforce")]
    public async Task EnforcedPolicy_DecidesTheReadById(string mode)
    {
        var seed = await SeedAsync();
        var defaultRead = mode == "defaultRuleEnforce" ? Policy(RtDefaultReadMode.Enforce) : null;
        await WithAsync(defaultRead, ContinentPolicies, async () =>
        {
            // Unrelated role: no grant of the enforced policy.
            Assert.Equal((null, null), await ReadContinentAsync(seed, Outsider, seed.Emp1Continent));
            Assert.Equal((null, null), await ReadContinentAsync(seed, RolelessClient, seed.Emp1Continent));
            // Owned-only grant: the own entity, never the foreign one.
            Assert.Equal(("Emp1-A", "Emp1-A"), await ReadContinentAsync(seed, Employee1, seed.Emp1Continent));
            Assert.Equal((null, null), await ReadContinentAsync(seed, Employee1, seed.Emp2Continent));
            // Full grant and system.
            Assert.Equal(("Emp2-C", "Emp2-C"), await ReadContinentAsync(seed, Management, seed.Emp2Continent));
            Assert.Equal(("Emp2-C", "Emp2-C"), await ReadContinentAsync(seed, null, seed.Emp2Continent));
        });
    }

    [Fact]
    public async Task WriteGuard_StillJudgesTheStoredEntity_WithTheDefaultRuleInEnforce()
    {
        var seed = await SeedAsync();
        await WithAsync(Policy(RtDefaultReadMode.Enforce), ContinentPolicies, async () =>
        {
            // Own entity: the update goes through.
            await UpdateContinentNameAsync(seed, Employee1, seed.Emp1Continent, "Updated-Own");
            // Foreign entity: hidden by owned-only read, refused as not found.
            await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                UpdateContinentNameAsync(seed, Employee1, seed.Emp2Continent, "Should-Not-Apply"));
            // Full grant: may update the foreign one.
            await UpdateContinentNameAsync(seed, Management, seed.Emp2Continent, "Updated-By-Mgmt");
        });

        Assert.Equal(("Updated-Own", "Updated-Own"), await ReadContinentAsync(seed, null, seed.Emp1Continent));
        Assert.Equal(("Updated-By-Mgmt", "Updated-By-Mgmt"),
            await ReadContinentAsync(seed, null, seed.Emp2Continent));
    }
}
