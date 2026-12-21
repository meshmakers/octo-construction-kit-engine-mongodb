using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

using Microsoft.Extensions.Logging;

using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.AutoIncrement;

/// <summary>
///     Numbering on release and deleted drafts: a delete archives the draft, and a release of it by its rtId is refused
///     like the release of an id that does not exist, without taking a number. The released documents stay consecutive.
/// </summary>
public partial class AutoIncrementReleaseTests
{
    private static IEntityUpdateInfo<RtEntity> Release(RtEntity draft)
    {
        var update = StateUpdate(draft.RtId, Released);
        return EntityUpdateInfo<RtEntity>.CreateUpdate(update.ToRtEntityId(), update);
    }

    private static IEntityUpdateInfo<RtEntity> ReplaceReleased(RtEntity draft)
    {
        var replacement = Invoice(Released, draft.RtId);
        return EntityUpdateInfo<RtEntity>.CreateReplace(replacement.ToRtEntityId(), replacement);
    }

    private static IEntityUpdateInfo<RtEntity> Delete(RtEntity draft) =>
        EntityUpdateInfo<RtEntity>.CreateDelete(draft.ToRtEntityId());

    private static async Task ApplyWithoutTransactionAsync(ITenantRepository repository,
        params IEntityUpdateInfo<RtEntity>[] updates)
    {
        using var session = await repository.GetSessionAsync();
        await repository.ApplyChangesAsync(session, updates, new OperationResult());
    }

