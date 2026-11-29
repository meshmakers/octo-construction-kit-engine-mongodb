using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     The sentences of a bulk duplicate-key message that follow the violated index and value: what is known about
///     the document that holds the value (<c>MongoDbDataSourceCollection.DescribeBulkDuplicateKeyAsync</c>).
/// </summary>
internal static class DuplicateKeyBlockerMessage
{
    /// <summary>
    ///     <paramref name="indexKind" /> is null when the definition of the violated index is not available.
    ///     <paramref name="blockerId" /> and <paramref name="state" /> are null when the lookup found no committed
    ///     document. <paramref name="keyIsExact" /> says that the key of the lookup came from the written document
    ///     and not from the key text of the server.
    /// </summary>
    internal static string Describe(string? indexName, UniquePartialFilter? indexKind, string? blockerId,
        string? state, bool keyIsExact)
    {
        if (blockerId != null)
        {
            // Without the index definition the key-only lookup can meet a document the index does not hold
            // (another type in the same collection), so it is not called the blocking document.
            var found = indexKind != null
                ? $"The blocking document '{blockerId}' is in state {state}."
                : $"Document '{blockerId}' has this value and is in state {state}.";
            return indexKind == UniquePartialFilter.Unique && state == nameof(RtState.Archived)
                ? found + $" Index '{indexName}' is a plain Unique index: it also blocks values of archived " +
                  "(deleted) entities. Erase the archived entity (delete with strategy Erase) or let the CK type " +
                  "declare the index as UniqueNotDeleted."
                : found;
        }

        // The index holds the value, but no committed document does: the holder is uncommitted (an earlier write of
        // the same import or transaction, or a concurrent write not yet visible under read concern majority), or it
        // left the index after the failed write.
        return keyIsExact && indexKind is UniquePartialFilter.Unique or UniquePartialFilter.UniqueNotDeleted
            ? "No committed document holds this value in the index: the conflicting entity is probably written " +
              "earlier in the same import or transaction, or by a concurrent write that is not visible yet."
            : "The blocking document is in state unknown.";
    }
}
