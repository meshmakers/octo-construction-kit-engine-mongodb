using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using TestCkModel.Generated.Test.v1;

using Xunit;

using DeleteOptions = Meshmakers.Octo.Runtime.Contracts.Repositories.DeleteOptions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.LargeBinary;

/// <summary>
///     An update or replace that writes a linked binary of an archived (deleted) entity is refused like a
///     write to a missing id before any bytes are uploaded, and the entity keeps its stored binary - with and without a
///     transaction.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class ArchivedEntityLinkedBinaryTests(ImportTestCkModelFixture fixture)
{
    private static readonly RtCkId<CkTypeId> BinaryEntityTypeId = new("Test/BinaryEntity");

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task LinkedBinaryWriteOfAnArchivedEntity_IsRefusedBeforeAnyBytesAreUploaded(bool replace,
        bool transaction)
    {
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var rtId = OctoObjectId.GenerateNewId();
        await using (var stored = File.OpenRead("testData/largeBinaries/Customers.xlsx"))
        {
            await WriteAsync(repository, true, s => repository.InsertOneRtEntityAsync(s, new RtBinaryEntity
            {
                RtId = rtId,
                DataCount = 5,
                Binary = new EntityBinaryInfo
                {
                    Filename = "Customers.xlsx",
                    ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    Stream = stored
                }
            }));
        }

        try
        {
            await WriteAsync(repository, true, s => repository.ApplyChangesAsync(s,
                [EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(BinaryEntityTypeId, rtId))],
                new OperationResult()));
            var before = await ReadAsync(repository, rtId);
            Assert.Equal(RtState.Archived, before.RtState);
            var storedBinaryId = before.Binary.BinaryId;
            Assert.NotNull(storedBinaryId);

            // A name no other test uses, so an upload by this write would be found.
            var filename = $"archived-{rtId}.pdf";
            await using (var bytes = File.OpenRead("testData/largeBinaries/Products.pdf"))
            {
                var written = new RtBinaryEntity
                {
                    DataCount = 7,
                    Binary = new EntityBinaryInfo { Filename = filename, ContentType = "application/pdf", Stream = bytes }
                };
                await Assert.ThrowsAsync<EntityNotFoundException>(() => WriteAsync(repository, transaction, s => replace
                    ? repository.ReplaceOneRtEntityByIdAsync(s, rtId, written)
                    : repository.UpdateOneRtEntityByIdAsync(s, rtId, written)));
            }

            var files = GetSystemMongoDatabase().GetCollection<BsonDocument>("fs.files");
            Assert.Equal(0, await files.CountDocumentsAsync(new BsonDocument("filename", filename),
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(1, await files.CountDocumentsAsync(
                new BsonDocument("_id", ObjectId.Parse(storedBinaryId.ToString())),
                cancellationToken: TestContext.Current.CancellationToken));

            var after = await ReadAsync(repository, rtId);
            Assert.Equal(RtState.Archived, after.RtState);
            Assert.Equal(storedBinaryId, after.Binary.BinaryId);
            Assert.Equal("Customers.xlsx", after.Binary.Filename);
            Assert.Equal(5L, Convert.ToInt64(after.DataCount));
        }
        finally
        {
            // Erase removes the entity and its linked binary, so the shared database keeps no leftovers.
            await WriteAsync(repository, true,
                s => repository.DeleteOneRtEntityByRtIdAsync<RtBinaryEntity>(s, rtId, DeleteOptions.Erase));
        }
    }

    private static async Task WriteAsync(ITenantRepository repository, bool transaction,
        Func<IOctoSession, Task> write)
    {
        using var session = await repository.GetSessionAsync();
        if (transaction)
        {
            session.StartTransaction();
        }

        await write(session);
        if (transaction)
        {
            await session.CommitTransactionAsync();
        }
    }

    private static async Task<RtBinaryEntity> ReadAsync(ITenantRepository repository, OctoObjectId rtId)
    {
        using var session = await repository.GetSessionAsync();
        var entity = await repository.GetRtEntityByRtIdAsync<RtBinaryEntity>(session, rtId);
        Assert.NotNull(entity);
        return entity;
    }

    private IMongoDatabase GetSystemMongoDatabase()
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

        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(config.SystemDatabaseName);
    }
}
