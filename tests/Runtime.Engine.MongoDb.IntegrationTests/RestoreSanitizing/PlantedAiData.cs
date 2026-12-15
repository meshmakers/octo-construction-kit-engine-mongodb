using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     Raw <c>System.Ai</c> entities planted into a tenant database before it is dumped: the credential types a restore
///     never takes over (a token lease, a credential binding of kind <c>DevSshAuthorizedKey</c>, a binding of a type
///     derived from <c>AiCredentialBinding</c> and a credential ticket), the registries and history it keeps, and an
///     <c>OwnsAiResource</c> edge from the agent configuration to each of them. A binding shares its collection with the
///     agent configuration, so only the CK type tells them apart.
/// </summary>
internal sealed class PlantedAiData
{
    internal const string DerivedBindingCkTypeId = "Custom.SshKeys/TeamSshKeyBinding";
    private const string ConfigurationCollection = "RtEntity_SystemConfiguration";
    private const string EntityCollection = "RtEntity_SystemAiEntity";
    private const string InheritanceCollection = "CkTypeInheritance";

    internal static readonly string[] StrippedCkTypeIds =
        ["System.Ai/AiTokenLease", "System.Ai/AiCredentialBinding", DerivedBindingCkTypeId, "System.Ai/AiCredentialTicket"];

    internal static readonly string[] KeptCkTypeIds =
    [
        "System.Ai/AiAgentConfig", "System.Ai/AiToolPolicy", "System.Ai/AiQuotaLimit", "System.Ai/AiKnowledgeSource",
        "System.Ai/AiPromptTemplate", "System.Ai/AiAgentJob", "System.Ai/AiAgentSession", "System.Ai/AiSessionEvent",
        "System.Ai/AiUsageRecord", "System.Ai/AiAuditEvent", "System.Ai/KnowledgePage"
    ];

    internal Dictionary<string, ObjectId> EntityIdsByCkType { get; } = [];
    internal ObjectId AgentConfigId => EntityIdsByCkType["System.Ai/AiAgentConfig"];

    internal static async Task<PlantedAiData> PlantAsync(IMongoDatabase database)
    {
        var planted = new PlantedAiData();
        await planted.WriteAsync(database);
        return planted;
    }

    internal static string CollectionOf(string ckTypeId) =>
        ckTypeId.EndsWith("AiCredentialBinding", StringComparison.Ordinal) ||
        ckTypeId == DerivedBindingCkTypeId ||
        ckTypeId == "System.Ai/AiAgentConfig"
            ? ConfigurationCollection
            : EntityCollection;

    private async Task WriteAsync(IMongoDatabase database)
    {
        await PlantDerivedBindingTypeAsync(database);
        foreach (var ckTypeId in KeptCkTypeIds.Concat(StrippedCkTypeIds))
        {
            var entityId = ObjectId.GenerateNewId();
            EntityIdsByCkType[ckTypeId] = entityId;
            await database.GetCollection<BsonDocument>(CollectionOf(ckTypeId))
                .InsertOneAsync(AiEntity(entityId, ckTypeId), cancellationToken: TestContext.Current.CancellationToken);
        }

        var ownershipEdges = EntityIdsByCkType
            .Where(entry => entry.Key != "System.Ai/AiAgentConfig")
            .Select(entry => OwnsAiResource(entry.Value, entry.Key));
        await database.GetCollection<BsonDocument>(PlantedTenantData.AssociationCollection)
            .InsertManyAsync(ownershipEdges, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task PlantDerivedBindingTypeAsync(IMongoDatabase database)
    {
        var inheritances = database.GetCollection<BsonDocument>(InheritanceCollection);
        var template = await inheritances.Find(FilterDefinition<BsonDocument>.Empty)
            .FirstAsync(TestContext.Current.CancellationToken);
        var derivedBindingRow = template.DeepClone().AsBsonDocument;
        derivedBindingRow["_id"] = ObjectId.GenerateNewId();
        derivedBindingRow["ckModelId"] = "Custom.SshKeys-1.0.0";
        derivedBindingRow["baseCkTypeId"] = "System.Ai-4.11.0/AiCredentialBinding";
        derivedBindingRow["inheritorCkTypeId"] = "Custom.SshKeys-1.0.0/TeamSshKeyBinding";
        await inheritances.InsertOneAsync(derivedBindingRow, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static BsonDocument AiEntity(ObjectId entityId, string ckTypeId)
    {
        var attributes = new BsonDocument { { "name", ckTypeId } };
        if (ckTypeId == "System.Ai/AiCredentialBinding")
        {
            attributes["credentialKind"] = "DevSshAuthorizedKey";
            attributes["encryptedValue"] = "enc:v2:planted";
        }

        return new BsonDocument { { "_id", entityId }, { "ckTypeId", ckTypeId }, { "attributes", attributes } };
    }

    private BsonDocument OwnsAiResource(ObjectId resourceId, string resourceCkTypeId) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { "originRtId", resourceId },
        { "originCkTypeId", resourceCkTypeId },
        { "targetRtId", AgentConfigId },
        { "targetCkTypeId", "System.Ai/AiAgentConfig" },
        { "associationRoleId", "System.Ai/OwnsAiResource" }
    };
}
