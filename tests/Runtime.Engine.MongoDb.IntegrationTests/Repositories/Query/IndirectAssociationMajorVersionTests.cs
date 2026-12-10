using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     Indirect association navigation (<c>includeIndirect: true</c>) on a CK model at major version 2. Stored
///     associations carry the type id without the model version (<c>Test/District</c>), while the versioned CK id of a
///     model above major version 1 carries it (<c>Test-2/District</c>). The indirect navigation must compare with the
///     stored form, so it answers the same items and total as a recursive walk of the direct navigation, whichever
///     write path created the data (repository API or runtime model import).
/// </summary>
[Collection(CkModelImportMigrationCollection.Name)]
public class IndirectAssociationMajorVersionTests(CkModelImportMigrationFixture fixture)
{
    private static readonly CkModelId TestV2ModelId = new("Test-2.0.0");

    private static readonly RtCkId<CkTypeId> Country = new("Test/Country");
    private static readonly RtCkId<CkTypeId> StateOrProvince = new("Test/StateOrProvince");
    private static readonly RtCkId<CkTypeId> District = new("Test/District");
    private static readonly RtCkId<CkTypeId> Municipality = new("Test/Municipality");
    private static readonly RtCkId<CkTypeId> HouseHold = new("Test/HouseHold");

    private static readonly RtCkId<CkTypeId>[] LocationTypes =
        [Country, StateOrProvince, District, Municipality, HouseHold];

    private static readonly OctoObjectId CountryId = OctoObjectId.Parse("6a1000000000000000000c01");
    private static readonly OctoObjectId StateId = OctoObjectId.Parse("6a1000000000000000000501");
    private static readonly OctoObjectId District1Id = OctoObjectId.Parse("6a1000000000000000000d01");
    private static readonly OctoObjectId District2Id = OctoObjectId.Parse("6a1000000000000000000d02");
    private static readonly OctoObjectId Municipality1Id = OctoObjectId.Parse("6a1000000000000000000e01");
    private static readonly OctoObjectId Municipality2Id = OctoObjectId.Parse("6a1000000000000000000e02");
    private static readonly OctoObjectId Municipality3Id = OctoObjectId.Parse("6a1000000000000000000e03");
    private static readonly OctoObjectId HouseHold1Id = OctoObjectId.Parse("6a1000000000000000000f01");

    public static TheoryData<string> WritePaths => ["RepositoryApi", "RuntimeImport"];

    /// <summary>
    ///     Navigations of the tree: origin, origin type, direction, target type and the targets a hand-checked walk
    ///     of the tree gives.
    /// </summary>
    private static readonly (OctoObjectId Origin, RtCkId<CkTypeId> OriginType, GraphDirections Direction,
        RtCkId<CkTypeId> TargetType, OctoObjectId[] Expected)[] Navigations =
        [
            (StateId, StateOrProvince, GraphDirections.Inbound, Municipality,
                [Municipality1Id, Municipality2Id, Municipality3Id]),
            (StateId, StateOrProvince, GraphDirections.Inbound, District, [District1Id, District2Id]),
            (CountryId, Country, GraphDirections.Inbound, HouseHold, [HouseHold1Id]),
            (HouseHold1Id, HouseHold, GraphDirections.Outbound, StateOrProvince, [StateId]),
            (Municipality3Id, Municipality, GraphDirections.Outbound, Country, [CountryId])
        ];

    [Theory]
    [MemberData(nameof(WritePaths))]
    public async Task IndirectNavigation_ReturnsTheItemsAndTotalOfTheRecursiveDirectWalk(string writePath)
    {
        var repository = await SeedAsync(writePath);

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        foreach (var navigation in Navigations)
        {
            var walked = await WalkDirectAsync(repository, session, navigation.Origin, navigation.OriginType,
                navigation.Direction, navigation.TargetType);
            Assert.Equal(navigation.Expected.OrderBy(x => x), walked.OrderBy(x => x));

            var indirect = await IndirectAsync(repository, session, navigation.Origin, navigation.OriginType,
                navigation.Direction, navigation.TargetType, null, null);
            Assert.Equal(walked.Count, indirect.TotalCount);
            Assert.Equal(walked.OrderBy(x => x), indirect.Items.Select(i => i.RtId).OrderBy(x => x));
            Assert.All(indirect.Items, i => Assert.Equal(navigation.TargetType, i.CkTypeId));
        }

        await session.CommitTransactionAsync();
    }

