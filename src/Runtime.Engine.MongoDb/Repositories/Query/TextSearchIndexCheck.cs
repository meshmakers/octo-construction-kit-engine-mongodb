using System.Collections.Concurrent;

using MongoDB.Bson;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

/// <summary>
///     Decides whether a runtime-entity query by CK type can run its text search: MongoDB refuses a text
///     search on a collection without a text index, so such a query keeps the unfiltered result it always returned and
///     says so in a warning - once per tenant and CK type in a process, because list searches repeat it on every key
///     stroke.
/// </summary>
internal static class TextSearchIndexCheck
{
    private static readonly ConcurrentDictionary<string, byte> WarnedTypes = new();

    /// <summary>True when one of <paramref name="indexes" /> (as <c>listIndexes</c> returns them) is a text index.</summary>
    internal static bool HasTextIndex(IEnumerable<BsonDocument> indexes) =>
        indexes.Any(index => index.TryGetValue("key", out var key) && key is BsonDocument keyDocument &&
                             keyDocument.Values.Any(direction => direction is BsonString { Value: "text" }));

    /// <summary>
    ///     True the first time it is asked for <paramref name="tenantId" /> and <paramref name="ckTypeId" /> in this
    ///     process, false afterwards.
    /// </summary>
    internal static bool ShouldWarn(string tenantId, string ckTypeId) =>
        WarnedTypes.TryAdd(tenantId + "|" + ckTypeId, 0);

    /// <summary>Forgets every warning given, so that the next one is logged again (tests).</summary>
    internal static void ForgetWarnings() => WarnedTypes.Clear();
}
