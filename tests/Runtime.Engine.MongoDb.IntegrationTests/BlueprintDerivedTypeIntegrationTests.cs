using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
/// AB#11340 - a seed with entities of a base type (Room) and of a type derived from it (TechnicalRoom), against MongoDB:
/// both are stored in one collection and a query for the base type returns both.
/// </summary>
[Collection(BlueprintServiceCollection.Name)]
public class BlueprintDerivedTypeIntegrationTests(BlueprintServiceFixture fixture)
{
    private static readonly BlueprintId V1 = new("TestDerivedBp", "1.0.0");
    private static readonly BlueprintId V2 = new("TestDerivedBp", "2.0.0");
    private static readonly RtCkId<CkTypeId> Room = new("Test/Room");
    private static readonly RtCkId<CkTypeId> TechnicalRoom = new("Test/TechnicalRoom");
    private static readonly RtCkId<CkTypeId> HouseHold = new("Test/HouseHold");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OctoObjectId Id(int number) => new($"6a1134000000000000000{number:d3}");

    private async Task<IRuntimeRepository> RepositoryAsync(string tenantId) =>
        (await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct))!;

    /// <summary>Every room with its stored type, its name and the number of associations to the house.</summary>
    private async Task<List<(string Type, string? WellKnownName, string? Name, int Parents)>> RoomsAsync(string tenantId)
    {
        var repository = await RepositoryAsync(tenantId);
        using var session = await repository.GetSessionAsync();
        var rooms = (await repository.GetRtEntitiesByTypeAsync(session, Room, RtEntityQueryOptions.Create())).Items;
        var result = new List<(string, string?, string?, int)>();
        foreach (var room in rooms.OrderBy(r => r.RtWellKnownName, StringComparer.Ordinal))
        {
            var parents = await repository.GetRtAssociationsAsync(session, new RtEntityId(room.CkTypeId!, room.RtId),
                RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound));
            result.Add((room.CkTypeId!.ToString(), room.RtWellKnownName, room.GetAttributeStringValueOrDefault("Name"),
                parents.Items.Count()));
        }

        return result;
    }

    [Fact]
    public async Task FullUpdate_KeepsDerivedEntitiesOfTheSeed_DeletesDroppedOnes_AndLeavesThoseOfTheTenant()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("derived");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();
            var repository = await RepositoryAsync(tenantId);
            var owned = new List<OctoObjectId>();
            using (var session = await repository.GetSessionAsync())
            {
                foreach (var (type, name) in new[] { (Room, "OwnRoom"), (TechnicalRoom, "OwnTechnical") })
                {
                    var own = await repository.CreateTransientRtEntityByRtCkIdAsync(type);
                    owned.Add(own.RtId);
                    own.RtWellKnownName = name;
                    own.SetAttributeValue("Name", AttributeValueTypesDto.String, name);
                    var changes = new OperationResult();
                    await repository.ApplyChangesAsync(session, [EntityUpdateInfo<RtEntity>.CreateInsert(own)],
                        [AssociationUpdateInfo.CreateInsert(own.ToRtEntityId(), new RtEntityId(HouseHold, Id(1)),
                            new RtCkId<CkAssociationRoleId>("System/ParentChild"))], changes);
                    changes.HasErrors.Should().BeFalse();
                }
            }

            var preview = await service.PreviewUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, Ct);
            var result = await service.ApplyUpdateAsync(tenantId, V2, BlueprintUpdateMode.Full, null, Ct);

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            (await RoomsAsync(tenantId)).Should().Equal(
                ("Test/TechnicalRoom", "Boiler", "Boiler room", 1),
                ("Test/TechnicalRoom", "Changing", "Is technical", 1),
                ("Test/Room", "Kitchen", "Kitchen", 1),
                ("Test/Room", "OwnRoom", "OwnRoom", 1),
                ("Test/TechnicalRoom", "OwnTechnical", "OwnTechnical", 1),
                ("Test/TechnicalRoom", "Server", "Server room v2", 1));
            preview.EntitiesToDelete.Should().Be(2, "OldRoom and OldTechnical");
            result.EntitiesDeleted.Should().Be(2);

            using var read = await repository.GetSessionAsync();
            (await repository.GetRtAssociationsAsync(read, new RtEntityId(HouseHold, Id(1)),
                    RtAssociationExtendedQueryOptions.Create(GraphDirections.Inbound))).Items
                .Select(a => a.OriginRtId).Where(id => !owned.Contains(id)).Should().BeEquivalentTo([Id(2), Id(3), Id(4), Id(7)],
                    "the associations of a deleted derived entity go with it");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact]
    public async Task Uninstall_RemovesBaseAndDerivedEntities()
    {
        var service = fixture.GetBlueprintService();
        var tenantId = await fixture.CreateTestTenantAsync("derivedun");
        try
        {
            (await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct)).IsSuccess.Should().BeTrue();

            var result = await service.UninstallAsync(tenantId, "TestDerivedBp", cascade: false, Ct);

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            result.EntitiesDeleted.Should().Be(7);
            (await RoomsAsync(tenantId)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }
}
