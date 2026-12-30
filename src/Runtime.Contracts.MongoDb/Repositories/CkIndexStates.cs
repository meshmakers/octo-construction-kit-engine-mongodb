using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;

namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

/// <summary>State of an index a CK type declares, compared with the indexes the database holds.</summary>
public enum CkDeclaredIndexState
{
    /// <summary>The database holds an index that serves the definition.</summary>
    Applied,

    /// <summary>The database does not hold it, and the last build failed (see the error text).</summary>
    Failed,

    /// <summary>The database does not hold it, and no failed build is recorded.</summary>
    Missing
}

/// <summary>
///     Selects the CK types whose index states are read (<see cref="ITenantContext.GetIndexStatesAsync" />). Every set
///     condition must hold; an empty filter selects every type of the tenant.
/// </summary>
public sealed record CkIndexStateFilter
{
    /// <summary>Only types of the model with this name (without version, compared case-sensitively).</summary>
    public string? ModelName { get; init; }

    /// <summary>Only the type with this id without versions (for example <c>EnergyCommunity/MeteringPoint</c>).</summary>
    public RtCkId<CkTypeId>? RtCkTypeId { get; init; }

    /// <summary>Only the types with these ids (with versions).</summary>
    public IReadOnlyCollection<CkId<CkTypeId>>? CkTypeIds { get; init; }
}

/// <summary>
///     The declared indexes of one CK type with their states. A type of a model that is not <c>Available</c> is not
///     evaluated and not part of the result, because index updates leave it out too.
/// </summary>
/// <param name="CkTypeId">The type that declares the indexes. Indexes of base types are listed at the base type.</param>
/// <param name="CkModelId">The model of the type.</param>
/// <param name="Indexes">One entry per declared index in declaration order; empty when the type declares none.</param>
public sealed record CkTypeIndexStates(
    CkId<CkTypeId> CkTypeId,
    CkModelId CkModelId,
    IReadOnlyList<CkDeclaredIndex> Indexes);

/// <summary>
///     An index a CK type declares. The database holds it once per collection that stores the type or a derived type; the
///     values of this record summarize these collections, the ones without the index are in
///     <paramref name="AffectedCollections" />.
/// </summary>
/// <param name="Name">
///     Name of the index in the collection that decides <paramref name="State" />: the existing index that serves the
///     definition, otherwise the name it gets when it is built. Null when no collection stores the type.
/// </param>
/// <param name="IndexType">Kind of the index.</param>
/// <param name="Fields">The attribute paths as the model declares them, in order.</param>
/// <param name="IsUnique">True for <see cref="IndexTypes.Unique" /> and <see cref="IndexTypes.UniqueNotDeleted" />.</param>
/// <param name="State">
///     The worst state over the collections: failed, then missing, then applied. Null when it cannot be told: no collection
///     stores the type (an abstract type without a stored derived type), or the indexes of a collection could not be read.
/// </param>
/// <param name="ErrorText">
///     Error of the last failed build, without the values of the entities it names. An applied index has one when it still
///     exists in its earlier shape because the build of the current shape failed.
/// </param>
/// <param name="RecordedAt">When the state was recorded (UTC); null when none is recorded, as for a missing index.</param>
/// <param name="CollectionCount">Number of collections that need the index.</param>
/// <param name="AffectedCollections">The collections whose state is not <see cref="CkDeclaredIndexState.Applied" />.</param>
public sealed record CkDeclaredIndex(
    string? Name,
    IndexTypes IndexType,
    IReadOnlyList<string> Fields,
    bool IsUnique,
    CkDeclaredIndexState? State,
    string? ErrorText,
    DateTime? RecordedAt,
    int CollectionCount,
    IReadOnlyList<CkDeclaredIndexCollection> AffectedCollections);

/// <summary>State of a declared index in one collection.</summary>
/// <param name="CollectionName">The MongoDB collection.</param>
/// <param name="IndexName">The existing index that serves the definition, otherwise the name it gets when it is built.</param>
/// <param name="State">The state; null when the indexes of the collection could not be read.</param>
/// <param name="ErrorText">See <see cref="CkDeclaredIndex.ErrorText" />.</param>
/// <param name="RecordedAt">See <see cref="CkDeclaredIndex.RecordedAt" />.</param>
public sealed record CkDeclaredIndexCollection(
    string CollectionName,
    string IndexName,
    CkDeclaredIndexState? State,
    string? ErrorText,
    DateTime? RecordedAt);
