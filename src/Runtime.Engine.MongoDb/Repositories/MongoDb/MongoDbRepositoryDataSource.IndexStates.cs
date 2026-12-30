using System.Collections.Concurrent;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Entities;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     The read side of the index update: which index a CK type declares exists, failed or is missing.
/// </summary>
internal sealed partial class MongoDbRepositoryDataSource
{
    /// <summary>How many collections are asked for their indexes at the same time.</summary>
    private const int IndexListParallelism = 8;

    /// <summary>The error text of a declared index the engine never builds.</summary>
    internal const string NoIndexableFieldText =
        "The index is not built: it has no field that may be indexed (Secret and Hidden attributes are never indexed).";

    /// <summary>The error text of a collection whose indexes could not be read.</summary>
    internal const string IndexListUnreadableText = "The indexes of the collection could not be read.";

    /// <inheritdoc />
    public async Task<IReadOnlyList<CkTypeIndexStates>> GetIndexStatesAsync(CkIndexStateFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        using var session = await GetSessionAsync();

        var wanted = await ReadTypesForIndexStatesAsync(session, filter);
        cancellationToken.ThrowIfCancellationRequested();

        // Per type and declared index the state in every collection that needs it.
        var states = wanted.ToDictionary(t => t.CkTypeId,
            t => DeclaredIndexesOf(t).Select(d => new DeclaredIndexStates(d)).ToList());
        if (states.Values.Any(declared => declared.Count > 0))
        {
            var plan = await ReadIndexUpdatePlanAsync(session, false, null, cancellationToken, forIndexUpdate: false);
            var collections = plan.CollectionRoots
                .Select(root => new CollectionTypes(root, plan.BaseTypesOf(root)))
                .Where(c => c.All.Any(t => states.TryGetValue(t.CkTypeId, out var declared) && declared.Count > 0))
                .ToList();
            var existing = await ReadIndexListsAsync(collections, cancellationToken);

            foreach (var collection in collections)
            {
                AddCollectionStates(collection, existing[collection.Root.CkTypeId], plan, states);
            }
        }

        return wanted
            .OrderBy(t => t.CkTypeId.FullName, StringComparer.Ordinal)
            .Select(t => new CkTypeIndexStates(t.CkTypeId, t.CkModelId,
                states[t.CkTypeId].Select(d => d.Summarize()).ToList()))
            .ToList();
    }

    /// <summary>The selected types of the <c>Available</c> models, in one query.</summary>
    private async Task<List<CkType>> ReadTypesForIndexStatesAsync(IOctoSession session, CkIndexStateFilter? filter)
    {
        IEnumerable<CkType> types;
        if (filter?.CkTypeIds is { } ckTypeIds)
        {
            var ids = ckTypeIds.Distinct().ToList();
            types = ids.Count == 0
                ? []
                : await _ckTypes.FindManyAsync(session,
                    t => ids.Contains(t.CkTypeId) && t.ModelState == ModelState.Available);
        }
        else
        {
            types = await _ckTypes.FindManyAsync(session, t => t.ModelState == ModelState.Available);
        }

        return types
            .Where(t => filter?.ModelName == null ||
                        string.Equals(t.CkModelId.Name, filter.ModelName, StringComparison.Ordinal))
            .Where(t => filter?.RtCkTypeId == null || t.CkTypeId.ToRtCkId().Equals(filter.RtCkTypeId))
            .ToList();
    }

    /// <summary>The indexes a type declares: the ones built per type, numbered as in their names, then the text ones.</summary>
    private static IEnumerable<DeclaredIndex> DeclaredIndexesOf(CkType type) =>
        RegularIndexesOf(type).Select((index, number) => new DeclaredIndex(index, number))
            .Concat((type.Indexes ?? []).Where(i => i.IndexType == IndexTypes.Text)
                .Select(index => new DeclaredIndex(index, null)));

