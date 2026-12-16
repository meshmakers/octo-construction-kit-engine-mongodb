using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

internal sealed class PlantedTenantData
{
    internal const string UserCollection = "RtEntity_SystemIdentityUser";
    internal const string RoleCollection = "RtEntity_SystemIdentityRole";
    internal const string ClientCollection = "RtEntity_SystemIdentityClient";
    internal const string AssociationCollection = "RtAssociation";
    internal const string SecretDefaultCollection = "RtEntity_SystemCommunicationSecretDefault";
    internal const string DataCollection = "RtEntity_RestoreSampleData";
    internal const string DataProtectionKeyCollection = "RtEntity_SystemIdentityDataProtectionKey";
    internal const string VerifiedExternalIdentifierCollection = "RtEntity_SystemIdentityVerifiedExternalIdentifier";

    internal static readonly string[] SessionCollections =
    [
        "RtEntity_SystemIdentityOAuthToken",
        "RtEntity_SystemIdentityOAuthAuthorization",
        "RtEntity_SystemIdentityPersistedGrant",
        "RtEntity_SystemIdentityServerSideSession"
    ];

    private PlantedTenantData(string userName, string dataMarker)
    {
        UserName = userName;
        DataMarker = dataMarker;
    }

    internal string UserName { get; }
    internal string DataMarker { get; }
    internal ObjectId UserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId RoleId { get; } = ObjectId.GenerateNewId();
    internal ObjectId ShadowUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId ShadowClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId MirrorClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId OwnClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId PascalKeyShadowUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId PascalKeyShadowClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId PascalKeyMirrorClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId WrappedShadowUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId WrappedShadowClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId WrappedKeyMirrorClientId { get; } = ObjectId.GenerateNewId();
    internal ObjectId ShadowOnlyInNormalizedNameUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId ShadowOnlyInPascalNormalizedNameUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId OnlyUserNameWrappedUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId OnlyNormalizedNameWrappedUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId NullAndWrappedNameArrayUserId { get; } = ObjectId.GenerateNewId();
    internal ObjectId DataProtectionKeyId { get; } = ObjectId.GenerateNewId();
    internal ObjectId VerifiedIdentifierId { get; } = ObjectId.GenerateNewId();
    internal ObjectId OrphanVerifiedIdentifierId { get; } = ObjectId.GenerateNewId();
    internal ObjectId DataId { get; } = ObjectId.GenerateNewId();

    internal static async Task<PlantedTenantData> PlantAsync(IMongoDatabase database, string userName,
        string dataMarker)
    {
        var planted = new PlantedTenantData(userName, dataMarker);
        await planted.WriteAsync(database);
        return planted;
    }

