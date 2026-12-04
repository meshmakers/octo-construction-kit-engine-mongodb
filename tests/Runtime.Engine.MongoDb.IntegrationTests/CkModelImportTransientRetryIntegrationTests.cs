using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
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