    [Theory]
    [MemberData(nameof(WritePaths))]
    public async Task IndirectNavigation_PagesAndCountOnly_KeepTheTotal(string writePath)
    {
        var repository = await SeedAsync(writePath);
        var expected = new[] { Municipality1Id, Municipality2Id, Municipality3Id };

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var firstPage = await IndirectAsync(repository, session, StateId, StateOrProvince, GraphDirections.Inbound,
            Municipality, null, 2);
        var secondPage = await IndirectAsync(repository, session, StateId, StateOrProvince, GraphDirections.Inbound,
            Municipality, 2, 2);
        var countOnly = await IndirectAsync(repository, session, StateId, StateOrProvince, GraphDirections.Inbound,
            Municipality, null, 0);
        var outboundCountOnly = await IndirectAsync(repository, session, HouseHold1Id, HouseHold,
            GraphDirections.Outbound, Country, null, 0);

        await session.CommitTransactionAsync();

        Assert.Equal(3, firstPage.TotalCount);
        Assert.Equal(2, firstPage.Items.Count());
        Assert.Equal(3, secondPage.TotalCount);
        Assert.Single(secondPage.Items);
        Assert.All(firstPage.Items.Concat(secondPage.Items), i => Assert.Contains(i.RtId, expected));

        Assert.Equal(3, countOnly.TotalCount);
        Assert.Empty(countOnly.Items);
        Assert.Equal(1, outboundCountOnly.TotalCount);
        Assert.Empty(outboundCountOnly.Items);
    }

    [Theory]
    [MemberData(nameof(WritePaths))]
    public async Task IndirectNavigation_SingleOriginOverload_FindsTheTargets(string writePath)
    {
        var repository = await SeedAsync(writePath);

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();

        var inbound = await repository.GetIndirectRtAssociationTargetsAsync(session,
            new RtEntityId(StateOrProvince, StateId), SystemCkIds.RtCkParentChildRoleId, Municipality,
            GraphDirections.Inbound);
        var outbound = await repository.GetIndirectRtAssociationTargetsAsync(session,
            new RtEntityId(HouseHold, HouseHold1Id), SystemCkIds.RtCkParentChildRoleId, District,
            GraphDirections.Outbound);

        await session.CommitTransactionAsync();

        Assert.Equal(3, inbound.TotalCount);
        Assert.Equal(3, inbound.Items.Count());
        Assert.Equal(1, outbound.TotalCount);
        Assert.Equal(District1Id, Assert.Single(outbound.Items).RtId);
    }

    private async Task<ITenantRepository> SeedAsync(string writePath)
    {
        await fixture.ResetTenantAsync();
        var systemContext = fixture.GetSystemContext();
        var operationResult = new OperationResult();
        await systemContext.ImportCkModelAsync(TestV2ModelId, operationResult);
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());

        var repository = systemContext.GetTenantRepository();
        if (writePath == "RuntimeImport")
        {
            var importRtModelCommand = fixture.GetService<IImportRtModelCommand>();
            await importRtModelCommand.ImportAsync(repository, "testData/indirectNavigationTestV2RtModel.yaml",
                ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert);
            return repository;
        }

