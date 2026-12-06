using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelRepositories;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers.Repository;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9787: the CK model import of a new tenant runs its two transactions (the <c>Importing</c> row and the element
///     import) through one helper that re-runs a transaction as a whole when MongoDB aborts it as retryable. Under cache
///     pressure mongod rolls a transaction back as WriteConflict (112) with the label <c>TransientTransactionError</c>
///     (CI builds 137225, 70685, 67261); before the fix that turned tenant creation, and with it the release train, red.
///     The abort is injected deterministically with the <c>failCommand</c> fail point (the shared container runs with
///     <c>enableTestCommands=1</c>), filtered to one collection of the tenant the test creates, so no other test of the
///     run is touched.
/// </summary>
/// <remarks>
///     The fail point is server-wide (one configuration per name), so the tests share one collection and run one after
///     the other; the namespace filter keeps the tests of other collections out of it.
/// </remarks>
[Collection(CkModelImportMigrationCollection.Name)]
public class CkModelImportTransientRetryIntegrationTests(CkModelImportMigrationFixture fixture)
{
    private const string AssociationRoleCollection = "CkAssociationRole";
    private const string CkModelCollection = "CkModel";
    private const string CkEnumCollection = "CkEnum";
    private const int WriteConflict = 112;

    // TransactionTooLargeForCache: mongod's non-transient abort of a transaction that alone outgrows the cache. It
    // carries no TransientTransactionError label and must never be retried.
    private const int TransactionTooLargeForCache = 388;

    /// <summary>
    ///     <c>CkAssociationRole</c>: the first insert of the element import transaction (build 137225);
    ///     <c>CkModel</c>: the insert of the <c>Importing</c> row (build 67261).
    /// </summary>
    [Theory]
    [InlineData(AssociationRoleCollection)]
    [InlineData(CkModelCollection)]
    public async Task TenantCreation_TransientAbortOfAnImportTransaction_IsRetriedAndTheTenantIsAsWithoutTheFault(
        string collection)
    {
        var reference = NewTenantId("retryref");
        var tenantId = NewTenantId("retry");
        try
        {
            await CreateChildAsync(reference);
            var expectedRoles = await ReadSortedAsync(reference, AssociationRoleCollection);
            Assert.NotEmpty(expectedRoles);

            long timesFired;
            var enteredBefore = await EnableFailPointAsync(tenantId, collection, times: 1, WriteConflict,
                ["TransientTransactionError"]);
            try
            {
                await CreateChildAsync(tenantId);
            }
            finally
            {
                timesFired = await DisableFailPointAsync() - enteredBefore;
            }

            Assert.Equal(1, timesFired);
            Assert.True(await IsChildExistingAsync(tenantId));
            // The same association role documents as the tenant created without the fault, field by field.
            Assert.Equal(expectedRoles, await ReadSortedAsync(tenantId, AssociationRoleCollection));
            // The same CkModel rows, every one Available: no Importing row left behind by the aborted attempt.
            Assert.Equal(await ModelStatesAsync(reference), await ModelStatesAsync(tenantId));
            Assert.All(await ModelStatesAsync(tenantId), row => Assert.Equal((int)ModelState.Available, row.State));
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), reference);
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    [Fact]
    public async Task TenantCreation_NonTransientAbortOfTheElementImport_IsNotRetriedAndReachesTheCaller()
    {
        var tenantId = NewTenantId("noretry");
        try
        {
            long timesFired;
            // times: 3 — every retry would hit the fail point again; one hit proves there was none.
            var enteredBefore = await EnableFailPointAsync(tenantId, AssociationRoleCollection, times: 3,
                TransactionTooLargeForCache, []);
            MongoCommandException? caught;
            try
            {
                var exception = await Record.ExceptionAsync(() => CreateChildAsync(tenantId));
                Assert.NotNull(exception);
                caught = FindMongoCommandException(exception!);
            }
            finally
            {
                timesFired = await DisableFailPointAsync() - enteredBefore;
            }

            Assert.NotNull(caught);
            Assert.Equal(TransactionTooLargeForCache, caught!.Code);
            Assert.Equal("TransactionTooLargeForCache", caught.CodeName);
            Assert.Empty(caught.ErrorLabels);
            Assert.Equal(1, timesFired);
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    /// <summary>
    ///     A re-import of a model whose extensible enum has tenant extension values, with a transient abort of the element
    ///     import (the first insert into <c>CkEnum</c>, after the extension values were merged into the in-memory model).
    ///     The retried attempt must start from the compiled enum values again (snapshot/restore before every attempt):
    ///     the stored enum holds every extension value exactly once and no compiled value an extension overrides, and the
    ///     override is audited once, naming the compiled value it replaced. Without the restore the second attempt merges
    ///     into the values of the first one: the stored values come out the same (the merge replaces by key), but every
    ///     extension value is audited as overriding itself (checked by removing the restore: two audit calls, "Mine"
    ///     over "Mine" instead of "Mine" over "Medium").
    /// </summary>
    /// <remarks>
    ///     The re-import is of the same version over a <c>ResolveFailed</c> row: an <c>Available</c> row of the same
    ///     version short-circuits the import. The extension values are matched by the version-less enum id, so
    ///     the same merge also runs on a version change (see the <c>VersionUpgrade_</c>/<c>VersionDowngrade_</c> tests).
    /// </remarks>
    [Fact]
    public async Task ReImport_TransientAbortOfTheElementImport_KeepsEveryExtensionValueOnceAndAuditsTheOverrideOnce()
    {
        var tenantId = NewTenantId("retryenum");
        var modelId = new CkModelId("RetryEnum-1.0.0");
        var enumId = new CkId<CkEnumId>(modelId, new CkEnumId("Shade-1"));
        try
        {
            await CreateChildAsync(tenantId);
            var system = await InstalledSystemAsync(tenantId);
            var auditTrail = A.Fake<ICkModelImportAuditTrail>();
            var repository = new DatabaseCkModelRepository(NullLogger<DatabaseCkModelRepository>.Instance,
                fixture.GetService<IRepositoryModelResolver>(), auditTrail);
            var source = NewSourceIdentifier(tenantId);

            await repository.UpdateModelAsync(ShadeModel(modelId, system, (0, "Light"), (1, "Dark")), source);
            await repository.CustomizeCkEnumAsync(enumId,
            [
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 2, Name = "Mine", IsExtension = true }
                },
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 10, Name = "Custom", IsExtension = true }
                }
            ], source);
            await Database(tenantId.ToLowerInvariant()).GetCollection<BsonDocument>(CkModelCollection).UpdateOneAsync(
                new BsonDocument("_id", modelId.FullName),
                new BsonDocument("$set", new BsonDocument("modelState", (int)ModelState.ResolveFailed)),
                cancellationToken: TestContext.Current.CancellationToken);
            Fake.ClearRecordedCalls(auditTrail);

            // The re-imported model now defines key 2 itself; the tenant's extension value "Mine" overrides it.
            long timesFired;
            var enteredBefore = await EnableFailPointAsync(tenantId, CkEnumCollection, times: 1, WriteConflict,
                ["TransientTransactionError"]);
            try
            {
                await repository.UpdateModelAsync(
                    ShadeModel(modelId, system, (0, "Light"), (1, "Dark"), (2, "Medium")), source);
            }
            finally
            {
                timesFired = await DisableFailPointAsync() - enteredBefore;
            }

            Assert.Equal(1, timesFired);
            // Every CkEnum row of the model name (System's enums live in the same collection).
            var shade = Assert.Single(await ReadSortedAsync(tenantId, CkEnumCollection),
                row => row["ckModelId"].AsString.StartsWith("RetryEnum-", StringComparison.Ordinal));
            Assert.Equal(enumId.FullName, shade["_id"].AsString);
            var values = shade["values"].AsBsonArray.Select(v => v.AsBsonDocument)
                .Select(v => (Key: v["key"].ToInt32(), Name: v["name"].AsString,
                    IsExtension: v.GetValue("isExtension", false).ToBoolean()))
                .OrderBy(v => v.Key).ToList();
            Assert.Equal(
                new (int Key, string Name, bool IsExtension)[]
                    { (0, "Light", false), (1, "Dark", false), (2, "Mine", true), (10, "Custom", true) }, values);
            Assert.Equal(new (string Id, int State)[] { (modelId.FullName, (int)ModelState.Available) },
                (await ModelStatesAsync(tenantId)).Where(row => row.Id.StartsWith("RetryEnum-", StringComparison.Ordinal)));
            A.CallTo(() => auditTrail.RecordExtensibleEnumValueOverrideAsync(null, null!, null!, null!, null!, 0))
                .WithAnyArguments().MustHaveHappenedOnceExactly();
            A.CallTo(() => auditTrail.RecordExtensibleEnumValueOverrideAsync(tenantId, modelId, enumId, "Medium", "Mine", 2))
                .MustHaveHappenedOnceExactly();
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    /// <summary>
    ///     A version upgrade of a model whose extensible enum has tenant extension values. The installed enum row
    ///     is <c>Model-1.0.0/Shade-1</c>, the imported one <c>Model-1.1.0/Shade-1</c>; the extension values must be
    ///     carried over to the row of the new version before <c>DeletePreviousVersion</c> removes the old one. Suspected
    ///     defect (fixed): <c>PreserveExtensibleEnumValues</c> matched the rows by the versioned enum id, so an upgrade
    ///     never matched and the tenant's values were lost.
    /// </summary>
    [Fact]
    public async Task VersionUpgrade_ExtensibleEnumWithTenantExtensionValues_KeepsTheExtensionValues()
    {
        var tenantId = NewTenantId("upgenum");
        var oldModelId = new CkModelId("UpgradeEnum-1.0.0");
        var newModelId = new CkModelId("UpgradeEnum-1.1.0");
        var oldEnumId = new CkId<CkEnumId>(oldModelId, new CkEnumId("Shade-1"));
        var newEnumId = new CkId<CkEnumId>(newModelId, new CkEnumId("Shade-1"));
        try
        {
            await CreateChildAsync(tenantId);
            var system = await InstalledSystemAsync(tenantId);
            var repository = new DatabaseCkModelRepository(NullLogger<DatabaseCkModelRepository>.Instance,
                fixture.GetService<IRepositoryModelResolver>(), A.Fake<ICkModelImportAuditTrail>());
            var source = NewSourceIdentifier(tenantId);

            await repository.UpdateModelAsync(ShadeModel(oldModelId, system, (0, "Light"), (1, "Dark")), source);
            await repository.CustomizeCkEnumAsync(oldEnumId,
            [
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 10, Name = "Custom", IsExtension = true }
                }
            ], source);

            // Precondition: the extension value is stored on the row of the installed version.
            var before = Assert.Single(await ReadSortedAsync(tenantId, CkEnumCollection),
                row => row["ckModelId"].AsString.StartsWith("UpgradeEnum-", StringComparison.Ordinal));
            Assert.Equal(oldEnumId.FullName, before["_id"].AsString);
            Assert.Contains((10, "Custom", true), EnumValues(before));

            // The upgrade: same enum, same compiled values, new model version.
            await repository.UpdateModelAsync(ShadeModel(newModelId, system, (0, "Light"), (1, "Dark")), source);

            Assert.Equal(new (string Id, int State)[] { (newModelId.FullName, (int)ModelState.Available) },
                (await ModelStatesAsync(tenantId)).Where(row => row.Id.StartsWith("UpgradeEnum-", StringComparison.Ordinal)));
            var after = Assert.Single(await ReadSortedAsync(tenantId, CkEnumCollection),
                row => row["ckModelId"].AsString.StartsWith("UpgradeEnum-", StringComparison.Ordinal));
            Assert.Equal(newEnumId.FullName, after["_id"].AsString);
            Assert.Equal(
                new (int Key, string Name, bool IsExtension)[] { (0, "Light", false), (1, "Dark", false), (10, "Custom", true) },
                EnumValues(after));
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    /// <summary>
    ///     A version downgrade (1.1.0 back to 1.0.0) keeps the tenant's extension values too: every version
    ///     change runs the same merge, not only an upgrade.
    /// </summary>
    [Fact]
    public async Task VersionDowngrade_ExtensibleEnumWithTenantExtensionValues_KeepsTheExtensionValues()
    {
        var tenantId = NewTenantId("dwnenum");
        var installedModelId = new CkModelId("DowngradeEnum-1.1.0");
        var olderModelId = new CkModelId("DowngradeEnum-1.0.0");
        var installedEnumId = new CkId<CkEnumId>(installedModelId, new CkEnumId("Shade-1"));
        var olderEnumId = new CkId<CkEnumId>(olderModelId, new CkEnumId("Shade-1"));
        try
        {
            await CreateChildAsync(tenantId);
            var system = await InstalledSystemAsync(tenantId);
            var repository = new DatabaseCkModelRepository(NullLogger<DatabaseCkModelRepository>.Instance,
                fixture.GetService<IRepositoryModelResolver>(), A.Fake<ICkModelImportAuditTrail>());
            var source = NewSourceIdentifier(tenantId);

            await repository.UpdateModelAsync(ShadeModel(installedModelId, system, (0, "Light"), (1, "Dark")), source);
            await repository.CustomizeCkEnumAsync(installedEnumId,
            [
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 10, Name = "Custom", IsExtension = true }
                }
            ], source);

            await repository.UpdateModelAsync(ShadeModel(olderModelId, system, (0, "Light"), (1, "Dark")), source);

            Assert.Equal(new (string Id, int State)[] { (olderModelId.FullName, (int)ModelState.Available) },
                (await ModelStatesAsync(tenantId)).Where(row => row.Id.StartsWith("DowngradeEnum-", StringComparison.Ordinal)));
            var after = Assert.Single(await ReadSortedAsync(tenantId, CkEnumCollection),
                row => row["ckModelId"].AsString.StartsWith("DowngradeEnum-", StringComparison.Ordinal));
            Assert.Equal(olderEnumId.FullName, after["_id"].AsString);
            Assert.Equal(
                new (int Key, string Name, bool IsExtension)[] { (0, "Light", false), (1, "Dark", false), (10, "Custom", true) },
                EnumValues(after));
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    /// <summary>
    ///     The new model version now defines a key the tenant extended (key 2). Consistent with the same-version
    ///     path (see the re-import test above): the tenant's extension value wins over the model's value, the key is stored once
    ///     (no duplicate), and the override is audited exactly once on the enum of the new version.
    /// </summary>
    [Fact]
    public async Task VersionUpgrade_NewVersionDefinesTheExtensionKey_ExtensionWinsOnceAndTheOverrideIsAuditedOnce()
    {
        var tenantId = NewTenantId("colenum");
        var oldModelId = new CkModelId("CollideEnum-1.0.0");
        var newModelId = new CkModelId("CollideEnum-1.1.0");
        var oldEnumId = new CkId<CkEnumId>(oldModelId, new CkEnumId("Shade-1"));
        var newEnumId = new CkId<CkEnumId>(newModelId, new CkEnumId("Shade-1"));
        try
        {
            await CreateChildAsync(tenantId);
            var system = await InstalledSystemAsync(tenantId);
            var auditTrail = A.Fake<ICkModelImportAuditTrail>();
            var repository = new DatabaseCkModelRepository(NullLogger<DatabaseCkModelRepository>.Instance,
                fixture.GetService<IRepositoryModelResolver>(), auditTrail);
            var source = NewSourceIdentifier(tenantId);

            await repository.UpdateModelAsync(ShadeModel(oldModelId, system, (0, "Light"), (1, "Dark")), source);
            await repository.CustomizeCkEnumAsync(oldEnumId,
            [
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 2, Name = "Mine", IsExtension = true }
                },
                new CkEnumUpdate
                {
                    Operation = CkExtensionUpdateOperations.Insert,
                    Value = new CkEnumValueDto { Key = 10, Name = "Custom", IsExtension = true }
                }
            ], source);
            Fake.ClearRecordedCalls(auditTrail);

            await repository.UpdateModelAsync(
                ShadeModel(newModelId, system, (0, "Light"), (1, "Dark"), (2, "Medium")), source);

            Assert.Equal(new (string Id, int State)[] { (newModelId.FullName, (int)ModelState.Available) },
                (await ModelStatesAsync(tenantId)).Where(row => row.Id.StartsWith("CollideEnum-", StringComparison.Ordinal)));
            var after = Assert.Single(await ReadSortedAsync(tenantId, CkEnumCollection),
                row => row["ckModelId"].AsString.StartsWith("CollideEnum-", StringComparison.Ordinal));
            Assert.Equal(newEnumId.FullName, after["_id"].AsString);
            Assert.Equal(
                new (int Key, string Name, bool IsExtension)[]
                    { (0, "Light", false), (1, "Dark", false), (2, "Mine", true), (10, "Custom", true) },
                EnumValues(after));
            A.CallTo(() => auditTrail.RecordExtensibleEnumValueOverrideAsync(null, null!, null!, null!, null!, 0))
                .WithAnyArguments().MustHaveHappenedOnceExactly();
            A.CallTo(() => auditTrail.RecordExtensibleEnumValueOverrideAsync(tenantId, newModelId, newEnumId, "Medium", "Mine", 2))
                .MustHaveHappenedOnceExactly();
        }
        finally
        {
            await ThrowawayTenant.DropAsync(fixture.GetSystemContext(), tenantId);
            await DropDatabaseAsync(tenantId);
        }
    }

    private static List<(int Key, string Name, bool IsExtension)> EnumValues(BsonDocument enumRow) =>
        enumRow["values"].AsBsonArray.Select(v => v.AsBsonDocument)
            .Select(v => (Key: v["key"].ToInt32(), Name: v["name"].AsString,
                IsExtension: v.GetValue("isExtension", false).ToBoolean()))
            .OrderBy(v => v.Key).ToList();

    /// <summary>A model with one extensible enum <c>Shade-1</c> holding <paramref name="values" />.</summary>
    private static CkCompiledModelRoot ShadeModel(CkModelId modelId, CkModelId system,
        params (int Key, string Name)[] values) => new()
    {
        ModelId = modelId,
        Description = "AB#9787 extensible enum re-import under a transient abort",
        Dependencies = [system],
        Enums =
        [
            new CkEnumDto
            {
                EnumId = new CkEnumId("Shade-1"),
                IsExtensible = true,
                Values = values.Select(v => new CkEnumValueDto { Key = v.Key, Name = v.Name }).ToList()
            }
        ]
    };

    private async Task<CkModelId> InstalledSystemAsync(string tenantId)
    {
        var row = await Database(tenantId.ToLowerInvariant()).GetCollection<BsonDocument>(CkModelCollection)
            .Find(new BsonDocument("modelId", "System")).SingleAsync(TestContext.Current.CancellationToken);
        return new CkModelId(row["_id"].AsString);
    }

    private TenantDatabaseSourceIdentifier NewSourceIdentifier(string tenantId)
    {
        var databaseName = tenantId.ToLowerInvariant();
        var dataSource = new MongoDbRepositoryDataSource(NullLogger<MongoDbRepositoryDataSource>.Instance,
            fixture.GetService<IAdminRepositoryAccess>().GetRepositoryClient(databaseName), databaseName, tenantId);
        return new TenantDatabaseSourceIdentifier(null, dataSource, tenantId);
    }

    private static string NewTenantId(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20];

    private static MongoCommandException? FindMongoCommandException(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is MongoCommandException commandException)
            {
                return commandException;
            }
        }

        return null;
    }

    /// <summary>
    ///     Arms the fail point for inserts into <paramref name="collection" /> of the tenant's database. Returns how often
    ///     it was entered before: mongod keeps that counter across configurations, so callers subtract it.
    /// </summary>
    private async Task<long> EnableFailPointAsync(string tenantId, string collection, int times, int errorCode,
        string[] errorLabels)
    {
        var data = new BsonDocument
        {
            { "failCommands", new BsonArray { "insert" } },
            { "namespace", $"{tenantId.ToLowerInvariant()}.{collection}" },
            { "errorCode", errorCode },
            { "errorLabels", new BsonArray(errorLabels) }
        };
        var result = await AdminDatabase().RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "configureFailPoint", "failCommand" },
            { "mode", new BsonDocument("times", times) },
            { "data", data }
        });
        return result.GetValue("count", 0).ToInt64();
    }

    /// <summary>Turns the fail point off and returns how often it was entered in total (see the arm call).</summary>
    private async Task<long> DisableFailPointAsync()
    {
        var result = await AdminDatabase().RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "configureFailPoint", "failCommand" },
            { "mode", "off" }
        });
        return result.GetValue("count", 0).ToInt64();
    }

    private async Task<List<BsonDocument>> ReadSortedAsync(string tenantId, string collection) =>
        await Database(tenantId.ToLowerInvariant()).GetCollection<BsonDocument>(collection)
            .Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync();

    private async Task<List<(string Id, int State)>> ModelStatesAsync(string tenantId) =>
        (await ReadSortedAsync(tenantId, CkModelCollection))
        .Select(row => (row["_id"].ToString()!, row.GetValue("modelState", -1).ToInt32()))
        .ToList();

    private Task DropDatabaseAsync(string tenantId) =>
        RunProgress.RunBoundedAsync($"drop database of '{tenantId}'",
            () => AdminDatabase().Client.DropDatabaseAsync(tenantId.ToLowerInvariant()), TimeSpan.FromSeconds(30));

    private IMongoDatabase AdminDatabase() => Database("admin");

    private IMongoDatabase Database(string databaseName)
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
        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(databaseName);
    }

    private async Task CreateChildAsync(string tenantId)
    {
        var systemContext = fixture.GetSystemContext();
        using var session = await systemContext.GetAdminSessionAsync();
        session.StartTransaction();
        await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
        await session.CommitTransactionAsync();
    }

    private async Task<bool> IsChildExistingAsync(string tenantId)
    {
        var systemContext = fixture.GetSystemContext();
        using var session = await systemContext.GetAdminSessionAsync();
        session.StartTransaction();
        var existing = await systemContext.IsChildTenantExistingAsync(session, tenantId);
        await session.CommitTransactionAsync();
        return existing;
    }
}
