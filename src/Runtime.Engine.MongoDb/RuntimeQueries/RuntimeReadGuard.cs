using System.Collections.Concurrent;

using Meshmakers.Octo.Runtime.Contracts.Repositories;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>
///     Reports runtime-entity reads that may return more than <see cref="RuntimeReadGuardOptions.MaxTake" /> entities,
///     registered by <c>AddRuntimeReadGuard</c>. The tenant repositories call <see cref="Observe" /> after every runtime
///     read with its <c>take</c>, key count and the number of entities it returned. The guard never changes a read.
///     <para>
///         The caller comes from <see cref="RuntimeReadScope" />: inside a pipeline execution one warning and one count
///         per execution and node (<see cref="RuntimeReadExecution.TryMarkReported" />), however often the node runs.
///         Reads outside an execution (the host's own reads) are reported with caller <c>unknown</c>, at most once per
///         tenant, CK type and <see cref="UnknownCallerInterval" />. Reads inside <see cref="RuntimeReadScope.Suppress" />
///         are deliberate and not reported.
///     </para>
///     <para>
///         A multiple-origin association read applies its take per origin. It counts as unbounded only when it is
///         unbounded per origin; its effective size (take x origins, x2 for <c>Any</c>) is recorded by
///         <see cref="ObserveBatch" /> instead. The returned count is <c>unknown</c> for a lazy result by
///         design: the guard never enumerates a result, so it never runs a lazy query twice.
///     </para>
/// </summary>
internal sealed class RuntimeReadGuard
{
    /// <summary>How often a read without execution is reported per tenant and CK type.</summary>
    internal static readonly TimeSpan UnknownCallerInterval = TimeSpan.FromHours(1);

    /// <summary>
    ///     The largest number of remembered unknown-caller keys. When the table is full, expired keys are dropped; while
    ///     it is still full, a new key is not remembered and its read not reported (counted in
    ///     <see cref="DroppedUnknownCallerReports" />), so the active keys keep their throttle.
    /// </summary>
    internal const int MaxUnknownCallerKeys = 10_000;

    /// <summary>
    ///     AB#11348: the most information lines (events 41008 and 41009 together) one process logs per
    ///     <see cref="UnknownCallerInterval" />, however many pipelines it runs. Reads beyond it are still counted in the
    ///     metric, and event 41010 says that the log is incomplete.
    /// </summary>
    internal const int MaxNodeReadInformationPerHour = 5_000;

    private const string Unknown = "unknown";

    private const string ReportedOnceHint = "Reported once per execution and node; the read was not changed. Give " +
                                            "the node a take (and page) or a filter that bounds it.";

    private readonly Func<RuntimeReadGuardOptions> _options;
    private readonly Func<string, string?>? _rawSetting;
    private readonly RuntimeReadGuardMetrics _metrics;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<(string Tenant, string CkType), DateTimeOffset> _unknownCallerReported = new();
    private readonly ConcurrentDictionary<(string Tenant, string CkType), DateTimeOffset> _unknownCallerNodeReads = new();
    private readonly HourlyLogBudget _nodeReadInformation = new(MaxNodeReadInformationPerHour, UnknownCallerInterval);
    private readonly ConcurrentDictionary<string, byte> _reportedConfigurationErrors = new();

    /// <summary>
    ///     How many reads without execution were not reported because the unknown-caller table was full of active
    ///     keys (<see cref="MaxUnknownCallerKeys" />); exported as
    ///     <see cref="RuntimeReadGuardMetrics.DroppedUnknownCallerMetricName" />.
    /// </summary>
    internal long DroppedUnknownCallerReports => _metrics.DroppedUnknownCallerReports;

