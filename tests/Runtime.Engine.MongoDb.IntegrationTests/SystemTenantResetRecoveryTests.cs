using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;

using Microsoft.Extensions.DependencyInjection;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The test fixtures survive a failed system tenant reset, and they drop their databases on teardown.
///     A reset drops the system tenant and creates it again; when the re-creation fails (a short MongoDB stall is
///     enough), the rollback removes the database and its user. These tests inject that failure through the tenant
///     notifications instead of stalling mongod. Each test builds its own fixture, so a broken system tenant never
///     leaks into another test.
/// </summary>
public class SystemTenantResetRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FailedReCreation_LeavesTheSystemTenantMissing_TheNextResetCreatesItAgain()
    {
        await using var fixture = new HookedSystemFixture();
        await fixture.InitializeAsync();
        var systemContext = fixture.GetSystemContext();

        // The re-creation of the reset fails after the database and its user were created: the rollback removes both.
        fixture.Notifications.OnPosTenantCreate = _ => throw new TimeoutException("injected: mongod stalled");
        await Assert.ThrowsAnyAsync<Exception>(fixture.ResetSystemTenantAsync);
        fixture.Notifications.OnPosTenantCreate = null;

        Assert.False(await systemContext.IsSystemTenantExistingAsync());
        Assert.False(await systemContext.IsDatabaseExistingAsync(fixture.SystemDatabaseName));

        // This is what wedged the fixtures before: the plain clear refuses a missing system tenant on every later call.
        await Assert.ThrowsAsync<TenantException>(systemContext.ClearSystemTenantAsync);

        // The next reset creates the system tenant again, and the fixture works as before - also through the
        // repository clients that were cached before the rollback dropped the database user.
        await fixture.ResetSystemTenantAsync();

        Assert.True(await systemContext.IsSystemTenantExistingAsync());
        await AssertSystemTenantUsableAsync(systemContext);

        // And it is back on the normal path: a further reset clears the existing tenant.
        await fixture.ResetSystemTenantAsync();
        Assert.True(await systemContext.IsSystemTenantExistingAsync());
    }

    [Fact]
    public async Task FailedReCreationTwice_EveryFollowingResetStillRecovers()
    {
        await using var fixture = new HookedSystemFixture();
        await fixture.InitializeAsync();
        var systemContext = fixture.GetSystemContext();

        fixture.Notifications.OnPosTenantCreate = _ => throw new TimeoutException("injected: mongod stalled");
        await Assert.ThrowsAnyAsync<Exception>(fixture.ResetSystemTenantAsync);
        // The stall is still there at the next reset: that one fails too, on the missing-tenant path.
        await Assert.ThrowsAnyAsync<Exception>(fixture.ResetSystemTenantAsync);
        fixture.Notifications.OnPosTenantCreate = null;

        await fixture.ResetSystemTenantAsync();

        Assert.True(await systemContext.IsSystemTenantExistingAsync());
        await AssertSystemTenantUsableAsync(systemContext);
    }

    [Fact]
    public async Task LeftoverDatabaseWithoutSystemModel_IsDroppedAndTheSystemTenantCreatedAgain()
    {
        await using var fixture = new HookedSystemFixture();
        await fixture.InitializeAsync();
        var systemContext = fixture.GetSystemContext();

        fixture.Notifications.OnPosTenantCreate = _ => throw new TimeoutException("injected: mongod stalled");
        await Assert.ThrowsAnyAsync<Exception>(fixture.ResetSystemTenantAsync);
        fixture.Notifications.OnPosTenantCreate = null;

        // A failed attempt whose rollback did not get through leaves the database without the System CK model;
        // CreateSystemTenantAsync refuses such a database, so the reset has to drop it first.
        var client = NewRawClient(fixture);
        await client.GetDatabase(fixture.SystemDatabaseName).GetCollection<BsonDocument>("leftover")
            .InsertOneAsync(new BsonDocument("left", "behind"), cancellationToken: Ct);
        Assert.True(await systemContext.IsDatabaseExistingAsync(fixture.SystemDatabaseName));
        // The existence check now reaches the database through the cached user client, whose user the rollback
        // dropped: it fails with "requires authentication" instead of answering. The reset takes that as missing too.
        await Assert.ThrowsAnyAsync<MongoException>(systemContext.IsSystemTenantExistingAsync);

        await fixture.ResetSystemTenantAsync();

        Assert.True(await systemContext.IsSystemTenantExistingAsync());
        var collections = await (await client.GetDatabase(fixture.SystemDatabaseName)
            .ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct);
        Assert.DoesNotContain("leftover", collections);
    }

    [Fact]
    public async Task Teardown_DropsTheSystemDatabaseAndTheRegisteredChildTenantDatabases()
    {
        var fixture = new HookedSystemFixture();
        IMongoClient client;
        string systemDatabase;
        var childTenantId = $"resetchild{Guid.NewGuid():N}"[..20];
        try
        {
            await fixture.InitializeAsync();
            client = NewRawClient(fixture);
            systemDatabase = fixture.SystemDatabaseName;

            var systemContext = fixture.GetSystemContext();
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await systemContext.CreateChildTenantAsync(session, childTenantId, childTenantId);
                await session.CommitTransactionAsync();
            }

            var before = await ListDatabaseNamesAsync(client);
            Assert.Contains(systemDatabase, before, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(childTenantId, before, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            await fixture.DisposeAsync();
        }

        var after = await ListDatabaseNamesAsync(client);
        Assert.DoesNotContain(systemDatabase, after, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(childTenantId, after, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task AssertSystemTenantUsableAsync(ISystemContext systemContext)
    {
        // Reads the System CK model from the CK cache and writes into the re-created database.
        OperationResult operationResult = new();
        await systemContext.ImportCkModelAsync(new CkModelId("Test"), operationResult);
        Assert.False(operationResult.HasErrors || operationResult.HasFatalErrors,
            operationResult.GetMessages());
    }

    /// <summary>A driver client with the fixture's admin credentials that outlives the fixture's service provider.</summary>
    private static MongoClient NewRawClient(SystemFixture fixture)
    {
        var adminClient = (AdminMongoRepositoryClient)fixture.GetService<IAdminRepositoryAccess>()
            .GetRepositoryClient(fixture.SystemDatabaseName);
        var settings = adminClient.ClientSettings.Clone();
        // Its own application name gives it its own cluster: a client with the fixture's exact settings shares the
        // fixture's cluster and is closed with it.
        settings.ApplicationName = $"reset-recovery-observer-{Guid.NewGuid():N}";
        return new MongoClient(settings);
    }

    private static async Task<List<string>> ListDatabaseNamesAsync(IMongoClient client) =>
        await (await client.ListDatabaseNamesAsync(Ct)).ToListAsync(Ct);

    /// <summary>A system fixture whose tenant notifications can be made to fail.</summary>
    private sealed class HookedSystemFixture : SystemFixture
    {
        public HookedSystemFixture()
        {
            // Registered after AddRuntimeEngine's TryAdd default: the last registration wins.
            Services.AddSingleton<ITenantNotifications>(Notifications);
        }

        public HookableTenantNotifications Notifications { get; } = new();
    }
}