    /// <summary>
    ///     Lists the indexes of the collections, one call per collection. MongoDB has no call for a whole database. Null
    ///     for a collection that cannot be read: one index the engine cannot interpret must not hide the others.
    /// </summary>
    private async Task<IReadOnlyDictionary<CkId<CkTypeId>, ExistingIndexes>> ReadIndexListsAsync(
        IReadOnlyCollection<CollectionTypes> collections, CancellationToken cancellationToken)
    {
        var result = new ConcurrentDictionary<CkId<CkTypeId>, ExistingIndexes>();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = IndexListParallelism, CancellationToken = cancellationToken
        };
        await Parallel.ForEachAsync(collections, options, async (types, token) =>
        {
            var collection = _repository.GetCollection(new RtEntityMongoDataSourceMapper<RtEntity>(),
                types.Root.CkTypeId.ToRtCkId().GetCkTypeCollectionName());
            ICollection<CkTypeIndexWithName>? indexes = null;
            try
            {
                indexes = await collection.GetIndexListAsync().WaitAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the indexes of '{CollectionName}' for the index states",
                    collection.CollectionName);
            }

            result[types.Root.CkTypeId] = new ExistingIndexes(collection.CollectionName, indexes);
        });

        return result;
    }

    /// <summary>Adds the state of every declared index of the selected types in one collection.</summary>
    private static void AddCollectionStates(CollectionTypes types, ExistingIndexes existing, IndexUpdatePlan plan,
        IReadOnlyDictionary<CkId<CkTypeId>, List<DeclaredIndexStates>> states)
    {
        var typeChains = IndexAttributePaths.BuildTypeChains(types.Base, types.Root);

        // The text indexes of all types of the collection are built as one, which belongs to the collection root and
        // takes the number after the root's own indexes.
        var textIndexNumber = RegularIndexesOf(types.Root).Count;

        foreach (var type in types.All)
        {
            if (!states.TryGetValue(type.CkTypeId, out var declaredStates))
            {
                continue;
            }

            foreach (var declaredState in declaredStates)
            {
                var declared = declaredState.Declared;
                var owner = declared.Number == null ? types.Root : type;
                var definition = ResolveIndexDefinition(type, declared.Index, plan.Attributes, plan.Records, types.All,
                    typeChains, NullLogger.Instance);
                var name = IndexBaseName(existing.CollectionName, declared.Number ?? textIndexNumber, owner) +
                           (definition?.Legacy != null ? TiebreakIndexShape.NameSuffix : "");
                declaredState.Collections.Add(StateIn(existing, name, definition, types.Root, type,
                    owner.IndexStates ?? []));
            }
        }
    }

    private static CkDeclaredIndexCollection StateIn(ExistingIndexes existing, string expectedName,
        IndexDefinition? definition, CkTypeInfo collectionRoot, CkType definingType,
        IReadOnlyCollection<CkIndexState> recordedStates)
    {
        if (definition == null)
        {
            return new CkDeclaredIndexCollection(existing.CollectionName, expectedName, CkDeclaredIndexState.Missing,
                NoIndexableFieldText, null);
        }

        if (existing.Indexes == null)
        {
            return new CkDeclaredIndexCollection(existing.CollectionName, expectedName, null, IndexListUnreadableText,
                null);
        }

        var recorded = recordedStates.Where(s =>
            string.Equals(s.CollectionName, existing.CollectionName, StringComparison.OrdinalIgnoreCase)).ToList();
        var failure = recorded.Where(s => s.State == IndexState.Failed &&
                                          (s.Name == expectedName ||
                                           TiebreakIndexShape.IsAlternateNameOf(s.Name, expectedName)))
            .MaxBy(s => s.AppliedAt);

        var serving = FindServingIndex(existing.Indexes, definition.Index, expectedName, collectionRoot, definingType);
        var inTargetShape = serving != null;
        if (serving == null && definition.Legacy != null && definition.Index.IndexType == IndexTypes.Ascending)
        {
            serving = FindServingIndex(existing.Indexes, definition.Legacy, expectedName, collectionRoot, definingType);
        }

        if (serving != null)
        {
            // The database decides: an index that does what is declared is applied, whatever is recorded. The earlier
            // shape of an Ascending index lacks only the paging tiebreak: same entities, same fields, and it never
            // enforced anything. So a failed rebuild is told by the error text and not by the state. An index that
            // protects or covers less (not unique, other keys, filter or types) is not found here: failed or missing.
            var applied = recorded.FirstOrDefault(s => s.State == IndexState.Applied && s.Name == serving.Name);
            return new CkDeclaredIndexCollection(existing.CollectionName, serving.Name, CkDeclaredIndexState.Applied,
                inTargetShape ? null : IndexErrorText.WithoutValues(failure?.ErrorMessage), applied?.AppliedAt);
        }

        return failure != null
            ? new CkDeclaredIndexCollection(existing.CollectionName, failure.Name, CkDeclaredIndexState.Failed,
                IndexErrorText.WithoutValues(failure.ErrorMessage), failure.AppliedAt)
            : new CkDeclaredIndexCollection(existing.CollectionName, expectedName, CkDeclaredIndexState.Missing, null,
                null);
    }

    /// <summary>
    ///     The existing index that serves a definition, by the rules of the index update (<see cref="SameDefinition" />,
    ///     no foreign options, the exact type set of a unique index). Any name counts, as types with the same keys share
    ///     an index. The text index of a collection holds the fields of all its types, so it only has to contain the
    ///     declared ones.
    /// </summary>
    private static CkTypeIndexWithName? FindServingIndex(IEnumerable<CkTypeIndexWithName> existing,
        CkTypeIndex definition, string expectedName, CkTypeInfo collectionRoot, CkType definingType)
    {
        var candidates = existing.Where(i => !i.HasForeignOptions);
        switch (definition.IndexType)
        {
            case IndexTypes.Text:
                var declared = definition.Fields.SelectMany(f => f.AttributeNames).ToList();
                return candidates.FirstOrDefault(i => i.IndexType == IndexTypes.Text &&
                                                      !declared.Except(i.Fields.SelectMany(f => f.AttributeNames),
                                                          StringComparer.OrdinalIgnoreCase).Any());
            case IndexTypes.Unique or IndexTypes.UniqueNotDeleted:
                var typeIds = CollectTypeIdsForIndex(collectionRoot, definingType, definition.IndexType.ToString())
                    .Select(t => t.ToString()).ToHashSet(StringComparer.Ordinal);
                candidates = candidates.Where(i => i.PartialFilterTypeIds?.SetEquals(typeIds) == true);
                break;
        }

        return candidates.Where(i => SameDefinition(i, definition))
            .OrderBy(i => i.Name == expectedName ? 0 : 1).ThenBy(i => i.Name, StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>The types stored in one collection: the base chain, the root and the derived types.</summary>
    private sealed class CollectionTypes(CkTypeInfo root, List<CkType> baseTypes)
    {
        public CkTypeInfo Root { get; } = root;
        public List<CkType> Base { get; } = baseTypes;

        public IReadOnlyList<CkType> All { get; } = baseTypes.Append(root).Concat(root.Inheritances)
            .DistinctBy(t => t.CkTypeId).ToList();
    }

    /// <param name="CollectionName">The MongoDB collection.</param>
    /// <param name="Indexes">Its indexes; null when they could not be read.</param>
    private sealed record ExistingIndexes(string CollectionName, ICollection<CkTypeIndexWithName>? Indexes);

    /// <param name="Index">The index as declared.</param>
    /// <param name="Number">Its number in the index name; null for a text index.</param>
    private sealed record DeclaredIndex(CkTypeIndex Index, int? Number);

    /// <summary>A declared index with its state per collection.</summary>
    private sealed class DeclaredIndexStates(DeclaredIndex declared)
    {
        public DeclaredIndex Declared { get; } = declared;
        public List<CkDeclaredIndexCollection> Collections { get; } = [];

        public CkDeclaredIndex Summarize()
        {
            var worst = Collections.OrderBy(c => Severity(c.State))
                .ThenBy(c => c.ErrorText == null ? 1 : 0)
                .ThenBy(c => c.CollectionName, StringComparer.Ordinal).FirstOrDefault();
            return new CkDeclaredIndex(worst?.IndexName, Declared.Index.IndexType,
                Declared.Index.Fields.SelectMany(f => f.AttributeNames).ToList(),
                Declared.Index.IndexType is IndexTypes.Unique or IndexTypes.UniqueNotDeleted,
                worst?.State, worst?.ErrorText, worst?.RecordedAt, Collections.Count,
                Collections.Where(c => c.State != CkDeclaredIndexState.Applied)
                    .OrderBy(c => Severity(c.State)).ThenBy(c => c.CollectionName, StringComparer.Ordinal).ToList());
        }

        private static int Severity(CkDeclaredIndexState? state) => state switch
        {
            CkDeclaredIndexState.Failed => 0,
            CkDeclaredIndexState.Missing => 1,
            null => 2,
            _ => 3
        };
    }
}
