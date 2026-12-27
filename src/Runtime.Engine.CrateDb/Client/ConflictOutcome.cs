using System.Globalization;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Runtime.Contracts.StreamData;

namespace Meshmakers.Octo.Runtime.Engine.CrateDb.Client;

/// <summary>
/// A row of an insert batch that the conflict guard did not store (AB#7598): its position in the batch the
/// caller handed in, and why.
/// </summary>
/// <param name="Index">Zero-based position of the row in the batch passed to the insert.</param>
/// <param name="Reason">Why the stored row was kept.</param>
public sealed record SkippedArchiveRow(int Index, StreamDataSkipReason Reason);

/// <summary>
/// Tells which rows of a guarded upsert were stored (AB#7598).
/// </summary>
/// <remarks>
/// <para>
/// A guarded upsert (<c>ON CONFLICT … DO UPDATE SET col = CASE WHEN guard THEN EXCLUDED.col ELSE col END</c>)
/// always "updates" a conflicting row, also when the guard keeps the stored values, so the affected-row count
/// cannot tell a win from a loss. The statement therefore ends with <c>RETURNING</c> the row key, the ranking
/// columns and the origin, and a row counts as stored when what CrateDB holds afterwards equals what was sent
/// in those columns. That is exact: the guard's last key admits equality, so a write equal to the stored row in
/// every ranking column always wins, and a write that lost leaves a stored row that differs from it in at least
/// the deciding column — or in the origin, when a manual value was kept against an automated delivery.
/// </para>
/// <para>
/// Values are compared the way CrateDB stores them: timestamps at millisecond precision in UTC, numbers by value
/// whatever CLR type the driver or the writer used, text ordinally.
/// </para>
/// </remarks>
internal static class ConflictOutcome
{
    /// <summary>One row as it was sent: its key, the values of the ranking columns and its origin.</summary>
    internal sealed record SentRow(
        string? RtId, string? CkTypeId, DateTime Start, DateTime? End,
        IReadOnlyDictionary<string, object?> Values, ArchiveRowOrigin Origin);

    /// <summary>
    /// The <c>RETURNING</c> clause (leading space included) for a guarded insert: the row key, the physical ranking
    /// columns (the origin key is the <c>row_origin</c> column) and, when the table records it, the origin.
    /// </summary>
    public static string ReturningClause(bool windowed, IReadOnlyList<ArchiveConflictKey> precedence, bool includeOrigin)
    {
        var columns = new List<string> { Constants.RtId, Constants.CkTypeId };
        columns.AddRange(windowed ? [Constants.WindowStart, Constants.WindowEnd] : [Constants.Timestamp]);
        columns.AddRange(precedence.Where(k => !k.IsOrigin).Select(k => k.Column));
        if (includeOrigin)
        {
            columns.Add(Constants.RowOrigin);
        }

        return " RETURNING " + string.Join(", ", columns.Distinct(StringComparer.Ordinal).Select(c => $"\"{c}\""));
    }

    /// <summary>
    /// What a guarded statement did with its rows: the rows the guard kept the stored values for, with the reason,
    /// and the rows CrateDB did not write at all (AB#8679).
    /// </summary>
    /// <param name="Skipped">Rows the guard decided against; their positions in the statement's rows.</param>
    /// <param name="Missing">Positions of rows without a <c>RETURNING</c> row: not written.</param>
    internal sealed record GuardOutcome(IReadOnlyList<SkippedArchiveRow> Skipped, IReadOnlyList<int> Missing);