        var entities = new (RtCkId<CkTypeId> Type, OctoObjectId Id, string Name)[]
        {
            (Country, CountryId, "Country"),
            (StateOrProvince, StateId, "State"),
            (District, District1Id, "District 1"),
            (District, District2Id, "District 2"),
            (Municipality, Municipality1Id, "Municipality 1"),
            (Municipality, Municipality2Id, "Municipality 2"),
            (Municipality, Municipality3Id, "Municipality 3"),
            (HouseHold, HouseHold1Id, "Household 1")
        };
        var parentChild = new (RtEntityId Child, RtEntityId Parent)[]
        {
            (new RtEntityId(StateOrProvince, StateId), new RtEntityId(Country, CountryId)),
            (new RtEntityId(District, District1Id), new RtEntityId(StateOrProvince, StateId)),
            (new RtEntityId(District, District2Id), new RtEntityId(StateOrProvince, StateId)),
            (new RtEntityId(Municipality, Municipality1Id), new RtEntityId(District, District1Id)),
            (new RtEntityId(Municipality, Municipality2Id), new RtEntityId(District, District1Id)),
            (new RtEntityId(Municipality, Municipality3Id), new RtEntityId(District, District2Id)),
            (new RtEntityId(HouseHold, HouseHold1Id), new RtEntityId(Municipality, Municipality1Id))
        };

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var writeResult = new OperationResult();
        await repository.ApplyChangesAsync(session,
            entities.Select(e => (IEntityUpdateInfo<RtEntity>)EntityUpdateInfo<RtEntity>.CreateInsert(
                new RtEntity(e.Type, e.Id, e.Type == Country
                    ? new Dictionary<string, object?> { { "DisplayName", e.Name }, { "ISOCode", "XX" } }
                    : new Dictionary<string, object?> { { "DisplayName", e.Name } }))).ToList(),
            parentChild.Select(a => AssociationUpdateInfo.CreateInsert(a.Child, a.Parent,
                SystemCkIds.RtCkParentChildRoleId)).ToList(),
            writeResult);
        Assert.False(writeResult.HasErrors, writeResult.GetMessages());
        await session.CommitTransactionAsync();
        return repository;
    }

    private static async Task<IResultSet<RtEntity>> IndirectAsync(ITenantRepository repository,
        IOctoSession session, OctoObjectId origin, RtCkId<CkTypeId> originType, GraphDirections direction,
        RtCkId<CkTypeId> targetType, int? skip, int? take)
    {
        var result = await repository.GetIndirectRtAssociationTargetsAsync(session, [origin], originType,
            SystemCkIds.RtCkParentChildRoleId, direction, null, targetType, RtEntityQueryOptions.Create(), skip,
            take);
        Assert.True(result.TryGetValue(new RtEntityId(originType, origin), out var resultSet),
            $"no result for origin {origin}");
        return resultSet;
    }

    /// <summary>
    ///     Follows the direct navigation level by level over every location type and keeps the targets of the
    ///     asked type.
    /// </summary>
    private static async Task<List<OctoObjectId>> WalkDirectAsync(ITenantRepository repository,
        IOctoSession session, OctoObjectId origin, RtCkId<CkTypeId> originType, GraphDirections direction,
        RtCkId<CkTypeId> targetType)
    {
        var found = new List<OctoObjectId>();
        var visited = new HashSet<OctoObjectId> { origin };
        var frontier = new Queue<RtEntityId>();
        frontier.Enqueue(new RtEntityId(originType, origin));
        while (frontier.Count > 0)
        {
            var node = frontier.Dequeue();
            var direct = await repository.GetRtAssociationTargetsAsync(session, [node.RtId], node.CkTypeId,
                SystemCkIds.RtCkParentChildRoleId, LocationTypes, direction, null, RtEntityQueryOptions.Create());
            if (!direct.TryGetValue(node, out var targets))
            {
                continue;
            }

            foreach (var target in targets.Items)
            {
                if (!visited.Add(target.RtId))
                {
                    continue;
                }

                if (target.CkTypeId == targetType)
                {
                    found.Add(target.RtId);
                }

                frontier.Enqueue(new RtEntityId(target.CkTypeId!, target.RtId));
            }
        }

        return found;
    }
}
