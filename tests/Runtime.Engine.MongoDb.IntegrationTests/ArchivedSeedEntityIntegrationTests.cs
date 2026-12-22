using System.Security.Cryptography;

using FluentAssertions;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.Secrets;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     A plain upsert, a blueprint update and a forced re-apply over entities the tenant changed, archived or
///     not, against the documents MongoDB holds.
/// </summary>
[Collection(BlueprintServiceCollection.Name)]
public class ArchivedSeedEntityIntegrationTests(BlueprintServiceFixture fixture)
{
    private static readonly BlueprintId V1 = new("ArchivedSeedBp", "1.0.0");
    private static readonly BlueprintId V2 = new("ArchivedSeedBp", "2.0.0");
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static readonly (RtCkId<CkTypeId> Type, OctoObjectId Id) Owner =
        (new RtCkId<CkTypeId>("Test/OwnershipEntity"), new OctoObjectId("6a1130210000000000000001"));
    private static readonly (RtCkId<CkTypeId> Type, OctoObjectId Id) Secret =
        (new RtCkId<CkTypeId>("Test/SecretHolder"), new OctoObjectId("6a1130210000000000000002"));
    private static readonly (RtCkId<CkTypeId> Type, OctoObjectId Id) Counter =
        (new RtCkId<CkTypeId>("System/AutoIncrement"), new OctoObjectId("6a1130210000000000000003"));
    private static readonly (RtCkId<CkTypeId> Type, OctoObjectId Id) Item =
        (new RtCkId<CkTypeId>("Test/DeployableItem"), new OctoObjectId("6a1130210000000000000004"));