    /// <summary>
    /// Decides for every row of <paramref name="sent" /> whether it was stored, skipped by the guard (with the reason)
    /// or not written.
    /// </summary>
    /// <remarks>
    /// A guarded upsert "updates" every conflicting row, also when the guard keeps the stored values, so CrateDB returns
    /// a row for every row it processed: a won insert, a won update and a lost update alike. A sent row without a
    /// returned row was therefore not processed — CrateDB dropped its shard request, e.g. when its memory circuit
    /// breaker tripped, and answered the statement without an error (AB#8679). Such a row is reported as
    /// <see cref="GuardOutcome.Missing" />, never as a precedence decision: before AB#8679 it was reported as
    /// <see cref="StreamDataSkipReason.LowerPrecedence" />, and the loss looked like a decision nobody retries.
    /// </remarks>
    public static GuardOutcome Decide(
        IReadOnlyList<SentRow> sent,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> returned,
        IReadOnlyList<ArchiveConflictKey> precedence,
        bool includeOrigin,
        bool windowed)
    {
        var keyColumns = precedence.Where(k => !k.IsOrigin).Select(k => k.Column).Distinct(StringComparer.Ordinal).ToList();

        // Returned rows by key; a batch may name one key twice, so each key holds a list that is consumed.
        var byKey = new Dictionary<string, List<IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var row in returned)
        {
            var key = Key(
                row.TryGetValue(Constants.RtId, out var rtId) ? rtId as string : null,
                row.TryGetValue(Constants.CkTypeId, out var ckTypeId) ? ckTypeId as string : null,
                AsUtcMilliseconds(row.TryGetValue(windowed ? Constants.WindowStart : Constants.Timestamp, out var start) ? start : null),
                windowed ? AsUtcMilliseconds(row.TryGetValue(Constants.WindowEnd, out var end) ? end : null) : null);
            if (!byKey.TryGetValue(key, out var list))
            {
                byKey[key] = list = [];
            }

            list.Add(row);
        }

        var skipped = new List<SkippedArchiveRow>();
        var missing = new List<int>();
        for (var i = 0; i < sent.Count; i++)
        {
            var s = sent[i];
            var key = Key(s.RtId, s.CkTypeId, AsUtcMilliseconds(s.Start), windowed ? AsUtcMilliseconds(s.End) : null);
            if (!byKey.TryGetValue(key, out var candidates) || candidates.Count == 0)
            {
                missing.Add(i);
                continue;
            }

            var match = candidates.FindIndex(r => Holds(r, s, keyColumns, includeOrigin));
            if (match >= 0)
            {
                candidates.RemoveAt(match);
                continue;
            }

            skipped.Add(new SkippedArchiveRow(i, DecidingReason(candidates[0], s, precedence, includeOrigin)));
        }