    private async Task WriteAsync(IMongoDatabase database)
    {
        await Insert(database, UserCollection,
            Entity(UserId, "System.Identity/User", ("userName", UserName), ("normalizedUserName", UserName.ToUpperInvariant())),
            Entity(ShadowUserId, "System.Identity/User", ("userName", "xt_parenttenant_victim"),
                ("normalizedUserName", "XT_PARENTTENANT_VICTIM")),
            Entity(PascalKeyShadowUserId, "System.Identity/User", ("UserName", "xt_parenttenant_other"),
                ("normalizedUserName", "ALICE")),
            Entity(WrappedShadowUserId, "System.Identity/User", ("userName", Wrapped("xt_parenttenant_hidden")),
                ("normalizedUserName", Wrapped("XT_PARENTTENANT_HIDDEN"))),
            Entity(ShadowOnlyInNormalizedNameUserId, "System.Identity/User", ("userName", "bob"),
                ("normalizedUserName", "XT_PARENTTENANT_BOB")),
            Entity(ShadowOnlyInPascalNormalizedNameUserId, "System.Identity/User", ("userName", "carol"),
                ("NormalizedUserName", "XT_PARENTTENANT_CAROL")),
            Entity(OnlyUserNameWrappedUserId, "System.Identity/User", ("userName", Wrapped("xt_parenttenant_dave")),
                ("normalizedUserName", "DAVE")),
            Entity(OnlyNormalizedNameWrappedUserId, "System.Identity/User", ("userName", "erin"),
                ("normalizedUserName", Wrapped("XT_PARENTTENANT_ERIN"))),
            Entity(NullAndWrappedNameArrayUserId, "System.Identity/User",
                ("userName", new BsonArray { BsonNull.Value, Wrapped("xt_parenttenant_victim") }),
                ("normalizedUserName", "FRANK")));
        await Insert(database, RoleCollection, Entity(RoleId, "System.Identity/Role", ("name", "Admins")));
        await Insert(database, ClientCollection,
            Entity(OwnClientId, "System.Identity/Client", ("clientId", "tenant-app")),
            Entity(ShadowClientId, "System.Identity/Client", ("clientId", "XT_parenttenant_service")),
            Entity(MirrorClientId, "System.Identity/Client", ("clientId", "parent-app"),
                ("provisionedByParentTenantId", "parenttenant")),
            Entity(PascalKeyShadowClientId, "System.Identity/Client", ("ClientId", "xt_parenttenant_worker")),
            Entity(PascalKeyMirrorClientId, "System.Identity/Client", ("clientId", "parent-portal"),
                ("ProvisionedByParentTenantId", "parenttenant")),
            Entity(WrappedShadowClientId, "System.Identity/Client", ("clientId", Wrapped("xt_parenttenant_hidden"))),
            Entity(WrappedKeyMirrorClientId, "System.Identity/Client", ("clientId", "parent-hidden"),
                ("provisionedByParentTenantId", Wrapped("parenttenant"))));
        await Insert(database, AssociationCollection,
            RoleAssignment(UserId, "System.Identity/User"),
            RoleAssignment(ShadowUserId, "System.Identity/User"),
            RoleAssignment(ShadowClientId, "System.Identity/Client"),
            RoleAssignment(MirrorClientId, "System.Identity/Client"),
            RoleAssignment(PascalKeyShadowUserId, "System.Identity/User"),
            RoleAssignment(WrappedShadowUserId, "System.Identity/User"),
            RoleAssignment(WrappedShadowClientId, "System.Identity/Client"),
            RoleAssignment(ShadowOnlyInNormalizedNameUserId, "System.Identity/User"),
            RoleAssignment(ShadowOnlyInPascalNormalizedNameUserId, "System.Identity/User"),
            RoleAssignment(OnlyUserNameWrappedUserId, "System.Identity/User"),
            RoleAssignment(OnlyNormalizedNameWrappedUserId, "System.Identity/User"),
            RoleAssignment(NullAndWrappedNameArrayUserId, "System.Identity/User"));
        foreach (var sessionCollection in SessionCollections)
        {
            await Insert(database, sessionCollection,
                Entity(ObjectId.GenerateNewId(), "System.Identity/Session", ("subjectId", UserId.ToString())));
        }

        await Insert(database, SecretDefaultCollection,
            Entity(ObjectId.GenerateNewId(), "System.Communication/SecretDefault", ("name", "planted-default")));
        await Insert(database, DataProtectionKeyCollection,
            Entity(DataProtectionKeyId, "System.Identity/DataProtectionKey", ("friendlyName", "planted-key")));
        await Insert(database, VerifiedExternalIdentifierCollection,
            Entity(VerifiedIdentifierId, "System.Identity/VerifiedExternalIdentifier",
                ("identifierValue", "+430000000000"), ("enrollmentTrust", "Strong")));
        await Insert(database, AssociationCollection,
            IdentifiesUser(VerifiedIdentifierId),
            IdentifiesUser(OrphanVerifiedIdentifierId));
        await Insert(database, AssociationCollection,
            ReferenceFromData(ShadowUserId, "System.Identity/User"),
            ReferenceFromData(ShadowClientId, "System.Identity/Client"),
            ReferenceFromData(MirrorClientId, "System.Identity/Client"),
            ReferenceFromData(VerifiedIdentifierId, "System.Identity/VerifiedExternalIdentifier"));
        await Insert(database, DataCollection,
            Entity(DataId, "Restore.Sample/Data", ("name", DataMarker)));
    }

    private BsonDocument ReferenceFromData(ObjectId targetId, string targetCkTypeId) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { "originRtId", DataId },
        { "originCkTypeId", "Restore.Sample/Data" },
        { "targetRtId", targetId },
        { "targetCkTypeId", targetCkTypeId },
        { "associationRoleId", "Restore.Sample/References" }
    };

    private BsonDocument IdentifiesUser(ObjectId verifiedIdentifierId) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { "originRtId", verifiedIdentifierId },
        { "originCkTypeId", "System.Identity/VerifiedExternalIdentifier" },
        { "targetRtId", UserId },
        { "targetCkTypeId", "System.Identity/User" },
        { "associationRoleId", "System.Identity/IdentifiesUser" }
    };

    private BsonDocument RoleAssignment(ObjectId originId, string originCkTypeId) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { "originRtId", originId },
        { "originCkTypeId", originCkTypeId },
        { "targetRtId", RoleId },
        { "targetCkTypeId", "System.Identity/Role" },
        { "associationRoleId", "System.Identity/AssignedRole" }
    };

    private static BsonDocument Wrapped(string value) => new() { { "_v", value } };

    private static BsonDocument Entity(ObjectId id, string ckTypeId, params (string Name, BsonValue Value)[] attributes)
    {
        var attributeDocument = new BsonDocument();
        foreach (var (name, value) in attributes)
        {
            attributeDocument[name] = value;
        }

        return new BsonDocument { { "_id", id }, { "ckTypeId", ckTypeId }, { "attributes", attributeDocument } };
    }

    private static Task Insert(IMongoDatabase database, string collectionName, params BsonDocument[] documents) =>
        database.GetCollection<BsonDocument>(collectionName)
            .InsertManyAsync(documents, cancellationToken: TestContext.Current.CancellationToken);
}
