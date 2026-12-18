using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.StreamData.Generated.System.StreamData.v1;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.StreamData;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData;

/// <summary>
/// MongoDB-backed <see cref="IArchiveRecomputeStateStore"/> (AB#4184). The recompute state lives on
/// the archive entity itself as runtime-state attributes, so each operation loads the
/// <see cref="RtArchive"/> (the unified Archive collection resolves the concrete subtype), mutates
/// the relevant attribute, and persists via the entity's concrete CkTypeId — the same idiom the
/// status / watermark / freeze writes use.
/// </summary>
public sealed class MongoArchiveRecomputeStateStore : IArchiveRecomputeStateStore
{
    private readonly ITenantRepository _tenantRepository;

    /// <summary>Constructs the store for a given tenant repository.</summary>
    public MongoArchiveRecomputeStateStore(ITenantRepository tenantRepository)
    {
        _tenantRepository = tenantRepository;
    }

    /// <inheritdoc />
    public Task AppendDirtyWindowAsync(OctoObjectId archiveRtId, ArchiveDirtyWindow window) =>
        MutateAsync(archiveRtId, entity =>
        {
            var list = entity.DirtyWindows ?? new AttributeRecordValueList<RtCkArchiveDirtyWindowRecord>();
            list.Add(ToRecord(window));
            entity.DirtyWindows = list;
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<ArchiveDirtyWindow>> GetDirtyWindowsAsync(OctoObjectId archiveRtId) =>
        ReadAsync(archiveRtId, entity =>
            (IReadOnlyList<ArchiveDirtyWindow>)(entity.DirtyWindows ?? Enumerable.Empty<RtCkArchiveDirtyWindowRecord>())
                .Select(FromRecord)
                .ToList());

    /// <inheritdoc />
    public Task ClearDirtyWindowsAsync(OctoObjectId archiveRtId) =>
        MutateAsync(archiveRtId, entity =>
            entity.DirtyWindows = new AttributeRecordValueList<RtCkArchiveDirtyWindowRecord>());

    /// <inheritdoc />
    public Task EnqueueRecomputeRangesAsync(OctoObjectId archiveRtId, IReadOnlyList<ArchiveRecomputeRange> ranges)
    {
        if (ranges.Count == 0)
        {
            return Task.CompletedTask;
        }

        return MutateAsync(archiveRtId, entity =>
        {
            var list = entity.PendingRecomputeRanges ?? new AttributeRecordValueList<RtCkArchiveRecomputeRangeRecord>();
            list.AddRange(ranges.Select(ToRecord));
            entity.PendingRecomputeRanges = list;
        });
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ArchiveRecomputeRange>> GetPendingRecomputeRangesAsync(OctoObjectId archiveRtId) =>
        ReadAsync(archiveRtId, entity =>
            (IReadOnlyList<ArchiveRecomputeRange>)(entity.PendingRecomputeRanges ?? Enumerable.Empty<RtCkArchiveRecomputeRangeRecord>())
                .Select(FromRecord)
                .ToList());

    /// <inheritdoc />
    public Task ClearPendingRecomputeRangesAsync(OctoObjectId archiveRtId) =>
        MutateAsync(archiveRtId, entity =>
            entity.PendingRecomputeRanges = new AttributeRecordValueList<RtCkArchiveRecomputeRangeRecord>());

    /// <inheritdoc />
    public Task UpdatePendingRecomputeRangesAsync(
        OctoObjectId archiveRtId,
        IReadOnlyList<ArchiveRecomputeRange> remove,
        IReadOnlyList<ArchiveRecomputeRange> add)
    {
        if (remove.Count == 0 && add.Count == 0)
        {
            return Task.CompletedTask;
        }

        return MutateAsync(archiveRtId, entity =>
        {
            var existing = entity.PendingRecomputeRanges ?? Enumerable.Empty<RtCkArchiveRecomputeRangeRecord>();
            var list = new AttributeRecordValueList<RtCkArchiveRecomputeRangeRecord>();
            // Removal is by value: the stored record is mapped back to the contract shape and
            // compared with what the caller read earlier. FromRecord ∘ ToRecord is the identity on
            // every field the record carries (pinned by MongoArchiveRecomputeStateStoreMappingTests),
            // so a range read from this list is removed by handing it back unchanged.
            var toRemove = remove.ToHashSet();
            list.AddRange(existing.Where(record => !toRemove.Contains(FromRecord(record))));
            list.AddRange(add.Select(ToRecord));
            entity.PendingRecomputeRanges = list;
        });
    }

    /// <inheritdoc />
    public Task MarkRecomputeStartedAsync(OctoObjectId archiveRtId, DateTime startedAt) =>
        MutateAsync(archiveRtId, entity =>
        {
            entity.RecomputeInProgress = true;
            entity.LastRecomputeStartedAt = startedAt;
        });

    /// <inheritdoc />
    public Task MarkRecomputeSucceededAsync(OctoObjectId archiveRtId, DateTime succeededAt) =>
        MutateAsync(archiveRtId, entity =>
        {
            entity.RecomputeInProgress = false;
            entity.LastRecomputeSuccessAt = succeededAt;
        });

    /// <inheritdoc />
    public Task MarkRecomputeFailedAsync(OctoObjectId archiveRtId, DateTime failedAt, string reason) =>
        MutateAsync(archiveRtId, entity =>
        {
            entity.RecomputeInProgress = false;
            entity.LastRecomputeFailureAt = failedAt;
            entity.LastRecomputeFailureReason = reason;
        });

    /// <summary>
    /// Writes the recompute state of an archive. A deleted (archived) archive has none to keep: the lifecycle drops its
    /// queued work after it archived the entity, and a recompute that was running reports its end even later. Both are
    /// skipped here, because an update of an archived entity is refused (AB#11317). A re-import replaces the whole
    /// entity, so it does not inherit what the deleted one still holds.
    /// </summary>
    private async Task MutateAsync(OctoObjectId archiveRtId, Action<RtArchive> mutate)
    {
        var session = await _tenantRepository.GetSessionAsync();
        var entity = await _tenantRepository.GetRtEntityByRtIdAsync<RtArchive>(session, archiveRtId)
            ?? throw new ArchiveNotFoundException(archiveRtId);
        if (entity.RtState == RtState.Archived)
        {
            return;
        }

        mutate(entity);

        // Persist via the concrete CkTypeId carried on the entity (Raw / TimeRange / Rollup); the
        // abstract <RtArchive> generic would hand the rule engine the abstract base type.
        await _tenantRepository.UpdateOneRtEntityByIdAsync(session, entity.CkTypeId!, archiveRtId, entity);
    }

    private async Task<T> ReadAsync<T>(OctoObjectId archiveRtId, Func<RtArchive, T> read)
    {
        var session = await _tenantRepository.GetSessionAsync();
        var entity = await _tenantRepository.GetRtEntityByRtIdAsync<RtArchive>(session, archiveRtId)
            ?? throw new ArchiveNotFoundException(archiveRtId);

        return read(entity);
    }

    /// <summary>Contract → stored record. Internal for the mapping tests.</summary>
    internal static RtCkArchiveDirtyWindowRecord ToRecord(ArchiveDirtyWindow window) => new()
    {
        WindowStart = window.WindowStart,
        WindowEnd = window.WindowEnd,
        ChangeKind = (RtCkRecomputeChangeKindEnum)(int)window.ChangeKind,
        Source = (RtCkRecomputeChangeSourceEnum)(int)window.Source,
        DetectedAt = window.DetectedAt,
        // AB#9016: the series of a late delivery; null = every series (as every window before 1.26.0).
        RtIds = window.RtIds is { } rtIds ? new AttributeStringValueList(rtIds.ToStrings().ToList()) : null,
    };

    /// <summary>Stored record → contract. Internal for the mapping tests.</summary>
    internal static ArchiveDirtyWindow FromRecord(RtCkArchiveDirtyWindowRecord record) => new(
        record.WindowStart,
        record.WindowEnd,
        (RecomputeChangeKind)(int)record.ChangeKind,
        (RecomputeChangeSource)(int)record.Source,
        record.DetectedAt)
    {
        RtIds = RtIdSet.Parse(record.RtIds),
    };

    /// <summary>Contract → stored record. Internal for the mapping tests.</summary>
    internal static RtCkArchiveRecomputeRangeRecord ToRecord(ArchiveRecomputeRange range) => new()
    {
        DependentArchiveRtId = range.DependentArchiveRtId.ToString(),
        RangeStart = range.RangeStart,
        RangeEnd = range.RangeEnd,
        RtIdScope = range.RtIdScope?.ToString() ?? string.Empty,
        EnqueuedAt = range.EnqueuedAt,
        // AB#5189 attempt tracking. Persisted so the backoff survives a service restart — the whole
        // point is to stop a broken rollup burning a recompute run per tick indefinitely, and an
        // in-memory counter would reset on every deployment.
        Attempts = range.Attempts,
        NextAttemptAt = range.NextAttemptAt,
        LastError = range.LastError,
        // AB#9016: the set a late-delivery obligation is refreshed for, inherited by the chained dependents.
        RtIdSet = range.RtIdSet is { } rtIds ? new AttributeStringValueList(rtIds.ToStrings().ToList()) : null,
    };

    /// <summary>Stored record → contract. Internal for the mapping tests.</summary>
    internal static ArchiveRecomputeRange FromRecord(RtCkArchiveRecomputeRangeRecord record) => new(
        string.IsNullOrEmpty(record.DependentArchiveRtId) ? default : new OctoObjectId(record.DependentArchiveRtId),
        record.RangeStart,
        record.RangeEnd,
        string.IsNullOrEmpty(record.RtIdScope) ? null : new OctoObjectId(record.RtIdScope),
        record.EnqueuedAt,
        // Ranges written before System.StreamData 1.9.0 have no attempt fields; they read back as
        // (0, null, null) and are therefore treated as due on the next tick, at attempt zero.
        record.Attempts,
        record.NextAttemptAt,
        string.IsNullOrEmpty(record.LastError) ? null : record.LastError)
    {
        // Ranges written before System.StreamData 1.26.0 carry no set and stay unscoped (AB#9016).
        RtIdSet = RtIdSet.Parse(record.RtIdSet),
    };
}
