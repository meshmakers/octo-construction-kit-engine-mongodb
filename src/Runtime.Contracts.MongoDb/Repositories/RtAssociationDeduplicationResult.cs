namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

/// <summary>State of the unique association index of a tenant (one active document per origin, role and target).</summary>
public enum RtAssociationUniqueIndexState
{
    /// <summary>The index is missing and was not built (dry run without duplicates).</summary>
    Missing,

    /// <summary>The index existed already.</summary>
    Present,

    /// <summary>The index was built now.</summary>
    Created,

    /// <summary>The index was not built because the tenant still holds associations stored more than once.</summary>
    SkippedDuplicates
}

/// <summary>
///     Result of the association deduplication of one tenant: how many associations were stored more than once, how
///     many surplus documents were removed (per role in <see cref="SurplusPerRole" />) and the state of the unique index
///     afterwards. Holds only identifiers and counts.
/// </summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="DryRun">Whether only counted, nothing removed.</param>
/// <param name="DuplicateGroups">Associations (origin, role, target) stored more than once.</param>
/// <param name="RemovedDocuments">Surplus documents removed (0 in a dry run).</param>
/// <param name="SurplusPerRole">Surplus documents found per association role id.</param>
/// <param name="IndexState">State of the unique association index afterwards.</param>
public sealed record RtAssociationDeduplicationResult(
    string TenantId,
    bool DryRun,
    long DuplicateGroups,
    long RemovedDocuments,
    IReadOnlyDictionary<string, long> SurplusPerRole,
    RtAssociationUniqueIndexState IndexState);
