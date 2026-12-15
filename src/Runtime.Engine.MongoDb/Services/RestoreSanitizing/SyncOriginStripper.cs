using System.Text.RegularExpressions;

using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>An origin a restore removed: the entity, its CK type and the source tenant the origin named, if any.</summary>
internal sealed record StrippedSyncOrigin(string RtId, string CkTypeId, string? SourceTenantId);

/// <summary>
///     Removes the sync origin (<c>RtSyncOrigin</c>, the mark of a master-data copy) a restore must not take over. An
///     origin is kept only from the tenant's own archive, under the camel key the write guard reads, on an entity that is
///     not a <c>System.Identity</c> entity, naming a source tenant other than the restored one and the entity's own id as
///     the source id. Every other origin is unset, the entity stays.
/// </summary>
internal static class SyncOriginStripper
{
    private const string EntityCollectionPrefix = "RtEntity_";
    private const string OriginKey = "rtSyncOrigin";
    private const string PascalOriginKey = "RtSyncOrigin";
    private const string OriginPath = "attributes." + OriginKey;
    private const string PascalOriginPath = "attributes." + PascalOriginKey;

    private static readonly Regex IdentityCkType = new(RestoredTenantSanitizer.IdentityCkTypePattern);

    public static async Task<IReadOnlyList<StrippedSyncOrigin>> StripAsync(IMongoDatabase database,
        RestoredIdentityHandling identityHandling, string restoredTenantId, CancellationToken cancellationToken)
    {
        var strippedOrigins = new List<StrippedSyncOrigin>();
        var keepsValidOrigins = identityHandling == RestoredIdentityHandling.KeptFromOwnArchive;
        var entityCollectionNames = await RestoredTenantSanitizer.CollectionNamesStartingWithAsync(database,
            EntityCollectionPrefix, cancellationToken);
        foreach (var collectionName in entityCollectionNames)
        {
            var collection = database.GetCollection<BsonDocument>(collectionName);
            var entitiesWithOrigin = await collection.Find(CarriesAnOriginFilter())
                .Project(Builders<BsonDocument>.Projection.Include("_id").Include("ckTypeId").Include(OriginPath)
                    .Include(PascalOriginPath))
                .ToListAsync(cancellationToken);
            var originsToStrip = entitiesWithOrigin
                .Where(entity => !(keepsValidOrigins && IsValidCopy(entity, restoredTenantId)))
                .ToList();
            if (originsToStrip.Count == 0)
            {
                continue;
            }

            var strippedIds = originsToStrip.Select(entity => entity["_id"]).ToList();
            await collection.UpdateManyAsync(Builders<BsonDocument>.Filter.In("_id", strippedIds),
                Builders<BsonDocument>.Update.Unset(OriginPath).Unset(PascalOriginPath),
                cancellationToken: cancellationToken);
            strippedOrigins.AddRange(originsToStrip.Select(Describe));
        }

        return strippedOrigins;
    }

    private static bool IsValidCopy(BsonDocument entity, string restoredTenantId)
    {
        var attributes = entity["attributes"].AsBsonDocument;
        if (attributes.Contains(PascalOriginKey) || IsIdentityEntity(entity))
        {
            return false;
        }

        var sourceTenantId = OriginMember(attributes, "sourceTenantId");
        var sourceRtId = OriginMember(attributes, "sourceRtId");
        var namesAnotherTenant = !string.IsNullOrWhiteSpace(sourceTenantId) &&
                                 !string.Equals(sourceTenantId.Trim(), restoredTenantId.Trim(),
                                     StringComparison.OrdinalIgnoreCase);
        var namesItsOwnId = sourceRtId != null &&
                            string.Equals(sourceRtId, entity["_id"].ToString(), StringComparison.OrdinalIgnoreCase);
        return namesAnotherTenant && namesItsOwnId;
    }

    private static bool IsIdentityEntity(BsonDocument entity)
    {
        var ckTypeId = entity.GetValue("ckTypeId", BsonNull.Value);
        return ckTypeId.IsString && IdentityCkType.IsMatch(ckTypeId.AsString);
    }

    private static string? OriginMember(BsonDocument attributes, string memberName)
    {
        var origin = attributes.GetValue(OriginKey, BsonNull.Value);
        if (!origin.IsBsonDocument)
        {
            return null;
        }

        var originAttributes = origin.AsBsonDocument.GetValue("attributes", BsonNull.Value);
        if (!originAttributes.IsBsonDocument)
        {
            return null;
        }

        var member = originAttributes.AsBsonDocument.GetValue(memberName, BsonNull.Value);
        return member.IsString ? member.AsString : null;
    }

    private static StrippedSyncOrigin Describe(BsonDocument entity)
    {
        var ckTypeId = entity.GetValue("ckTypeId", BsonNull.Value);
        var attributes = entity["attributes"].AsBsonDocument;
        return new StrippedSyncOrigin(entity["_id"].ToString()!, ckTypeId.IsString ? ckTypeId.AsString : "unknown",
            OriginMember(attributes, "sourceTenantId"));
    }

    private static FilterDefinition<BsonDocument> CarriesAnOriginFilter() =>
        Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Exists(OriginPath),
            Builders<BsonDocument>.Filter.Exists(PascalOriginPath));
}
