using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using Xunit;

using DeleteOptions = Meshmakers.Octo.Runtime.Contracts.Repositories.DeleteOptions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#10489 on MongoDB: <c>Test/Country</c> and <c>Test/Continent</c> share the collection of their root
///     <c>Test/Location</c>. A non-system write that names <c>Country</c> never reaches a stored <c>Continent</c> - not
///     through the write funnel (update, delete by id; answered like a missing entity), not through a filter write (the filter
///     matches only the named type's subtree, as a read does) and not through a bulk upsert over an archived record (the
///     raw read returns it with its stored type) - on a tenant without data-policy rules.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class StoredTypeWriteInvariantIntegrationTests(ImportTestCkModelFixture fixture)
{
    // The stored type: Continent. The named sibling: Country.
    private static readonly RtCkId<CkTypeId> StoredType = new("Test/Continent");
    private static readonly RtCkId<CkTypeId> SiblingType = new("Test/Country");
    private static readonly RtCkId<CkTypeId> RootType = new("Test/Location");

    private static readonly RtSecurityContext Caller =
        RtSecurityContext.ForUser("caller-10489", ["TenantManagement"], RtPrincipalKind.Client);

    private async Task<(ITenantRepository Repository, OctoObjectId StoredRtId)> StoreContinentAsync(string name)
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        var rtId = OctoObjectId.GenerateNewId();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        await repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(StoredType, rtId,
                new Dictionary<string, object?> { ["Name"] = name }))], new OperationResult());
        await session.CommitTransactionAsync();
        return (repository, rtId);
    }

    private static async Task<RtEntity?> ReadContinentAsync(ITenantRepository repository, OctoObjectId rtId)
    {
        using var session = await repository.GetSessionAsync();
        var result = await repository.GetRtEntitiesByIdAsync(session, StoredType, [rtId],
            RtEntityQueryOptions.Create());
        return result.Items.SingleOrDefault();
    }

    [Fact]
    public async Task FunnelUpdateNamedAsTheSibling_IsRefusedLikeAMissingEntity_AndTheContinentIsUnchanged()
    {
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-a");
        // No transaction: a write that got through would stay, so the read-back below can fail.
        async Task<string> AnswerAsync(OctoObjectId rtId)
        {
            using var session = await repository.GetSessionAsync(Caller);
            var exception = await Assert.ThrowsAsync<EntityNotFoundException>(() => repository.ApplyChangesAsync(
                session,
                [
                    EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(SiblingType, rtId),
                        new RtEntity(SiblingType, rtId, new Dictionary<string, object?> { ["Name"] = "rewritten" }))
                ],
                new OperationResult()));
            return exception.Message.Replace(rtId.ToString(), "<rtId>");
        }

        Assert.Equal(await AnswerAsync(OctoObjectId.GenerateNewId()), await AnswerAsync(storedRtId));

        var stored = await ReadContinentAsync(repository, storedRtId);
        Assert.NotNull(stored);
        Assert.Equal("Europe-10489-a", stored.GetAttributeValueOrDefault("Name"));
    }

    [Theory]
    [InlineData(DeleteStrategies.Archive)]
    [InlineData(DeleteStrategies.Erase)]
    public async Task DeleteByIdNamedAsTheSibling_IsRefused_AndTheContinentStays(DeleteStrategies strategy)
    {
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-b");

        // No transaction: a delete or archive that got through would stay, so the read-back below can fail.
        async Task<string> AnswerAsync(OctoObjectId rtId)
        {
            using var session = await repository.GetSessionAsync(Caller);
            var exception = await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                repository.DeleteOneRtEntityByRtIdAsync(session, SiblingType, rtId,
                    new DeleteOptions { Strategy = strategy }));
            return exception.Message.Replace(rtId.ToString(), "<rtId>");
        }

        Assert.Equal(await AnswerAsync(OctoObjectId.GenerateNewId()), await AnswerAsync(storedRtId));

        var stored = await ReadContinentAsync(repository, storedRtId);
        Assert.NotNull(stored);
        Assert.Equal(RtState.Active, stored.RtState ?? RtState.Active);
    }

    [Fact]
    public async Task FilterWritesNamedAsTheSibling_MatchNoContinent()
    {
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-c");
        var filter = FieldFilterCriteria.Create().FieldEquals("Name", "Europe-10489-c");

        using (var session = await repository.GetSessionAsync(Caller))
        {
            var update = await repository.CreateTransientRtEntityByRtCkIdAsync(SiblingType);
            update.SetAttributeValue("Name", ConstructionKit.Contracts.DataTransferObjects.AttributeValueTypesDto.String,
                "rewritten");
            await repository.UpdateManyRtEntityAsync(session, filter, update);
            // The single-entity writes need exactly one match; the continent is no match of the named type. The
            // message pins the reason: no match of the named type, not a match that failed later.
            var noMatch = TenantRepositoryException.EntityFilterReturnNotExactlyOne().Message;
            Assert.Equal(noMatch, (await Assert.ThrowsAsync<TenantRepositoryException>(() =>
                repository.UpdateOneRtEntityAsync(session, filter, update))).Message);
            Assert.Equal(noMatch, (await Assert.ThrowsAsync<TenantRepositoryException>(() =>
                repository.ReplaceOneRtEntityAsync(session, filter, update))).Message);
            Assert.Equal(noMatch, (await Assert.ThrowsAsync<TenantRepositoryException>(() =>
                repository.DeleteOneRtEntityAsync(session, SiblingType, filter, DeleteOptions.Erase))).Message);
            await repository.DeleteManyRtEntitiesAsync(session, SiblingType, filter, DeleteOptions.Erase);
        }

        var stored = await ReadContinentAsync(repository, storedRtId);
        Assert.NotNull(stored);
        Assert.Equal("Europe-10489-c", stored.GetAttributeValueOrDefault("Name"));
    }

    [Fact]
    public async Task FilterUpdateNamedAsTheStoredType_StillWrites()
    {
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-d");
        var filter = FieldFilterCriteria.Create().FieldEquals("Name", "Europe-10489-d");

        using (var session = await repository.GetSessionAsync(Caller))
        {
            session.StartTransaction();
            var update = await repository.CreateTransientRtEntityByRtCkIdAsync(StoredType);
            update.SetAttributeValue("Name", ConstructionKit.Contracts.DataTransferObjects.AttributeValueTypesDto.String,
                "Europe-10489-d-renamed");
            await repository.UpdateManyRtEntityAsync(session, filter, update);
            await session.CommitTransactionAsync();
        }

        var stored = await ReadContinentAsync(repository, storedRtId);
        Assert.Equal("Europe-10489-d-renamed", stored!.GetAttributeValueOrDefault("Name"));
    }

    [Fact]
    public async Task FilterWritesNamedAsTheBaseType_StillReachTheDerivedStoredType()
    {
        // A base type names its whole subtree (identity deletes sessions and tokens this way, CK migrations delete by
        // base type): the type clause is the subtree, never only the named type.
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-e");
        var filter = FieldFilterCriteria.Create().FieldEquals("Name", "Europe-10489-e");

        using (var session = await repository.GetSessionAsync(Caller))
        {
            session.StartTransaction();
            await repository.DeleteManyRtEntitiesAsync(session, RootType, filter, DeleteOptions.Erase);
            await session.CommitTransactionAsync();
        }

        Assert.Null(await ReadContinentAsync(repository, storedRtId));
    }

    [Fact]
    public async Task FilterWriteWithoutAnyFilter_IsRefused_AndSelectsNothing()
    {
        // The type clause alone must never turn an empty filter into "every entity of the type".
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-f");

        // No transaction: an erase that got through would stay, so the read-back below can fail.
        using (var session = await repository.GetSessionAsync())
        {
            var refused = await Assert.ThrowsAsync<TenantRepositoryException>(() =>
                repository.DeleteManyRtEntitiesAsync(session, StoredType, FieldFilterCriteria.Create(),
                    DeleteOptions.Erase));
            Assert.Equal(TenantRepositoryException.NoFilterDefinitions().Message, refused.Message);
        }

        Assert.NotNull(await ReadContinentAsync(repository, storedRtId));
    }

    [Fact]
    public async Task RawReads_ReturnAnArchivedRecordWithItsStoredType_SoAnUpsertNamedAsTheSiblingIsRefused()
    {
        // The engine's stored-type step (octo-construction-kit-engine PR 411) reads the stored records raw: no type,
        // state or permission filter. On MongoDB an archived Continent is still returned, with its stored type, so a
        // caller-scoped bulk upsert under the sibling type cannot replace it (an InsertOnly bulk replaces an archived
        // record by id).
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-g");
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.DeleteOneRtEntityByRtIdAsync(session, StoredType, storedRtId,
                new DeleteOptions { Strategy = DeleteStrategies.Archive });
            await session.CommitTransactionAsync();
        }

        using (var session = await repository.GetSessionAsync())
        {
            var raw = Assert.Single(await repository.GetRawRtEntitiesByRtIdAsync(session, SiblingType, [storedRtId]));
            Assert.Equal(StoredType.FullName, raw.CkTypeId!.FullName);
            Assert.Equal(RtState.Archived, raw.RtState);
        }

        // No transaction: a replace that got through would stay, so the raw read-back below can fail.
        using (var session = await repository.GetSessionAsync(Caller))
        {
            await Assert.ThrowsAsync<EntityNotFoundException>(() => repository.BulkInsertRtEntitiesAsync(session,
                [new RtEntity(SiblingType, storedRtId, new Dictionary<string, object?> { ["Name"] = "replaced" })],
                new BulkOperationOptions()));
        }

        using (var session = await repository.GetSessionAsync())
        {
            var raw = Assert.Single(await repository.GetRawRtEntitiesByRtIdAsync(session, StoredType, [storedRtId]));
            Assert.Equal(StoredType.FullName, raw.CkTypeId!.FullName);
            Assert.Equal("Europe-10489-g", raw.GetAttributeValueOrDefault("Name"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlainFunnelInsertNamedAsTheSibling_WithTheRtIdOfACountry_FailsLikeAnyTakenRtId_AndWritesNothing(
        bool archived)
    {
        // AB#10499 (Tyr, PR #411 review 2, medium 4): the stored-type step leaves a plain funnel insert alone, because
        // the persistence refuses an rtId that is taken in the collection - active or archived, whatever its stored
        // type - with its duplicate-key error. Here a Country (stored with its Continent parent) is the taken record
        // and the caller inserts a Continent under its rtId: the answer equals the one for inserting a Continent under
        // the rtId of a stored Continent, so it tells nothing about the stored type, and the Country is not replaced.
        // (A bulk-mode insert can overwrite an archived record; the engine judges it with the exact type.)
        var (repository, continentRtId) = await StoreContinentAsync("Europe-10499-i");
        var countryType = SiblingType;
        var countryRtId = OctoObjectId.GenerateNewId();
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.ApplyChangesAsync(session,
                [
                    EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(countryType, countryRtId,
                        new Dictionary<string, object?> { ["Name"] = "Austria-10499", ["ISOCode"] = "AT" }))
                ],
                [
                    AssociationUpdateInfo.CreateInsert(new RtEntityId(countryType, countryRtId),
                        new RtEntityId(StoredType, continentRtId), new RtCkId<CkAssociationRoleId>("System/ParentChild"))
                ], new OperationResult());
            await session.CommitTransactionAsync();
        }

        if (archived)
        {
            using var archiveSession = await repository.GetSessionAsync();
            archiveSession.StartTransaction();
            await repository.DeleteOneRtEntityByRtIdAsync(archiveSession, countryType, countryRtId,
                new DeleteOptions { Strategy = DeleteStrategies.Archive });
            await archiveSession.CommitTransactionAsync();
        }

        async Task<string> InsertContinentAsync(OctoObjectId rtId)
        {
            // No transaction: an insert that got through would stay, so the raw read-back below can fail.
            using var session = await repository.GetSessionAsync(Caller);
            var exception = await Record.ExceptionAsync(() => repository.ApplyChangesAsync(session,
                [
                    EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(StoredType, rtId,
                        new Dictionary<string, object?> { ["Name"] = "inserted" }))
                ], new OperationResult()));
            Assert.NotNull(exception);
            // The outer message names the operation; the inner MongoDB write error names the collection, the index and
            // the key, so both are compared (the rtId masked).
            var bulkWrite = Assert.IsAssignableFrom<MongoDB.Driver.MongoBulkWriteException>(exception.InnerException);
            var writeError = Assert.Single(bulkWrite.WriteErrors);
            Assert.Equal(MongoDB.Driver.ServerErrorCategory.DuplicateKey, writeError.Category);
            return $"{exception.GetType().Name}: {exception.Message} | {writeError.Message}"
                .Replace(rtId.ToString(), "<rtId>");
        }

        var overTheCountry = await InsertContinentAsync(countryRtId);
        var overAContinent = await InsertContinentAsync(continentRtId);

        Assert.True(overAContinent == overTheCountry, $"over the Country: {overTheCountry} | over a Continent: {overAContinent}");
        Assert.Contains("index: _id_", overTheCountry);
        using var readSession = await repository.GetSessionAsync();
        var raw = Assert.Single(await repository.GetRawRtEntitiesByRtIdAsync(readSession, countryType, [countryRtId]));
        Assert.Equal(countryType.FullName, raw.CkTypeId!.FullName);
        Assert.Equal("Austria-10499", raw.GetAttributeValueOrDefault("Name"));
        Assert.Equal(archived, raw.RtState == RtState.Archived);

        // Control: the same Continent payload under a free rtId is valid and inserted, so the refusals are the taken id.
        using var controlSession = await repository.GetSessionAsync(Caller);
        await repository.ApplyChangesAsync(controlSession,
        [
            EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(StoredType, OctoObjectId.GenerateNewId(),
                new Dictionary<string, object?> { ["Name"] = "inserted" }))
        ], new OperationResult());
    }

    [Fact]
    public async Task AssociationToAnEndStoredAsTheSibling_IsAnsweredExactlyLikeAMissingEnd()
    {
        // The real graph validation refuses a missing association end (message 9); the engine's stored-type step must
        // give a sibling-stored end exactly that answer (engine PR 411), so the answer tells nothing about existence.
        var (repository, storedRtId) = await StoreContinentAsync("Europe-10489-h");
        var customerType = new RtCkId<CkTypeId>("Test/Customer");
        var customerRtId = OctoObjectId.GenerateNewId();
        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            await repository.ApplyChangesAsync(session,
                [EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(customerType, customerRtId))],
                new OperationResult());
            await session.CommitTransactionAsync();
        }

        async Task<string> AnswerAsync(OctoObjectId targetRtId)
        {
            // No transaction: an association that got through would stay.
            using var session = await repository.GetSessionAsync(Caller);
            var exception = await Record.ExceptionAsync(() => repository.ApplyChangesAsync(session,
                [
                    // References (N:M) targets System/Entity, so the sibling Country is a valid target type.
                    AssociationUpdateInfo.CreateInsert(new RtEntityId(customerType, customerRtId),
                        new RtEntityId(SiblingType, targetRtId), new RtCkId<CkAssociationRoleId>("Test/References"))
                ], new OperationResult()));
            Assert.NotNull(exception);
            return $"{exception.GetType().Name}: {exception.Message.Replace(targetRtId.ToString(), "<rtId>")}";
        }

        var siblingAnswer = await AnswerAsync(storedRtId);
        var missingAnswer = await AnswerAsync(OctoObjectId.GenerateNewId());

        // The answer comes from the graph validation (message 9, EntityNotFound for the named Country), not from an
        // earlier refusal that would hit both calls alike.
        Assert.Contains("Entity 'Test/Country", missingAnswer);
        Assert.Contains("does not exist", missingAnswer);
        Assert.Equal(missingAnswer, siblingAnswer);
        Assert.NotNull(await ReadContinentAsync(repository, storedRtId));
    }
}
