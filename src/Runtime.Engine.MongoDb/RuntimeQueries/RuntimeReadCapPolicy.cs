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
    RuntimeReadGuardMode Mode);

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
///         default is <see cref="RuntimeReadGuardOptions.DefaultTake" />, never above the effective maximum (AB#10713),
///         so a read without take never gets more than an explicit take may have. Without a take the read uses the
///         default (capped, also in Enforce); without a default it is unchanged in Warn and refused in Enforce. A take
///         above the effective maximum is cut to it in Warn and refused in Enforce. A take of 0 is never changed.
///     </para>
///     <para>
///         A capped read logs one warning (event 41003) per execution and node and counts
///         <c>octo.engine.runtime_read.unbounded</c> with <c>mode=capped</c>; outside an execution both happen at most
///         once per tenant, CK type and hour (AB#10713). A refusal logs a warning (event 41004) and counts with
///         <c>mode=enforce</c> every time. Every decision reads the options once (one snapshot).
///     </para>
/// </summary>
public sealed class RuntimeReadCapPolicy
{
    private const string Unknown = "unknown";

    /// <summary>The <c>mode</c> label of a refused read on <c>octo.engine.runtime_read.unbounded</c>.</summary>
    public const string RefusedModeLabel = "enforce";

    /// <summary>The <c>mode</c> label of a capped read on <c>octo.engine.runtime_read.unbounded</c>.</summary>
    public const string CappedModeLabel = "capped";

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
    ///     Creates a policy outside dependency injection with a reader of the raw section values (AB#10713): when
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
    ///     The effective maximum of a node read (AB#10713): <paramref name="maxResultTake" /> when set, else in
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
        var mode = settings.Mode;
        if (mode == RuntimeReadGuardMode.Off)
        {
            return new RuntimeReadCapDecision(RuntimeReadCapOutcome.Unchanged, take, take, null, mode);
        }

        // AB#10713: the default is bounded by the same maximum as an explicit take.
        var limit = EffectiveMaximum(mode, settings.MaxTake, settings.MaxResultTake);
        var defaultTake = settings.DefaultTake is { } d && limit is { } m ? Math.Min(d, m) : settings.DefaultTake;
        var noTake = take is not { } t || t < 0 || t == int.MaxValue;

        if (noTake)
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
    ///     Decides the take of a node read with the current configuration, logs and counts a capped or refused read.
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
        if (decision.Outcome == RuntimeReadCapOutcome.Unchanged)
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

            // Capped: once per execution and node, as the guard's warning (its own key, so both can be reported);
            // outside an execution once per tenant, CK type and hour (AB#10713), as the guard's unknown-caller reads.
            if (execution != null
                    ? !execution.TryMarkReported("cap:" + (caller?.NodeKey ?? nodePath))
                    : !_guard.ShouldReportCappedWithoutExecution(tenantId, ckTypeId))
            {
                return decision;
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
        catch
        {
            // Observability only: the decision stands.
        }

        return decision;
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
}