    /// <summary>
    ///     Creates the guard of a host. <paramref name="configuration" /> (optional) is read only when the section cannot
    ///     be bound, for its raw <c>Mode</c> and <c>MaxTake</c>: an Enforce section with a wrong value fails
    ///     closed instead of degrading to Warn.
    /// </summary>
    public RuntimeReadGuard(IOptionsMonitor<RuntimeReadGuardOptions> options, RuntimeReadGuardMetrics metrics,
        ILogger<RuntimeReadGuard> logger, IConfiguration? configuration = null)
        : this(() => options.CurrentValue, metrics, logger, TimeProvider.System,
            configuration is null
                ? null
                : key => configuration[RuntimeReadGuardOptions.SectionName + ConfigurationPath.KeyDelimiter + key])
    {
    }

    /// <param name="options">The current options (throws when the section cannot be bound).</param>
    /// <param name="metrics">The metrics.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock of the unknown-caller throttle.</param>
    /// <param name="rawSetting">
    ///     Reads a raw value of the section by key (<c>Mode</c>, <c>MaxTake</c>), or null when the host has none; used
    ///     only when <paramref name="options" /> throws.
    /// </param>
    internal RuntimeReadGuard(Func<RuntimeReadGuardOptions> options, RuntimeReadGuardMetrics metrics, ILogger logger,
        TimeProvider timeProvider, Func<string, string?>? rawSetting = null)
    {
        _options = options;
        _rawSetting = rawSetting;
        _metrics = metrics;
        _logger = logger;
        _timeProvider = timeProvider;

        // Validate the configuration when the host first resolves the guard, so a wrong value is in the log at
        // startup and not only at the first unbounded read.
        ResolveCapSettings();
    }

    /// <summary>
    ///     AB#8917: the aggregation bounds of an engine-direct caller (a host with <c>AddRuntimeReadGuard</c>) when no
    ///     caller set <see cref="RuntimeAggregationBound" />: the entities bounded by
    ///     <see cref="RuntimeReadGuardOptions.MaxResultTake" /> (unset:
    ///     <see cref="RuntimeReadGuardOptions.DefaultMaxAggregationEntities" />, AB#11308), the groups by
    ///     <see cref="RuntimeReadGuardOptions.MaxGroups" />. Warn reports, Enforce refuses, Off returns null (unbounded).
    ///     An aggregation above a bound logs a warning (event 41006) and counts
    ///     <see cref="RuntimeReadGuardMetrics.AggregationAboveLimitMetricName" />. A section that cannot be bound uses the
    ///     defaults of <see cref="ResolveCapSettings" /> (Enforce fails closed with the default group limit).
    /// </summary>
    internal RuntimeAggregationLimits? ResolveAggregationLimits(string tenantId)
    {
        var settings = ResolveCapSettings();
        if (settings.Mode == RuntimeReadGuardMode.Off)
        {
            return null;
        }

        int maxGroups;
        try
        {
            maxGroups = _options().EffectiveMaxGroups;
        }
        catch (Exception)
        {
            // Reported once by ResolveCapSettings; the default bound applies.
            maxGroups = RuntimeReadGuardOptions.DefaultMaxGroups;
        }

        var mode = settings.Mode == RuntimeReadGuardMode.Enforce ? "enforce" : "warn";
        return new RuntimeAggregationLimits(
            settings.MaxResultTake ?? RuntimeReadGuardOptions.DefaultMaxAggregationEntities, maxGroups,
            settings.Mode == RuntimeReadGuardMode.Enforce)
        {
            OnExceeded = exceeded =>
            {
                _metrics.RecordAggregationAboveLimit(exceeded.Kind, mode);
                var caller = RuntimeReadScope.Current;
                _logger.LogWarning(RuntimeReadGuardEvents.AggregationAboveLimit,
                    "Runtime aggregation on CK type {CkTypeId} in tenant {TenantId} is above its {LimitKind} limit " +
                    "{Limit} (found at least {Found}), mode {Mode}, refused {Refused}; node {NodeType} at {NodePath}, " +
                    "pipeline {PipelineId}, execution {ExecutionId} (AB#8917)",
                    exceeded.CkTypeId, tenantId, exceeded.Kind, exceeded.Limit, exceeded.Found, mode,
                    exceeded.Refused, caller?.NodeType ?? Unknown, caller?.NodePath ?? Unknown,
                    caller?.Execution?.PipelineId ?? Unknown, caller?.Execution?.ExecutionId ?? Unknown);
            }
        };
    }

