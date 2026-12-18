// ReSharper disable UnusedAutoPropertyAccessor.Global
// ReSharper disable AutoPropertyCanBeMadeGetOnly.Global

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>
///     What the runtime read guard does with an unbounded runtime-entity read.
/// </summary>
public enum RuntimeReadGuardMode
{
    /// <summary>Nothing is logged or counted.</summary>
    Off,

    /// <summary>
    ///     Reads are only reported, never changed. <see cref="RuntimeReadGuardOptions.DefaultTake" /> and
    ///     <see cref="RuntimeReadGuardOptions.MaxResultTake" /> are the planned limits a node read is judged against
    ///     (<see cref="RuntimeReadCapPolicy.Report" />, AB#11348).
    /// </summary>
    Warn,

    /// <summary>
    ///     AB#8911, AB#11347: a node read (<see cref="RuntimeReadCapPolicy" />) without <c>take</c> is complete up to
    ///     <see cref="RuntimeReadGuardOptions.DefaultTake" /> and fails above it (<c>RUNTIME_READ_LIMIT_EXCEEDED</c>);
    ///     without a default, or with a <c>take</c> above its limit, it is refused (<c>RUNTIME_READ_UNBOUNDED</c>). It is
    ///     never cut. Every other read the guard observes
    ///     (internal reads of the host) is reported as in <see cref="Warn" />, never refused.
    /// </summary>
    Enforce
}

