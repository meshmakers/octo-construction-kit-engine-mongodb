using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     An association update writes only the fields its document sets: a partial document (the archive of an entity's
///     edges sets only the state) never overwrites the keys of the matched edges with empty values, and a document
///     that sets nothing is refused.
/// </summary>
public class RtAssociationUpdateMapperTests
{
    private static BsonDocument Render(RtAssociation association)
    {
        var update = new RtAssociationMongoDataSourceMapper().ApplyUpdate(association);
        return update.Render(new RenderArgs<RtAssociation>(BsonSerializer.LookupSerializer<RtAssociation>(),
            BsonSerializer.SerializerRegistry)).AsBsonDocument;
    }

    private static IReadOnlyList<string> SetKeys(BsonDocument rendered) =>
        rendered.TryGetValue("$set", out var value) ? value.AsBsonDocument.Names.ToList() : [];

    [Fact]
    public void StateOnlyDocument_SetsOnlyTheState()
    {
        var keys = SetKeys(Render(new RtAssociation { RtState = RtState.Archived }));

        var key = Assert.Single(keys);
        Assert.Equal("rtState", key, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullDocument_SetsEveryKeyField()
    {
        var keys = SetKeys(Render(new RtAssociation
        {
            OriginRtId = OctoObjectId.GenerateNewId(),
            OriginCkTypeId = new RtCkId<CkTypeId>("Test/Customer"),
            TargetRtId = OctoObjectId.GenerateNewId(),
            TargetCkTypeId = new RtCkId<CkTypeId>("Test/Customer"),
            AssociationRoleId = new RtCkId<CkAssociationRoleId>("Test/References")
        }));

        foreach (var field in new[] { "originRtId", "originCkTypeId", "targetRtId", "targetCkTypeId", "associationRoleId" })
        {
            Assert.Contains(keys, k => k.Equals(field, StringComparison.OrdinalIgnoreCase));
        }

        Assert.DoesNotContain(keys, k => k.Equals("rtState", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EmptyDocument_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => new RtAssociationMongoDataSourceMapper().ApplyUpdate(new RtAssociation()));
    }
}
