using System.Text.RegularExpressions;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>
///     Removes the <c>System.Ai</c> credentials a restore never takes over - token leases, credential bindings (every
///     kind, <c>DevSshAuthorizedKey</c> included) and credential tickets - with every type the restored CK models derive
///     from them and every association naming one. Matched by CK type in every entity collection: a binding shares its
///     collection with the agent configurations, which stay.
/// </summary>
internal static class AiCredentialStripper
{
    private const string EntityCollectionPrefix = "RtEntity_";
    private const string InheritanceCollectionName = "CkTypeInheritance";
    private const string AiModelName = "System.Ai";

    private static readonly string[] CredentialTypeNames = ["AiTokenLease", "AiCredentialBinding", "AiCredentialTicket"];

    public static async Task<long> RemoveAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        var credentialTypeIds = await CredentialTypeIdsAsync(database, cancellationToken);
        var credentialTypeFilter = new BsonRegularExpression(AnyOfTypesPattern(credentialTypeIds), "i");
        long removedEntities = 0;
        var entityCollectionNames =
            await RestoredTenantSanitizer.CollectionNamesStartingWithAsync(database, EntityCollectionPrefix,
                cancellationToken);
        foreach (var collectionName in entityCollectionNames)
        {
            removedEntities += await RestoredTenantSanitizer.RemoveEntitiesAsync(database, collectionName,
                Builders<BsonDocument>.Filter.Regex("ckTypeId", credentialTypeFilter), cancellationToken);
        }

        await RestoredTenantSanitizer.Associations(database).DeleteManyAsync(Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Regex("originCkTypeId", credentialTypeFilter),
            Builders<BsonDocument>.Filter.Regex("targetCkTypeId", credentialTypeFilter)), cancellationToken);
        return removedEntities;
    }

    /// <summary>
    ///     The credential types and, transitively, every type the restored CK models derive from one, each as
    ///     <c>Model/Type</c> without the model version.
    /// </summary>
    private static async Task<IReadOnlySet<string>> CredentialTypeIdsAsync(IMongoDatabase database,
        CancellationToken cancellationToken)
    {
        var inheritanceRows = await database.GetCollection<BsonDocument>(InheritanceCollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty)
            .Project(Builders<BsonDocument>.Projection.Include("baseCkTypeId").Include("inheritorCkTypeId"))
            .ToListAsync(cancellationToken);
        var inheritorsByBase = inheritanceRows
            .Select(row => (Base: TypeIdOf(row, "baseCkTypeId"), Inheritor: TypeIdOf(row, "inheritorCkTypeId")))
            .Where(link => link.Base != null && link.Inheritor != null)
            .ToLookup(link => link.Base!, link => link.Inheritor!, StringComparer.OrdinalIgnoreCase);

        var credentialTypeIds = new HashSet<string>(
            CredentialTypeNames.Select(typeName => $"{AiModelName}/{typeName}"), StringComparer.OrdinalIgnoreCase);
        var typesToVisit = new Queue<string>(credentialTypeIds);
        while (typesToVisit.TryDequeue(out var baseTypeId))
        {
            foreach (var inheritorTypeId in inheritorsByBase[baseTypeId].Where(credentialTypeIds.Add))
            {
                typesToVisit.Enqueue(inheritorTypeId);
            }
        }

        return credentialTypeIds;
    }

    private static string? TypeIdOf(BsonDocument inheritanceRow, string fieldName)
    {
        var typeId = inheritanceRow.GetValue(fieldName, BsonNull.Value);
        return typeId.IsString && typeId.AsString.Contains('/') ? WithoutModelVersion(typeId.AsString) : null;
    }

    private static string WithoutModelVersion(string ckTypeId)
    {
        var separatorIndex = ckTypeId.IndexOf('/');
        var modelId = ckTypeId[..separatorIndex];
        var versionMatch = Regex.Match(modelId, "-[0-9]");
        var modelName = versionMatch.Success ? modelId[..versionMatch.Index] : modelId;
        return modelName + ckTypeId[separatorIndex..];
    }

    private static string AnyOfTypesPattern(IEnumerable<string> ckTypeIds)
    {
        var alternatives = ckTypeIds.Select(ckTypeId =>
        {
            var separatorIndex = ckTypeId.IndexOf('/');
            var modelName = Regex.Escape(ckTypeId[..separatorIndex]);
            var typeName = Regex.Escape(ckTypeId[(separatorIndex + 1)..]);
            return $"{modelName}(-[0-9][^/]*)?/{typeName}";
        });
        return $"^({string.Join("|", alternatives)})$";
    }
}
