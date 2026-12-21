using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     An archived entity is deleted: an update or replace through the guarded write funnel
///     (<see cref="SyncOriginGuardedBulkRtMutation" />) does not reach it and is answered exactly like a write to an id
///     that does not exist. Deletes are not affected (an archived entity can be erased). Writers that work on archived
///     entities on purpose - bulk import, the maintenance repository, migrations - do not run in the funnel's
///     <see cref="SyncOriginWriteScope" /> and are not affected either.
/// </summary>
internal static class ArchivedEntityWriteRule
{
    /// <summary>
    ///     The stable code of the log line of a refused write. The caller gets the answer of a missing id, so the log is the
    ///     only place that tells the two apart; operators search for this code.
    /// </summary>
    public const string LogCode = "ARCHIVED_ENTITY_WRITE_REFUSED";

    private const string StateField = "rtState";

    /// <summary>Matches the entities that are not archived, as the queries do.</summary>
    public static FilterDefinition<TDocument> NotArchived<TDocument>() =>
        new BsonDocument(StateField, new BsonDocument("$ne", (int)RtState.Archived));

    /// <summary>
    ///     The clause the statement that updates or replaces <paramref name="document" /> adds to its id filter, or
    ///     <c>null</c> when the rule does not apply. <paramref name="writesItems" />: the statement also writes RecordArray
    ///     items, which the archive statement of a delete never does.
    /// </summary>
    public static FilterDefinition<TDocument>? WriteFilter<TDocument>(TDocument document, bool writesItems = false)
    {
        var scope = SyncOriginWriteScope.Current;
        return scope == null || document is not RtEntity entity || scope.IsArchiveOfADelete(entity, writesItems)
            ? null
            : NotArchived<TDocument>();
    }

    /// <summary>
    ///     Refuses the write when the entity read for it is archived. For the steps of a write that have an effect
    ///     before its statement (a number taken from a counter, linked binaries replaced).
    /// </summary>
    public static void ThrowIfArchived(RtEntity? stored, string operation, ILogger logger)
    {
        if (SyncOriginWriteScope.Current is { } scope)
        {
            ThrowIfArchived(stored, operation, scope.TenantId, logger);
        }
    }

    /// <summary>The same check for the funnel itself, which runs it before it opens the scope.</summary>
    public static void ThrowIfArchived(RtEntity? stored, string operation, string tenantId, ILogger logger)
    {
        if (stored?.RtState == RtState.Archived)
        {
            Log(stored, operation, tenantId, logger);
            throw EntityNotFoundException.IdNotFound(nameof(RtEntity), stored.RtId.ToString());
        }
    }

    /// <summary>
    ///     After an update or replace statement matched nothing: logs the refusal when the entity is stored and archived
    ///     (one read, only on this path and only within the funnel). The caller reports its usual outcome.
    /// </summary>
    public static async Task LogIfArchivedAsync<TDocument>(IMongoCollection<TDocument> collection,
        IClientSessionHandle sessionHandle, FilterDefinition<TDocument> idFilter, string operation, ILogger logger)
    {
        if (SyncOriginWriteScope.Current is not { } scope || !typeof(RtEntity).IsAssignableFrom(typeof(TDocument)))
        {
            return;
        }

        var archived = await collection
            .Find(sessionHandle, Builders<TDocument>.Filter.And(idFilter,
                new BsonDocument(StateField, (int)RtState.Archived)))
            .Limit(1)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);
        if (archived is RtEntity entity)
        {
            Log(entity, operation, scope.TenantId, logger);
        }
    }

    private static void Log(RtEntity stored, string operation, string tenantId, ILogger logger)
    {
        logger.LogWarning(
            "{Code}: {Operation} of the archived entity '{RtId}' of type '{CkTypeId}' in tenant '{TenantId}' was refused; the caller is told that the id does not exist",
            LogCode, operation, stored.RtId, stored.CkTypeId?.FullName, tenantId);
    }
}
