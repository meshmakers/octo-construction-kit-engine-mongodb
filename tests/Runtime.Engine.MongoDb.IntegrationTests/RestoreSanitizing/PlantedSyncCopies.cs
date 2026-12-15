using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     Synced copies in a tenant before it is dumped: one copy of <see cref="SourceTenant" /> written by its sync writer
///     the way the sync does, and raw entities whose origin a restore must never keep - the origin under the Pascal key,
///     one whose source id is not the entity's id, one naming the tenant itself, one without a source tenant, and a
///     <c>System.Identity</c> role with an otherwise valid origin.
/// </summary>
internal sealed class PlantedSyncCopies
{
    internal const string SourceTenant = "group-a";
    internal static readonly RtCkId<CkTypeId> EntityType = new("Test/SeedGuardEntity");

    internal static readonly RtSecurityContext Caller =
        RtSecurityContext.ForUser("caller-1", ["TenantManagement"], RtPrincipalKind.Interactive);

    private const string OriginKey = "rtSyncOrigin";

    internal OctoObjectId ValidCopyId { get; private set; }
    internal ObjectId PascalKeyOriginId { get; } = ObjectId.GenerateNewId();
    internal ObjectId MismatchedSourceRtId { get; } = ObjectId.GenerateNewId();
    internal ObjectId OwnTenantAsSourceId { get; } = ObjectId.GenerateNewId();
    internal ObjectId MissingSourceTenantId { get; } = ObjectId.GenerateNewId();
    internal ObjectId IdentityRoleId { get; } = ObjectId.GenerateNewId();

    internal IEnumerable<ObjectId> MalformedOriginIds =>
        [PascalKeyOriginId, MismatchedSourceRtId, OwnTenantAsSourceId, MissingSourceTenantId];

    internal IEnumerable<ObjectId> AlwaysStrippedIds => [.. MalformedOriginIds, IdentityRoleId];

    internal static async Task<PlantedSyncCopies> PlantAsync(RestoreScenario scenario, string tenantId,
        string databaseName)
    {
        var tenantContext = await scenario.SystemContext.GetChildTenantContextAsync(tenantId);
        await tenantContext.ImportCkModelAsync(new CkModelId("Test"), new OperationResult());
        var planted = new PlantedSyncCopies();
        planted.ValidCopyId = await InsertCopyAsync(tenantContext.GetTenantRepository());
        await planted.PlantInvalidOriginsAsync(scenario.Database(databaseName), tenantId);
        return planted;
    }

    internal static RtEntity Entity(OctoObjectId rtId, string text, string? originSourceTenant = null)
    {
        var attributes = new Dictionary<string, object?> { { "GuardText", text } };
        if (originSourceTenant != null)
        {
            attributes[SyncOriginWriteRules.AttributeName] = new RtSyncOriginRecord
            {
                SourceTenantId = originSourceTenant, SourceRtId = rtId.ToString(), SyncedAt = DateTime.UtcNow
            };
        }

        return new RtEntity(EntityType, rtId, attributes);
    }

    internal static async Task WriteAsync(IOctoSession session, ITenantRepository repository,
        IEntityUpdateInfo<RtEntity> update)
    {
        session.StartTransaction();
        await repository.ApplyChangesAsync(session, [update], new OperationResult());
        await session.CommitTransactionAsync();
    }

    internal static async Task<BsonDocument?> FindRawAsync(IMongoDatabase database, BsonValue id)
    {
        var collectionNames = await (await database.ListCollectionNamesAsync(
            cancellationToken: TestContext.Current.CancellationToken)).ToListAsync(TestContext.Current.CancellationToken);
        foreach (var collectionName in collectionNames.Where(name => name.StartsWith("RtEntity_", StringComparison.Ordinal)))
        {
            var document = await database.GetCollection<BsonDocument>(collectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("_id", id)).FirstOrDefaultAsync(TestContext.Current.CancellationToken);
            if (document != null)
            {
                return document;
            }
        }

        return null;
    }

    internal static bool CarriesAnOrigin(BsonDocument entity)
    {
        var attributes = entity["attributes"].AsBsonDocument;
        return attributes.Contains(OriginKey) || attributes.Contains("RtSyncOrigin");
    }

    private static async Task<OctoObjectId> InsertCopyAsync(ITenantRepository repository)
    {
        var copyId = OctoObjectId.GenerateNewId();
        using var session = await repository.GetSyncWriterSessionAsync(Caller, SourceTenant);
        await WriteAsync(session, repository,
            EntityUpdateInfo<RtEntity>.CreateInsert(Entity(copyId, "copy", SourceTenant)));
        return copyId;
    }

    private async Task PlantInvalidOriginsAsync(IMongoDatabase database, string tenantId)
    {
        var validCopy = await FindRawAsync(database, ObjectId.Parse(ValidCopyId.ToString()));
        Assert.NotNull(validCopy);
        var validOrigin = validCopy["attributes"][OriginKey].AsBsonDocument;

        await database.GetCollection<BsonDocument>(PlantedTenantData.DataCollection).InsertManyAsync(
        [
            CopyWithOrigin(PascalKeyOriginId, "RtSyncOrigin", OriginFor(validOrigin, PascalKeyOriginId)),
            CopyWithOrigin(MismatchedSourceRtId, OriginKey, OriginFor(validOrigin, ObjectId.GenerateNewId())),
            CopyWithOrigin(OwnTenantAsSourceId, OriginKey, OriginFor(validOrigin, OwnTenantAsSourceId, tenantId)),
            CopyWithOrigin(MissingSourceTenantId, OriginKey, WithoutSourceTenant(OriginFor(validOrigin, MissingSourceTenantId)))
        ], cancellationToken: TestContext.Current.CancellationToken);
        var identityRole = CopyWithOrigin(IdentityRoleId, OriginKey, OriginFor(validOrigin, IdentityRoleId));
        identityRole["ckTypeId"] = "System.Identity/Role";
        await database.GetCollection<BsonDocument>(PlantedTenantData.RoleCollection)
            .InsertOneAsync(identityRole, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static BsonDocument OriginFor(BsonDocument validOrigin, ObjectId sourceRtId,
        string sourceTenantId = SourceTenant)
    {
        var origin = validOrigin.DeepClone().AsBsonDocument;
        origin["attributes"]["sourceRtId"] = sourceRtId.ToString();
        origin["attributes"]["sourceTenantId"] = sourceTenantId;
        return origin;
    }

    private static BsonDocument WithoutSourceTenant(BsonDocument origin)
    {
        origin["attributes"].AsBsonDocument.Remove("sourceTenantId");
        return origin;
    }

    private static BsonDocument CopyWithOrigin(ObjectId id, string originKey, BsonDocument origin) => new()
    {
        { "_id", id },
        { "ckTypeId", "Restore.Sample/Data" },
        { "attributes", new BsonDocument { { "name", "planted copy" }, { originKey, origin } } }
    };
}
