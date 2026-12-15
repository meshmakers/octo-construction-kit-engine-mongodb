using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSanitizing;

/// <summary>
///     The <c>System.Ai</c> credentials (token leases, credential bindings of every kind and derived type, credential
///     tickets) never come back from an archive, with every association that names one, whatever the archive and also
///     with keepIdentity. They are matched by CK type, not by collection. The agent configurations, policies, quotas,
///     knowledge sources, prompt templates, the history and the knowledge pages come back as they were.
/// </summary>
[Collection(SystemCollection.Name)]
public class RestoreStripsAiCredentialsTests(SystemFixture systemFixture)
{
    [Theory]
    [InlineData(ArchiveRestoreMode.OwnArchive)]
    [InlineData(ArchiveRestoreMode.ForeignArchive)]
    [InlineData(ArchiveRestoreMode.ForeignArchiveWithKeepIdentity)]
    public async Task Restore_RemovesEveryCredentialType_AndKeepsTheRegistriesAndHistory(ArchiveRestoreMode mode)
    {
        await using var scenario = new RestoreScenario(systemFixture);

        var restored = await ArchiveRestore.RestoreAsync(scenario, mode,
            (_, databaseName) => PlantedAiData.PlantAsync(scenario.Database(databaseName)));

        foreach (var strippedCkTypeId in PlantedAiData.StrippedCkTypeIds)
        {
            var entityId = restored.Planted.EntityIdsByCkType[strippedCkTypeId];
            Assert.True(0 == await scenario.CountByIdAsync(restored.DatabaseName,
                PlantedAiData.CollectionOf(strippedCkTypeId), entityId), $"{strippedCkTypeId} must be removed ({mode})");
            Assert.True(0 == await scenario.CountAssociationsOfAsync(restored.DatabaseName, entityId),
                $"The associations of {strippedCkTypeId} must be removed ({mode})");
            Assert.True(0 == await CountAssociationsNamingTypeAsync(scenario, restored.DatabaseName, strippedCkTypeId),
                $"No association may name {strippedCkTypeId} ({mode})");
        }

        foreach (var keptCkTypeId in PlantedAiData.KeptCkTypeIds)
        {
            var entityId = restored.Planted.EntityIdsByCkType[keptCkTypeId];
            Assert.True(1 == await scenario.CountByIdAsync(restored.DatabaseName,
                PlantedAiData.CollectionOf(keptCkTypeId), entityId), $"{keptCkTypeId} must be kept ({mode})");
            if (keptCkTypeId != "System.Ai/AiAgentConfig")
            {
                Assert.True(1 == await scenario.CountAssociationsOfAsync(restored.DatabaseName, entityId),
                    $"The ownership edge of {keptCkTypeId} must be kept ({mode})");
            }
        }
    }

    private static Task<long> CountAssociationsNamingTypeAsync(RestoreScenario scenario, string databaseName,
        string ckTypeId) =>
        scenario.CountAsync(databaseName, PlantedTenantData.AssociationCollection,
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("originCkTypeId", ckTypeId),
                Builders<BsonDocument>.Filter.Eq("targetCkTypeId", ckTypeId)));
}
