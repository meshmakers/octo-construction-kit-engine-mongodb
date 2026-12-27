using System.Globalization;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Client;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests;

// AB#9580: .NET 11 converts a double to decimal exactly, so a stored 0.1m no longer equalled the double 0.1 sent from
// it and a retried row looked like a different row. The comparison converts through LegacyNumeric.
public class ConflictOutcomeDecimalDoubleTests
{
    [Theory]
    [InlineData("1.23")]
    [InlineData("0.1")]
    [InlineData("2.675")]
    public void AStoredDecimal_EqualsTheDoubleSentFromIt(string text)
    {
        var stored = decimal.Parse(text, CultureInfo.InvariantCulture);
        var sent = double.Parse(text, CultureInfo.InvariantCulture);

        Assert.True(ConflictOutcome.ValuesEqual(stored, sent));
        Assert.True(ConflictOutcome.ValuesEqual(sent, stored));
        Assert.False(ConflictOutcome.ValuesEqual(stored, sent + 0.5));
    }
}