    private static Task ApplyAsync(ITenantRepository repository, bool transaction,
        params IEntityUpdateInfo<RtEntity>[] updates) =>
        transaction ? ApplyAsync(repository, updates) : ApplyWithoutTransactionAsync(repository, updates);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ReleaseOfADeletedDraft_IsRefusedLikeAMissingOne_AndTakesNoNumber(bool replace, bool transaction)
    {
        await WithTenantAsync("relarch", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var deleted = Invoice(Draft);
            var next = Invoice(Draft);
            await ApplyAsync(repository, Insert(deleted), Insert(next));
            await ApplyAsync(repository, Delete(deleted));
            var counterBefore = await CounterDocumentAsync(database, counterId);
            var documentBefore = await TryFindDocumentAsync(database, deleted.RtId);

            var refused = await Assert.ThrowsAsync<EntityNotFoundException>(() => ApplyAsync(repository, transaction,
                replace ? ReplaceReleased(deleted) : Release(deleted)));

            Assert.Equal(EntityNotFoundException.IdNotFound(nameof(RtEntity), deleted.RtId.ToString()).Message,
                refused.Message);
            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            Assert.Equal(documentBefore, await TryFindDocumentAsync(database, deleted.RtId));

            await ApplyAsync(repository, Release(next));
            Assert.EndsWith("-00001", (await AttributesAsync(database, next.RtId))["number"].AsString);
        });
    }

    /// <summary>
    ///     The caller cannot tell an archived entity from a missing one, the operator can: every refusal - by the
    ///     statement, by the release and by the replace - logs one line with the stable code, tenant, type and rtId.
    /// </summary>
    [Fact]
    public async Task EveryRefusal_IsLoggedOnceWithItsCode_AndWithoutAttributeValues()
    {
        await WithTenantAsync("rellog", async (repository, _, _) =>
        {
            await InsertReleaseCounterAsync(repository);
            var retitled = Invoice(Draft);
            var released = Invoice(Draft);
            var replaced = Invoice(Draft);
            await ApplyAsync(repository, Insert(retitled), Insert(released), Insert(replaced));
            await ApplyAsync(repository, Delete(retitled), Delete(released), Delete(replaced));
            var retitle = new RtEntity(InvoiceTypeId, retitled.RtId,
                new Dictionary<string, object?> { ["Title"] = "confidential" });

            foreach (var (write, operation) in new[]
                     {
                         (EntityUpdateInfo<RtEntity>.CreateUpdate(retitle.ToRtEntityId(), retitle), "Update"),
                         (Release(released), "Update"), (ReplaceReleased(replaced), "Replace")
                     })
            {
                await Assert.ThrowsAsync<EntityNotFoundException>(() => ApplyAsync(repository, write));

                var line = Assert.Single(fixture.Logs.Find(LogLevel.Warning, "ARCHIVED_ENTITY_WRITE_REFUSED",
                    write.RtId!.Value.ToString()));
                Assert.Contains(operation, line);
                Assert.Contains($"'{repository.TenantId}'", line);
                Assert.Contains("'ReleaseTest/Invoice", line);
                Assert.DoesNotContain("confidential", line);
                Assert.DoesNotContain("invoice'", line.Replace("ReleaseTest/Invoice", string.Empty));
            }

            var missing = Invoice(Draft);
            await Assert.ThrowsAsync<EntityNotFoundException>(() => ApplyAsync(repository, Release(missing)));
            Assert.Empty(fixture.Logs.Find(LogLevel.Warning, "ARCHIVED_ENTITY_WRITE_REFUSED", missing.RtId.ToString()));
        });
    }

    /// <summary>The number is refused before any of the batch is taken, so it holds without a transaction too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchReleaseWithOneDeletedDraft_IsRefusedAsAWhole_AndTakesNoNumber(bool transaction)
    {
        await WithTenantAsync("relbatch", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var drafts = new[] { Invoice(Draft), Invoice(Draft), Invoice(Draft) };
            await ApplyAsync(repository, drafts.Select(Insert).ToArray());
            await ApplyAsync(repository, Delete(drafts[1]));
            var counterBefore = await CounterDocumentAsync(database, counterId);

            await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                ApplyAsync(repository, transaction, drafts.Select(Release).ToArray()));

            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            foreach (var draft in drafts)
            {
                var stored = await AttributesAsync(database, draft.RtId);
                Assert.Equal(Draft, stored["documentState"].ToInt32());
                Assert.False(stored.Contains("number"));
            }

            await ApplyAsync(repository, Release(drafts[0]), Release(drafts[2]));
            Assert.Equal(2, (await PeriodsAsync(database, counterId)).Values.Single());
        });
    }

    /// <summary>
    ///     The delete commits between the read and the write of the release: the release still sees the draft in its
    ///     snapshot, takes a number, and the write conflict aborts both. Its retry sees the deleted draft.
    /// </summary>
    [Fact]
    public async Task DeleteCommittedBetweenReadAndWriteOfARelease_RollsTheNumberBack()
    {
        await WithTenantAsync("relrace", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var deleted = Invoice(Draft);
            var next = Invoice(Draft);
            await ApplyAsync(repository, Insert(deleted), Insert(next));
            var counterBefore = await CounterDocumentAsync(database, counterId);

            using (var session = await repository.GetSessionAsync())
            {
                session.StartTransaction();
                Assert.NotNull(await repository.GetRtEntityByRtIdAsync(session, deleted.ToRtEntityId()));
                await ApplyAsync(repository, Delete(deleted));

                var conflict = await Assert.ThrowsAnyAsync<Exception>(() =>
                    repository.ApplyChangesAsync(session, [Release(deleted)], new OperationResult()));
                Assert.True(IsTransient(conflict), conflict.ToString());
                await session.AbortTransactionAsync();
            }

            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            await Assert.ThrowsAsync<EntityNotFoundException>(() => ApplyAsync(repository, Release(deleted)));
            Assert.False((await AttributesAsync(database, deleted.RtId)).Contains("number"));

            await ApplyAsync(repository, Release(next));
            Assert.EndsWith("-00001", (await AttributesAsync(database, next.RtId))["number"].AsString);
        });
    }

    /// <summary>Each draft is released and deleted at the same time; whoever wins, the numbers have no gap.</summary>
    [Fact]
    public async Task ConcurrentDeleteAndRelease_LeaveConsecutiveNumbers_AndNoneOnADeletedDraft()
    {
        await WithTenantAsync("relconc", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var drafts = Enumerable.Range(0, 12).Select(_ => Invoice(Draft)).ToArray();
            await ApplyAsync(repository, drafts.Select(Insert).ToArray());

            foreach (var draft in drafts)
            {
                await Task.WhenAll(
                    RetryTransientAsync(() => ApplyAsync(repository, Release(draft))),
                    RetryTransientAsync(() => ApplyAsync(repository, Delete(draft))));
            }

            var last = Invoice(Draft);
            await ApplyAsync(repository, Insert(last));
            await ApplyAsync(repository, Release(last));

            var numbers = new List<int>();
            foreach (var draft in drafts.Append(last))
            {
                var document = (await TryFindDocumentAsync(database, draft.RtId))!;
                var attributes = document["attributes"].AsBsonDocument;
                var archived = document.TryGetValue("rtState", out var state) && state.ToInt32() == (int)RtState.Archived;
                Assert.NotEqual(archived, attributes.Contains("number"));
                if (!archived)
                {
                    numbers.Add(int.Parse(attributes["number"].AsString[^5..]));
                }
            }

            Assert.Equal(Enumerable.Range(1, numbers.Count), numbers.Order());
            Assert.Equal(numbers.Count, (await PeriodsAsync(database, counterId)).Values.Single());
        });
    }

    [Fact]
    public async Task AbortedRelease_RollsTheNumberBack_AndTheNextReleaseTakesIt()
    {
        await WithTenantAsync("relabort", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var draft = Invoice(Draft);
            await ApplyAsync(repository, Insert(draft));
            var counterBefore = await CounterDocumentAsync(database, counterId);

            using (var session = await repository.GetSessionAsync())
            {
                session.StartTransaction();
                await repository.ApplyChangesAsync(session, [Release(draft)], new OperationResult());
                await session.AbortTransactionAsync();
            }

            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            await ApplyAsync(repository, Release(draft));
            Assert.EndsWith("-00001", (await AttributesAsync(database, draft.RtId))["number"].AsString);
        });
    }

    /// <summary>
    ///     A change set that deletes a draft and also updates it with <c>RtState = Archived</c> and a new title, with
    ///     and without a released state: only the archive statement of the delete itself may reach the archived draft,
    ///     so the update is refused like a write to a missing id, takes no number and writes no attribute. Both orders,
    ///     before and after an earlier delete, with and without a transaction.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeleteWithArchivedPayloadCases))]
    public async Task DeleteWithAnArchivedPayload_IsRefused_TakesNoNumber_AndChangesNoAttribute(bool release,
        bool deletedBefore, bool deleteFirst, bool transaction)
    {
        await WithTenantAsync("reldelpay", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var draft = Invoice(Draft);
            var next = Invoice(Draft);
            await ApplyAsync(repository, Insert(draft), Insert(next));
            if (deletedBefore)
            {
                await ApplyAsync(repository, Delete(draft));
            }

            var counterBefore = await CounterDocumentAsync(database, counterId);
            var attributes = new Dictionary<string, object?> { ["Title"] = "rewritten" };
            if (release)
            {
                attributes[StateAttribute] = Released;
            }

            var payload = new RtEntity(InvoiceTypeId, draft.RtId, attributes) { RtState = RtState.Archived };
            var update = EntityUpdateInfo<RtEntity>.CreateUpdate(payload.ToRtEntityId(), payload);
            IEntityUpdateInfo<RtEntity>[] changes = deleteFirst ? [Delete(draft), update] : [update, Delete(draft)];

            var refused = await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                ApplyAsync(repository, transaction, changes));

            Assert.Equal(EntityNotFoundException.IdNotFound(nameof(RtEntity), draft.RtId.ToString()).Message,
                refused.Message);
            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            var stored = await AttributesAsync(database, draft.RtId);
            Assert.False(stored.Contains("number"), stored.ToString());
            Assert.Equal(Draft, stored["documentState"].ToInt32());
            Assert.Equal("invoice", stored["title"].AsString);

            await ApplyAsync(repository, Release(next));
            Assert.EndsWith("-00001", (await AttributesAsync(database, next.RtId))["number"].AsString);
        });
    }

    public static TheoryData<bool, bool, bool, bool> DeleteWithArchivedPayloadCases()
    {
        var cases = new TheoryData<bool, bool, bool, bool>();
        foreach (var release in new[] { false, true })
        foreach (var deletedBefore in new[] { false, true })
        foreach (var deleteFirst in new[] { false, true })
        foreach (var transaction in new[] { false, true })
        {
            cases.Add(release, deletedBefore, deleteFirst, transaction);
        }

        return cases;
    }

    /// <summary>
    ///     A guarded update (<see cref="AttributeNewerThanGuard" />) of a deleted draft with a guard that passes for an
    ///     active one: a plain one writes nothing and raises no error (like a missing id), one that would release the
    ///     draft is refused like a missing id and takes no number. The same writes apply to an active draft.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuardedUpdateOfADeletedDraft_WritesNothing_AndAGuardedReleaseTakesNoNumber(bool transaction)
    {
        await WithTenantAsync("relguard", async (repository, database, _) =>
        {
            var counterId = await InsertReleaseCounterAsync(repository);
            var deleted = Invoice(Draft);
            var active = Invoice(Draft);
            await ApplyAsync(repository, Insert(deleted), Insert(active));
            await ApplyAsync(repository, Delete(deleted));
            var counterBefore = await CounterDocumentAsync(database, counterId);
            var documentBefore = await TryFindDocumentAsync(database, deleted.RtId);
            var guard = new AttributeNewerThanGuard("rtChangedDateTime", DateTime.UtcNow.AddHours(1));

            IEntityUpdateInfo<RtEntity> Retitle(OctoObjectId rtId)
            {
                var retitle = new RtEntity(InvoiceTypeId, rtId,
                    new Dictionary<string, object?> { ["Title"] = "guarded" });
                return EntityUpdateInfo<RtEntity>.CreateConditionalUpdate(retitle.ToRtEntityId(), retitle, guard);
            }

            IEntityUpdateInfo<RtEntity> GuardedRelease(OctoObjectId rtId)
            {
                var release = StateUpdate(rtId, Released);
                return EntityUpdateInfo<RtEntity>.CreateConditionalUpdate(release.ToRtEntityId(), release, guard);
            }

            await ApplyAsync(repository, transaction, Retitle(deleted.RtId));
            Assert.Equal(documentBefore, await TryFindDocumentAsync(database, deleted.RtId));

            var refused = await Assert.ThrowsAsync<EntityNotFoundException>(() =>
                ApplyAsync(repository, transaction, GuardedRelease(deleted.RtId)));
            Assert.Equal(EntityNotFoundException.IdNotFound(nameof(RtEntity), deleted.RtId.ToString()).Message,
                refused.Message);
            Assert.Equal(counterBefore, await CounterDocumentAsync(database, counterId));
            Assert.Equal(documentBefore, await TryFindDocumentAsync(database, deleted.RtId));

            // Control: the guard passes for the active draft.
            await ApplyAsync(repository, transaction, Retitle(active.RtId));
            Assert.Equal("guarded", (await AttributesAsync(database, active.RtId))["title"].AsString);
            await ApplyAsync(repository, transaction, GuardedRelease(active.RtId));
            Assert.EndsWith("-00001", (await AttributesAsync(database, active.RtId))["number"].AsString);
        });
    }

    private static bool IsTransient(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is MongoException mongo && mongo.HasErrorLabel("TransientTransactionError"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Repeats a write that lost a write conflict. The loser of the race then ends with its final answer: a release
    ///     of the deleted draft is not found, a delete of the released document is refused by the released-document lock.
    /// </summary>
    private static async Task RetryTransientAsync(Func<Task> write)
    {
        for (var attempt = 0;; attempt++)
        {
            try
            {
                await write();
                return;
            }
            catch (Exception e) when (attempt < 20 && IsTransient(e))
            {
                await Task.Yield();
            }
            catch (EntityNotFoundException)
            {
                return;
            }
            catch (ReleasedDocumentLockedException)
            {
                return;
            }
        }
    }
}