/// <summary>
///     The runtime read guard of a host that reads runtime entities directly through the engine (pipeline nodes in the
///     mesh adapter). Bound from the host's <c>"RuntimeReadGuard"</c> configuration section. Active only in a host that
///     registers it with <c>AddRuntimeReadGuard</c>; the asset repository does not, because its API has a guard of its
///     own, so a read is never counted twice.
/// </summary>
/// <remarks>
///     A read is unbounded when it may return more than <see cref="MaxTake" /> entities: no <c>take</c>, or a
///     <c>take</c> above <see cref="MaxTake" /> (<c>int.MaxValue</c> included), unless a key list of at most
///     <see cref="MaxTake" /> ids bounds it. The guard never caps or refuses a read: results, paging and errors are the
///     same in every mode. AB#8911 adds the limits of the node reads that ask
///     <see cref="RuntimeReadCapPolicy" /> (<see cref="DefaultTake" />, <see cref="MaxResultTake" />, mode
///     <see cref="RuntimeReadGuardMode.Enforce" />); a read is complete or fails, it is never cut, and Warn changes no result.
/// </remarks>
public sealed class RuntimeReadGuardOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "RuntimeReadGuard";

    /// <summary>The default of <see cref="MaxTake" />, the page limit of the asset repository's query guard.</summary>
    public const int DefaultMaxTake = 1000;

    /// <summary>
    ///     What the guard does: the name of a <see cref="RuntimeReadGuardMode" /> (<c>Off</c>, <c>Warn</c> or
    ///     <c>Enforce</c>, case
    ///     ignored). Default <c>Warn</c>. Text rather than the enum, so that a wrong value does not fail the binding
    ///     of the whole section: the guard logs it once as a warning and runs as <c>Warn</c>.
    /// </summary>
    public string? Mode { get; set; } = nameof(RuntimeReadGuardMode.Warn);

    /// <summary>
    ///     <see cref="Mode" /> as a <see cref="RuntimeReadGuardMode" />, or false when it names none (empty, unknown, a
    ///     number or a list).
    /// </summary>
    internal bool TryGetMode(out RuntimeReadGuardMode mode) => TryParseMode(Mode, out mode);

    /// <summary>
    ///     A mode text as a <see cref="RuntimeReadGuardMode" /> by the rules of <see cref="Mode" />, or false when it
    ///     names none. Also used for the raw <c>Mode</c> value of a section that cannot be bound.
    /// </summary>
    internal static bool TryParseMode(string? value, out RuntimeReadGuardMode mode)
    {
        mode = RuntimeReadGuardMode.Warn;
        var text = value?.Trim();
        // Only a plain name: Enum.TryParse would also take numbers and comma lists ("Off,Warn").
        if (string.IsNullOrEmpty(text) || !text.All(char.IsLetter))
        {
            return false;
        }

        return Enum.TryParse(text, true, out mode) && Enum.IsDefined(mode);
    }

    /// <summary>
    ///     The largest <c>take</c> that counts as bounded. Default <see cref="DefaultMaxTake" />; a value below 1 is
    ///     treated as the default.
    /// </summary>
    public int MaxTake { get; set; } = DefaultMaxTake;

    /// <summary>The effective limit.</summary>
    internal int EffectiveMaxTake => MaxTake > 0 ? MaxTake : DefaultMaxTake;

    /// <summary>
    ///     AB#8911, AB#11347: the most entities a node read without <c>take</c> may match
    ///     (<see cref="RuntimeReadCapPolicy" />). In <see cref="RuntimeReadGuardMode.Enforce" /> the read is complete up
    ///     to it and the node fails above it; unset (default) such a read is refused. In
    ///     <see cref="RuntimeReadGuardMode.Warn" /> it is the planned limit: results are unchanged and only judged
    ///     against it. A value below 1 counts as unset and is logged once. Never above the effective maximum:
    ///     <see cref="MaxResultTake" /> when that is set, else in <see cref="RuntimeReadGuardMode.Enforce" />
    ///     <see cref="MaxTake" />; a larger value is logged once as a warning (also at startup) and the maximum is used.
    ///     <see cref="RuntimeReadGuardMode.Warn" /> without <see cref="MaxResultTake" /> logs no such warning, but judges
    ///     with <see cref="MaxTake" /> as the maximum, as Enforce would.
    /// </summary>
    public int? DefaultTake { get; set; }

    /// <summary>
    ///     AB#8911, AB#11347: the largest <c>take</c> a node read may have. A higher one is refused in
    ///     <see cref="RuntimeReadGuardMode.Enforce" /> and reported as such in <see cref="RuntimeReadGuardMode.Warn" />,
    ///     where it changes no result. Unset (default): <see cref="MaxTake" /> in Enforce; a value below 1 counts as
    ///     unset and is logged once. Also the entity bound of aggregations
    ///     (unset: <see cref="DefaultMaxAggregationEntities" />). Not <see cref="MaxTake" />: that is the guard's bound
    ///     of one read and the page size of the paged node reads.
    /// </summary>
    public int? MaxResultTake { get; set; }

    /// <summary>
    ///     AB#11308: the most entities an aggregation through the engine may load while <see cref="MaxResultTake" /> is
    ///     unset, as in the asset repository. Above it the aggregation is reported in
    ///     <see cref="RuntimeReadGuardMode.Warn" /> and refused in <see cref="RuntimeReadGuardMode.Enforce" />.
    /// </summary>
    public const int DefaultMaxAggregationEntities = 10_000;

    /// <summary>The default of <see cref="MaxGroups" /> (AB#8917).</summary>
    public const int DefaultMaxGroups = 1000;

    /// <summary>
    ///     AB#8917: the largest number of groups a grouping aggregation through the engine may yield. Above it the
    ///     aggregation is reported in <see cref="RuntimeReadGuardMode.Warn" /> and refused in
    ///     <see cref="RuntimeReadGuardMode.Enforce" /> (<c>RuntimeAggregationLimitExceededException</c>). Default
    ///     <see cref="DefaultMaxGroups" />; a value below 1 is treated as the default. The entities an aggregation may
    ///     load are bounded by <see cref="MaxResultTake" />
    ///     (unset: <see cref="DefaultMaxAggregationEntities" />).
    /// </summary>
    public int MaxGroups { get; set; } = DefaultMaxGroups;

    /// <summary>The effective group limit.</summary>
    internal int EffectiveMaxGroups => MaxGroups > 0 ? MaxGroups : DefaultMaxGroups;
}
