using System.Globalization;

using Meshmakers.Octo.Runtime.Contracts.Repositories;

using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>What <see cref="RuntimeReadCapPolicy" /> decided for the take of a node read (AB#8911, AB#11347).</summary>
public enum RuntimeReadCapOutcome
{
    /// <summary>The read runs with the node's own take.</summary>
    Unchanged,

    /// <summary>
    ///     No longer produced since AB#11347: a node read is never cut. Kept only so that source that names it still
    ///     compiles. A host built against an earlier version does not know <see cref="Limited" />: it would run a read
    ///     without take unbounded in Enforce. Every host must handle <see cref="Limited" /> with
    ///     <see cref="RuntimeReadCapDecision.IsLimitExceeded" /> before a cluster runs Enforce, and declares it with
    ///     <see cref="RuntimeReadCapPolicy.Apply(string, string, string, string, int?, bool)" />.
    /// </summary>
    Capped,

    /// <summary>Mode Enforce: the read must not run; the node fails with <c>RUNTIME_READ_UNBOUNDED</c>.</summary>
    Refused,

    /// <summary>
    ///     Mode Enforce, a read without take: it runs without take and returns the complete result, or the node fails as
    ///     soon as more than <see cref="RuntimeReadCapDecision.Limit" /> entities match
    ///     (<see cref="RuntimeReadCapDecision.IsLimitExceeded" />). It never returns a part.
    /// </summary>
    Limited
}

/// <summary>
///     The cases a node read is reported as (AB#11348): the <c>case</c> label of
///     <c>octo.engine.runtime_read.node_reads</c> and the <c>Case</c> field of the log events.
/// </summary>
public static class RuntimeReadCases
{
    /// <summary>Within the limits, one page.</summary>
    public const string Ok = "ok";

    /// <summary>Within the limits, read in more than one page.</summary>
    public const string Paged = "paged";

    /// <summary>Mode Warn: no take and more hits than the planned limit; Enforce would fail the node.</summary>
    public const string WouldFail = "would_fail";

    /// <summary>Mode Warn: Enforce would refuse the read with the planned limits, whatever the number of hits.</summary>
    public const string WouldRefuse = "would_refuse";

    /// <summary>
    ///     Mode Warn without <c>DefaultTake</c> and <c>MaxResultTake</c>: there is no planned limit to judge a read
    ///     without take, or with a take above <c>MaxTake</c>, against.
    /// </summary>
    public const string NotConfigured = "not_configured";

    /// <summary>Mode Enforce: no take and more hits than the limit; the node failed.</summary>
    public const string Failed = "failed";

    /// <summary>Mode Enforce: the read was refused, nothing was read.</summary>
    public const string Refused = "refused";
}

/// <summary>The decision of <see cref="RuntimeReadCapPolicy" /> for one node read (AB#8911, AB#11347).</summary>
/// <param name="Outcome">Run unchanged, run limited or refuse.</param>
/// <param name="Take">The take the read runs with: always the node's own take (null for no take); null when refused.</param>
/// <param name="RequestedTake">The node's own take as configured.</param>
/// <param name="Limit">
///     The limit the read is measured against in Enforce: with <see cref="RuntimeReadCapOutcome.Limited" /> the most
///     entities that may match, otherwise the largest take. Null when none applies (Off, Warn).
/// </param>
/// <param name="Mode">The effective mode.</param>
public sealed record RuntimeReadCapDecision(
    RuntimeReadCapOutcome Outcome,
    int? Take,
    int? RequestedTake,
    int? Limit,
    RuntimeReadGuardMode Mode)
{
    /// <summary>
    ///     What mode Enforce decides with the same settings. In Enforce the same as <see cref="Outcome" />; in Off
    ///     <see cref="RuntimeReadCapOutcome.Unchanged" />.
    /// </summary>
    public RuntimeReadCapOutcome EnforceOutcome { get; init; }

    /// <summary>The limit of <see cref="EnforceOutcome" />; null in Off.</summary>
    public int? EnforceLimit { get; init; }

    /// <summary>True when <c>DefaultTake</c> or <c>MaxResultTake</c> is set, so there are limits to judge a read against.</summary>
    public bool LimitsConfigured { get; init; }

    /// <summary>The largest take that counts as bounded (<c>MaxTake</c>) at the time of the decision.</summary>
    internal int MaxTake { get; init; }

    /// <summary>
    ///     Mode Warn with configured limits: Enforce would refuse the read. Always false in Off and Enforce, and in Warn
    ///     without <c>DefaultTake</c> and <c>MaxResultTake</c>.
    /// </summary>
    public bool WouldRefuseInEnforce => Mode == RuntimeReadGuardMode.Warn && LimitsConfigured &&
                                        EnforceOutcome == RuntimeReadCapOutcome.Refused;

    /// <summary>
    ///     True when the host must fail the read: the outcome is <see cref="RuntimeReadCapOutcome.Limited" /> and
    ///     <paramref name="hits" /> is above <see cref="Limit" />.
    /// </summary>
    /// <param name="hits">How many entities match (after skip; for association targets: of one origin).</param>
    public bool IsLimitExceeded(long hits) =>
        Outcome == RuntimeReadCapOutcome.Limited && Limit is { } limit && hits > limit;

    /// <summary>The case of a finished read (<see cref="RuntimeReadCases" />), or null in mode Off.</summary>
    internal string? Judge(long hits, int pages)
    {
        switch (Mode)
        {
            case RuntimeReadGuardMode.Off:
                return null;
            case RuntimeReadGuardMode.Enforce when Outcome == RuntimeReadCapOutcome.Refused:
                return RuntimeReadCases.Refused;
            case RuntimeReadGuardMode.Enforce when IsLimitExceeded(hits):
                return RuntimeReadCases.Failed;
            case RuntimeReadGuardMode.Warn when !LimitsConfigured &&
                                                (RuntimeReadCapPolicy.IsNoTake(RequestedTake) || RequestedTake > MaxTake):
                return RuntimeReadCases.NotConfigured;
            case RuntimeReadGuardMode.Warn when WouldRefuseInEnforce:
                return RuntimeReadCases.WouldRefuse;
            case RuntimeReadGuardMode.Warn when LimitsConfigured && EnforceOutcome == RuntimeReadCapOutcome.Limited &&
                                                hits > EnforceLimit:
                return RuntimeReadCases.WouldFail;
            default:
                return pages > 1 ? RuntimeReadCases.Paged : RuntimeReadCases.Ok;
        }
    }
}

/// <summary>The effective settings of the limits: mode, the guard's bound and the two caps (unset = null).</summary>
internal readonly record struct RuntimeReadCapSettings(
    RuntimeReadGuardMode Mode,
    int MaxTake,
    int? DefaultTake,
    int? MaxResultTake);

/// <summary>
///     AB#8911, AB#11347: the limits of the runtime reads of pipeline nodes. The mesh adapter asks
///     <see cref="Apply(string, string, string, string, int?, bool)" /> (association targets:
///     <see cref="DecidePerOrigin" />) before every such read, before paging,
///     and calls <see cref="Report" /> when the number of hits is known. Registered by <c>AddRuntimeReadGuard</c>;
///     configured in the same section as the guard (<see cref="RuntimeReadGuardOptions" />).
///     <para>
///         <b>Invariant:</b> a node read without take returns the complete result or fails; it never returns a part. A
///         take set by the author returns at most that many entities, as asked. Modes Off and Warn never change a read,
///         whatever the caps are.
///     </para>
///     <para>
///         Rules of mode Enforce: "no take" is a take that is null, negative or <c>int.MaxValue</c>. The effective
///         maximum (<see cref="EffectiveMaximum" />) is <see cref="RuntimeReadGuardOptions.MaxResultTake" /> when set,
///         else <see cref="RuntimeReadGuardOptions.MaxTake" />. A read without take is limited to
///         <see cref="RuntimeReadGuardOptions.DefaultTake" />, never above the effective maximum: up to the limit it is
///         complete, above it the node fails. Without a default it is refused before anything is read. A take above the
///         effective maximum is refused. A take of 0 is never changed. Association targets have no take option: without a
///         default their limit is the effective maximum, per origin.
///     </para>
///     <para>
///         In mode Warn <c>DefaultTake</c> and <c>MaxResultTake</c> are the planned limits: each read is judged as
///         Enforce would judge it (<see cref="RuntimeReadCases" />) and runs unchanged.
///     </para>
///     <para>
///         A read counts <c>octo.engine.runtime_read.node_reads</c> with its case and logs the event of the case, once per
///         execution, node, tenant, CK type and case (outside an execution once per tenant, CK type, case and hour); a
///         failed or refused read every time. Every decision reads the options once (one snapshot).
///     </para>
/// </summary>
public sealed class RuntimeReadCapPolicy
{
    private const string Unknown = "unknown";

    /// <summary>The <c>mode</c> label of a refused read on <c>octo.engine.runtime_read.unbounded</c>.</summary>
    public const string RefusedModeLabel = "enforce";

    /// <summary>
    ///     The <c>mode</c> label of a read on <c>octo.engine.runtime_read.unbounded</c> that mode Warn runs and mode
    ///     Enforce would refuse with the planned limits (dry run).
    /// </summary>
    public const string WouldRefuseModeLabel = "would_refuse";

    private readonly RuntimeReadGuard _guard;

    internal RuntimeReadCapPolicy(RuntimeReadGuard guard)
    {
        _guard = guard;
    }

    /// <summary>
    ///     Creates a policy outside dependency injection (tests, hosts without <c>AddRuntimeReadGuard</c>) on its own
    ///     guard state: the options are read on every decision.
    /// </summary>
    /// <param name="options">The current options.</param>
    /// <param name="logger">The logger of the events.</param>
    /// <param name="meterFactory">The meter factory of the counters.</param>
    public static RuntimeReadCapPolicy Create(Func<RuntimeReadGuardOptions> options, ILogger logger,
        System.Diagnostics.Metrics.IMeterFactory meterFactory) =>
        Create(options, logger, meterFactory, null);

    /// <summary>
    ///     Creates a policy outside dependency injection with a reader of the raw section values: when
    ///     <paramref name="options" /> throws because the section cannot be bound, the raw <c>Mode</c> and
    ///     <c>MaxTake</c> decide (Enforce fails closed).
    /// </summary>
    /// <param name="options">The current options.</param>
    /// <param name="logger">The logger of the events.</param>
    /// <param name="meterFactory">The meter factory of the counters.</param>
    /// <param name="rawSetting">Reads a raw value of the section by key (<c>Mode</c>, <c>MaxTake</c>), or null.</param>
    public static RuntimeReadCapPolicy Create(Func<RuntimeReadGuardOptions> options, ILogger logger,
        System.Diagnostics.Metrics.IMeterFactory meterFactory, Func<string, string?>? rawSetting) =>
        new(new RuntimeReadGuard(options, new RuntimeReadGuardMetrics(meterFactory), logger, TimeProvider.System,
            rawSetting));

    /// <summary>
    ///     The effective maximum of a node read: <paramref name="maxResultTake" /> when set, else in
    ///     <see cref="RuntimeReadGuardMode.Enforce" /> <paramref name="maxTake" />; null (none) in Warn without
    ///     <c>MaxResultTake</c> and in Off.
    /// </summary>
    internal static int? EffectiveMaximum(RuntimeReadGuardMode mode, int maxTake, int? maxResultTake) => mode switch
    {
        RuntimeReadGuardMode.Off => null,
        RuntimeReadGuardMode.Enforce => maxResultTake ?? maxTake,
        _ => maxResultTake
    };

    /// <summary>Decides a node read from the settings alone (no logging). See the class for the rules.</summary>
    /// <param name="settings">The effective settings.</param>
    /// <param name="take">The node's own take, or null.</param>
    /// <param name="perOrigin">
    ///     True for association targets: the node has no take option, so without a default the limit is the effective
    ///     maximum instead of a refusal.
    /// </param>
    /// <param name="handlesLimited">
    ///     False for a host that does not handle <see cref="RuntimeReadCapOutcome.Limited" />: it gets
    ///     <see cref="RuntimeReadCapOutcome.Refused" /> instead.
    /// </param>
    internal static RuntimeReadCapDecision Decide(RuntimeReadCapSettings settings, int? take, bool perOrigin = false,
        bool handlesLimited = true)
    {
        var mode = settings.Mode;
        if (mode == RuntimeReadGuardMode.Off)
        {
            return new RuntimeReadCapDecision(RuntimeReadCapOutcome.Unchanged, take, take, null, mode);
        }

        var (outcome, limit) = DecideEnforce(settings, take, perOrigin);
        if (outcome == RuntimeReadCapOutcome.Limited && !handlesLimited)
        {
            // The host would run the read without a bound. The limit of a refusal is the largest take that runs.
            (outcome, limit) = (RuntimeReadCapOutcome.Refused, settings.MaxResultTake ?? settings.MaxTake);
        }

        var enforced = mode == RuntimeReadGuardMode.Enforce;
        return new RuntimeReadCapDecision(
            enforced ? outcome : RuntimeReadCapOutcome.Unchanged,
            enforced && outcome == RuntimeReadCapOutcome.Refused ? null : take,
            take,
            enforced ? limit : null,
            mode)
        {
            EnforceOutcome = outcome,
            EnforceLimit = limit,
            LimitsConfigured = settings.DefaultTake is not null || settings.MaxResultTake is not null,
            MaxTake = settings.MaxTake
        };
    }

    internal static bool IsNoTake(int? take) => take is not { } t || t < 0 || t == int.MaxValue;

    private static (RuntimeReadCapOutcome Outcome, int Limit) DecideEnforce(RuntimeReadCapSettings settings, int? take,
        bool perOrigin)
    {
        var maximum = settings.MaxResultTake ?? settings.MaxTake;
        if (!IsNoTake(take))
        {
            return (take!.Value > maximum ? RuntimeReadCapOutcome.Refused : RuntimeReadCapOutcome.Unchanged, maximum);
        }

        // The default is bounded by the same maximum as an explicit take.
        if (settings.DefaultTake is { } defaultTake)
        {
            return (RuntimeReadCapOutcome.Limited, Math.Min(defaultTake, maximum));
        }

        return (perOrigin ? RuntimeReadCapOutcome.Limited : RuntimeReadCapOutcome.Refused, maximum);
    }

    /// <summary>
    ///     Decides a node read with the current configuration; a refused read is logged (event 41004) and counted here,
    ///     because nothing is read. Otherwise the caller runs the read with the node's own take, fails it when
    ///     <see cref="RuntimeReadCapDecision.IsLimitExceeded" /> and calls <see cref="Report" />. When
    ///     <see cref="RuntimeReadCapOutcome.Refused" /> it fails the node with <c>RUNTIME_READ_UNBOUNDED</c>. The decision
    ///     never throws; a failing log or metric is swallowed.
    ///     <para>
    ///         This overload does not say whether the host handles <see cref="RuntimeReadCapOutcome.Limited" />. A later
    ///         version answers <see cref="RuntimeReadCapOutcome.Refused" /> here instead: use the overload with
    ///         <c>handlesLimited</c>.
    ///     </para>
    /// </summary>
    /// <param name="tenantId">The tenant that is read.</param>
    /// <param name="ckTypeId">The CK type that is read.</param>
    /// <param name="nodeType">The node type, e.g. <c>GetRtEntitiesByType@1</c>.</param>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="take">The node's own take, or null.</param>
    public RuntimeReadCapDecision Apply(string tenantId, string ckTypeId, string nodeType, string nodePath, int? take) =>
        Apply(tenantId, ckTypeId, nodeType, nodePath, take, handlesLimited: true);

    /// <summary>
    ///     As <see cref="Apply(string, string, string, string, int?)" />, for a host that declares whether it handles
    ///     <see cref="RuntimeReadCapOutcome.Limited" />.
    /// </summary>
    /// <param name="tenantId">The tenant that is read.</param>
    /// <param name="ckTypeId">The CK type that is read.</param>
    /// <param name="nodeType">The node type, e.g. <c>GetRtEntitiesByType@1</c>.</param>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="take">The node's own take, or null.</param>
    /// <param name="handlesLimited">
    ///     True: the host fails a limited read when <see cref="RuntimeReadCapDecision.IsLimitExceeded" />. False: in mode
    ///     Enforce a read without take is refused, because the host would run it without a bound.
    /// </param>
    public RuntimeReadCapDecision Apply(string tenantId, string ckTypeId, string nodeType, string nodePath, int? take,
        bool handlesLimited)
    {
        var decision = Decide(_guard.ResolveCapSettings(), take, handlesLimited: handlesLimited);
        if (decision.Outcome != RuntimeReadCapOutcome.Refused)
        {
            return decision;
        }

        try
        {
            var execution = RuntimeReadScope.Current?.Execution;
            _guard.Metrics.RecordNodeRead(tenantId, ckTypeId, nodeType, RuntimeReadCases.Refused);
            _guard.Metrics.RecordUnbounded(tenantId, ckTypeId, nodeType, RefusedModeLabel);
            _guard.Logger.LogWarning(RuntimeReadCapEvents.RefusedRead,
                "Runtime-entity read refused (mode Enforce): node {NodeType} at {NodePath} reads CK type {CkTypeId} " +
                "in tenant {TenantId} with take {Take}, limit {Limit}; pipeline {PipelineId}, execution " +
                "{ExecutionId}. Give the node a take of at most the limit (and page).",
                nodeType, nodePath, ckTypeId, tenantId, FormatTake(take), decision.Limit,
                execution?.PipelineId ?? Unknown, execution?.ExecutionId ?? Unknown);
        }
        catch
        {
            // Observability only: the decision stands.
        }

        return decision;
    }

    /// <summary>
    ///     Decides a read of association targets, which has no take option: in Enforce it is limited per origin to
    ///     <c>DefaultTake</c>, else to the effective maximum, and never refused. Otherwise as
    ///     <see cref="Apply(string, string, string, string, int?, bool)" />. Every caller must handle
    ///     <see cref="RuntimeReadCapOutcome.Limited" />.
    /// </summary>
    public RuntimeReadCapDecision DecidePerOrigin() => Decide(_guard.ResolveCapSettings(), null, perOrigin: true);

    /// <summary>
    ///     Reports a finished (or failed) read: counts its case and logs the event of the case. Call it once per read,
    ///     when the hits are known. Never throws.
    /// </summary>
    /// <param name="decision">The decision of <c>Apply</c> or <see cref="DecidePerOrigin" />.</param>
    /// <param name="tenantId">The tenant that was read.</param>
    /// <param name="ckTypeId">The CK type that was read (for association reads the target type).</param>
    /// <param name="nodeType">The node type.</param>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="hits">How many entities match after skip; for association targets the most of one origin.</param>
    /// <param name="pages">How many pages the result needed.</param>
    /// <param name="origin">For association targets the origin with <paramref name="hits" />.</param>
    public void Report(RuntimeReadCapDecision decision, string tenantId, string ckTypeId, string nodeType,
        string nodePath, long hits, int pages, string? origin = null)
    {
        try
        {
            var readCase = decision.Judge(hits, pages);
            if (readCase is null or RuntimeReadCases.Refused)
            {
                // Off, or already reported by Apply.
                return;
            }

            var caller = RuntimeReadScope.Current;
            var execution = caller?.Execution;
            if (readCase != RuntimeReadCases.Failed && !ShouldReport(caller, execution, readCase, tenantId, ckTypeId,
                    nodePath))
            {
                return;
            }

            _guard.Metrics.RecordNodeRead(tenantId, ckTypeId, nodeType, readCase);
            Log(readCase, decision, execution, caller?.NodeKey ?? nodePath, tenantId, ckTypeId, nodeType, nodePath,
                hits, pages, origin);
        }
        catch
        {
            // Observability only: never fails the read.
        }
    }

    private bool ShouldReport(RuntimeReadCaller? caller, RuntimeReadExecution? execution, string readCase,
        string tenantId, string ckTypeId, string nodePath)
    {
        // Tenant and CK type belong to the key: one node may read several tenants (targetTenants) or types.
        return execution != null
            ? execution.TryMarkReported(string.Join('|', "node-read", readCase, tenantId, ckTypeId,
                caller?.NodeKey ?? nodePath))
            : _guard.ShouldReportNodeReadWithoutExecution(tenantId, ckTypeId + "|" + readCase);
    }

    private void Log(string readCase, RuntimeReadCapDecision decision, RuntimeReadExecution? execution,
        string nodeKey, string tenantId, string ckTypeId, string nodeType, string nodePath, long hits, int pages,
        string? origin)
    {
        var pipeline = execution?.PipelineId ?? Unknown;
        var executionId = execution?.ExecutionId ?? Unknown;
        var take = FormatTake(decision.RequestedTake);
        var originText = origin ?? "-";
        switch (readCase)
        {
            case RuntimeReadCases.Failed:
                _guard.Logger.LogWarning(RuntimeReadCapEvents.LimitExceeded,
                    "Runtime-entity read failed, limit exceeded (mode Enforce): node {NodeType} at {NodePath} reads CK " +
                    "type {CkTypeId} in tenant {TenantId} without take; at least {Hits} entities match, limit {Limit}, " +
                    "origin {OriginRtId}. Case {Case}; pipeline {PipelineId}, execution {ExecutionId}. Nothing was " +
                    "returned.",
                    nodeType, nodePath, ckTypeId, tenantId, hits, decision.Limit, originText, readCase, pipeline,
                    executionId);
                break;

            case RuntimeReadCases.WouldFail:
                _guard.Logger.LogWarning(RuntimeReadCapEvents.WouldFailRead,
                    "Runtime-entity read would fail in mode Enforce: node {NodeType} at {NodePath} reads CK type " +
                    "{CkTypeId} in tenant {TenantId} without take; {Hits} entities match, planned limit " +
                    "{EnforceLimit}, origin {OriginRtId}. Case {Case}; pipeline {PipelineId}, execution {ExecutionId}. " +
                    "The result is complete and unchanged; narrow the filter or read in pages before the switch.",
                    nodeType, nodePath, ckTypeId, tenantId, hits, decision.EnforceLimit, originText, readCase, pipeline,
                    executionId);
                break;

            case RuntimeReadCases.WouldRefuse:
                _guard.Metrics.RecordUnbounded(tenantId, ckTypeId, nodeType, WouldRefuseModeLabel);
                _guard.Logger.LogWarning(RuntimeReadCapEvents.WouldRefuseRead,
                    "Runtime-entity read would be refused in mode Enforce: node {NodeType} at {NodePath} reads CK type " +
                    "{CkTypeId} in tenant {TenantId} with take {Take}, planned limit {EnforceLimit}; {Hits} entities " +
                    "match. Case {Case}; pipeline {PipelineId}, execution {ExecutionId}. The result is unchanged; give " +
                    "the node a take of at most the limit (and page) before the switch.",
                    nodeType, nodePath, ckTypeId, tenantId, take, decision.EnforceLimit, hits, readCase, pipeline,
                    executionId);
                break;

            case RuntimeReadCases.NotConfigured:
                // Like the proof below: it states the configuration, not one execution.
                if (!MayLogInformation(readCase, tenantId, pipeline, nodeKey, ckTypeId))
                {
                    break;
                }

                _guard.Logger.LogInformation(RuntimeReadCapEvents.LimitsNotConfigured,
                    "Runtime-entity read not judged, limits are not configured: node {NodeType} at {NodePath} reads CK " +
                    "type {CkTypeId} in tenant {TenantId} with take {Take}; {Hits} entities match. Case {Case}; " +
                    "pipeline {PipelineId}, execution {ExecutionId}. Set RuntimeReadGuard DefaultTake and MaxResultTake " +
                    "to the planned limits; in mode Warn they change no result. Logged once per pipeline node and hour.",
                    nodeType, nodePath, ckTypeId, tenantId, take, hits, readCase, pipeline, executionId);
                break;

            default:
                // The proof that the node ran: once per pipeline node, tenant, CK type and hour, not per execution.
                if (MayLogInformation(RuntimeReadCases.Ok, tenantId, pipeline, nodeKey, ckTypeId))
                {
                    _guard.Logger.LogInformation(RuntimeReadCapEvents.WithinLimits,
                        "Runtime-entity read within the limits: node {NodeType} at {NodePath} reads CK type {CkTypeId} " +
                        "in tenant {TenantId} with take {Take}; {Hits} entities match, limit {EnforceLimit}, {Pages} " +
                        "pages, mode {Mode}. Case {Case}; pipeline {PipelineId}, execution {ExecutionId}. Logged once " +
                        "per pipeline node and hour.",
                        nodeType, nodePath, ckTypeId, tenantId, take, hits, decision.EnforceLimit, pages, decision.Mode,
                        readCase, pipeline, executionId);
                }

                break;
        }
    }

    /// <summary>
    ///     The hourly throttle of the information events. Its key is the node key, not the node path: the path carries
    ///     the iteration of a <c>ForEach@1</c>, so it would log one line per element.
    /// </summary>
    private bool MayLogInformation(string readCase, string tenantId, string pipeline, string nodeKey, string ckTypeId)
    {
        var verdict = _guard.CheckNodeReadInformation(tenantId,
            string.Join('|', readCase, pipeline, nodeKey, ckTypeId));
        if (verdict == HourlyLogBudget.Verdict.ExhaustedFirst)
        {
            _guard.Logger.LogWarning(RuntimeReadCapEvents.InformationIncomplete,
                "Not every runtime-entity read of a pipeline node is logged any more: this process reached {MaxLines} " +
                "information lines (events 41008, 41009) in an hour. A missing event 41009 does not mean that a " +
                "node did not run; the counter octo.engine.runtime_read.node_reads goes on, once per execution, node and " +
                "case. Warnings are not affected.",
                RuntimeReadGuard.MaxNodeReadInformationPerHour);
        }

        return verdict == HourlyLogBudget.Verdict.Log;
    }

    internal static string FormatTake(int? take) => take switch
    {
        null => "null",
        int.MaxValue => "int.MaxValue",
        _ => take.Value.ToString(CultureInfo.InvariantCulture)
    };
}

/// <summary>Event ids of <see cref="RuntimeReadCapPolicy" />.</summary>
public static class RuntimeReadCapEvents
{
    /// <summary>
    ///     Mode Enforce: a node read without take matched more entities than the limit; the node failed. Before AB#11347
    ///     the id named a read that was cut.
    /// </summary>
    public static readonly EventId LimitExceeded = new(41003, "RuntimeReadGuard.LimitExceeded");

    /// <summary>Mode Enforce: a node read was refused, nothing was read.</summary>
    public static readonly EventId RefusedRead = new(41004, "RuntimeReadGuard.RefusedRead");

    /// <summary>Mode Warn: a node read that Enforce would refuse with the planned limits; the read is unchanged.</summary>
    public static readonly EventId WouldRefuseRead = new(41005, "RuntimeReadGuard.WouldRefuseRead");

    /// <summary>
    ///     Mode Warn: a node read without take with more hits than the planned limit, which Enforce would fail; the
    ///     result is complete and unchanged.
    /// </summary>
    public static readonly EventId WouldFailRead = new(41007, "RuntimeReadGuard.WouldFailRead");

    /// <summary>Mode Warn without planned limits: a node read that cannot be judged (information).</summary>
    public static readonly EventId LimitsNotConfigured = new(41008, "RuntimeReadGuard.LimitsNotConfigured");

    /// <summary>
    ///     A node read within the limits (information), once per pipeline node, tenant, CK type and hour: the proof that
    ///     the node ran.
    /// </summary>
    public static readonly EventId WithinLimits = new(41009, "RuntimeReadGuard.WithinLimits");

    /// <summary>
    ///     The process reached its hourly number of information lines (41008, 41009), so the log does not prove every
    ///     node that ran (warning, once per hour).
    /// </summary>
    public static readonly EventId InformationIncomplete = new(41010, "RuntimeReadGuard.InformationIncomplete");
}
