using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.PreDocumentModifications;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests.AutoIncrement;

/// <summary>
///     The reader of the gap report without a database: a number is read back into its counter value only when it is a
///     text the format writes for that fiscal year, and the prefix is the literal text before the counter (the fiscal
///     year included), which the report uses as the anchored index range of the number attribute.
/// </summary>
public class AutoIncrementNumberReaderTests
{
    private static AutoIncrementNumberReader Reader(string? format, int? fiscalYear)
    {
        Assert.True(AutoIncrementNumberFormat.TryParse(format, out var parsed, out var error), error);
        return parsed.CreateReader(fiscalYear);
    }

    [Theory]
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-")]
    [InlineData("{yy}/{counter:D3}", 2027, "27/")]
    [InlineData("GS {counter:D2} ({yyyy})", 2026, "GS ")]
    [InlineData("INV-{0:D6}", null, "INV-")]
    [InlineData("{{x}}-{0:D4}", null, "{x}-")]
    [InlineData("{0:D4}-A", null, "")]
    [InlineData(null, null, "")]
    public void Prefix_IsTheTextBeforeTheCounter(string? format, int? fiscalYear, string expected)
    {
        Assert.Equal(expected, Reader(format, fiscalYear).Prefix);
    }

    [Theory]
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-00007", 7)]
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-123456", 123456)]
    [InlineData("{yy}/{counter:D3}", 2027, "27/009", 9)]
    [InlineData("GS {counter:D2} ({yyyy})", 2026, "GS 03 (2026)", 3)]
    [InlineData("INV-{0:D6}", null, "INV-000042", 42)]
    [InlineData("{{x}}-{0:D4}", null, "{x}-0042", 42)]
    [InlineData(null, null, "15", 15)]
    [InlineData(null, null, "0", 0)]
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-00012-2027", 12)]
    [InlineData("{counter}{counter}", null, "1212", 12)]
    [InlineData("{counter:D3}-{counter}", null, "012-12", 12)]
    [InlineData("{counter}{counter:D3}", null, "12012", 12)]
    [InlineData("{0}{0}", null, "1212", 12)]
    [InlineData("A{0:D3}B{0:D2}", null, "A007B07", 7)]
    [InlineData("{counter:D5}", null, "00000", 0)]
    public void TryRead_ReadsWhatTheFormatWrites(string? format, int? fiscalYear, string number, long expected)
    {
        var reader = Reader(format, fiscalYear);

        Assert.True(reader.TryRead(number, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2026-00007")] // another fiscal year
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-0007")] // other padding
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-000007")] // other padding
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "GS-2027-00007")] // another prefix
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2027-00007x")] // trailing text
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "")]
    [InlineData("INV-{0:D6}", null, "INV-42")]
    [InlineData(null, null, "007")]
    [InlineData(null, null, "-1")]
    [InlineData("{counter}{counter}", null, "1213")] // the counter differs between its places
    [InlineData("{counter:D3}-{counter}", null, "12-12")] // padding of the first place
    [InlineData("{0}{0}", null, "121")]
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-00012-2028")] // another fiscal year
    public void TryRead_RefusesWhatTheFormatDoesNotWrite(string? format, int? fiscalYear, string number)
    {
        Assert.False(Reader(format, fiscalYear).TryRead(number, out _));
    }

    /// <summary>
    ///     With the year after the counter the prefix does not hold the year: the report reads the numbers of every
    ///     fiscal year and must tell a number of another fiscal year (not its business) from a malformed one of its own.
    /// </summary>
    [Theory]
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-00012-2028", true)]
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-0012-2026", true)] // malformed, but of another fiscal year
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-00012-2027", false)]
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-0012-2027", false)] // malformed number of this fiscal year
    [InlineData("RE-{counter:D5}-{yyyy}", 2027, "RE-garbage", false)]
    [InlineData("{counter:D4}/{yy}", 2027, "0001/28", true)]
    [InlineData("{counter:D4}/{yy}", 2027, "0001/27", false)]
    [InlineData("RE-{yyyy}-{counter:D5}", 2027, "RE-2026-00001", true)]
    [InlineData("INV-{0:D6}", null, "INV-000042", false)]
    // Two year fields that disagree belong to no fiscal year: malformed, so irregular in this one.
    [InlineData("RE-{counter:D5}-{yyyy}/{yy}", 2027, "RE-00012-2028/27", false)]
    [InlineData("RE-{counter:D5}-{yyyy}/{yy}", 2027, "RE-00012-2028/28", true)]
    // A repeated counter locates the year: 20271202620271 is counter 20271 of 2026, not of 2027.
    [InlineData("{counter}{yyyy}{counter}", 2027, "20271202620271", true)]
    [InlineData("{counter}{yyyy}{counter}", 2027, "20271202720271", false)]
    [InlineData("{counter:D5}{yyyy}{counter}", 2027, "0012202612", true)] // wrong padding, unambiguous year
    public void BelongsToAnotherFiscalYear_ReadsOnlyTheYear(string format, int? fiscalYear, string number,
        bool expected)
    {
        Assert.Equal(expected, Reader(format, fiscalYear).BelongsToAnotherFiscalYear(number));
    }

    /// <summary>
    ///     A legacy specifier that writes more than digits (a group separator, hex) cannot be read back, so the gap
    ///     report refuses the format instead of reporting its numbers as irregular; digit-only formats read back.
    /// </summary>
    [Theory]
    [InlineData("INV-{0:N0}", 1_234_567, false)]
    [InlineData("INV-{0:X}", 1_234_567, false)]
    [InlineData("INV-{0:N0}", 12, true)]
    [InlineData("INV-{0:D6}", 1_234_567, true)]
    [InlineData("{counter}{counter}", 1_234_567, true)]
    [InlineData(null, 1_234_567, true)]
    public void ReadsBack_OnlyWhenTheCounterIsWrittenAsDigits(string? format, long value, bool expected)
    {
        Assert.Equal(expected, Reader(format, null).ReadsBack(value));
    }
}
