using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>
///     The instruments of the runtime read guard on the meter <see cref="MongoCommandObservability.MeterName" />, which
///     every host that calls <c>AddObservability()</c> exports:
///     <list type="bullet">
///         <item>
///             <c>octo.engine.runtime_read.unbounded</c> (Prometheus form
///             <c>octo_engine_runtime_read_unbounded_total</c>): unbounded reads, once per execution and node. Labels
///             <c>tenant</c>, <c>ck_type</c>, <c>node_type</c> (<c>unknown</c> outside a pipeline node) and
///             <c>mode</c>.
///         </item>
///         <item>
///             <c>octo.engine.runtime_read.effective_take</c> (histogram): the effective size of a bounded
///             multiple-origin association read whose per-origin take times its origins (times two for direction
///             <c>Any</c>) exceeds <c>MaxTake</c>. Such a batch is bounded and is never counted as unbounded. Labels
///             <c>tenant</c>, <c>ck_type</c>, <c>node_type</c> and <c>read_kind</c>.
///         </item>
///         <item>
///             <c>octo.engine.runtime_read.node_reads</c>: see <see cref="NodeReadsMetricName" />. Observable like the
///             unbounded counter.
///         </item>
///         <item>
///             <c>octo.engine.runtime_read.unknown_caller_dropped</c>: reads without execution that were not
///             reported because the unknown-caller table was full of active keys. No labels.
///         </item>
///     </list>
///     The labelled instruments are bounded by the tenants, CK types, node types and read kinds of an installation and
///     each capped at <see cref="MaxSeries" /> series, the overflow series included (the node-read counter has one
///     overflow series per case).
/// </summary>
/// <remarks>
///     <para>
///         <b>The first hit is countable.</b> A plain counter exports a series only from its first increment, so a rate
///         or <c>increase()</c> over a series that starts at 1 shows 0 for that first hit. The unbounded counter is
///         observable: a series is exported as 0 at the first collection after its first hit and with its real value
///         from the next collection on, so every hit appears as an increase. The value lags one export interval behind
///         the log line. The effective-take histogram is not observable: a new series starts with its first
///         recording, so <c>increase()</c> over its <c>_count</c> misses the first batch of a series. Query new
///         series separately (<c>..._count unless ..._count offset 1h</c>, see docs/runtime-read-guard.md) and add
///         each <c>sum(...)</c> term with <c>or vector(0)</c>: <c>sum()</c> over no series is empty, and an empty term
///         empties the whole sum, in the steady state as well as while only new series exist.
///     </para>
///     <para>
///         <b>Known limitation:</b> the "exported as 0 first" mark is kept per series, not per metric reader. A host
///         that exports through two readers at the same time (Prometheus scrape and OTLP push) shows the 0 only to the
///         reader that collects first. The clusters export through one reader (<c>Observability:PrometheusPort</c>
///         defaults to 0).
///     </para>
/// </remarks>
internal sealed class RuntimeReadGuardMetrics
{
    /// <summary>Counter name. Contract with Dash0 queries; must not change.</summary>
    public const string UnboundedMetricName = "octo.engine.runtime_read.unbounded";

    /// <summary>
    ///     AB#11348: counter name of the judged node reads (<see cref="RuntimeReadCapPolicy" />), once per execution, node
    ///     and case. Labels <c>tenant</c>, <c>ck_type</c>, <c>node_type</c> and <c>case</c>
    ///     (<see cref="RuntimeReadCases" />); the pipeline is only in the log event, so the number of series stays small.
    ///     Contract with Dash0 queries; must not change.
    /// </summary>
    public const string NodeReadsMetricName = "octo.engine.runtime_read.node_reads";

    /// <summary>Histogram name of the effective size of a large bounded batch.</summary>
    public const string EffectiveTakeMetricName = "octo.engine.runtime_read.effective_take";

    /// <summary>
    ///     Bucket boundaries advised for <see cref="EffectiveTakeMetricName" />. Every recorded value is above
    ///     <c>MaxTake</c> (default 1000); the default OpenTelemetry boundaries end at 10,000 and spend most of their
    ///     buckets below 1000, so they would put every large batch into two or three buckets.
    /// </summary>
    public static readonly IReadOnlyList<long> EffectiveTakeBucketBoundaries =
        [1_000, 2_000, 5_000, 10_000, 20_000, 50_000, 100_000, 200_000, 500_000, 1_000_000];

    /// <summary>Counter name of the unknown-caller reports left out because the table was full.</summary>
    public const string DroppedUnknownCallerMetricName = "octo.engine.runtime_read.unknown_caller_dropped";

    /// <summary>
    ///     AB#8917: aggregations above <c>RuntimeReadGuard:MaxResultTake</c> (entities) or <c>RuntimeReadGuard:MaxGroups</c>
    ///     (groups), labelled by <c>limit_kind</c> and <c>mode</c> (warn = reported, enforce = refused).
    /// </summary>
    public const string AggregationAboveLimitMetricName = "octo.engine.runtime_aggregation.above_limit";

