using System.Collections.Concurrent;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

/// <summary>
///     Decides whether a runtime-entity query by CK type can run its text search: MongoDB refuses a text
///     search on a collection without a text index, so such a query keeps the unfiltered result it always returned and
///     says so in a warning - once per tenant and CK type in a process, because list searches repeat it on every key
///     stroke.
/// </summary>
internal static class TextSearchIndexCheck
{
    private const int IndexNotFoundErrorCode = 27;
    private const string IndexNotFoundCodeName = "IndexNotFound";

    /// <summary>
    ///     True when the server refused a text search because the collection has no text index (any more).
    /// </summary>
    internal static bool IsMissingTextIndex(MongoCommandException exception)
    {
        var isIndexNotFound = exception.Code == IndexNotFoundErrorCode ||
                              exception.CodeName == IndexNotFoundCodeName;
        var namesTextIndex =
            exception.ErrorMessage?.Contains("text index", StringComparison.OrdinalIgnoreCase) == true;
        return isIndexNotFound && namesTextIndex;
    }

    private static readonly ConcurrentDictionary<string, byte> WarnedTypes = new();

    /// <summary>True when one of <paramref name="indexes" /> (as <c>listIndexes</c> returns them) is a text index.</summary>
    internal static bool HasTextIndex(IEnumerable<BsonDocument> indexes) => indexes.Any(IsTextIndex);

    private static bool IsTextIndex(BsonDocument index)
    {
        if (!index.TryGetValue("key", out var indexKeyValue) || indexKeyValue is not BsonDocument indexKey)
        {
            return false;
        }

        return indexKey.Values.Any(IsTextField);
    }

    private static bool IsTextField(BsonValue fieldDirection) => fieldDirection is BsonString { Value: "text" };

    /// <summary>
    ///     Whether the collection with <paramref name="indexes" /> has a text index; indexes that could not be listed
    ///     (null) are unknown.
    /// </summary>
    internal static TextIndexState GetTextIndexState(IReadOnlyList<BsonDocument>? indexes)
    {
        if (indexes == null)
        {
            return TextIndexState.Unknown;
        }

        return HasTextIndex(indexes) ? TextIndexState.Present : TextIndexState.Missing;
    }

    /// <summary>
    ///     True the first time it is asked for <paramref name="tenantId" /> and <paramref name="ckTypeId" /> in this
    ///     process, false afterwards.
    /// </summary>
    internal static bool ShouldWarn(string tenantId, string ckTypeId) =>
        WarnedTypes.TryAdd(tenantId + "|" + ckTypeId, 0);

    /// <summary>Forgets every warning given, so that the next one is logged again (tests).</summary>
    internal static void ForgetWarnings() => WarnedTypes.Clear();
}

/// <summary>Whether a collection has a text index, as far as its listed indexes tell.</summary>
internal enum TextIndexState
{
    Unknown,
    Present,
    Missing
}
