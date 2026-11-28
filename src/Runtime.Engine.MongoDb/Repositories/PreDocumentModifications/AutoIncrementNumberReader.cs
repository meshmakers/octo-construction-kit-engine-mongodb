using System.Globalization;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.PreDocumentModifications;

/// <summary>
///     Reads the numbers of one <see cref="AutoIncrementNumberFormat" /> and one fiscal year back into their counter
///     value (<see cref="AutoIncrementNumberFormat.CreateReader" />). <see cref="Prefix" /> is the literal text every
///     such number starts with (the text before the counter, the fiscal year included), so a query can find the numbers
///     of one fiscal year through an index on the number attribute.
/// </summary>
public sealed class AutoIncrementNumberReader
{
    private readonly AutoIncrementNumberFormat _format;
    private readonly Regex _pattern;
    private readonly Regex? _anyYearPattern;

    internal AutoIncrementNumberReader(AutoIncrementNumberFormat format, int? fiscalYear, string prefix, Regex pattern,
        Regex? anyYearPattern)
    {
        _format = format;
        FiscalYear = fiscalYear;
        Prefix = prefix;
        _pattern = pattern;
        _anyYearPattern = anyYearPattern;
    }

    /// <summary>The text before the counter, e.g. <c>RE-2027-</c> for <c>RE-{yyyy}-{counter:D5}</c> and 2027.</summary>
    public string Prefix { get; }

    /// <summary>The fiscal year the reader reads the numbers of; null for a range without fiscal-year periods.</summary>
    public int? FiscalYear { get; }

    /// <summary>
    ///     The counter value of <paramref name="number" />, when it is a number this format writes for this fiscal year:
    ///     the text matches the format and formatting the value gives the same text again (so <c>RE-2027-007</c> is
    ///     not read for <c>{counter:D5}</c>, and <c>RE-2026-00007</c> not for 2027).
    /// </summary>
    public bool TryRead(string? number, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(number))
        {
            return false;
        }

        var match = _pattern.Match(number);
        if (!match.Success || !long.TryParse(match.Groups["c"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                out var parsed))
        {
            return false;
        }

        if (!string.Equals(TryFormat(parsed), number, StringComparison.Ordinal))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>
    ///     True when <paramref name="number" /> has the shape of this format for another fiscal year: the year it shows
    ///     (<c>{yyyy}</c>, else <c>{yy}</c>) is not the reader's. Such a number belongs to the report of its own fiscal
    ///     year, not to this one; a text with the reader's year that is not read is malformed, and so is a text whose
    ///     <c>{yyyy}</c> and <c>{yy}</c> show two different years. Always false for a format that does not show the
    ///     fiscal year.
    /// </summary>
    public bool BelongsToAnotherFiscalYear(string? number)
    {
        if (_anyYearPattern == null || FiscalYear == null || string.IsNullOrEmpty(number))
        {
            return false;
        }

        var match = _anyYearPattern.Match(number);
        if (!match.Success)
        {
            return false;
        }

        var year4 = match.Groups["y4"];
        var year2 = match.Groups["y2"];
        if (year4.Success)
        {
            var shown = int.Parse(year4.Value, NumberStyles.None, CultureInfo.InvariantCulture);
            // A number whose two year fields disagree (RE-00012-2028/27) is of no fiscal year: it is malformed.
            if (year2.Success && int.Parse(year2.Value, NumberStyles.None, CultureInfo.InvariantCulture) != shown % 100)
            {
                return false;
            }

            return shown != FiscalYear.Value;
        }

        return year2.Success &&
               int.Parse(year2.Value, NumberStyles.None, CultureInfo.InvariantCulture) != FiscalYear.Value % 100;
    }

    /// <summary>
    ///     True when the number the format writes for <paramref name="value" /> is read back into that value. False for
    ///     a legacy specifier that writes more than digits for the counter (e.g. <c>{0:N0}</c>, which writes
    ///     <c>1,234</c>): the gap report refuses such a format instead of reporting its numbers as irregular.
    /// </summary>
    public bool ReadsBack(long value) =>
        TryFormat(value) is { } number && TryRead(number, out var read) && read == value;

    private string? TryFormat(long value)
    {
        try
        {
            return _format.Format(value, FiscalYear);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