    /// <summary>Label names.</summary>
    public const string TenantLabel = "tenant";

    /// <inheritdoc cref="TenantLabel" />
    public const string CkTypeLabel = "ck_type";

    /// <inheritdoc cref="TenantLabel" />
    public const string NodeTypeLabel = "node_type";

    /// <inheritdoc cref="TenantLabel" />
    public const string ModeLabel = "mode";

    /// <inheritdoc cref="TenantLabel" />
    public const string ReadKindLabel = "read_kind";

    /// <summary>Label of <see cref="NodeReadsMetricName" />: one of <see cref="RuntimeReadCases" />.</summary>
    public const string CaseLabel = "case";

    /// <summary>Label value of <see cref="NodeTypeLabel" /> for a read outside a pipeline node.</summary>
    public const string UnknownNodeType = "unknown";

    /// <summary>Label value of the overflow series once <see cref="MaxSeries" /> series exist.</summary>
    public const string OtherLabelValue = "other";

    /// <summary>
    ///     The largest number of series per labelled instrument, the overflow series included (the counter
    ///     <see cref="NodeReadsMetricName" /> has one overflow series per case); further label
    ///     combinations are recorded under <see cref="OtherLabelValue" />.
    /// </summary>
    public const int MaxSeries = 2000;

    private readonly SeriesTable<SeriesKey, Series> _unbounded = new();
    private readonly SeriesTable<SeriesKey, Series> _nodeReads = new();
    private readonly SeriesTable<BatchKey, byte> _batches = new();
    private readonly Histogram<long> _effectiveTake;
    private long _droppedUnknownCallerReports;
    private readonly Counter<long> _aggregationAboveLimit;