    /// <summary>The metrics of the guard, shared with <see cref="RuntimeReadCapPolicy" />.</summary>
    internal RuntimeReadGuardMetrics Metrics => _metrics;

    /// <summary>The logger of the guard, shared with <see cref="RuntimeReadCapPolicy" />.</summary>
    internal ILogger Logger => _logger;

    /// <summary>
    ///     The effective mode and limit plus the caps of the node reads, from one read of the options
    ///     (one snapshot, so a configuration change cannot mix old and new settings within one decision). A
    ///     <see cref="RuntimeReadGuardOptions.DefaultTake" /> or <see cref="RuntimeReadGuardOptions.MaxResultTake" />
    ///     below 1 counts as unset and is logged once per distinct value (event 41002): a wrong value never becomes a
    ///     take of 0. A <see cref="RuntimeReadGuardOptions.DefaultTake" /> above the effective
    ///     maximum (<see cref="RuntimeReadGuardOptions.MaxResultTake" />, else in Enforce
    ///     <see cref="RuntimeReadGuardOptions.MaxTake" />) is logged once per distinct value and bounded by it. A section
    ///     that cannot be bound fails closed in Enforce (<see cref="ResolveUnboundSection" />). Never throws.
    /// </summary>
    internal RuntimeReadCapSettings ResolveCapSettings()
    {
        RuntimeReadGuardOptions options;
        try
        {
            options = _options();
        }
        catch (Exception e)
        {
            // Without a bound section there is no cap: in Enforce the strictest bound applies, otherwise Warn.
            var (unboundMode, unboundMaxTake) = ResolveUnboundSection(e);
            return new RuntimeReadCapSettings(unboundMode, unboundMaxTake, null, null);
        }

        var (mode, maxTake) = ResolveSettings(options);
        var maxResult = ValidCap(options.MaxResultTake, nameof(RuntimeReadGuardOptions.MaxResultTake));
        var defaultTake = ValidCap(options.DefaultTake, nameof(RuntimeReadGuardOptions.DefaultTake));
        var effectiveMax = RuntimeReadCapPolicy.EffectiveMaximum(mode, maxTake, maxResult);
        if (mode != RuntimeReadGuardMode.Off && defaultTake is { } d && effectiveMax is { } m && d > m)
        {
            var bound = maxResult is not null
                ? nameof(RuntimeReadGuardOptions.MaxResultTake)
                : nameof(RuntimeReadGuardOptions.MaxTake);
            ReportConfigurationError("defaultTakeAboveMax:" + mode + ":" + d + ":" + m, () => _logger.LogWarning(
                RuntimeReadGuardEvents.InvalidConfiguration,
                "Runtime read guard DefaultTake {DefaultTake} (configuration {Section}:DefaultTake) is above the " +
                "effective maximum {EffectiveMaximum} ({Bound}, mode {Mode}). Reads without take are limited to " +
                "{EffectiveMaximum}, the same bound as an explicit take.",
                d, RuntimeReadGuardOptions.SectionName, m, bound, mode, m));
            defaultTake = m;
        }

        return new RuntimeReadCapSettings(mode, maxTake, defaultTake, maxResult);
    }

    private int? ValidCap(int? value, string name)
    {
        if (value is not { } v || v > 0)
        {
            return value;
        }

        ReportConfigurationError(name + ":" + v, () => _logger.LogWarning(RuntimeReadGuardEvents.InvalidConfiguration,
            "Runtime read guard {Setting} {InvalidValue} (configuration {Section}:{Setting}) is not valid: it must be " +
            "a whole number of at least 1. It is treated as unset.",
            name, v, RuntimeReadGuardOptions.SectionName, name));
        return null;
    }