    private static readonly (RtCkId<CkTypeId> Type, OctoObjectId Id)[] All = [Owner, Secret, Counter, Item];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool> Paths
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var path in new[] { "import", "merge", "full", "reapply" })
            {
                data.Add(path, true);
                data.Add(path, false);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Write_KeepsWhatTheTenantOwns(string path, bool archived)
    {
        var tenantId = await fixture.CreateTestTenantAsync("archseed");
        try
        {
            var service = fixture.GetBlueprintService();
            var install = await service.ApplyBlueprintAsync(tenantId, V1, force: false, Ct);
            install.IsSuccess.Should().BeTrue(string.Join("; ", install.OperationResult.Messages.Select(m => m.MessageText)));
            var repository = (await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct))!;
            await PlayTenantAsync(tenantId, repository);
            if (archived)
            {
                using var session = await repository.GetSessionAsync();
                session.StartTransaction();
                var deleted = new OperationResult();
                await repository.ApplyChangesAsync(session,
                    All.Select(e => EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(e.Type, e.Id))).ToArray(), deleted);
                deleted.HasErrors.Should().BeFalse();
                await session.CommitTransactionAsync();
            }

            var before = await RawAsync(tenantId);
            before[Owner.Id]["attributes"]["tariffRate"].ToDouble().Should().Be(9.75);
            before[Counter.Id]["attributes"]["currentValue"].ToInt64().Should().Be(4711);
            before[Secret.Id]["attributes"]["apiKey"]["e"].AsString.Should().StartWith("enc:v2:");

            string? snapshotId = null;
            switch (path)
            {
                case "import":
                    var seed = Path.Combine(AppContext.BaseDirectory, "TestBlueprints", "blueprints", "v1", "ArchivedSeedBp",
                        "2.0.0", "seed-data", "entities.yaml");
                    await fixture.GetService<IImportRtModelCommand>().ImportAsync(repository, seed,
                        ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert);
                    break;
                case "merge" or "full":
                    var result = await service.ApplyUpdateAsync(tenantId, V2,
                        path == "full" ? BlueprintUpdateMode.Full : BlueprintUpdateMode.Merge,
                        new BlueprintUpdateOptions { Snapshot = BlueprintSnapshotMode.Required }, Ct);
                    result.Success.Should().BeTrue(string.Join("; ", result.Errors));
                    snapshotId = result.SnapshotId;
                    break;
                case "reapply":
                    (await service.ApplyBlueprintAsync(tenantId, V1, force: true, Ct)).IsSuccess.Should().BeTrue();
                    break;
            }

            var after = await RawAsync(tenantId);
            var version = path == "reapply" ? "1.0.0" : "2.0.0";
            // seed-owned values follow the import, every entity is active
            after[Owner.Id]["attributes"]["name"].AsString.Should().Be($"Owner {version}");
            after[Secret.Id]["attributes"]["name"].AsString.Should().Be($"Secret {version}");
            using (var session = await repository.GetSessionAsync())
            {
                foreach (var (type, id) in All)
                {
                    (await repository.GetRtEntitiesByIdAsync(session, type, [id], RtEntityQueryOptions.Create()))
                        .Items.Should().ContainSingle($"{type} is active again");
                    after[id]["rtCreationDateTime"].ToUniversalTime().Should().Be(Created, $"creation stamp of {type}");
                }
            }

            // tenant-owned values and secrets
            after[Owner.Id]["attributes"]["tariffRate"].ToDouble().Should().Be(9.75);
            after[Owner.Id]["attributes"]["apiKey"].Should().Be(before[Owner.Id]["attributes"]["apiKey"]);
            after[Secret.Id]["attributes"]["apiKey"].Should().Be(before[Secret.Id]["attributes"]["apiKey"]);
            after[Secret.Id]["attributes"]["credentials"][0]["attributes"]["value"]
                .Should().Be(before[Secret.Id]["attributes"]["credentials"][0]["attributes"]["value"]);
            after[Secret.Id]["attributes"]["primaryCredential"]["attributes"]["value"]
                .Should().Be(before[Secret.Id]["attributes"]["primaryCredential"]["attributes"]["value"]);
            // the counter, also the one of a fiscal year
            after[Counter.Id]["attributes"]["currentValue"].ToInt64().Should().Be(4711);
            var period = after[Counter.Id]["attributes"]["periods"].AsBsonArray.Should().ContainSingle().Subject["attributes"];
            (period["fiscalYear"].ToInt64(), period["currentValue"].ToInt64()).Should().Be((2026, 42));

            // runtime state: of the import over an archived entity, of the tenant otherwise
            after[Owner.Id]["attributes"]["syncCursor"].AsString.Should().Be(archived ? "seed-cursor" : "cursor-42");
            after[Item.Id]["attributes"]["itemDeployState"].ToInt32().Should().Be(archived ? 0 : 2);

            if (snapshotId != null)
            {
                await AssertBackupAsync(tenantId, snapshotId, archived);
            }
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    private async Task AssertBackupAsync(string tenantId, string snapshotId, bool archived)
    {
        var store = new EntityBlueprintSnapshotStore(fixture.GetRuntimeRepositoryProvider(),
            Options.Create(new BlueprintSnapshotOptions()), NullLogger<EntityBlueprintSnapshotStore>.Instance);
        var entities = (await store.GetAsync(tenantId, snapshotId, Ct))!.Entities;
        foreach (var (type, id) in All)
        {
            var entity = entities.Single(e => e.RtId == id.ToString());
            entity.Action.Should().Be(BlueprintSnapshotAction.Changed, type.ToString());
            entity.StateBefore.Should().Be(archived ? RtState.Archived : null, type.ToString());
        }

        var owner = entities.Single(e => e.RtId == Owner.Id.ToString());
        owner.Attributes.Single(a => a.Name == "Name").Before.ToString().Should().Contain("Owner 1.0.0");
        owner.Attributes.Should().NotContain(a => a.Name == "TariffRate", "the import keeps it");
        var item = entities.Single(e => e.RtId == Item.Id.ToString());
        if (archived)
        {
            owner.Attributes.Single(a => a.Name == "SyncCursor").Before.ToString().Should().Contain("cursor-42");
            item.Attributes.Single(a => a.Name == "ItemDeployState").Before.ToString().Should().Contain("2");
        }
        else
        {
            owner.Attributes.Should().NotContain(a => a.Name == "SyncCursor");
            item.Attributes.Should().NotContain(a => a.Name == "ItemDeployState");
        }
    }

    private async Task PlayTenantAsync(string tenantId, IRuntimeRepository repository)
    {
        var protector = CreateProtector();
        RtRecord Credential(string key, string value)
        {
            var record = new RtRecord { CkRecordId = new RtCkId<CkRecordId>("Test/CredentialEntry") };
            record.SetAttributeRawValue("Key", key);
            record.SetAttributeValue("Value", AttributeValueTypesDto.Secret, protector.Protect(value));
            return record;
        }

        async Task UpdateAsync((RtCkId<CkTypeId> Type, OctoObjectId Id) entity, Action<RtEntity> change)
        {
            var update = new RtEntity(entity.Type, entity.Id, new Dictionary<string, object?>());
            change(update);
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            await repository.UpdateOneRtEntityByIdAsync(session, entity.Type, entity.Id, update);
            await session.CommitTransactionAsync();
        }

        await UpdateAsync(Owner, e =>
        {
            e.SetAttributeRawValue("TariffRate", 9.75);
            e.SetAttributeRawValue("SyncCursor", "cursor-42");
            e.SetAttributeRawValue("ApiKey", "DUMMY-OWNER-KEY");
        });
        await UpdateAsync(Secret, e =>
        {
            e.SetAttributeValue("ApiKey", AttributeValueTypesDto.Secret, protector.Protect("DUMMY-A"));
            e.SetAttributeRawValue("Credentials", new List<RtRecord> { Credential("k1", "DUMMY-B") });
            e.SetAttributeRawValue("PrimaryCredential", Credential("p1", "DUMMY-C"));
        });
        await UpdateAsync(Item, e => e.SetAttributeRawValue("ItemDeployState", 2));
        await UpdateAsync(Counter, e =>
        {
            var period = new RtRecord { CkRecordId = new RtCkId<CkRecordId>("System/AutoIncrementPeriod") };
            period.SetAttributeRawValue("FiscalYear", 2026);
            period.SetAttributeRawValue("CurrentValue", 42);
            e.SetAttributeRawValue("CurrentValue", 4711);
            e.SetAttributeRawValue("Periods", new List<RtRecord> { period });
        });

        foreach (var (_, id) in All)
        {
            var (collection, _) = await FindRawAsync(GetTenantDatabase(tenantId), id);
            await collection.UpdateOneAsync(new BsonDocument("_id", new ObjectId(id.ToString())),
                new BsonDocument("$set", new BsonDocument("rtCreationDateTime", Created)), cancellationToken: Ct);
        }
    }

    private async Task<Dictionary<OctoObjectId, BsonDocument>> RawAsync(string tenantId)
    {
        var documents = new Dictionary<OctoObjectId, BsonDocument>();
        foreach (var (_, id) in All)
        {
            documents[id] = (await FindRawAsync(GetTenantDatabase(tenantId), id)).Document;
        }

        return documents;
    }

    private static ISecretAttributeProtector CreateProtector()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRuntimeEngine();
        services.Configure<SecretEncryptionOptions>(options =>
        {
            options.Keys["t1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            options.ActiveKeyId = "t1";
        });
        return services.BuildServiceProvider().GetRequiredService<ISecretAttributeProtector>();
    }

    private IMongoDatabase GetTenantDatabase(string tenantId)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var urlBuilder = new MongoUrlBuilder
        {
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };
        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(tenantId.ToLowerInvariant());
    }

    private static async Task<(IMongoCollection<BsonDocument> Collection, BsonDocument Document)> FindRawAsync(
        IMongoDatabase database, OctoObjectId rtId)
    {
        var filter = new BsonDocument("_id", new ObjectId(rtId.ToString()));
        using var cursor = await database.ListCollectionNamesAsync(cancellationToken: Ct);
        foreach (var name in (await cursor.ToListAsync(Ct)).Where(n => n.StartsWith("RtEntity_", StringComparison.Ordinal)))
        {
            var collection = database.GetCollection<BsonDocument>(name);
            var document = await collection.Find(filter).FirstOrDefaultAsync(Ct);
            if (document != null)
            {
                return (collection, document);
            }
        }

        throw new InvalidOperationException($"No stored document with _id {rtId}.");
    }
}
