using Meshmakers.Common.Shared;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>
///     Removes from a restored, not yet attached tenant database what a restore never takes over from an archive, and
///     replaces the identity data of a foreign archive with the target tenant's own. Works on the raw collections: the
///     archive's documents were never written through the repository, so none of its write rules applies to them.
/// </summary>
internal class RestoredTenantSanitizer(
    IAdminRepositoryAccess adminRepositoryAccess,
    IOptions<OctoSystemConfiguration> systemConfiguration,
    ILogger<RestoredTenantSanitizer> logger)
{
    private const string AssociationCollectionName = "RtAssociation";
    private const string IdentityCollectionPrefix = "RtEntity_SystemIdentity";
    private const string ShadowPrincipalPattern = "^xt_";
    internal const string IdentityCkTypePattern = @"^System\.Identity(-[0-9][^/]*)?/";
    private const string IdentityServiceOnlyCkTypePattern =
        @"^System\.Identity(-[0-9][^/]*)?/(DataProtectionKey|VerifiedExternalIdentifier)$";

    private const string UserCollectionName = "RtEntity_SystemIdentityUser";
    private const string ClientCollectionName = "RtEntity_SystemIdentityClient";
    private const string ClientMirrorCollectionName = "RtEntity_SystemIdentityClientMirror";
    private const string MirrorChildTenantIdName = "childTenantId";
    private const string PipelineExecutionCollectionName = "RtEntity_SystemCommunicationPipelineExecution";

    private static readonly string[] AlwaysClearedCollectionNames =
    [
        "RtEntity_SystemIdentityOAuthToken",
        "RtEntity_SystemIdentityOAuthAuthorization",
        "RtEntity_SystemIdentityPersistedGrant",
        "RtEntity_SystemIdentityServerSideSession",
        "RtEntity_SystemCommunicationSecretDefault"
    ];

    private static readonly string[] IdentityServiceOnlyCollectionNames =
    [
        "RtEntity_SystemIdentityDataProtectionKey",
        "RtEntity_SystemIdentityVerifiedExternalIdentifier"
    ];

    private static readonly string[] SealedCallerAttributePaths =
        [.. AttributePaths("sealedCaller"), .. AttributePaths("callerAccessToken")];

    /// <summary>
    ///     The source the archive's ownership marker records, read from <paramref name="scratchDatabaseName" /> into which
    ///     only that marker was restored; <c>null</c> when the archive carries none.
    /// </summary>
    public async Task<ArchiveSourceTenant?> ReadArchiveSourceAsync(string scratchDatabaseName,
        CancellationToken cancellationToken)
    {
        var marker = await OpenDatabase(scratchDatabaseName)
            .GetCollection<TenantOwnershipRecord>(TenantOwnershipStore.CollectionName)
            .Find(record => record.Id == TenantOwnershipRecord.DocumentId)
            .FirstOrDefaultAsync(cancellationToken);
        return marker == null ? null : new ArchiveSourceTenant(marker.TenantId, marker.OwnerSystemDatabaseName);
    }

    /// <summary>
    ///     Strips <paramref name="databaseName" />: shadow users and clients (<c>xt_</c>) with their associations, client
    ///     mirror copies (re-created from the parent by the identity service's mirror reconciliation), persisted OAuth
    ///     tokens, authorizations, grants and sessions, secret defaults, data protection keys and verified external
    ///     identifiers with every association that names one, the sealed caller of executions, and every client mirror
    ///     row whose child tenant is not in <paramref name="mirrorChildTenantIds" />, the <c>System.Ai</c> credentials and
    ///     every sync origin a restore of <paramref name="restoredTenantId" /> does not keep. For
    ///     <see cref="RestoredIdentityHandling.DroppedForeignArchive" /> the archive's identity data goes first and the
    ///     identity data of <paramref name="targetIdentityDatabaseName" />, when given, takes its place.
    /// </summary>
    public virtual async Task<RestoreSanitizeReport> SanitizeAsync(string databaseName, string restoredTenantId,
        RestoredIdentityHandling identityHandling, string? targetIdentityDatabaseName,
        IReadOnlySet<string> mirrorChildTenantIds, CancellationToken cancellationToken)
    {
        var database = OpenDatabase(databaseName);
        if (identityHandling == RestoredIdentityHandling.DroppedForeignArchive)
        {
            await RemoveIdentityDataAsync(database, cancellationToken);
            if (targetIdentityDatabaseName != null)
            {
                await CopyIdentityDataAsync(OpenDatabase(targetIdentityDatabaseName), database, cancellationToken);
            }
        }

        var shadowUsers = await RemoveEntitiesAsync(database, UserCollectionName,
            ShadowNameFilter("userName", "normalizedUserName"), cancellationToken);
        var shadowClients = await RemoveEntitiesAsync(database, ClientCollectionName,
            ShadowNameFilter("clientId"), cancellationToken);
        var mirrorCopies = await RemoveEntitiesAsync(database, ClientCollectionName, MirrorCopyFilter(),
            cancellationToken);
        var foreignMirrorRows = await RemoveMirrorRowsOutsideAsync(database, mirrorChildTenantIds,
            cancellationToken);
        foreach (var collectionName in AlwaysClearedCollectionNames)
        {
            await database.GetCollection<BsonDocument>(collectionName)
                .DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken);
        }

        long identityServiceOnlyEntities = 0;
        foreach (var collectionName in IdentityServiceOnlyCollectionNames)
        {
            identityServiceOnlyEntities += await RemoveEntitiesAsync(database, collectionName,
                FilterDefinition<BsonDocument>.Empty, cancellationToken);
        }

        await Associations(database).DeleteManyAsync(TouchesIdentityServiceOnlyTypeFilter(), cancellationToken);
        await RemoveSealedCallersAsync(database, cancellationToken);
        var removedAiCredentials = await AiCredentialStripper.RemoveAsync(database, cancellationToken);
        var strippedSyncOrigins = await SyncOriginStripper.StripAsync(database, identityHandling, restoredTenantId,
            cancellationToken);
        logger.LogInformation(
            "Restored database '{DatabaseName}': identity data {IdentityHandling}; removed {ShadowUsers} shadow users, " +
            "{ShadowClients} shadow clients, {MirrorCopies} client mirror copies, {ForeignMirrorRows} mirror rows naming " +
            "a tenant outside its subtree and {IdentityServiceOnlyEntities} data protection keys and verified external " +
            "identifiers, {AiCredentials} AI credentials and {SyncOrigins} sync origins; cleared tokens, " +
            "authorizations, grants, sessions, secret defaults and sealed callers",
            databaseName, identityHandling, shadowUsers, shadowClients, mirrorCopies, foreignMirrorRows,
            identityServiceOnlyEntities, removedAiCredentials, strippedSyncOrigins.Count);
        return new RestoreSanitizeReport(strippedSyncOrigins, removedAiCredentials);
    }

    private async Task RemoveIdentityDataAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        foreach (var collectionName in await IdentityCollectionNamesAsync(database, cancellationToken))
        {
            await database.GetCollection<BsonDocument>(collectionName)
                .DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken);
        }

        await Associations(database).DeleteManyAsync(TouchesIdentityFilter(), cancellationToken);
    }

    private static async Task CopyIdentityDataAsync(IMongoDatabase targetIdentityDatabase,
        IMongoDatabase restoredDatabase, CancellationToken cancellationToken)
    {
        var copiedCollectionNames = (await IdentityCollectionNamesAsync(targetIdentityDatabase, cancellationToken))
            .Except(AlwaysClearedCollectionNames, StringComparer.Ordinal)
            .Except(IdentityServiceOnlyCollectionNames, StringComparer.Ordinal);
        foreach (var collectionName in copiedCollectionNames)
        {
            var documents = await targetIdentityDatabase.GetCollection<BsonDocument>(collectionName)
                .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(cancellationToken);
            await UpsertAsync(restoredDatabase.GetCollection<BsonDocument>(collectionName), documents,
                cancellationToken);
        }

        var identityAssociations = await Associations(targetIdentityDatabase)
            .Find(BetweenIdentitiesFilter()).ToListAsync(cancellationToken);
        await UpsertAsync(Associations(restoredDatabase), identityAssociations, cancellationToken);
    }

    internal static async Task<long> RemoveEntitiesAsync(IMongoDatabase database, string collectionName,
        FilterDefinition<BsonDocument> filter, CancellationToken cancellationToken)
    {
        var collection = database.GetCollection<BsonDocument>(collectionName);
        var removedIds = await collection.Find(filter).Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);
        if (removedIds.Count == 0)
        {
            return 0;
        }

        var idValues = removedIds.Select(document => document["_id"]).ToList();
        var idsAsText = idValues.Select(id => (BsonValue)id.ToString()!);
        var allIdForms = idValues.Concat(idsAsText).ToList();
        await collection.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", idValues), cancellationToken);
        await Associations(database).DeleteManyAsync(Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.In("originRtId", allIdForms),
            Builders<BsonDocument>.Filter.In("targetRtId", allIdForms)), cancellationToken);
        return idValues.Count;
    }

    private static async Task<long> RemoveMirrorRowsOutsideAsync(IMongoDatabase database,
        IReadOnlySet<string> mirrorChildTenantIds, CancellationToken cancellationToken)
    {
        var mirrorRows = await database.GetCollection<BsonDocument>(ClientMirrorCollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty)
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("attributes"))
            .ToListAsync(cancellationToken);
        var rowIdsOutside = mirrorRows
            .Where(row => !NamesOnlyRegisteredDescendants(row, mirrorChildTenantIds))
            .Select(row => row["_id"])
            .ToList();
        return await RemoveEntitiesAsync(database, ClientMirrorCollectionName,
            Builders<BsonDocument>.Filter.In("_id", rowIdsOutside), cancellationToken);
    }

    private static bool NamesOnlyRegisteredDescendants(BsonDocument mirrorRow,
        IReadOnlySet<string> mirrorChildTenantIds)
    {
        var attributes = mirrorRow.GetValue("attributes", BsonNull.Value);
        if (!attributes.IsBsonDocument)
        {
            return false;
        }

        var namedChildTenantIds = AttributeKeySpellings(MirrorChildTenantIdName)
            .Where(attributes.AsBsonDocument.Contains)
            .Select(key => attributes.AsBsonDocument[key])
            .Select(value => value.IsString ? value.AsString.Trim() : string.Empty)
            .ToList();
        return namedChildTenantIds.Count > 0 && namedChildTenantIds.All(mirrorChildTenantIds.Contains);
    }

    private static async Task RemoveSealedCallersAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        var update = Builders<BsonDocument>.Update.Combine(
            SealedCallerAttributePaths.Select(path => Builders<BsonDocument>.Update.Unset(path)));
        var anySealedCaller = Builders<BsonDocument>.Filter.Or(
            SealedCallerAttributePaths.Select(path => Builders<BsonDocument>.Filter.Exists(path)));
        await database.GetCollection<BsonDocument>(PipelineExecutionCollectionName)
            .UpdateManyAsync(anySealedCaller, update, cancellationToken: cancellationToken);
    }

    private static async Task UpsertAsync(IMongoCollection<BsonDocument> collection,
        IReadOnlyCollection<BsonDocument> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return;
        }

        var replacements = documents.Select(document => new ReplaceOneModel<BsonDocument>(
            Builders<BsonDocument>.Filter.Eq("_id", document["_id"]), document) { IsUpsert = true });
        await collection.BulkWriteAsync(replacements, cancellationToken: cancellationToken);
    }

    private static Task<IReadOnlyList<string>> IdentityCollectionNamesAsync(IMongoDatabase database,
        CancellationToken cancellationToken) =>
        CollectionNamesStartingWithAsync(database, IdentityCollectionPrefix, cancellationToken);

    internal static async Task<IReadOnlyList<string>> CollectionNamesStartingWithAsync(IMongoDatabase database,
        string collectionNamePrefix, CancellationToken cancellationToken)
    {
        var collectionNames = await (await database.ListCollectionNamesAsync(cancellationToken: cancellationToken))
            .ToListAsync(cancellationToken);
        return collectionNames.Where(name => name.StartsWith(collectionNamePrefix, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    ///     The stored keys an attribute is read from: the repository maps a key to its attribute by upper-casing only
    ///     the first character, so an archive can carry either spelling.
    /// </summary>
    private static string[] AttributeKeySpellings(string camelCaseName) =>
        [camelCaseName, camelCaseName.ToPascalCase()];

    private static IEnumerable<string> AttributePaths(string camelCaseName) =>
        AttributeKeySpellings(camelCaseName).Select(key => "attributes." + key);

    private static FilterDefinition<BsonDocument> ShadowNameFilter(params string[] attributeNames) =>
        Builders<BsonDocument>.Filter.Or(attributeNames.SelectMany(AttributePaths).Select(path =>
            Builders<BsonDocument>.Filter.Regex(path, new BsonRegularExpression(ShadowPrincipalPattern, "i"))));

    private static FilterDefinition<BsonDocument> MirrorCopyFilter() =>
        Builders<BsonDocument>.Filter.Or(AttributePaths("provisionedByParentTenantId").Select(path =>
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Exists(path),
                Builders<BsonDocument>.Filter.Ne(path, BsonNull.Value),
                Builders<BsonDocument>.Filter.Ne(path, string.Empty))));

    private static FilterDefinition<BsonDocument> TouchesIdentityFilter() =>
        Builders<BsonDocument>.Filter.Or(IsIdentityType("originCkTypeId"), IsIdentityType("targetCkTypeId"));

    private static FilterDefinition<BsonDocument> TouchesIdentityServiceOnlyTypeFilter()
    {
        var identityServiceOnlyType = new BsonRegularExpression(IdentityServiceOnlyCkTypePattern);
        return Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Regex("originCkTypeId", identityServiceOnlyType),
            Builders<BsonDocument>.Filter.Regex("targetCkTypeId", identityServiceOnlyType));
    }

    private static FilterDefinition<BsonDocument> BetweenIdentitiesFilter() =>
        Builders<BsonDocument>.Filter.And(IsIdentityType("originCkTypeId"), IsIdentityType("targetCkTypeId"));

    private static FilterDefinition<BsonDocument> IsIdentityType(string ckTypeIdPath) =>
        Builders<BsonDocument>.Filter.Regex(ckTypeIdPath, new BsonRegularExpression(IdentityCkTypePattern));

    internal static IMongoCollection<BsonDocument> Associations(IMongoDatabase database) =>
        database.GetCollection<BsonDocument>(AssociationCollectionName);

    private IMongoDatabase OpenDatabase(string databaseName)
    {
        var adminClient = adminRepositoryAccess.GetRepositoryClient(systemConfiguration.Value.SystemDatabaseName);
        return ((MongoRepository)adminClient.GetRepository(databaseName)).Database;
    }
}