    /// <summary>
    ///     The effective mode and limit. A configuration that names no <see cref="RuntimeReadGuardMode" /> is logged
    ///     once per distinct value as a warning (event 41002) and the guard runs as <see cref="RuntimeReadGuardMode.Warn" />
    ///     with the configured limit. A section that cannot be bound at all: <see cref="ResolveUnboundSection" />. A
    ///     misconfiguration never silently turns the guard off. Reads the options once. Never throws.
    /// </summary>
    internal (RuntimeReadGuardMode Mode, int MaxTake) ResolveSettings()
    {
        RuntimeReadGuardOptions options;
        try
        {
            options = _options();
        }
        catch (Exception e)
        {
            return ResolveUnboundSection(e);
        }

        return ResolveSettings(options);
    }

    private (RuntimeReadGuardMode Mode, int MaxTake) ResolveSettings(RuntimeReadGuardOptions options)
    {
        if (options.TryGetMode(out var mode))
        {
            return (mode, options.EffectiveMaxTake);
        }

        var value = options.Mode ?? string.Empty;
        ReportConfigurationError("mode:" + value, () => _logger.LogWarning(RuntimeReadGuardEvents.InvalidConfiguration,
            "Runtime read guard mode '{InvalidMode}' (configuration {Section}:Mode) is not valid. Valid: " +
            "{ValidModes}. The guard runs as {FallbackMode}; reads are not changed.",
            value, RuntimeReadGuardOptions.SectionName, ValidModes, RuntimeReadGuardMode.Warn));
        return (RuntimeReadGuardMode.Warn, options.EffectiveMaxTake);
    }

