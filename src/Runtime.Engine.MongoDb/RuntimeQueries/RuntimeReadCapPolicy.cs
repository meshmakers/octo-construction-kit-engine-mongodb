using System.Globalization;

using Meshmakers.Octo.Runtime.Contracts.Repositories;

using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>What <see cref="RuntimeReadCapPolicy" /> decided for the take of a node read (AB#8911).</summary>
public enum RuntimeReadCapOutcome
{
    /// <summary>The read runs with the node's own take.</summary>
    Unchanged,

    /// <summary>The read runs with a smaller take (<see cref="RuntimeReadCapDecision.Take" />); a warning says so.</summary>
    Capped,

    /// <summary>Mode Enforce: the read must not run; the node fails with <c>RUNTIME_READ_UNBOUNDED</c>.</summary>
    Refused
}

/// <summary>The decision of <see cref="RuntimeReadCapPolicy" /> for one node read (AB#8911).</summary>
/// <param name="Outcome">Run unchanged, run capped or refuse.</param>
/// <param name="Take">The take the read runs with (the node's take when unchanged, null for no take); null when refused.</param>
/// <param name="RequestedTake">The node's own take as configured.</param>
/// <param name="Limit">The limit the read was measured against (the cap, or in Enforce the guard's bound); null when none applies.</param>
/// <param name="Mode">The effective mode.</param>
public sealed record RuntimeReadCapDecision(
    RuntimeReadCapOutcome Outcome,
    int? Take,
    int? RequestedTake,
    int? Limit,
    RuntimeReadGuardMode Mode)
{
    /// <summary>
    ///     Mode Warn only (dry run): the same read would be refused in mode Enforce with the same settings - no take
    ///     and no <c>DefaultTake</c>, or a take above <see cref="EnforceLimit" />. The read itself runs as decided
    ///     (<see cref="Outcome" />, <see cref="Take" />); only a warning and a counter label say so. Always false in Off
    ///     and Enforce.
    /// </summary>
    public bool WouldRefuseInEnforce { get; init; }

    /// <summary>
    ///     With <see cref="WouldRefuseInEnforce" />: the limit Enforce would measure the read against
    ///     (<c>MaxResultTake</c>, else <c>MaxTake</c>); null otherwise.
    /// </summary>
    public int? EnforceLimit { get; init; }
}

/// <summary>The effective settings of the cap: mode, the guard's bound and the two caps (unset = null).</summary>
internal readonly record struct RuntimeReadCapSettings(
    RuntimeReadGuardMode Mode,
    int MaxTake,
    int? DefaultTake,
    int? MaxResultTake);

/// <summary>
///     AB#8911: caps the total of the runtime reads of pipeline nodes that read with a node-configured <c>take</c>
///     (the mesh adapter asks it before every such read, before paging). Registered by <c>AddRuntimeReadGuard</c>;
///     configured in the same section as the guard (<see cref="RuntimeReadGuardOptions" />).
///     <para>
///         <b>Invariant:</b> with mode Warn or Enforce a node read never returns more entities than its effective
///         limit and never more than the node's own take, and in Enforce a read is never capped silently: it is within
///         the limit or refused. Mode Off and unset caps keep the node's take unchanged.
///     </para>
///     <para>
///         Rules: "no take" is a take that is null, negative or <c>int.MaxValue</c>. The effective maximum
///         (<see cref="EffectiveMaximum" />) is <see cref="RuntimeReadGuardOptions.MaxResultTake" /> when set, else in
///         Enforce the guard's bound <see cref="RuntimeReadGuardOptions.MaxTake" /> (none in Warn). The effective
///         default is <see cref="RuntimeReadGuardOptions.DefaultTake" />, never above the effective maximum,
///         so a read without take never gets more than an explicit take may have. Without a take the read uses the
///         default (capped, also in Enforce); without a default it is unchanged in Warn and refused in Enforce. A take
///         above the effective maximum is cut to it in Warn and refused in Enforce. A take of 0 is never changed.
///     </para>
///     <para>
///         A capped read logs one warning (event 41003) per execution and node and counts
///         <c>octo.engine.runtime_read.unbounded</c> with <c>mode=capped</c>; outside an execution both happen at most
///         once per tenant, CK type and hour. A refusal logs a warning (event 41004) and counts with
///         <c>mode=enforce</c> every time. Every decision reads the options once (one snapshot).
///     </para>
///     <para>
///         Dry run of Enforce in mode Warn: a read that Enforce would refuse with the same settings (no take and no
///         <c>DefaultTake</c>, or a take above <c>MaxResultTake</c>, else <c>MaxTake</c>) logs one warning (event
///         41005) and counts with <c>mode=would_refuse</c>, throttled as a capped read in a key and table of its
///         own; a read that is also capped reports both. The read itself runs as decided in Warn.
///     </para>
/// </summary>
public sealed class RuntimeReadCapPolicy
{
    private const string Unknown = "unknown";

    /// <summary>The <c>mode</c> label of a refused read on <c>octo.engine.runtime_read.unbounded</c>.</summary>
    public const string RefusedModeLabel = "enforce";

    /// <summary>The <c>mode</c> label of a capped read on <c>octo.engine.runtime_read.unbounded</c>.</summary>
    public const string CappedModeLabel = "capped";

    /// <summary>
    ///     The <c>mode</c> label of a read on <c>octo.engine.runtime_read.unbounded</c> that mode Warn runs and mode
    ///     Enforce would refuse (dry run).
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
    /// <param name="logger">The logger of the warnings.</param>
    /// <param name="meterFactory">The meter factory of <c>octo.engine.runtime_read.unbounded</c>.</param>
    public static RuntimeReadCapPolicy Create(Func<RuntimeReadGuardOptions> options, ILogger logger,
        System.Diagnostics.Metrics.IMeterFactory meterFactory) =>
        Create(options, logger, meterFactory, null);

    /// <summary>
    ///     Creates a policy outside dependency injection with a reader of the raw section values: when
    ///     <paramref name="options" /> throws because the section cannot be bound, the raw <c>Mode</c> and
    ///     <c>MaxTake</c> decide (Enforce fails closed).
    /// </summary>
    /// <param name="options">The current options.</param>
    /// <param name="logger">The logger of the warnings.</param>
    /// <param name="meterFactory">The meter factory of <c>octo.engine.runtime_read.unbounded</c>.</param>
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

    /// <summary>
    ///     Decides the take of a node read from the settings alone (no logging). See the class for the rules.
    /// </summary>
    internal static RuntimeReadCapDecision Decide(RuntimeReadCapSettings settings, int? take)
    {
        var decision = DecideTake(settings, take);
        if (settings.Mode != RuntimeReadGuardMode.Warn)
        {
            return decision;
        }

        // Dry run of Enforce with the same settings: Enforce refuses a read without take when there is no default,
        // and a take above its maximum (MaxResultTake, else MaxTake). Its default is bounded by that maximum, so a
        // read without take is never refused while a default is set; a take of 0 is never above it.
        var enforceLimit = settings.MaxResultTake ?? settings.MaxTake;
        var wouldRefuse = IsNoTake(take)
            ? settings.DefaultTake is null
            : take!.Value > enforceLimit;
        return wouldRefuse
            ? decision with { WouldRefuseInEnforce = true, EnforceLimit = enforceLimit }
            : decision;
    }

    private static bool IsNoTake(int? take) => take is not { } t || t < 0 || t == int.MaxValue;

    private static RuntimeReadCapDecision DecideTake(RuntimeReadCapSettings settings, int? take)
    {
        var mode = settings.Mode;
        if (mode == RuntimeReadGuardMode.Off)
        {
            return new RuntimeReadCapDecision(RuntimeReadCapOutcome.Unchanged, take, take, null, mode);
        }

        // The default is bounded by the same maximum as an explicit take.
        var limit = EffectiveMaximum(mode, settings.MaxTake, settings.MaxResultTake);
        var defaultTake = settings.DefaultTake is { } d && limit is { } m ? Math.Min(d, m) : settings.DefaultTake;
        if (IsNoTake(take))
        {
            if (defaultTake is { } dt)
            {
                return new RuntimeReadCapDecision(RuntimeReadCapOutcome.Capped, dt, take, dt, mode);
            }

            return mode == RuntimeReadGuardMode.Enforce
                ? new RuntimeReadCapDecision(RuntimeReadCapOutcome.Refused, null, take, limit, mode)
                : new RuntimeReadCapDecision(RuntimeReadCapOutcome.Unchanged, take, take, null, mode);
        }

        var requested = take!.Value;
        if (limit is not { } l || requested <= l)
        {
            return new RuntimeReadCapDecision(RuntimeReadCapOutcome.Unchanged, take, take, limit, mode);
        }

        return mode == RuntimeReadGuardMode.Enforce
            ? new RuntimeReadCapDecision(RuntimeReadCapOutcome.Refused, null, take, l, mode)
            : new RuntimeReadCapDecision(RuntimeReadCapOutcome.Capped, l, take, l, mode);
    }

    /// <summary>
    ///     Decides the take of a node read with the current configuration, logs and counts a capped or refused read,
    ///     and in mode Warn a read that Enforce would refuse (<see cref="RuntimeReadCapDecision.WouldRefuseInEnforce" />).
    ///     The caller runs the read with <see cref="RuntimeReadCapDecision.Take" /> or, when
    ///     <see cref="RuntimeReadCapOutcome.Refused" />, fails the node with <c>RUNTIME_READ_UNBOUNDED</c>. The decision
    ///     never throws; a failing log or metric is swallowed.
    /// </summary>
    /// <param name="tenantId">The tenant that is read.</param>
    /// <param name="ckTypeId">The CK type that is read.</param>
    /// <param name="nodeType">The node type, e.g. <c>GetRtEntitiesByType@1</c>.</param>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="take">The node's own take, or null.</param>
    public RuntimeReadCapDecision Apply(string tenantId, string ckTypeId, string nodeType, string nodePath, int? take)
    {
        var decision = Decide(_guard.ResolveCapSettings(), take);
        if (decision.Outcome == RuntimeReadCapOutcome.Unchanged && !decision.WouldRefuseInEnforce)
        {
            return decision;
        }

        try
        {
            var caller = RuntimeReadScope.Current;
            var execution = caller?.Execution;
            if (decision.Outcome == RuntimeReadCapOutcome.Refused)
            {
                _guard.Logger.LogWarning(RuntimeReadCapEvents.RefusedRead,
                    "Runtime-entity read refused (mode Enforce): node {NodeType} at {NodePath} reads CK type {CkTypeId} " +
                    "in tenant {TenantId} with take {Take}, limit {Limit}; pipeline {PipelineId}, execution " +
                    "{ExecutionId}. Give the node a take of at most the limit (and page).",
                    nodeType, nodePath, ckTypeId, tenantId, FormatTake(take), decision.Limit,
                    execution?.PipelineId ?? Unknown, execution?.ExecutionId ?? Unknown);
                _guard.Metrics.RecordUnbounded(tenantId, ckTypeId, nodeType, RefusedModeLabel);
                return decision;
            }

            if (decision.Outcome == RuntimeReadCapOutcome.Capped)
            {
                ReportCapped(decision, caller, execution, tenantId, ckTypeId, nodeType, nodePath, take);
            }
        }
        catch
        {
            // Observability only: the decision stands.
        }

        try
        {
            if (decision.WouldRefuseInEnforce)
            {
                var caller = RuntimeReadScope.Current;
                ReportWouldRefuse(decision, caller, caller?.Execution, tenantId, ckTypeId, nodeType, nodePath, take);
            }
        }
        catch
        {
            // Observability only: the decision stands.
        }

        return decision;
    }

    private void ReportCapped(RuntimeReadCapDecision decision, RuntimeReadCaller? caller,
        RuntimeReadExecution? execution, string tenantId, string ckTypeId, string nodeType, string nodePath, int? take)
    {
        // Capped: once per execution and node, as the guard's warning (its own key, so both can be reported);
        // outside an execution once per tenant, CK type and hour, as the guard's unknown-caller reads.
        if (execution != null
                ? !execution.TryMarkReported("cap:" + (caller?.NodeKey ?? nodePath))
                : !_guard.ShouldReportCappedWithoutExecution(tenantId, ckTypeId))
        {
            return;
        }

        _guard.Logger.LogWarning(RuntimeReadCapEvents.CappedRead,
            "Runtime-entity read capped: node {NodeType} at {NodePath} reads CK type {CkTypeId} in tenant " +
            "{TenantId} with take {Take}; the read uses take {CappedTake} (limit {Limit}, mode {Mode}), so the " +
            "result may be incomplete. Pipeline {PipelineId}, execution {ExecutionId}. Reported once per execution " +
            "and node (outside an execution once per tenant, CK type and hour); give the node a take of at most " +
            "the limit (and page).",
            nodeType, nodePath, ckTypeId, tenantId, FormatTake(take), decision.Take, decision.Limit, decision.Mode,
            execution?.PipelineId ?? Unknown, execution?.ExecutionId ?? Unknown);
        _guard.Metrics.RecordUnbounded(tenantId, ckTypeId, nodeType, CappedModeLabel);
    }

    private void ReportWouldRefuse(RuntimeReadCapDecision decision, RuntimeReadCaller? caller,
        RuntimeReadExecution? execution, string tenantId, string ckTypeId, string nodeType, string nodePath, int? take)
    {
        // Dry run: once per execution and node (its own key, independent of the cap's and the guard's report);
        // outside an execution once per tenant, CK type and hour, in a throttle table of its own.
        if (execution != null
                ? !execution.TryMarkReported("would-refuse:" + (caller?.NodeKey ?? nodePath))
                : !_guard.ShouldReportWouldRefuseWithoutExecution(tenantId, ckTypeId))
        {
            return;
        }

        _guard.Logger.LogWarning(RuntimeReadCapEvents.WouldRefuseRead,
            "Runtime-entity read would be refused in mode Enforce: node {NodeType} at {NodePath} reads CK type " +
            "{CkTypeId} in tenant {TenantId} with take {Take}, Enforce limit {EnforceLimit}. Mode {Mode} runs the read " +
            "with take {EffectiveTake} as before. Pipeline {PipelineId}, execution {ExecutionId}. Reported once per " +
            "execution and node (outside an execution once per tenant, CK type and hour); give the node a take of at " +
            "most the limit (and page) before the switch to Enforce.",
            nodeType, nodePath, ckTypeId, tenantId, FormatTake(take), decision.EnforceLimit, decision.Mode,
            FormatTake(decision.Take), execution?.PipelineId ?? Unknown, execution?.ExecutionId ?? Unknown);
        _guard.Metrics.RecordUnbounded(tenantId, ckTypeId, nodeType, WouldRefuseModeLabel);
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
    /// <summary>A node read was capped to the default or the maximum (mode Warn, or a default in Enforce).</summary>
    public static readonly EventId CappedRead = new(41003, "RuntimeReadGuard.CappedRead");

    /// <summary>A node read was refused (mode Enforce).</summary>
    public static readonly EventId RefusedRead = new(41004, "RuntimeReadGuard.RefusedRead");

    /// <summary>
    ///     Mode Warn (dry run): a node read that mode Enforce would refuse with the same settings; the read runs as
    ///     decided in Warn.
    /// </summary>
    public static readonly EventId WouldRefuseRead = new(41005, "RuntimeReadGuard.WouldRefuseRead");
}
