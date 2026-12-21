using System.Linq.Expressions;

using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;

using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

internal class MongoDbDataSourceCollection<TKey, TDocument> : IMongoDbDataSourceCollection<TKey, TDocument>
    where TDocument : class, new()
    where TKey : notnull
{
    // ReSharper disable once StaticMemberInGenericType
    private readonly IMongoCollection<TDocument> _documentCollection;
    private readonly ILogger<MongoDbDataSourceCollection<TKey, TDocument>> _logger;
    private readonly IMongoDataSourceMapper<TKey, TDocument> _mongoDataSourceMapper;
    private readonly IMongoDocumentReadNormalizer<TDocument>? _readNormalizer;

    internal MongoDbDataSourceCollection(ILogger<MongoDbDataSourceCollection<TKey, TDocument>> logger,
        IMongoCollection<TDocument> documentCollection,
        IMongoDataSourceMapper<TKey, TDocument> mongoDataSourceMapper)
    {
        _logger = logger;
        _mongoDataSourceMapper = mongoDataSourceMapper;
        _documentCollection = documentCollection;
        _readNormalizer = mongoDataSourceMapper as IMongoDocumentReadNormalizer<TDocument>;
    }

    /// <summary>
    ///     AB#5533: hands a document read from the collection to the mapper's read normaliser (legacy
    ///     strings in Secret slots become <c>RtSecretValue.LegacyPlaintext</c>).
    /// </summary>
    private TDocument? NormalizeRead(TDocument? document)
    {
        if (document != null && _readNormalizer != null)
        {
            _readNormalizer.NormalizeAfterRead([document]);
        }

        return document;
    }

    /// <summary>
    ///     AB#5533: normalises every document of one read operation.
    /// </summary>
    private TList NormalizeRead<TList>(TList documents) where TList : IEnumerable<TDocument>
    {
        _readNormalizer?.NormalizeAfterRead(documents);
        return documents;
    }

    public IMongoDataSourceMapper<TKey, TDocument> MongoDataSourceMapper => _mongoDataSourceMapper;

    public IMongoCollection<TDocument> GetMongoCollection()
    {
        return _documentCollection;
    }

    public async Task<TDocument?> FindOneAndUpsertAsync(IOctoSession session, FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> updateDefinition, ReturnDocument returnDocument = ReturnDocument.After)
    {
        var options = new FindOneAndUpdateOptions<TDocument> { IsUpsert = true, ReturnDocument = returnDocument };
        var document = await _documentCollection.FindOneAndUpdateAsync(((IOctoSessionInternal)session).SessionHandle,
            filter,
            updateDefinition, options);
        return NormalizeRead(document);
    }

    public IAggregateFluent<TDocument> Aggregate(IOctoSession session)
    {
        return _documentCollection.Aggregate(((IOctoSessionInternal)session).SessionHandle,
            new AggregateOptions { AllowDiskUse = true });
    }

    public IAsyncCursor<TOutput> Aggregate<TOutput>(IOctoSession session,
        PipelineDefinition<TDocument, TOutput> pipelineDefinition)
    {
        return _documentCollection.Aggregate(((IOctoSessionInternal)session).SessionHandle, pipelineDefinition);
    }

    public IAsyncCursor<TOutput> Aggregate<TOutput>(IOctoSession session,
        PipelineDefinition<TDocument, TOutput> pipelineDefinition, AggregateOptions? options)
    {
        return _documentCollection.Aggregate(((IOctoSessionInternal)session).SessionHandle, pipelineDefinition,
            options);
    }

    public string CollectionName => _documentCollection.CollectionNamespace.CollectionName;

    public async Task CreateAscendingIndexAsync(string name, IEnumerable<string> fields)
    {
        ArgumentValidation.ValidateString(nameof(name), name);

        // Fields arrive already fully resolved (e.g. "attributes.timeRange.attributes.from")
        // or as system attributes (e.g. "ckTypeId", "rtState")
        var indexKeys = fields.Select(f => Builders<TDocument>.IndexKeys.Ascending(f));

        await _documentCollection.Indexes.CreateOneAsync(new CreateIndexModel<TDocument>(
            Builders<TDocument>.IndexKeys.Combine(indexKeys), new CreateIndexOptions { Background = true, Name = name }
        ));
        // AB#9138: the page hint of this process reads the indexes of the collection again.
        CollectionIndexCache.Invalidate(_documentCollection);
    }

    public async Task CreateTextIndexAsync(string name, string language,
        IEnumerable<CkIndexFields> fields)
    {
        ArgumentValidation.ValidateString(nameof(name), name);
        ArgumentValidation.ValidateString(nameof(language), language);

        var weights = new Dictionary<string, int>();

        var fieldList = fields.ToList();
        // Fields arrive already fully resolved
        var indexKeys =
            fieldList.SelectMany(f => f.AttributeNames).Distinct().Select(f =>
                Builders<TDocument>.IndexKeys.Text(f));

        HashSet<string> attributePaths = new();
        foreach (var field in fieldList.OrderBy(f => f.Weight))
        {
            foreach (var attributePath in field.AttributeNames)
            {
                if (attributePaths.Contains(attributePath.ToLower()))
                {
                    continue; // Skip if already added
                }

                weights.Add(attributePath, field.Weight.GetValueOrDefault(1));
                attributePaths.Add(attributePath.ToLower());
            }
        }

        await _documentCollection.Indexes.CreateOneAsync(new CreateIndexModel<TDocument>(
            Builders<TDocument>.IndexKeys.Combine(
                indexKeys),
            new CreateIndexOptions { Name = name, Weights = new BsonDocument(weights), DefaultLanguage = language }
        ));
        // AB#9138: the page hint of this process reads the indexes of the collection again.
        CollectionIndexCache.Invalidate(_documentCollection);
    }

    public async Task CreateUniqueIndexAsync(string name, IEnumerable<string> fields,
        IEnumerable<RtCkId<CkTypeId>> rtCkTypeIds)
    {
        ArgumentValidation.ValidateString(nameof(name), name);

        // Fields arrive already fully resolved
        var indexKeys = fields.Select(f => Builders<TDocument>.IndexKeys.Ascending(f));

        // Create partial filter for specific type IDs
        var partialFilterExpression =
            Builders<TDocument>.Filter.In(nameof(RtEntity.CkTypeId).ToCamelCase(), rtCkTypeIds);

        var options = new CreateIndexOptions<TDocument>
        {
            Background = true, Name = name, Unique = true, PartialFilterExpression = partialFilterExpression
        };

        await _documentCollection.Indexes.CreateOneAsync(new CreateIndexModel<TDocument>(
            Builders<TDocument>.IndexKeys.Combine(indexKeys),
            options
        ));
        // AB#9138: the page hint of this process reads the indexes of the collection again.
        CollectionIndexCache.Invalidate(_documentCollection);
    }

    public async Task CreateUniqueNotDeletedIndexAsync(string name, IEnumerable<string> fields,
        IEnumerable<RtCkId<CkTypeId>> rtCkTypeIds)
    {
        ArgumentValidation.ValidateString(nameof(name), name);

        // Fields arrive already fully resolved
        var indexKeys = fields.Select(f => Builders<TDocument>.IndexKeys.Ascending(f));

        // Create partial filter for active entities (not deleted) and specific type IDs
        var partialFilterExpression = Builders<TDocument>.Filter.And(
            Builders<TDocument>.Filter.In(nameof(RtEntity.RtState).ToCamelCase(), new int?[] { null, 0 }),
            Builders<TDocument>.Filter.In(nameof(RtEntity.CkTypeId).ToCamelCase(), rtCkTypeIds)
        );

        var options = new CreateIndexOptions<TDocument>
        {
            Background = true, Name = name, Unique = true, PartialFilterExpression = partialFilterExpression
        };

        await _documentCollection.Indexes.CreateOneAsync(new CreateIndexModel<TDocument>(
            Builders<TDocument>.IndexKeys.Combine(indexKeys),
            options
        ));
        // AB#9138: the page hint of this process reads the indexes of the collection again.
        CollectionIndexCache.Invalidate(_documentCollection);
    }

    public async Task DropIndexAsync(string name)
    {
        ArgumentValidation.ValidateString(nameof(name), name);

        var r = await _documentCollection.Indexes.ListAsync();
        foreach (var i in await r.ToListAsync())
        {
            var indexName = i["name"].ToString();
            if (!string.IsNullOrEmpty(indexName) &&
                string.Compare(indexName, name, StringComparison.InvariantCultureIgnoreCase) == 0)
            {
                await _documentCollection.Indexes.DropOneAsync(indexName);
                // AB#9138: the page hint of this process reads the indexes of the collection again.
                CollectionIndexCache.Invalidate(_documentCollection);
                return;
            }
        }
    }

    /// <summary>The values of the <c>ckTypeId: {$in: [...]}</c> condition of a partial filter, or null without one.</summary>
    private static IReadOnlySet<string>? FindTypeIds(BsonDocument filter)
    {
        foreach (var element in filter)
        {
            if (element.Name == nameof(RtEntity.CkTypeId).ToCamelCase() && element.Value is BsonDocument condition &&
                condition.TryGetValue("$in", out var values) && values is BsonArray array)
            {
                return array.Select(v => v.ToString()!).ToHashSet(StringComparer.Ordinal);
            }

            var nested = element.Value switch
            {
                BsonDocument document => FindTypeIds(document),
                BsonArray conditions => conditions.OfType<BsonDocument>().Select(FindTypeIds)
                    .FirstOrDefault(found => found != null),
                _ => null
            };
            if (nested != null)
            {
                return nested;
            }
        }

        return null;
    }

    public async Task<ICollection<CkTypeIndexWithName>> GetIndexListAsync(string? prefix = null)
    {
        try
        {
            List<CkTypeIndexWithName> indexes = new();

            var r = await _documentCollection.Indexes.ListAsync();
            foreach (var doc in await r.ToListAsync())
            {
                var indexName = doc["name"].ToString();
                if (!string.IsNullOrEmpty(indexName) && indexName != Constants.IdIndexName &&
                    (string.IsNullOrWhiteSpace(prefix) || indexName.StartsWith(prefix)))
                {
                    var fieldsDict = new List<Tuple<string, int>>();
                    var indexType = IndexTypes.Ascending;
                    string? language = null;

                    // Check for unique constraint
                    bool isUnique = false;
                    if (doc.TryGetValue("unique", out var uniqueElement))
                    {
                        isUnique = uniqueElement.AsBoolean;
                    }

                    // Check for partial filter expression (for UniqueNotDeleted)
                    bool hasPartialFilter = false;
                    if (doc.TryGetValue("partialFilterExpression", out var partialFilterElement))
                    {
                        hasPartialFilter = partialFilterElement != null;
                    }

                    if (doc.TryGetValue("key", out var keyElement) && keyElement is BsonDocument keyDoc)
                    {
                        if (keyDoc.TryGetValue("_fts", out var valueElement))
                        {
                            if (valueElement.AsString == "text")
                            {
                                indexType = IndexTypes.Text;

                                if (doc.TryGetValue("default_language", out var languageElement))
                                {
                                    language = languageElement.AsString;
                                }

                                if (doc.TryGetValue("weights", out var keyElement2) &&
                                    keyElement2 is BsonDocument weightsDoc)
                                {
                                    foreach (var elem in weightsDoc.Elements)
                                    {
                                        // Store the full MongoDB field path as-is
                                        fieldsDict.Add(new Tuple<string, int>(elem.Name, elem.Value.AsInt32));
                                    }
                                }
                            }
                            else
                            {
                                throw OperationFailedException.IndexTypeNotSupported(valueElement.AsString);
                            }
                        }
                        else
                        {
                            // Determine if it's a unique index
                            if (isUnique)
                            {
                                // Both unique types carry a partial filter (the types of the index); only
                                // UniqueNotDeleted filters rtState too. Reading every partial unique index as
                                // UniqueNotDeleted made a Unique index never match its definition (AB#8960).
                                // A condition named rtState, not the text "rtState" anywhere (a type id such as
                                // "Model/StartState" contains it).
                                indexType = hasPartialFilter &&
                                            TiebreakIndexShape.HasStateCondition(partialFilterElement)
                                    ? IndexTypes.UniqueNotDeleted
                                    : IndexTypes.Unique;
                            }

                            foreach (var elem in keyDoc.Elements)
                            {
                                // Store the full MongoDB field path as-is (e.g. "attributes.timeRange.attributes.from",
                                // "ckTypeId", "rtState"). Paths are now fully resolved during index creation.
                                fieldsDict.Add(new Tuple<string, int>(elem.Name, elem.Value.AsInt32));
                            }
                        }
                    }

                    List<CkIndexFields> fields = new();
                    if (indexType == IndexTypes.Ascending || indexType == IndexTypes.Unique ||
                        indexType == IndexTypes.UniqueNotDeleted)
                    {
                        fields.Add(new CkIndexFields
                        {
                            Weight = null, AttributeNames = fieldsDict.Select(t => t.Item1).ToList()
                        });
                    }
                    else
                    {
                        foreach (var grouping in fieldsDict.GroupBy(x => x.Item2))
                        {
                            fields.Add(new CkIndexFields
                            {
                                Weight = grouping.Key, AttributeNames = grouping.Select(a => a.Item1).ToList()
                            });
                        }
                    }

                    var index = new CkTypeIndexWithName
                    {
                        Name = indexName, IndexType = indexType, Fields = fields, Language = language,
                        // AB#8960: options the engine never sets on a CK index of this type. A unique index counts as a
                        // CK index only with exactly the engine's partial filter (types, and for UniqueNotDeleted the
                        // state): a further predicate narrows what it keeps unique, and the engine never builds one
                        // without a filter.
                        HasForeignOptions = doc.Contains("collation") ||
                                            (doc.TryGetValue("sparse", out var sparse) && sparse.ToBoolean()) ||
                                            (doc.TryGetValue("hidden", out var hidden) && hidden.ToBoolean()) ||
                                            doc.Contains("expireAfterSeconds") ||
                                            (hasPartialFilter && !isUnique) ||
                                            (isUnique && (!hasPartialFilter ||
                                                          TiebreakIndexShape.ClassifyUniquePartialFilter(
                                                              partialFilterElement) !=
                                                          (indexType == IndexTypes.UniqueNotDeleted
                                                              ? UniquePartialFilter.UniqueNotDeleted
                                                              : UniquePartialFilter.Unique))),
                        PartialFilterTypeIds = hasPartialFilter && partialFilterElement is BsonDocument partialFilter
                            ? FindTypeIds(partialFilter)
                            : null
                    };
                    indexes.Add(index);
                }
            }

            return indexes;
        }
        // When MongoCommandException and code 26 (NamespaceNotFound)
        catch (MongoCommandException e) when (e.Code == 26)
        {
            return new List<CkTypeIndexWithName>();
        }
        catch (Exception ex)
        {
            throw OperationFailedException.CannotQueryIndexes(ex);
        }
    }

    public async Task DropAllIndexesAsync(string prefix)
    {
        ArgumentValidation.ValidateString(nameof(prefix), prefix);

        var r = await _documentCollection.Indexes.ListAsync();
        foreach (var i in await r.ToListAsync())
        {
            var indexName = i["name"].ToString();
            if (!string.IsNullOrEmpty(indexName) && indexName.StartsWith(prefix))
            {
                await _documentCollection.Indexes.DropOneAsync(indexName);
                // AB#9138: the page hint of this process reads the indexes of the collection again.
                CollectionIndexCache.Invalidate(_documentCollection);
            }
        }
    }

    public async Task<ICollection<TDocument>> FindManyAsync(IOctoSession session,
        FilterDefinition<TDocument> filterDefinition,
        SortDefinition<TDocument>? sort = null, int? skip = null, int? take = null)
    {
        try
        {
            var cursor = await _documentCollection.FindAsync(((IOctoSessionInternal)session).SessionHandle,
                filterDefinition, new FindOptions<TDocument> { Sort = sort, Skip = skip, Limit = take });
            return NormalizeRead(await cursor.ToListAsync());
        }
        catch (Exception e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(FindManyAsync), e);
        }
    }

    public async Task<ICollection<TDocument>> FindManyAsync(IOctoSession session,
        Expression<Func<TDocument, bool>> expression,
        int? skip = null,
        int? limit = null)
    {
        try
        {
            var cursor = await _documentCollection.FindAsync(((IOctoSessionInternal)session).SessionHandle,
                expression,
                new FindOptions<TDocument> { Skip = skip, Limit = limit });
            return NormalizeRead(await cursor.ToListAsync());
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(FindManyAsync), e);
        }
    }

    public Task<IQueryable<TDocument>> AsQueryableAsync(IOctoSession? session)
    {
        if (session != null)
        {
            var queryable = GetMongoCollection().AsQueryable(((IOctoSessionInternal)session).SessionHandle);
            return Task.FromResult(queryable);
        }
        else
        {
            var queryable = GetMongoCollection().AsQueryable();
            return Task.FromResult(queryable);
        }
    }

    public IQueryable<TDocument> AsQueryable(IOctoSession? session)
    {
        if (session != null)
        {
            var queryable = GetMongoCollection().AsQueryable(((IOctoSessionInternal)session).SessionHandle);
            return queryable;
        }
        else
        {
            var queryable = GetMongoCollection().AsQueryable();
            return queryable;
        }
    }

    public async Task<TDocument?> FindSingleOrDefaultAsync(IOctoSession session,
        Expression<Func<TDocument, bool>> expression)
    {
        try
        {
            return NormalizeRead(await (await _documentCollection.FindAsync(
                ((IOctoSessionInternal)session).SessionHandle, expression)).SingleOrDefaultAsync());
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(FindSingleOrDefaultAsync), e);
        }
    }

    public async Task<long> GetTotalCountAsync(IOctoSession session)
    {
        return await GetTotalCountAsync(session, document => true);
    }

    public async Task<long> GetTotalCountAsync(IOctoSession session, FilterDefinition<TDocument> filterDefinition)
    {
        return await _documentCollection.CountDocumentsAsync(((IOctoSessionInternal)session).SessionHandle,
            filterDefinition);
    }

    public async Task<long> GetTotalCountAsync(IOctoSession session, FilterDefinition<TDocument> filterDefinition,
        long limit)
    {
        return await _documentCollection.CountDocumentsAsync(((IOctoSessionInternal)session).SessionHandle,
            filterDefinition, new CountOptions { Limit = limit });
    }


    public async Task<long> GetTotalCountAsync(IOctoSession session, Expression<Func<TDocument, bool>> expression)
    {
        return await _documentCollection.CountDocumentsAsync(((IOctoSessionInternal)session).SessionHandle,
            expression);
    }

    public async Task UpdateOneAsync(IOctoSession session, IEnumerable<TDocument> documents)
    {
        foreach (var document in documents)
        {
            var id = _mongoDataSourceMapper.GetId(document);
            var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
            var filterDefinition = WriteIdFilter(id, document);
            var updateDefinition = _mongoDataSourceMapper.ApplyUpdate(document);

            if (RequiresNullAttributesRepair(document))
            {
                // AB#5148 defense in depth: a document persisted before the serializer fix may
                // carry an explicit `attributes: null`, under which MongoDB refuses to create a
                // subpath (write error code 28). One ordered bulk write first normalizes the
                // stored null to an empty document and then applies the subpath $set update, so
                // the first write heals the entity instead of erroring — with no extra round
                // trip and inside the ambient transaction.
                var bulkResult = await _documentCollection.BulkWriteAsync(
                    sessionHandle,
                    new WriteModel<TDocument>[]
                    {
                        CreateNullAttributesRepairModel(id, document),
                        new UpdateOneModel<TDocument>(filterDefinition, updateDefinition)
                    },
                    new BulkWriteOptions { IsOrdered = true });
                ThrowIfNotAcknowledged(bulkResult.IsAcknowledged);
                // The repair filter is the id filter narrowed by `attributes: null`, so it can
                // only match when the main update matches too — an aggregate MatchedCount of 0
                // still means "document not found".
                if (bulkResult.MatchedCount == 0)
                {
                    await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Update").ConfigureAwait(false);
                }

                ThrowIfMatchedCountZero<TDocument>(bulkResult.MatchedCount, id);
            }
            else
            {
                var result = await _documentCollection.UpdateOneAsync(sessionHandle,
                    filterDefinition,
                    updateDefinition);
                ThrowIfNotAcknowledged(result.IsAcknowledged);
                if (result.MatchedCount == 0)
                {
                    await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Update").ConfigureAwait(false);
                }

                ThrowIfMatchedCountZero<TDocument>(result.MatchedCount, id);
            }
        }
    }

    /// <summary>
    ///     AB#5148: only <see cref="RtEntityMongoDataSourceMapper{TEntity}" /> produces
    ///     `attributes.&lt;name&gt;` subpath $sets, and only when the partial document carries
    ///     attribute values — everything else cannot hit the attributes-null write conflict.
    /// </summary>
    private static bool RequiresNullAttributesRepair(TDocument document)
    {
        return document is RtEntity { Attributes.Count: > 0 };
    }

    /// <summary>
    ///     Builds the repair statement that normalizes a stored `attributes: null` to an empty
    ///     document for the given id. Raw BSON definitions on purpose: the typed field renderer
    ///     would resolve the `attributes` member through
    ///     <see cref="Serialization.RtAttributeDictionarySerializer" />, which never produces a
    ///     BSON null/empty-document pair for a filter value. The id filter is the write filter of the main statement
    ///     (<see cref="WriteIdFilter(TKey, TDocument)" />): the repair matches only an entity the main statement may write, so a refused
    ///     copy or entity is neither repaired nor counted in an aggregate MatchedCount.
    /// </summary>
    private static UpdateOneModel<TDocument> CreateNullAttributesRepairModel(TKey id, TDocument document)
    {
        var repairFilter = Builders<TDocument>.Filter.And(
            WriteIdFilter(id, document),
            new BsonDocument(Constants.AttributesName, BsonNull.Value));
        var repairUpdate = new BsonDocumentUpdateDefinition<TDocument>(
            new BsonDocument("$set", new BsonDocument(Constants.AttributesName, new BsonDocument())));
        return new UpdateOneModel<TDocument>(repairFilter, repairUpdate);
    }

    public async Task<bool> UpdateOneIfGuardMatchesAsync(IOctoSession session, TDocument document,
        AttributeNewerThanGuard guard)
    {
        // Optimistic-concurrency filter: apply only if the persisted value at
        // guard.AttributePath is missing, null, or <= guard.NewValue. A strictly-newer
        // persisted value means a later writer has already won — we skip silently. <= (not
        // <) makes ties idempotent: two writes with identical timestamps both apply, last-
        // arriving wins on the actual document content. The race this protects against has
        // monotonically increasing timestamps in practice (each writer captures
        // DateTime.UtcNow before its DB roundtrip), so ties are extremely rare regardless.
        var id = _mongoDataSourceMapper.GetId(document);

        if (RequiresNullAttributesRepair(document))
        {
            // AB#5148 defense in depth (see UpdateOneAsync): normalize a stored
            // `attributes: null` before the guarded update. A separate statement rather than an
            // ordered bulk write, because the guarded update's own MatchedCount is this method's
            // return value — folding both into one bulk write would report a heal-only write
            // (guard rejected, repair matched) as an applied update.
            var repairModel = CreateNullAttributesRepairModel(id, document);
            await _documentCollection.UpdateOneAsync(((IOctoSessionInternal)session).SessionHandle,
                repairModel.Filter, repairModel.Update);
        }

        var idFilter = WriteIdFilter(id, document);
        var bsonNewValue = BsonValue.Create(guard.NewValue);
        var guardFilter = Builders<TDocument>.Filter.Or(
            Builders<TDocument>.Filter.Not(Builders<TDocument>.Filter.Exists(guard.AttributePath)),
            Builders<TDocument>.Filter.Eq(guard.AttributePath, BsonNull.Value),
            Builders<TDocument>.Filter.Lte(guard.AttributePath, bsonNewValue));
        var combinedFilter = Builders<TDocument>.Filter.And(idFilter, guardFilter);

        var updateDefinition = _mongoDataSourceMapper.ApplyUpdate(document);
        var result = await _documentCollection.UpdateOneAsync(((IOctoSessionInternal)session).SessionHandle,
            combinedFilter, updateDefinition);
        ThrowIfNotAcknowledged(result.IsAcknowledged);
        // MatchedCount=0 is the intended outcome when the guard rejects a stale write —
        // do NOT throw. The caller can detect a no-op via the return value. A synced copy the session may not touch
        // is refused, though (SyncOriginWriteRules).
        if (result.MatchedCount == 0)
        {
            await ThrowIfSyncOriginRefusedAsync(((IOctoSessionInternal)session).SessionHandle, id, "Update")
                .ConfigureAwait(false);
        }

        return result.MatchedCount > 0;
    }

    public async Task<bool> UpdateOneIfVersionMatchesAsync(IOctoSession session, TDocument document,
        ulong expectedRtVersion)
    {
        // AB#7769: optimistic concurrency. The version check is part of the update filter, so check and write are
        // one atomic statement; the update itself increments rtVersion like every update.
        var id = _mongoDataSourceMapper.GetId(document);
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;

        if (RequiresNullAttributesRepair(document))
        {
            // AB#5148 defense in depth (see UpdateOneAsync); a separate statement for the same reason as in
            // UpdateOneIfGuardMatchesAsync: the versioned update's own MatchedCount is this method's result.
            var repairModel = CreateNullAttributesRepairModel(id, document);
            await _documentCollection.UpdateOneAsync(sessionHandle, repairModel.Filter, repairModel.Update)
                .ConfigureAwait(false);
        }

        var filter = Builders<TDocument>.Filter.And(WriteIdFilter(id, document),
            CreateRtVersionFilter(expectedRtVersion));
        var updateDefinition = _mongoDataSourceMapper.ApplyUpdate(document);

        try
        {
            var result = await _documentCollection.UpdateOneAsync(sessionHandle, filter, updateDefinition)
                .ConfigureAwait(false);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            if (result.MatchedCount > 0)
            {
                return true;
            }
        }
        catch (Exception ex) when (IsWriteConflict(ex))
        {
            // Inside a transaction a concurrent writer that committed after this transaction's snapshot surfaces as a
            // write conflict instead of a filter mismatch: the same "someone changed it first" outcome.
            _logger.LogDebug(ex, "Write conflict while updating document with id {Id}", id);
            return false;
        }

        await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Update").ConfigureAwait(false);
        await ThrowIfDocumentMissingAsync(sessionHandle, id, document).ConfigureAwait(false);
        return false;
    }

    public async Task<bool> UpdateOneWithRecordArrayItemsAsync(IOctoSession session, TDocument document,
        IReadOnlyCollection<RtRecordArrayItemUpdate> itemUpdates, bool requireItemMatch)
    {
        // AB#7445: ONE atomic statement - the regular attribute updates (ApplyUpdate: attributes, rtChangedDateTime,
        // $inc rtVersion) plus $set on attributes.<array>.$[iN].attributes.<member> with arrayFilters on the match
        // member. The stored document is neither read nor version-checked, so a concurrent update of another item (or
        // the same item) of the same entity cannot be lost; the same item keeps the last write.
        var id = _mongoDataSourceMapper.GetId(document);
        var statement = RecordArrayItemUpdateStatement<TDocument>.Create(itemUpdates);
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
        var hasRegularAttributes = RequiresNullAttributesRepair(document);

        // AB#7466: no AB#5148 `attributes: null` repair before the item statement. Its filter requires every
        // referenced array to be `$type: array`, which a stored `attributes: null` can never satisfy, so the
        // statement either does not match or runs on a document whose `attributes` is an object: the happy path
        // costs exactly one command. The repair belongs to the fallback below.
        var filter = Builders<TDocument>.Filter.And(WriteIdFilter(id, document, writesItems: true),
            statement.ArraysExistFilter);
        if (requireItemMatch)
        {
            // Nothing else to write: no matching item means no write at all (no rtVersion bump).
            filter = Builders<TDocument>.Filter.And(filter, statement.AnyItemMatchesFilter);
        }

        var update = Builders<TDocument>.Update.Combine(
            new[] { _mongoDataSourceMapper.ApplyUpdate(document) }.Concat(statement.Sets));
        var result = await _documentCollection.UpdateOneAsync(sessionHandle, filter, update,
            new UpdateOptions { ArrayFilters = statement.ArrayFilters });
        ThrowIfNotAcknowledged(result.IsAcknowledged);
        if (result.MatchedCount > 0)
        {
            return true;
        }

        if (requireItemMatch)
        {
            // No extra read on this path: a synced copy the session may not touch is not written either and is
            // reported like any item update that matched nothing.
            return false;
        }

        // Regular attributes to write but an array is missing (or null) on the stored entity, so no item can match:
        // write the regular attributes alone; a missing entity is an error as for any update.
        var fallbackFilter = WriteIdFilter(id, document);
        var fallbackUpdate = _mongoDataSourceMapper.ApplyUpdate(document);
        if (hasRegularAttributes)
        {
            // AB#5148 + AB#7466: the stored `attributes` may be `null` (which is why the item statement could not
            // match), under which the subpath $sets fail with write error 28. One ordered bulk write [repair, update]
            // exactly like UpdateOneAsync; the repair filter is the id filter narrowed by `attributes: null`, so an
            // aggregate MatchedCount of 0 still means "entity not found".
            var bulkResult = await _documentCollection.BulkWriteAsync(sessionHandle,
                new WriteModel<TDocument>[]
                {
                    CreateNullAttributesRepairModel(id, document),
                    new UpdateOneModel<TDocument>(fallbackFilter, fallbackUpdate)
                },
                new BulkWriteOptions { IsOrdered = true });
            ThrowIfNotAcknowledged(bulkResult.IsAcknowledged);
            if (bulkResult.MatchedCount == 0)
            {
                await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Update").ConfigureAwait(false);
            }

            ThrowIfMatchedCountZero<TDocument>(bulkResult.MatchedCount, id);
            return true;
        }

        var fallback = await _documentCollection.UpdateOneAsync(sessionHandle, fallbackFilter, fallbackUpdate);
        ThrowIfNotAcknowledged(fallback.IsAcknowledged);
        if (fallback.MatchedCount == 0)
        {
            await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Update").ConfigureAwait(false);
        }

        ThrowIfMatchedCountZero<TDocument>(fallback.MatchedCount, id);
        return true;
    }

    public async Task UpdateManyAsync(IOctoSession session, Expression<Func<TDocument, bool>> expression,
        TDocument document)
    {
        var updateDefinition = _mongoDataSourceMapper.ApplyUpdate(document);
        var result = await _documentCollection.UpdateManyAsync(((IOctoSessionInternal)session).SessionHandle,
            expression,
            updateDefinition);
        ThrowIfNotAcknowledged(result.IsAcknowledged);
    }

    public async Task ReplaceManyAsync(IOctoSession session, IEnumerable<TDocument> documents)
    {
        foreach (var document in documents)
        {
            var id = _mongoDataSourceMapper.GetId(document);
            var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
            var filterDefinition = WriteIdFilter(id, document);
            var result = await _documentCollection.ReplaceOneAsync(sessionHandle,
                filterDefinition,
                document);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            if (result.MatchedCount == 0)
            {
                await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Replace").ConfigureAwait(false);
            }

            ThrowIfMatchedCountZero<TDocument>(result.MatchedCount, id);
        }
    }

    public async Task ReplaceByIdAsync(IOctoSession session, TKey id, TDocument document)
    {
        try
        {
            var filter = Builders<TDocument>.Filter.BuildIdFilter(id);
            var result = await _documentCollection.ReplaceOneAsync(((IOctoSessionInternal)session).SessionHandle,
                filter, document);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            ThrowIfMatchedCountZero<TDocument>(result.MatchedCount, id);
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error replacing document with id {Id}", id);
            throw CreateWriteException<TDocument>(nameof(ReplaceByIdAsync), ex);
        }
    }

    public async Task<bool> ReplaceByIdIfVersionMatchesAsync(IOctoSession session, TKey id, TDocument document,
        ulong expectedRtVersion)
    {
        // AB#7769: optimistic concurrency, see UpdateOneIfVersionMatchesAsync. The replacement document carries the
        // new version (set by the caller); a replace does not increment on its own.
        var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
        var filter = Builders<TDocument>.Filter.And(WriteIdFilter(id, document),
            CreateRtVersionFilter(expectedRtVersion));

        try
        {
            var result = await _documentCollection.ReplaceOneAsync(sessionHandle, filter, document)
                .ConfigureAwait(false);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            if (result.MatchedCount > 0)
            {
                return true;
            }
        }
        catch (Exception ex) when (IsWriteConflict(ex))
        {
            _logger.LogDebug(ex, "Write conflict while replacing document with id {Id}", id);
            return false;
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error replacing document with id {Id}", id);
            throw CreateWriteException<TDocument>(nameof(ReplaceByIdIfVersionMatchesAsync), ex);
        }

        await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Replace").ConfigureAwait(false);
        await ThrowIfDocumentMissingAsync(sessionHandle, id, document).ConfigureAwait(false);
        return false;
    }

    public async Task ReplaceOneAsync(IOctoSession session, FilterDefinition<TDocument> filterDefinition,
        TDocument entity)
    {
        try
        {
            var result = await _documentCollection.ReplaceOneAsync(((IOctoSessionInternal)session).SessionHandle,
                filterDefinition, entity);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            ThrowIfMatchedCountZero(result.MatchedCount, filterDefinition);
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error replacing document with filter {@FilterDefinition}", filterDefinition);
            throw CreateWriteException<TDocument>(nameof(ReplaceOneAsync), ex);
        }
    }

    public async Task<long> ReplaceOneWithModificationCountAsync(IOctoSession session,
        FilterDefinition<TDocument> filterDefinition, TDocument entity)
    {
        try
        {
            var result = await _documentCollection.ReplaceOneAsync(((IOctoSessionInternal)session).SessionHandle,
                filterDefinition, entity);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            return result.ModifiedCount;
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error replacing document with filter {@FilterDefinition}", filterDefinition);
            throw CreateWriteException<TDocument>(nameof(ReplaceOneWithModificationCountAsync), ex);
        }
    }

    public async Task UpdateOneAsync(IOctoSession session, TKey id,
        UpdateDefinition<TDocument> updateDefinition)
    {
        try
        {
            var filter = Builders<TDocument>.Filter.BuildIdFilter(id);
            var result = await _documentCollection.UpdateOneAsync(((IOctoSessionInternal)session).SessionHandle,
                filter, updateDefinition);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
            ThrowIfMatchedCountZero<TDocument>(result.MatchedCount, id);
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error updating document with id {Id}", id);
            throw CreateWriteException<TDocument>(nameof(UpdateOneAsync), ex);
        }
    }

    public async Task UpdateManyAsync(IOctoSession session, FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> updateDefinition)
    {
        try
        {
            var result = await _documentCollection.UpdateManyAsync(((IOctoSessionInternal)session).SessionHandle,
                filter, updateDefinition);
            ThrowIfNotAcknowledged(result.IsAcknowledged);
        }
        catch (MongoWriteException ex)
        {
            _logger.LogError(ex, "Error updating documents with filter {@FilterDefinition}", filter);
            throw CreateWriteException<TDocument>(nameof(UpdateManyAsync), ex);
        }
    }

    public async Task<TDocument?> DocumentAsync(IOctoSession session, TKey key)
    {
        try
        {
            var filter = Builders<TDocument>.Filter.BuildIdFilter(key);
            var result = await _documentCollection.FindAsync(
                ((IOctoSessionInternal)session).SessionHandle, filter);

            var document = await result.SingleOrDefaultAsync();
            if (document == null)
            {
                return null;
            }

            return NormalizeRead(document);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DocumentAsync), e);
        }
    }

    public async Task<IReadOnlyList<TDocument>> DocumentsAsync(IOctoSession session, IEnumerable<TKey> keys)
    {
        try
        {
            List<FilterDefinition<TDocument>> filters = new();
            foreach (var key in keys)
            {
                var filter = Builders<TDocument>.Filter.BuildIdFilter(key);
                filters.Add(filter);
            }

            var orFilter = Builders<TDocument>.Filter.Or(filters);
            var result = await _documentCollection.FindAsync(
                ((IOctoSessionInternal)session).SessionHandle, orFilter);

            var documents = await result.ToListAsync();

            return NormalizeRead(documents);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DocumentAsync), e);
        }
    }

    async Task<TDerived?> IDataSourceCollection<TKey, TDocument>.DocumentAsync<TDerived>(IOctoSession session, TKey key)
        where TDerived : default
    {
        try
        {
            var filter = Builders<TDocument>.Filter.BuildIdFilter(key);
            var result = await _documentCollection.FindAsync(
                ((IOctoSessionInternal)session).SessionHandle, filter);

            var document = await result.SingleOrDefaultAsync();
            if (document == null)
            {
                return default;
            }

            return (TDerived)NormalizeRead(document)!;
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DocumentAsync), e);
        }
    }

    public async Task<IEnumerable<TDocument>> GetAsync(IOctoSession session, int? skip = null, int? take = null)
    {
        try
        {
            var options = new FindOptions<TDocument> { Limit = take, Skip = skip };
            return NormalizeRead(await (await _documentCollection.FindAsync(
                ((IOctoSessionInternal)session).SessionHandle, _ => true, options)).ToListAsync());
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(GetAsync), e);
        }
    }

    public async Task<bool> TryDeleteOneAsync(IOctoSession session, TKey id)
    {
        try
        {
            var filter = Builders<TDocument>.Filter.BuildIdFilter(id);
            var deleteResult =
                await _documentCollection.DeleteOneAsync(((IOctoSessionInternal)session).SessionHandle, filter);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
            return deleteResult.DeletedCount > 0;
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(TryDeleteOneAsync), e);
        }
    }

    public async Task<bool> TryDeleteOneAsync(IOctoSession session, Expression<Func<TDocument, bool>> expression)
    {
        try
        {
            var deleteResult =
                await _documentCollection.DeleteOneAsync(((IOctoSessionInternal)session).SessionHandle, expression);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);

            return deleteResult.DeletedCount > 0;
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteOneAsync), e);
        }
    }

    public async Task DeleteOneAsync(IOctoSession session, TKey id)
    {
        try
        {
            var sessionHandle = ((IOctoSessionInternal)session).SessionHandle;
            var filter = WriteIdFilter(id);
            var deleteResult = await _documentCollection.DeleteOneAsync(sessionHandle, filter);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
            if (deleteResult.DeletedCount == 0)
            {
                await ThrowIfSyncOriginRefusedAsync(sessionHandle, id, "Delete").ConfigureAwait(false);
            }

            ThrowIfMatchedCountZero(deleteResult.DeletedCount, id);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteOneAsync), e);
        }
    }

    public async Task DeleteOneAsync(IOctoSession session, FilterDefinition<TDocument> filter)
    {
        try
        {
            var deleteResult =
                await _documentCollection.DeleteOneAsync(((IOctoSessionInternal)session).SessionHandle, filter);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
            ThrowIfMatchedCountZero(deleteResult.DeletedCount, filter);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteOneAsync), e);
        }
    }

    public async Task DeleteOneAsync(IOctoSession session, IEnumerable<TKey> ids)
    {
        try
        {
            var filter = Builders<TDocument>.Filter.In(Constants.IdField, ids);

            var deleteResult =
                await _documentCollection.DeleteManyAsync(((IOctoSessionInternal)session).SessionHandle, filter);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
            ThrowIfMatchedCountZero(deleteResult.DeletedCount);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteManyAsync), e);
        }
    }

    public async Task DeleteManyAsync(IOctoSession session, FilterDefinition<TDocument> filter)
    {
        try
        {
            var deleteResult =
                await _documentCollection.DeleteManyAsync(((IOctoSessionInternal)session).SessionHandle,
                    filter);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteManyAsync), e);
        }
    }

    public async Task<IBulkImportResult> BulkImportAsync(IOctoSession session, IEnumerable<TDocument> documents,
        BulkOperationOptions options)
    {
        var listWrites = new List<WriteModel<TDocument>>();
        documents = documents as IReadOnlyCollection<TDocument> ?? documents.ToList();
        try
        {
            List<RtAssociation> existingAssociations = new();
            // An association is written once: a stored one is skipped with either strategy (InsertOnly too - it
            // inserted every edge before and so stored copies), and an import that names it twice writes it once.
            var writtenAssociations = new HashSet<(OctoObjectId Origin, OctoObjectId Target, string? Role)>();

            if (documents.OfType<RtAssociation>().Any())
            {
                // For associations, we do not have an id, so we need to check if the association already exists
                // because if the filter doesn't contain the id field, the upsert will not call the IdGenerator
                // and we end up with associations with id 0 and this association is used for every import.
                // So we need to find all existing associations first
                // and then only insert the new ones
                var filterConditions = documents.OfType<RtAssociation>().Select(association =>
                    Builders<TDocument>.Filter.And(
                        Builders<TDocument>.Filter.BuildAssociationFilter(association))).ToList();

                // Only active copies count as stored, like the unique association index: the archived edges of
                // an archived entity must not block the edges of its re-import. The lookup runs in bounded chunks:
                // one $or clause per incoming association in a single query would exceed MongoDB's 16 MiB command
                // limit on a large import and fail it before any write.
                foreach (var chunk in filterConditions.Chunk(AssociationLookupChunkSize))
                {
                    var combinedFilter = Builders<TDocument>.Filter.And(
                        Builders<TDocument>.Filter.Or(chunk), ActiveStateFilter());
                    existingAssociations.AddRange((await _documentCollection
                            .Find(((IOctoSessionInternal)session).SessionHandle, combinedFilter).ToListAsync())
                        .OfType<RtAssociation>());
                }
            }

            foreach (var v in documents)
            {
                switch (options.InsertStrategy)
                {
                    case BulkInsertStrategies.InsertOnly:
                        if (v is RtEntity)
                        {
                            // AB#7018: an ARCHIVED document with the same rtId (the default GraphQL delete only
                            // archives) is free: it is replaced by the incoming entity, which is active again.
                            // An ACTIVE document with that rtId still fails with a duplicate key on the primary key,
                            // because the replace filter does not match it and the upsert then tries to insert it.
                            // One atomic statement per entity, so no read-then-write race.
                            listWrites.Add(new ReplaceOneModel<TDocument>(
                                Builders<TDocument>.Filter.And(
                                    Builders<TDocument>.Filter.BuildIdFilter(_mongoDataSourceMapper.GetId(v)),
                                    ArchivedStateFilter()),
                                v) { IsUpsert = true });
                        }
                        else if (v is RtAssociation insertAssociation)
                        {
                            if (IsNewAssociation(insertAssociation, existingAssociations, writtenAssociations))
                            {
                                listWrites.Add(new InsertOneModel<TDocument>(v));
                            }
                        }
                        else
                        {
                            listWrites.Add(new InsertOneModel<TDocument>(v));
                        }

                        break;
                    case BulkInsertStrategies.Upsert:
                        if (v is RtAssociation association)
                        {
                            // Only insert if not existing otherwise just skip because the association already exists
                            if (IsNewAssociation(association, existingAssociations, writtenAssociations))
                            {
                                listWrites.Add(new InsertOneModel<TDocument>(v));
                            }
                        }
                        else
                        {
                            listWrites.Add(new ReplaceOneModel<TDocument>(
                                Builders<TDocument>.Filter.BuildIdFilter(_mongoDataSourceMapper.GetId(v)),
                                v) { IsUpsert = true });
                        }

                        break;
                }
            }

            BulkWriteResult<TDocument>? result = null;
            if (listWrites.Any())
            {
                result =
                    await _documentCollection.BulkWriteAsync(((IOctoSessionInternal)session).SessionHandle, listWrites);
            }

            return new BulkImportResult(result);
        }
        catch (MongoBulkWriteException<TDocument> e)
        {
            if (e.WriteErrors.Any(x => x.Category == ServerErrorCategory.DuplicateKey))
            {
                throw await DescribeBulkDuplicateKeyAsync(e, listWrites).ConfigureAwait(false);
            }

            throw OperationFailedException.BulkImportError(e);
        }
        catch (MongoBulkWriteException e)
        {
            throw OperationFailedException.BulkImportError(e);
        }
    }

    /// <summary>Incoming associations per existence lookup of a bulk import (one $or clause each, bounded command size).</summary>
    internal const int AssociationLookupChunkSize = 1000;

    private const string RtStateField = "rtState";

    /// <summary>
    ///     Whether <paramref name="association" /> is neither stored (<paramref name="existingAssociations" />) nor
    ///     written earlier in the same bulk import; remembers it as written.
    /// </summary>
    private static bool IsNewAssociation(RtAssociation association, List<RtAssociation> existingAssociations,
        HashSet<(OctoObjectId Origin, OctoObjectId Target, string? Role)> writtenAssociations)
    {
        var stored = existingAssociations.Any(a =>
            a.OriginRtId == association.OriginRtId &&
            a.TargetRtId == association.TargetRtId &&
            a.AssociationRoleId == association.AssociationRoleId);
        return !stored && writtenAssociations.Add((association.OriginRtId, association.TargetRtId,
            association.AssociationRoleId?.ToString()));
    }

    /// <summary>
    ///     Turns the raw E11000 of a bulk write into a message an operator can act on: the entity that was written,
    ///     the violated index, and the state (Active / Archived) of the document that blocks it.
    ///     The index definition is read fresh (<see cref="FindIndexDefinitionAsync" />). The key values come from the
    ///     written document at the fields of the violated index's key, and only from the key text of the server when
    ///     there is no written document or no index definition, or the key cannot be read from the document
    ///     (<see cref="DuplicateKeyBlockerFilter.FromWrittenDocument{TDocument}" />). The lookup runs without the
    ///     transaction session: the failed write has aborted the transaction, so only a committed blocking document
    ///     can be found, and its state is the last committed one. When none is found, the message says the holder is
    ///     probably uncommitted (same import or transaction, or a concurrent write not visible yet) only when the
    ///     index is classified Unique or UniqueNotDeleted and the key came from the written document; otherwise the
    ///     state is unknown. The plain-Unique advice is given only when the index is classified Unique and the blocker
    ///     it holds is Archived. Without the definition the message says the found document has this value (it is not
    ///     called the blocking document), with its state and no advice. These sentences are built by
    ///     <see cref="DuplicateKeyBlockerMessage.Describe" />.
    /// </summary>
    private async Task<Exception> DescribeBulkDuplicateKeyAsync(MongoBulkWriteException<TDocument> exception,
        IReadOnlyList<WriteModel<TDocument>> writes)
    {
        var error = exception.WriteErrors.First(x => x.Category == ServerErrorCategory.DuplicateKey);
        try
        {
            var written = error.Index >= 0 && error.Index < writes.Count ? GetWrittenDocument(writes[error.Index]) : default;
            var parsed = DuplicateKeyMessageParser.Parse(error.Message);
            var entity = written is RtEntity rtEntity
                ? $"entity of type '{rtEntity.CkTypeId}' with rtId '{rtEntity.RtId}'"
                : $"document of type '{typeof(TDocument).Name}'";

            string description;
            if (parsed.IndexName == IdIndexName && written != null)
            {
                var state = await FindStateAsync(Builders<TDocument>.Filter.BuildIdFilter(_mongoDataSourceMapper.GetId(written)))
                    .ConfigureAwait(false);
                description = $"Cannot insert {entity}: a document with this id already exists in state " +
                              $"{state ?? "unknown"} (primary key '{IdIndexName}' of collection '{CollectionName}'). " +
                              "Import with replace (Upsert) to overwrite it.";
            }
            else
            {
                // Only documents the violated index holds can block it: the key filter is narrowed by the index's
                // partial filter (types, and for UniqueNotDeleted the active state), which also lets the lookup use
                // the index. Without the index definition the key filter alone is used and the kind stays unknown.
                // A unique index with a collation does not get here: the server writes the collation between the
                // index name and the key, a form DuplicateKeyMessageParser does not read, so no index is named.
                var index = parsed.IndexName != null
                    ? await FindIndexDefinitionAsync(parsed.IndexName).ConfigureAwait(false)
                    : null;
                var partialFilter =
                    index != null && index.TryGetValue(PartialFilterExpressionField, out var partialValue)
                        ? partialValue as BsonDocument
                        : null;
                UniquePartialFilter? indexKind = index == null
                    ? null
                    : TiebreakIndexShape.ClassifyUniquePartialFilter(partialFilter);

                // The key values come from the written document at the fields of the index key: the key text of the
                // server shortens long strings, prints backslashes and quotes raw and doubles with limited precision,
                // so it does not always read back to the stored value. The text is the fallback for the lookup without
                // a written document or index definition, or when the key cannot be read from the document; only a
                // key from the written document is exact.
                var keyFromWrittenDocument = written != null && index != null &&
                                             index.TryGetValue(IndexKeyField, out var indexKey) &&
                                             indexKey is BsonDocument indexKeyDocument
                    ? KeyFilterFromWrittenDocument(written, indexKeyDocument)
                    : null;
                var keyFilter = keyFromWrittenDocument ??
                                DuplicateKeyMessageParser.BuildKeyFilter<TDocument>(parsed.DupKey);
                var keyIsExact = keyFromWrittenDocument != null;

                string? state = null;
                string? blockerId = null;
                if (keyFilter != null)
                {
                    var lookupFilter = partialFilter != null
                        ? Builders<TDocument>.Filter.And(keyFilter,
                            new BsonDocumentFilterDefinition<TDocument>(partialFilter))
                        : keyFilter;
                    var blocker = await FindBlockerAsync(lookupFilter,
                        preferActive: indexKind != UniquePartialFilter.UniqueNotDeleted).ConfigureAwait(false);
                    state = blocker.State;
                    blockerId = blocker.Id;
                }

                description = $"Cannot write {entity}: the value {parsed.DupKey ?? "(unknown)"} violates the unique index " +
                              $"'{parsed.IndexName ?? "(unknown)"}' of collection '{CollectionName}'. " +
                              DuplicateKeyBlockerMessage.Describe(parsed.IndexName, indexKind, blockerId, state,
                                  keyIsExact);
            }

            return OperationFailedException.BulkImportDuplicateKey(description, exception);
        }
        catch (Exception lookupFailure) when (lookupFailure is not OperationCanceledException)
        {
            // The diagnosis is a convenience: never hide the original failure behind a failed lookup.
            _logger.LogWarning(lookupFailure, "Could not determine the state of the document blocking a duplicate key");
            return OperationFailedException.BulkImportError(exception);
        }
    }

    private const string IdIndexName = "_id_";

    private static TDocument? GetWrittenDocument(WriteModel<TDocument> write)
    {
        return write switch
        {
            InsertOneModel<TDocument> insert => insert.Document,
            ReplaceOneModel<TDocument> replace => replace.Replacement,
            _ => default
        };
    }

    private async Task<string?> FindStateAsync(FilterDefinition<TDocument> filter)
    {
        var found = await _documentCollection.Find(filter)
            .Project<BsonDocument>(Builders<TDocument>.Projection.Include(RtStateField))
            .FirstOrDefaultAsync().ConfigureAwait(false);
        return found == null ? null : DescribeState(found);
    }

    /// <summary>
    ///     Finds a committed document that matches <paramref name="filter" />. With <paramref name="preferActive" /> an
    ///     active document (<see cref="ActiveStateFilter" />) comes first and any matching document is taken only when
    ///     no active one matches; this is the tie-break when the filter does not already select active documents only
    ///     (a plain Unique index, or an index whose definition could not be read). The filter is rendered once and
    ///     every query gets its own copy: the driver can merge the active condition into a document of a filter it
    ///     combines, which must not reach the fallback query.
    /// </summary>
    private async Task<(string? Id, string? State)> FindBlockerAsync(FilterDefinition<TDocument> filter,
        bool preferActive)
    {
        var rendered = filter.Render(new RenderArgs<TDocument>(_documentCollection.DocumentSerializer,
            _documentCollection.Settings.SerializerRegistry));
        var found = (preferActive
                        ? await FindFirstWithStateAsync(Builders<TDocument>.Filter.And(
                                DuplicateKeyBlockerFilter.CopyFor<TDocument>(rendered), ActiveStateFilter()))
                            .ConfigureAwait(false)
                        : null)
                    ?? await FindFirstWithStateAsync(DuplicateKeyBlockerFilter.CopyFor<TDocument>(rendered))
                        .ConfigureAwait(false);
        return found == null
            ? (null, null)
            : (found.TryGetValue("_id", out var id) ? id.ToString() : null, DescribeState(found));
    }

    private async Task<BsonDocument?> FindFirstWithStateAsync(FilterDefinition<TDocument> filter)
    {
        return await _documentCollection.Find(filter)
            .Project<BsonDocument>(Builders<TDocument>.Projection.Include(RtStateField))
            .FirstOrDefaultAsync().ConfigureAwait(false);
    }

    private const string PartialFilterExpressionField = "partialFilterExpression";
    private const string IndexKeyField = "key";

    /// <summary>
    ///     The definition of the index named <paramref name="indexName" /> from a fresh <c>listIndexes</c>. This rare
    ///     error path does not use <see cref="CollectionIndexCache" />: a cached list can be up to its TTL old and lack
    ///     the index, or hold an older definition under the same name (dropped and rebuilt by another process or
    ///     replica). Null when the indexes cannot be listed or no index has that name.
    /// </summary>
    private async Task<BsonDocument?> FindIndexDefinitionAsync(string indexName)
    {
        List<BsonDocument> indexes;
        try
        {
            using var cursor = await _documentCollection.Indexes.ListAsync().ConfigureAwait(false);
            indexes = await cursor.ToListAsync().ConfigureAwait(false);
        }
        catch (Exception listFailure) when (listFailure is not OperationCanceledException)
        {
            _logger.LogDebug(listFailure, "Could not list the indexes of collection '{Collection}'", CollectionName);
            return null;
        }

        return indexes.FirstOrDefault(i =>
            i.TryGetValue("name", out var name) && name.IsString && name.AsString == indexName);
    }

    /// <summary>
    ///     The key filter of the violated index with the values of the written document, serialized with the
    ///     collection's document serializer as the write stored it
    ///     (<see cref="DuplicateKeyBlockerFilter.FromWrittenDocument{TDocument}" />); null when that is not possible
    ///     (the caller falls back to the key text of the server).
    /// </summary>
    private FilterDefinition<TDocument>? KeyFilterFromWrittenDocument(TDocument written, BsonDocument indexKey)
    {
        BsonDocument serialized;
        try
        {
            serialized = new BsonDocument();
            using (var writer = new global::MongoDB.Bson.IO.BsonDocumentWriter(serialized))
            {
                _documentCollection.DocumentSerializer.Serialize(
                    global::MongoDB.Bson.Serialization.BsonSerializationContext.CreateRoot(writer), default, written);
            }
        }
        catch (Exception serializationFailure) when (serializationFailure is not OperationCanceledException)
        {
            _logger.LogDebug(serializationFailure, "Could not serialize the written document of a duplicate key");
            return null;
        }

        return DuplicateKeyBlockerFilter.FromWrittenDocument<TDocument>(serialized, indexKey);
    }

    private const string UnknownState = "unknown";

    private static string DescribeState(BsonDocument document)
    {
        // Compared numerically, as the filters do: a missing or null rtState and any numeric 0 are Active (the partial
        // filter of UniqueNotDeleted reads null/0 as active), any numeric 1 (NumberLong(1), 1.0) is Archived, and every
        // other value (1.5, 2, NumberDecimal("1.0000000000000001"), a string) is unknown.
        if (!document.TryGetValue(RtStateField, out var value) || value.IsBsonNull)
        {
            return nameof(RtState.Active);
        }

        if (!value.IsNumeric)
        {
            return UnknownState;
        }

        // A Decimal128 is compared as it is: as a double, a value next to a state (1.0000000000000001) would round
        // to that state.
        if (value.IsDecimal128)
        {
            var exact = value.AsDecimal128;
            return Decimal128.Compare(exact, new Decimal128((int)RtState.Active)) == 0 ? nameof(RtState.Active)
                : Decimal128.Compare(exact, new Decimal128((int)RtState.Archived)) == 0 ? nameof(RtState.Archived)
                : UnknownState;
        }

        var number = value.ToDouble();
        return number == (int)RtState.Active ? nameof(RtState.Active)
            : number == (int)RtState.Archived ? nameof(RtState.Archived)
            : UnknownState;
    }

    private static FilterDefinition<TDocument> ArchivedStateFilter()
    {
        return Builders<TDocument>.Filter.Eq(RtStateField, (int)RtState.Archived);
    }

    // Active as the partial filter of a UniqueNotDeleted index reads it: rtState missing, null or 0.
    private static FilterDefinition<TDocument> ActiveStateFilter()
    {
        return Builders<TDocument>.Filter.In(RtStateField, new int?[] { null, 0 });
    }


    public IUpdateStream<TDocument> WatchAsync(UpdateTypes updateTypes,
        Func<FilterDefinition<ChangeStreamDocument<TDocument>>?>? documentFilterFunc = null,
        Func<FilterDefinition<ChangeStreamDocument<TDocument>>?>? documentBeforeFilterFunc = null,
        CancellationToken cancellationToken = default)
    {
        // AB#5533: change-stream documents (full document and pre-image) are normalised like reads.
        var updateStream = new UpdateStream<TDocument>(_readNormalizer);

        PipelineDefinition<ChangeStreamDocument<TDocument>, ChangeStreamDocument<TDocument>> pipeline =
            new EmptyPipelineDefinition<ChangeStreamDocument<TDocument>>();

        pipeline = pipeline.Match(x =>
            (x.OperationType == ChangeStreamOperationType.Update &&
             updateTypes.HasFlag(UpdateTypes.Update)) ||
            (x.OperationType == ChangeStreamOperationType.Insert &&
             updateTypes.HasFlag(UpdateTypes.Insert)) ||
            (x.OperationType == ChangeStreamOperationType.Delete &&
             updateTypes.HasFlag(UpdateTypes.Delete)) ||
            (x.OperationType == ChangeStreamOperationType.Replace &&
             updateTypes.HasFlag(UpdateTypes.Replace)) ||
            updateTypes == UpdateTypes.Undefined
        );

        FilterDefinition<ChangeStreamDocument<TDocument>>? documentFilter = null;
        FilterDefinition<ChangeStreamDocument<TDocument>>? documentBeforeFilter = null;

        if (documentFilterFunc != null)
        {
            documentFilter = documentFilterFunc();
        }

        if (documentBeforeFilterFunc != null)
        {
            documentBeforeFilter = documentBeforeFilterFunc();
        }

        var combinedFilter = BuildExtensions.ComposeWatchFilter(documentFilter, documentBeforeFilter);
        if (combinedFilter != null)
        {
            pipeline = pipeline.Match(combinedFilter);
        }

        updateStream.Watch(_documentCollection, pipeline, cancellationToken);

        return updateStream;
    }

    public async Task DeleteOneAsync(IOctoSession session, Expression<Func<TDocument, bool>> expression)
    {
        try
        {
            var deleteResult =
                await _documentCollection.DeleteOneAsync(((IOctoSessionInternal)session).SessionHandle, expression);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
            ThrowIfMatchedCountZero(deleteResult.DeletedCount, expression);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteOneAsync), e);
        }
    }

    public async Task DeleteManyAsync(IOctoSession session, Expression<Func<TDocument, bool>> expression)
    {
        try
        {
            var deleteResult =
                await _documentCollection.DeleteManyAsync(((IOctoSessionInternal)session).SessionHandle,
                    expression);
            ThrowIfNotAcknowledged(deleteResult.IsAcknowledged);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(DeleteManyAsync), e);
        }
    }

    #region Insert operations

    public async Task InsertManyAsync(IOctoSession session, IEnumerable<TDocument> documentCollection)
    {
        try
        {
            await _documentCollection.InsertManyAsync(((IOctoSessionInternal)session).SessionHandle,
                documentCollection);
        }
        catch (MongoWriteException ex)
        {
            throw CreateWriteException<TDocument>(nameof(InsertManyAsync), ex);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(InsertManyAsync), e);
        }
    }

    public async Task InsertOneAsync(IOctoSession session, TDocument document)
    {
        try
        {
            await _documentCollection.InsertOneAsync(((IOctoSessionInternal)session).SessionHandle, document);
        }
        catch (MongoWriteException ex)
        {
            throw CreateWriteException<TDocument>(nameof(InsertOneAsync), ex);
        }
        catch (MongoException e)
        {
            throw OperationFailedException.DatabaseOperationFailed(nameof(InsertOneAsync), e);
        }
    }

    #endregion Insert operations

    #region Exception helpers

    /// <summary>
    ///     Maps a failed single-document write. <see cref="MongoWriteException.WriteError" /> is <c>null</c> when only the
    ///     write concern failed (e.g. the <c>wtimeout</c> of <c>w:majority</c>): the write is applied on the primary but not
    ///     confirmed. The driver exception stays the inner exception, so the method host can answer
    ///     <c>METHOD_OUTCOME_UNKNOWN</c> for it (AB#8020); before, the <c>null</c> write error threw a
    ///     <see cref="NullReferenceException" /> here and the cause was lost.
    /// </summary>
    internal static Exception CreateWriteException<T>(string operationName, MongoWriteException ex)
    {
        if (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return DuplicateKeyException.DuplicateKeyError(typeof(T), ex);
        }

        return OperationFailedException.DatabaseOperationFailed(operationName, ex);
    }

    /// <summary>
    ///     Filter on the stored <c>rtVersion</c> (AB#7769). A document persisted before the field existed has no
    ///     <c>rtVersion</c> and reads as version 0, so version 0 also matches a missing or null field.
    /// </summary>
    private static FilterDefinition<TDocument> CreateRtVersionFilter(ulong expectedRtVersion)
    {
        var equalsVersion = Builders<TDocument>.Filter.Eq("rtVersion", checked((long)expectedRtVersion));
        if (expectedRtVersion != 0)
        {
            return equalsVersion;
        }

        return Builders<TDocument>.Filter.Or(equalsVersion,
            Builders<TDocument>.Filter.Not(Builders<TDocument>.Filter.Exists("rtVersion")),
            Builders<TDocument>.Filter.Eq("rtVersion", BsonNull.Value));
    }

    private static bool IsWriteConflict(Exception ex)
    {
        // 112 = WriteConflict
        return ex is MongoCommandException { Code: 112 } or MongoWriteException { WriteError.Code: 112 };
    }

    /// <summary>
    ///     The id filter of a runtime-entity write, narrowed by the sync-origin write filter while the guarded write
    ///     funnel applies a change set (<see cref="SyncOriginWriteScope" />); exactly the id filter otherwise.
    /// </summary>
    private static FilterDefinition<TDocument> WriteIdFilter(TKey id)
    {
        var idFilter = Builders<TDocument>.Filter.BuildIdFilter(id);
        var originFilter = SyncOriginWriteScope.WriteFilter<TDocument>();
        return originFilter == null ? idFilter : Builders<TDocument>.Filter.And(idFilter, originFilter);
    }

    /// <summary>
    ///     The id filter of the statement that updates or replaces <paramref name="document" />: the write filter above,
    ///     and within the guarded funnel never an archived entity (<see cref="ArchivedEntityWriteRule" />), which then
    ///     answers like a missing id.
    /// </summary>
    private static FilterDefinition<TDocument> WriteIdFilter(TKey id, TDocument document, bool writesItems = false)
    {
        var idFilter = WriteIdFilter(id);
        var notArchived = ArchivedEntityWriteRule.WriteFilter(document, writesItems);
        return notArchived == null ? idFilter : Builders<TDocument>.Filter.And(idFilter, notArchived);
    }

    /// <summary>
    ///     After a write by id matched nothing: refuses a synced copy the session may not touch (one read, only on this
    ///     path and only within the guarded funnel); otherwise the caller reports its usual outcome. An update or replace
    ///     that an archived entity refused is logged here (<see cref="ArchivedEntityWriteRule.LogCode" />).
    /// </summary>
    private async Task ThrowIfSyncOriginRefusedAsync(IClientSessionHandle sessionHandle, TKey id, string operation)
    {
        var idFilter = Builders<TDocument>.Filter.BuildIdFilter(id);
        await SyncOriginWriteScope.ThrowIfRefusedAsync(_documentCollection, sessionHandle, idFilter, operation)
            .ConfigureAwait(false);
        if (operation != "Delete")
        {
            await ArchivedEntityWriteRule.LogIfArchivedAsync(_documentCollection, sessionHandle, idFilter, operation,
                _logger).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     After a versioned write matched nothing: a missing document is the usual not-found error (an archived entity
    ///     counts as missing, <see cref="ArchivedEntityWriteRule" />), a present one
    ///     means the version differed (the caller reports the conflict).
    /// </summary>
    private async Task ThrowIfDocumentMissingAsync(IClientSessionHandle sessionHandle, TKey id, TDocument document)
    {
        var count = await _documentCollection.CountDocumentsAsync(sessionHandle,
            WriteIdFilter(id, document), new CountOptions { Limit = 1 }).ConfigureAwait(false);
        if (count == 0)
        {
            throw EntityNotFoundException.IdNotFound(typeof(TDocument).Name, id.ToString() ?? "unknown");
        }
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private void ThrowIfNotAcknowledged(bool acknowledged)
    {
        if (!acknowledged)
        {
            throw new MongoException("The action was not acknowledged.");
        }
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private void ThrowIfMatchedCountZero<T>(long matchedCount, TKey id)
    {
        if (matchedCount == 0)
        {
            throw EntityNotFoundException.IdNotFound(typeof(T).Name, id.ToString() ?? "unknown");
        }
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private void ThrowIfMatchedCountZero(long matchedCount, Expression<Func<TDocument, bool>> expression)
    {
        if (matchedCount == 0)
        {
            throw EntityNotFoundException.FilterNotMatching<TDocument>(expression.ToString());
        }
    }

    private void ThrowIfMatchedCountZero(long matchedCount, FilterDefinition<TDocument> filter)
    {
        if (matchedCount == 0)
        {
            throw EntityNotFoundException.FilterNotMatching<TDocument>(filter.ToString() ?? "");
        }
    }

    private void ThrowIfMatchedCountZero<TField>(long matchedCount, TField idField)
    {
        if (matchedCount == 0)
        {
            throw EntityNotFoundException.FilterNotMatching<TDocument>(idField?.ToString() ?? "");
        }
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private void ThrowIfMatchedCountZero(long matchedCount)
    {
        if (matchedCount == 0)
        {
            throw EntityNotFoundException.NoDataMatched();
        }
    }

    #endregion Exception helpers
}