    /// <summary>
    ///     The mode and limit of a section that cannot be bound (e.g. a non-integer <c>DefaultTake</c>). The
    ///     raw <c>Mode</c> of the section decides: <see cref="RuntimeReadGuardMode.Enforce" /> stays Enforce and fails
    ///     closed - no <c>DefaultTake</c>, no <c>MaxResultTake</c>, and as limit the raw <c>MaxTake</c> when it is a
    ///     whole number from 1 to <see cref="RuntimeReadGuardOptions.DefaultMaxTake" />, else
    ///     <see cref="RuntimeReadGuardOptions.DefaultMaxTake" /> - so node reads without take or above the limit are
    ///     refused (error, event 41002, once per distinct error). Any other raw mode, or no readable raw value, runs as
    ///     <see cref="RuntimeReadGuardMode.Warn" /> with the default limit, as before (warning, event 41002). Never
    ///     throws.
    /// </summary>
    private (RuntimeReadGuardMode Mode, int MaxTake) ResolveUnboundSection(Exception e)
    {
        var rawMode = ReadRaw(nameof(RuntimeReadGuardOptions.Mode));
        if (RuntimeReadGuardOptions.TryParseMode(rawMode, out var mode) && mode == RuntimeReadGuardMode.Enforce)
        {
            var maxTake = ReadRaw(nameof(RuntimeReadGuardOptions.MaxTake)) is { } rawMaxTake &&
                          int.TryParse(rawMaxTake.Trim(), System.Globalization.NumberStyles.None,
                              System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
                          parsed is >= 1 and <= RuntimeReadGuardOptions.DefaultMaxTake
                ? parsed
                : RuntimeReadGuardOptions.DefaultMaxTake;
            ReportConfigurationError("binding:enforce:" + maxTake + ":" + e.GetType().Name + ":" + e.Message,
                () => _logger.LogError(RuntimeReadGuardEvents.InvalidConfiguration, e,
                    "Runtime read guard configuration (section {Section}) cannot be bound: {Error}. Mode Enforce fails " +
                    "closed: no DefaultTake and no MaxResultTake apply, node reads without take or with a take above " +
                    "{FallbackMaxTake} are refused (RUNTIME_READ_UNBOUNDED) until the section is valid. Valid: " +
                    "DefaultTake, MaxResultTake and MaxTake whole numbers of at least 1.",
                    RuntimeReadGuardOptions.SectionName, e.Message, maxTake));
            return (RuntimeReadGuardMode.Enforce, maxTake);
        }

        ReportConfigurationError("binding:" + e.GetType().Name + ":" + e.Message, () => _logger.LogWarning(
            RuntimeReadGuardEvents.InvalidConfiguration, e,
            "Runtime read guard configuration (section {Section}) cannot be bound: {Error}. Valid: Mode {ValidModes}, " +
            "MaxTake a positive integer. The guard runs as {FallbackMode} with MaxTake {FallbackMaxTake}; reads " +
            "are not changed.",
            RuntimeReadGuardOptions.SectionName, e.Message, ValidModes, RuntimeReadGuardMode.Warn,
            RuntimeReadGuardOptions.DefaultMaxTake));
        return (RuntimeReadGuardMode.Warn, RuntimeReadGuardOptions.DefaultMaxTake);
    }

    private string? ReadRaw(string key)
    {
        try
        {
            return _rawSetting?.Invoke(key);
        }
        catch
        {
            return null;
        }
    }

    private static string ValidModes => string.Join(" | ", Enum.GetNames<RuntimeReadGuardMode>());

    private void ReportConfigurationError(string key, Action log)
    {
        try
        {
            if (_reportedConfigurationErrors.TryAdd(key, 0))
            {
                log();
            }
        }
        catch
        {
            // Observability only.
        }
    }

    /// <summary>
    ///     True when a read with <paramref name="take" /> and <paramref name="keyCount" /> may return more than
    ///     <paramref name="maxTake" /> entities.
    /// </summary>
    /// <param name="take">The take of the read, or null.</param>
    /// <param name="keyCount">The number of ids a by-id read is limited to, or null for a read by type.</param>
    /// <param name="maxTake">The limit.</param>
    internal static bool IsUnbounded(int? take, int? keyCount, int maxTake)
    {
        if (take is >= 0 and < int.MaxValue && take.Value <= maxTake)
        {
            return false;
        }

        return keyCount is not { } keys || keys > maxTake;
    }

    /// <summary>
    ///     True when <see cref="Observe" /> may report a read with <paramref name="take" /> and
    ///     <paramref name="keyCount" />: the guard is on and the read is unbounded. Lets the repositories skip counting
    ///     the result of every bounded read. Never throws.
    /// </summary>
    public bool IsCandidate(int? take, int? keyCount)
    {
        var (mode, maxTake) = ResolveSettings();
        return mode != RuntimeReadGuardMode.Off && IsUnbounded(take, keyCount, maxTake);
    }

    /// <summary>
    ///     Reports the read when it is unbounded (see the class). Never throws: a failure is logged at debug level.
    /// </summary>
    /// <param name="tenantId">The tenant of the repository.</param>
    /// <param name="readKind">The read method, e.g. <c>ByType</c>, <c>GraphByType</c>, <c>AssociationTargets</c>.</param>
    /// <param name="ckTypeId">The CK type that is read (for association reads the target type).</param>
    /// <param name="take">The take of the read, or null.</param>
    /// <param name="keyCount">The number of ids a by-id read is limited to, or null.</param>
    /// <param name="returnedCount">The number of entities the read returned, or null when it is not known without enumerating the result.</param>
    public void Observe(string tenantId, string readKind, string ckTypeId, int? take, int? keyCount,
        long? returnedCount)
    {
        try
        {
            var (mode, maxTake) = ResolveSettings();
            if (mode == RuntimeReadGuardMode.Off)
            {
                return;
            }

            if (!IsUnbounded(take, keyCount, maxTake))
            {
                return;
            }

            var caller = RuntimeReadScope.Current;
            if (caller is { Suppressed: true })
            {
                return;
            }

            if (!ShouldReport(caller, tenantId, ckTypeId))
            {
                return;
            }

            var execution = caller?.Execution;
            if (execution?.PipelineName is { } pipelineName)
            {
                _logger.LogWarning(RuntimeReadGuardEvents.UnboundedRead,
                    "Unbounded runtime-entity read ({ReadKind}) on CK type {CkTypeId} in tenant {TenantId}: take " +
                    "{Take}, {ReturnedCount} entities returned, limit {MaxTake}; node {NodeType} at {NodePath}, " +
                    "pipeline {PipelineId} ({PipelineName}), data flow {DataFlowId}, execution {ExecutionId}. " +
                    ReportedOnceHint,
                    readKind, ckTypeId, tenantId, FormatTake(take), (object?)returnedCount ?? Unknown, maxTake,
                    caller?.NodeType ?? Unknown, caller?.NodePath ?? Unknown,
                    execution.PipelineId ?? Unknown, pipelineName,
                    execution.DataFlowId ?? Unknown, execution.ExecutionId ?? Unknown);
            }
            else
            {
                // The pipeline name is optional (the mesh adapter's pipeline contract carries only the ids), so the
                // message and the structured properties leave it out instead of logging a placeholder.
                _logger.LogWarning(RuntimeReadGuardEvents.UnboundedRead,
                    "Unbounded runtime-entity read ({ReadKind}) on CK type {CkTypeId} in tenant {TenantId}: take " +
                    "{Take}, {ReturnedCount} entities returned, limit {MaxTake}; node {NodeType} at {NodePath}, " +
                    "pipeline {PipelineId}, data flow {DataFlowId}, execution {ExecutionId}. " + ReportedOnceHint,
                    readKind, ckTypeId, tenantId, FormatTake(take), (object?)returnedCount ?? Unknown, maxTake,
                    caller?.NodeType ?? Unknown, caller?.NodePath ?? Unknown,
                    execution?.PipelineId ?? Unknown,
                    execution?.DataFlowId ?? Unknown, execution?.ExecutionId ?? Unknown);
            }

            _metrics.RecordUnbounded(tenantId, ckTypeId, caller?.NodeType, "warn");
        }
        catch (Exception e)
        {
            // Observability only: a failure here must never fail the read - also not the report of the failure.
            try
            {
                _logger.LogDebug(e, "Runtime read guard failed for CK type {CkTypeId} in tenant {TenantId}", ckTypeId,
                    tenantId);
            }
            catch
            {
                // Nothing left to report to.
            }
        }
    }

    /// <summary>
    ///     Records the effective size of a bounded multiple-origin association read. Such a read applies its
    ///     <paramref name="take" /> per origin, so it may return up to take x <paramref name="originCount" /> x
    ///     <paramref name="directions" /> entities. That batch is bounded: it raises no warning and is not counted as
    ///     unbounded (those are the signals of a later Enforce mode). When its effective size exceeds
    ///     <c>MaxTake</c>, it is recorded in <see cref="RuntimeReadGuardMetrics.EffectiveTakeMetricName" /> so large
    ///     batches stay visible. A read that is unbounded per origin is left to <see cref="Observe" />; suppressed
    ///     reads and mode Off record nothing. Never throws.
    /// </summary>
    /// <param name="tenantId">The tenant of the repository.</param>
    /// <param name="readKind">The read method (<see cref="RuntimeReadKinds" />).</param>
    /// <param name="ckTypeId">The target CK type.</param>
    /// <param name="take">The per-origin take, or null.</param>
    /// <param name="keyCount">The number of target ids the read is limited to, or null.</param>
    /// <param name="originCount">The number of origins.</param>
    /// <param name="directions">2 for direction <c>Any</c> (two directed reads merged per origin), otherwise 1.</param>
    public void ObserveBatch(string tenantId, string readKind, string ckTypeId, int? take, int? keyCount,
        int originCount, int directions)
    {
        try
        {
            var (mode, maxTake) = ResolveSettings();
            if (mode == RuntimeReadGuardMode.Off || IsUnbounded(take, keyCount, maxTake))
            {
                return;
            }

            var caller = RuntimeReadScope.Current;
            if (caller is { Suppressed: true })
            {
                return;
            }

            var effective = EffectiveTake(take, keyCount, originCount, directions);
            if (effective > maxTake)
            {
                _metrics.RecordEffectiveTake(tenantId, ckTypeId, caller?.NodeType, readKind, effective);
            }
        }
        catch (Exception e)
        {
            // Observability only: a failure here must never fail the read.
            try
            {
                _logger.LogDebug(e, "Runtime read guard failed for CK type {CkTypeId} in tenant {TenantId}", ckTypeId,
                    tenantId);
            }
            catch
            {
                // Nothing left to report to.
            }
        }
    }

    /// <summary>
    ///     The most entities a bounded multiple-origin read can return: the per-origin bound (the take, or the key
    ///     count when that is smaller or the take is missing) x origins x directions.
    /// </summary>
    internal static long EffectiveTake(int? take, int? keyCount, int originCount, int directions)
    {
        long perOrigin = (take, keyCount) switch
        {
            ({ } t, { } k) => Math.Min(t, k),
            ({ } t, null) => t,
            (null, { } k) => k,
            _ => 0
        };
        return perOrigin * Math.Max(originCount, 0) * Math.Max(directions, 1);
    }

    private bool ShouldReport(RuntimeReadCaller? caller, string tenantId, string ckTypeId)
    {
        if (caller?.Execution is { } execution)
        {
            return execution.TryMarkReported(caller.NodeKey);
        }

        return TryMarkUnknownCaller(_unknownCallerReported, tenantId, ckTypeId);
    }

    /// <summary>
    ///     True when a node read outside an execution (no <see cref="RuntimeReadScope" /> execution) may be reported by
    ///     <see cref="RuntimeReadCapPolicy" />: once per tenant, CK type with case, and
    ///     <see cref="UnknownCallerInterval" />, in a table of its own.
    /// </summary>
    internal bool ShouldReportNodeReadWithoutExecution(string tenantId, string ckTypeAndCase) =>
        TryMarkUnknownCaller(_unknownCallerNodeReads, tenantId, ckTypeAndCase);

    /// <summary>
    ///     Whether an information event of a node read (41008, 41009) may be logged: once per tenant, key (event,
    ///     pipeline node and CK type) and <see cref="UnknownCallerInterval" />, at most
    ///     <see cref="MaxNodeReadInformationPerHour" /> per interval and process.
    /// </summary>
    internal HourlyLogBudget.Verdict CheckNodeReadInformation(string tenantId, string key) =>
        _nodeReadInformation.Check(tenantId, key, _timeProvider.GetUtcNow());

    private bool TryMarkUnknownCaller(ConcurrentDictionary<(string Tenant, string CkType), DateTimeOffset> table,
        string tenantId, string ckTypeId)
    {
        var now = _timeProvider.GetUtcNow();
        var key = (tenantId, ckTypeId);
        while (true)
        {
            if (table.TryGetValue(key, out var last))
            {
                if (now - last < UnknownCallerInterval)
                {
                    return false;
                }

                if (table.TryUpdate(key, now, last))
                {
                    return true;
                }

                continue;
            }

            if (table.Count >= MaxUnknownCallerKeys)
            {
                PruneExpiredUnknownCallers(table, now);
                if (table.Count >= MaxUnknownCallerKeys)
                {
                    // Full of active keys: keep their throttle (clearing them would report every one of them again)
                    // and leave the new key out.
                    _metrics.RecordDroppedUnknownCallerReport();
                    return false;
                }
            }

            if (table.TryAdd(key, now))
            {
                return true;
            }
        }
    }

    /// <summary>
    ///     Forgets the hourly throttles of a tenant (unknown callers and the information events of node reads), the guard's
    ///     only tenant-keyed state, so nothing of the tenant outlives its lease on a pooled adapter or its deletion.
    ///     Called by <c>ISystemContext.InvalidateTenantResolveImportGuards</c>. The next read of the tenant
    ///     without execution is reported again. The counter series of <see cref="RuntimeReadGuardMetrics" /> are kept: they carry the tenant
    ///     only as a label and are cumulative by design. Never throws.
    /// </summary>
    internal void ForgetTenant(string tenantId)
    {
        if (string.IsNullOrEmpty(tenantId))
        {
            return;
        }

        _nodeReadInformation.ForgetTenant(tenantId);
        foreach (var table in new[] { _unknownCallerReported, _unknownCallerNodeReads })
        {
            foreach (var key in table.Keys)
            {
                if (string.Equals(key.Tenant, tenantId, StringComparison.OrdinalIgnoreCase))
                {
                    table.TryRemove(key, out _);
                }
            }
        }
    }

    private static void PruneExpiredUnknownCallers(
        ConcurrentDictionary<(string Tenant, string CkType), DateTimeOffset> table, DateTimeOffset now)
    {
        foreach (var (key, last) in table)
        {
            if (now - last >= UnknownCallerInterval)
            {
                table.TryRemove(new KeyValuePair<(string Tenant, string CkType), DateTimeOffset>(key, last));
            }
        }
    }

    private static string FormatTake(int? take) => take switch
    {
        null => "null",
        int.MaxValue => "int.MaxValue",
        _ => take.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}

/// <summary>Event ids of the runtime read guard.</summary>
internal static class RuntimeReadGuardEvents
{
    /// <summary>An unbounded runtime-entity read was reported.</summary>
    public static readonly EventId UnboundedRead = new(41001, "RuntimeReadGuard.UnboundedRead");

    /// <summary>
    ///     The configuration names no valid mode or cannot be bound (the guard runs as Warn, or in Enforce fails closed),
    ///     a cap is below 1, or DefaultTake is above the effective maximum.
    /// </summary>
    public static readonly EventId InvalidConfiguration = new(41002, "RuntimeReadGuard.InvalidConfiguration");

    /// <summary>AB#8917: an aggregation was above its entity or group bound (reported or refused).</summary>
    public static readonly EventId AggregationAboveLimit = new(41006, "RuntimeReadGuard.AggregationAboveLimit");
}

/// <summary>The read kinds the tenant repositories report (<c>ReadKind</c> of the warning).</summary>
internal static class RuntimeReadKinds
{
    /// <summary>Entities of one CK type (<c>GetRtEntitiesByTypeAsync</c>).</summary>
    public const string ByType = "ByType";

    /// <summary>Entities by id (<c>GetRtEntitiesByIdAsync</c>); bounded by its key list up to the limit.</summary>
    public const string ById = "ById";

    /// <summary>Entities of one CK type with navigation (<c>GetRtEntitiesGraphByTypeAsync</c>; persistent queries).</summary>
    public const string GraphByType = "GraphByType";

    /// <summary>Entities by id with navigation (<c>GetRtEntitiesGraphByIdAsync</c>).</summary>
    public const string GraphById = "GraphById";

    /// <summary>Direct association targets of a set of origins (<c>GetRtAssociationTargetsAsync</c>).</summary>
    public const string AssociationTargets = "AssociationTargets";

    /// <summary>Indirect association targets of a set of origins (<c>GetIndirectRtAssociationTargetsAsync</c>).</summary>
    public const string IndirectAssociationTargets = "IndirectAssociationTargets";

    /// <summary>A deep graph below a set of origins (<c>GetRtDeepGraphAsync</c>).</summary>
    public const string DeepGraph = "DeepGraph";
}