        return new GuardOutcome(skipped, missing);
    }

    /// <summary>
    /// Why the stored row stayed, named after the key that decided (AB#8637). The guard is lexicographic, so the
    /// deciding key is the first one, in the archive's order, in which the stored row differs from the sent one; a
    /// ranking column the row does not send keeps its stored value and ties (AB#8622).
    /// That is <c>$Origin</c> — the stored row manual, the write automated — only when no column key before it
    /// differs: <see cref="StreamDataSkipReason.ManualValueProtected" />. A column key that differs earlier decided,
    /// also against a manual row: <see cref="StreamDataSkipReason.LowerPrecedence" />. An archive that ignores the
    /// origin has no <c>$Origin</c> key here, so it never reports a protected manual value.
    /// </summary>
    private static StreamDataSkipReason DecidingReason(IReadOnlyDictionary<string, object?> stored, SentRow sent,
        IReadOnlyList<ArchiveConflictKey> precedence, bool includeOrigin)
    {
        foreach (var key in precedence)
        {
            if (key.IsOrigin)
            {
                if (!includeOrigin)
                {
                    continue;
                }

                var storedOrigin = ArchiveRowOriginColumns.FromStoredValue(
                    stored.TryGetValue(Constants.RowOrigin, out var origin) ? origin : null);
                if (storedOrigin != sent.Origin)
                {
                    // A manual write always passes the origin key, so a difference that decided against the write
                    // is a manual row kept against an automated delivery.
                    return storedOrigin == ArchiveRowOrigin.Manual
                        ? StreamDataSkipReason.ManualValueProtected
                        : StreamDataSkipReason.LowerPrecedence;
                }

                continue;
            }

            // AB#8622: a ranking column the row does not send keeps its stored value, so it ties and cannot decide.
            if (!sent.Values.TryGetValue(key.Column, out var sentValue))
            {
                continue;
            }

            var storedValue = stored.TryGetValue(key.Column, out var v) ? v : null;
            if (!ValuesEqual(storedValue, sentValue))
            {
                return StreamDataSkipReason.LowerPrecedence;
            }
        }

        return StreamDataSkipReason.LowerPrecedence;
    }

    private static bool Holds(IReadOnlyDictionary<string, object?> stored, SentRow sent, IReadOnlyList<string> keyColumns,
        bool includeOrigin)
    {
        foreach (var column in keyColumns)
        {
            // AB#8622: a ranking column the row does not send keeps its stored value; the guard compared it on the
            // merged row, so it equals what CrateDB holds and says nothing about the outcome.
            if (!sent.Values.TryGetValue(column, out var sentValue))
            {
                continue;
            }

            var storedValue = stored.TryGetValue(column, out var v) ? v : null;
            if (!ValuesEqual(storedValue, sentValue))
            {
                return false;
            }
        }

        return !includeOrigin
               || ArchiveRowOriginColumns.FromStoredValue(stored.TryGetValue(Constants.RowOrigin, out var origin) ? origin : null)
               == sent.Origin;
    }

    internal static string Key(string? rtId, string? ckTypeId, long? start, long? end)
        => string.Join("\u001f", rtId ?? "", ckTypeId ?? "", start?.ToString(CultureInfo.InvariantCulture) ?? "",
            end?.ToString(CultureInfo.InvariantCulture) ?? "");

    /// <summary>Equality as CrateDB stores the value; <c>null</c> equals only <c>null</c>.</summary>
    internal static bool ValuesEqual(object? stored, object? sent)
    {
        if (stored is null || stored is DBNull)
        {
            return sent is null or DBNull;
        }

        if (sent is null or DBNull)
        {
            return false;
        }

        // The raw insert path passes values on as the writer sent them: a time or a number can arrive as a string.
        if (sent is string text)
        {
            if (IsNumber(stored) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return ValuesEqual(stored, number);
            }

            if ((IsTime(stored) || stored is long)
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            {
                return AsUtcMilliseconds(stored) == time.ToUnixTimeMilliseconds();
            }
        }

        if (AsUtcMilliseconds(stored) is { } storedMs && AsUtcMilliseconds(sent) is { } sentMs && IsTime(stored) && IsTime(sent))
        {
            return storedMs == sentMs;
        }

        if (IsNumber(stored) && IsNumber(sent))
        {
            try
            {
                return LegacyNumeric.ToDecimal(stored, CultureInfo.InvariantCulture) == LegacyNumeric.ToDecimal(sent, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                return Convert.ToDouble(stored, CultureInfo.InvariantCulture).Equals(Convert.ToDouble(sent, CultureInfo.InvariantCulture));
            }
        }

        if (stored is string s1 && sent is string s2)
        {
            return string.Equals(s1, s2, StringComparison.Ordinal);
        }

        // An enum written as its name and stored as its key, or the reverse, compares by the key.
        if (sent is Enum e && IsNumber(stored))
        {
            return Convert.ToInt64(e, CultureInfo.InvariantCulture) == Convert.ToInt64(stored, CultureInfo.InvariantCulture);
        }

        return stored.Equals(sent);
    }

    private static bool IsTime(object value) => value is DateTime or DateTimeOffset;

    private static bool IsNumber(object value) => value is sbyte or byte or short or ushort or int or uint or long or ulong
        or float or double or decimal;

    internal static long? AsUtcMilliseconds(object? value) => value switch
    {
        DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime())
            .ToUnixTimeMilliseconds(),
        DateTimeOffset dto => dto.ToUnixTimeMilliseconds(),
        long ms => ms,
        _ => null
    };
}