    public RuntimeReadGuardMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(new MeterOptions(MongoCommandObservability.MeterName) { Version = "1.0.0" });
        meter.CreateObservableCounter(
            UnboundedMetricName,
            () => Observe(_unbounded, ModeLabel),
            unit: "{read}",
            description: "Runtime-entity reads through the engine (pipeline nodes) without take or with take above " +
                         "RuntimeReadGuard:MaxTake, once per execution and node.");
        meter.CreateObservableCounter(
            NodeReadsMetricName,
            () => Observe(_nodeReads, CaseLabel),
            unit: "{read}",
            description: "Runtime-entity reads of pipeline nodes by case (ok, paged, would_fail, would_refuse, " +
                         "not_configured, failed, refused), once per execution, node and case.");
        _effectiveTake = meter.CreateHistogram<long>(
            EffectiveTakeMetricName,
            unit: "{entity}",
            description: "Effective size (per-origin take x origins, x2 for direction Any) of a bounded " +
                         "multiple-origin association read above RuntimeReadGuard:MaxTake. Not an unbounded read.",
            tags: null,
            advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = EffectiveTakeBucketBoundaries });
        meter.CreateObservableCounter(
            DroppedUnknownCallerMetricName,
            () => Interlocked.Read(ref _droppedUnknownCallerReports),
            unit: "{read}",
            description: "Unbounded reads without execution not reported because the unknown-caller table of the " +
                         "runtime read guard was full of active tenant/CK type pairs.");
        _aggregationAboveLimit = meter.CreateCounter<long>(
            AggregationAboveLimitMetricName,
            unit: "{aggregation}",
            description: "Runtime aggregations through the engine above RuntimeReadGuard:MaxResultTake (entities) or " +
                         "RuntimeReadGuard:MaxGroups (groups); mode warn = reported, enforce = refused.");
    }

    /// <summary>Counts one aggregation above a bound (<see cref="AggregationAboveLimitMetricName" />).</summary>
    public void RecordAggregationAboveLimit(RuntimeAggregationLimitKind kind, string mode) =>
        _aggregationAboveLimit.Add(1,
            new KeyValuePair<string, object?>("limit_kind", kind == RuntimeAggregationLimitKind.Groups ? "groups" : "entities"),
            new KeyValuePair<string, object?>("mode", mode));

    /// <summary>How many unknown-caller reports were left out (<see cref="DroppedUnknownCallerMetricName" />).</summary>
    public long DroppedUnknownCallerReports => Interlocked.Read(ref _droppedUnknownCallerReports);

    /// <summary>Counts one unbounded read.</summary>
    public void RecordUnbounded(string tenantId, string ckTypeId, string? nodeType, string mode) =>
        Increment(_unbounded, tenantId, ckTypeId, nodeType, mode);

    /// <summary>Counts one judged node read (<see cref="NodeReadsMetricName" />).</summary>
    public void RecordNodeRead(string tenantId, string ckTypeId, string? nodeType, string readCase) =>
        Increment(_nodeReads, tenantId, ckTypeId, nodeType, readCase);

    private static void Increment(SeriesTable<SeriesKey, Series> table, string tenantId, string ckTypeId,
        string? nodeType, string kind)
    {
        var key = new SeriesKey(tenantId, ckTypeId, NodeTypeOrUnknown(nodeType), kind);
        var series = table.GetOrAdd(key, new SeriesKey(OtherLabelValue, OtherLabelValue, OtherLabelValue, kind),
            static () => new Series());
        Interlocked.Increment(ref series.Count);
    }

    /// <summary>Records the effective size of one large bounded batch (<see cref="EffectiveTakeMetricName" />).</summary>
    public void RecordEffectiveTake(string tenantId, string ckTypeId, string? nodeType, string readKind,
        long effectiveTake)
    {
        var key = new BatchKey(tenantId, ckTypeId, NodeTypeOrUnknown(nodeType), readKind);
        if (!_batches.TryGetOrAdd(key, static () => 0, out _))
        {
            key = new BatchKey(OtherLabelValue, OtherLabelValue, OtherLabelValue, OtherLabelValue);
            _batches.GetOrAddOverflow(key, static () => 0);
        }

        _effectiveTake.Record(effectiveTake,
            new KeyValuePair<string, object?>(TenantLabel, key.Tenant),
            new KeyValuePair<string, object?>(CkTypeLabel, key.CkType),
            new KeyValuePair<string, object?>(NodeTypeLabel, key.NodeType),
            new KeyValuePair<string, object?>(ReadKindLabel, key.ReadKind));
    }

    /// <summary>Counts one unknown-caller report left out because the table was full.</summary>
    public void RecordDroppedUnknownCallerReport() => Interlocked.Increment(ref _droppedUnknownCallerReports);

    /// <summary>The number of series of the unbounded counter (tests).</summary>
    internal int UnboundedSeriesCount => _unbounded.Count;

    /// <summary>The number of series of the effective-take histogram (tests).</summary>
    internal int EffectiveTakeSeriesCount => _batches.Count;

    private static string NodeTypeOrUnknown(string? nodeType) =>
        string.IsNullOrEmpty(nodeType) ? UnknownNodeType : nodeType;

    private IEnumerable<Measurement<long>> Observe(SeriesTable<SeriesKey, Series> table,
        string kindLabel)
    {
        foreach (var (key, series) in table.Entries)
        {
            var value = Interlocked.Exchange(ref series.Published, 1) == 0 ? 0 : Interlocked.Read(ref series.Count);
            yield return new Measurement<long>(value,
                new KeyValuePair<string, object?>(TenantLabel, key.Tenant),
                new KeyValuePair<string, object?>(CkTypeLabel, key.CkType),
                new KeyValuePair<string, object?>(NodeTypeLabel, key.NodeType),
                new KeyValuePair<string, object?>(kindLabel, key.Kind));
        }
    }

    private readonly record struct SeriesKey(string Tenant, string CkType, string NodeType, string Kind);

    private readonly record struct BatchKey(string Tenant, string CkType, string NodeType, string ReadKind);

    private sealed class Series
    {
        public long Count;
        public int Published;
    }

    /// <summary>
    ///     A table of label combinations that never holds more than <see cref="MaxSeries" /> entries, also under
    ///     concurrent first hits: a new combination first reserves a slot with an atomic counter, so two
    ///     threads can never both take the last slot. One slot stays reserved for the overflow series.
    /// </summary>
    private sealed class SeriesTable<TKey, TValue> where TKey : notnull
    {
        private readonly ConcurrentDictionary<TKey, TValue> _entries = new();
        private int _reserved;

        public int Count => _entries.Count;

        public IEnumerable<KeyValuePair<TKey, TValue>> Entries => _entries;

        /// <summary>The value of <paramref name="key" />, or of <paramref name="overflowKey" /> when the table is full.</summary>
        public TValue GetOrAdd(TKey key, TKey overflowKey, Func<TValue> create) =>
            TryGetOrAdd(key, create, out var value) ? value : GetOrAddOverflow(overflowKey, create);

        /// <summary>False when <paramref name="key" /> is new and every regular slot is taken.</summary>
        public bool TryGetOrAdd(TKey key, Func<TValue> create, out TValue value)
        {
            if (_entries.TryGetValue(key, out value!))
            {
                return true;
            }

            // MaxSeries - 1 regular slots; the last one belongs to the overflow series.
            if (Interlocked.Increment(ref _reserved) > MaxSeries - 1)
            {
                Interlocked.Decrement(ref _reserved);
                return _entries.TryGetValue(key, out value!);
            }

            var created = create();
            if (_entries.TryAdd(key, created))
            {
                value = created;
                return true;
            }

            // Another thread added the same key first: give the slot back.
            Interlocked.Decrement(ref _reserved);
            value = _entries[key];
            return true;
        }

        /// <summary>The overflow series, added on first use outside the regular slots.</summary>
        public TValue GetOrAddOverflow(TKey overflowKey, Func<TValue> create) =>
            _entries.GetOrAdd(overflowKey, _ => create());
    }
}
