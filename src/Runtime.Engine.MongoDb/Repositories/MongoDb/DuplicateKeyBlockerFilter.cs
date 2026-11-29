using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     Filters of the lookup that finds the document blocking a duplicate key of a bulk write
///     (<c>MongoDbDataSourceCollection.DescribeBulkDuplicateKeyAsync</c>).
/// </summary>
internal static class DuplicateKeyBlockerFilter
{
    /// <summary>
    ///     An equality filter over the fields of <paramref name="indexKey" /> (the <c>key</c> document of the violated
    ///     index) with the values of <paramref name="writtenDocument" />, the written document as the collection's
    ///     serializer stores it. A field the document does not have is <c>null</c>, as the unique index treats it.
    ///     Null when the key has no fields, a field is not an ascending or descending key, or a path meets an array
    ///     (a multikey value has no single equality); the caller then falls back to the key text of the server.
    /// </summary>
    internal static FilterDefinition<TDocument>? FromWrittenDocument<TDocument>(BsonDocument writtenDocument,
        BsonDocument indexKey)
    {
        if (indexKey.ElementCount == 0)
        {
            return null;
        }

        var conditions = new List<FilterDefinition<TDocument>>();
        foreach (var field in indexKey)
        {
            if (!field.Value.IsNumeric || !TryGetValue(writtenDocument, field.Name, out var value))
            {
                return null;
            }

            conditions.Add(Builders<TDocument>.Filter.Eq<BsonValue>(field.Name, value));
        }

        return Builders<TDocument>.Filter.And(conditions);
    }

    /// <summary>
    ///     <paramref name="keyFilter" /> narrowed by the partial filter of the violated index. The partial filter is
    ///     copied first: it comes from the process-wide <see cref="CollectionIndexCache" />, and the driver can merge
    ///     a further condition on the same field into the document of a filter it combines.
    /// </summary>
    internal static FilterDefinition<TDocument> WithPartialFilter<TDocument>(FilterDefinition<TDocument> keyFilter,
        BsonDocument partialFilter)
    {
        return Builders<TDocument>.Filter.And(keyFilter,
            new BsonDocumentFilterDefinition<TDocument>(partialFilter.DeepClone().AsBsonDocument));
    }

    private static bool TryGetValue(BsonDocument document, string path, out BsonValue value)
    {
        BsonValue current = document;
        foreach (var part in path.Split('.'))
        {
            if (current is BsonArray)
            {
                value = BsonNull.Value;
                return false;
            }

            if (current is not BsonDocument level || !level.TryGetValue(part, out var next))
            {
                value = BsonNull.Value;
                return true;
            }

            current = next;
        }

        value = current;
        return current is not BsonArray;
    }
}
