using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     The database naming rules the reconcile walk checks before it opens a registry (AB#10583). Pure unit tests:
///     no MongoDB container.
/// </summary>
public class MongoDatabaseNameRulesTests
{
    [Theory]
    [InlineData("octosystem")]
    [InlineData("s16_ab10583e")]
    [InlineData("tenant-with-dash_and_underscore")]
    [InlineData("UPPER123")]
    [InlineData("ä")]
    public void AValidName_Passes(string name)
    {
        Assert.True(MongoDatabaseNameRules.TryValidate(name, out var reason));
        Assert.Null(reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnEmptyName_IsInvalid(string? name)
    {
        Assert.False(MongoDatabaseNameRules.TryValidate(name, out var reason));
        Assert.Equal("the name is empty", reason);
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    [InlineData('.')]
    [InlineData(' ')]
    [InlineData('"')]
    [InlineData('$')]
    [InlineData('*')]
    [InlineData('<')]
    [InlineData('>')]
    [InlineData(':')]
    [InlineData('|')]
    [InlineData('?')]
    public void ANameWithAForbiddenCharacter_IsInvalid(char forbidden)
    {
        Assert.False(MongoDatabaseNameRules.TryValidate($"abc{forbidden}x", out var reason));
        Assert.Equal($"the name contains the character '{forbidden}'", reason);
    }

    [Fact]
    public void ANameWithANul_IsInvalid()
    {
        Assert.False(MongoDatabaseNameRules.TryValidate("abc\0x", out var reason));
        Assert.Equal("the name contains a NUL character", reason);
    }

    [Fact]
    public void ANameWithAControlCharacter_IsInvalid()
    {
        Assert.False(MongoDatabaseNameRules.TryValidate("abc\tx", out var reason));
        Assert.Equal("the name contains the control character U+0009", reason);
    }

    [Fact]
    public void TheNameOfTheAbortIncident_IsInvalid()
    {
        // The shape the two *_WhenARegistryCannotBeRead tests plant: "<name>/x".
        Assert.False(MongoDatabaseNameRules.TryValidate("rfx_0123456789abcdef/x", out _));
    }

    [Fact]
    public void ANameOf63Bytes_Passes_And64Bytes_IsInvalid()
    {
        Assert.True(MongoDatabaseNameRules.TryValidate(new string('a', 63), out _));

        Assert.False(MongoDatabaseNameRules.TryValidate(new string('a', 64), out var reason));
        Assert.Equal("the name is 64 bytes long, at most 63 are allowed", reason);
    }

    [Fact]
    public void TheLimitCountsBytes_NotCharacters()
    {
        // 'ä' is 2 bytes in UTF-8: 31 of them (62 bytes) plus one ASCII letter is 63 bytes; 32 of them is 64 bytes
        // in 32 characters.
        Assert.True(MongoDatabaseNameRules.TryValidate(new string('ä', 31) + "a", out _));

        Assert.False(MongoDatabaseNameRules.TryValidate(new string('ä', 32), out var reason));
        Assert.Equal("the name is 64 bytes long, at most 63 are allowed", reason);
    }

    [Theory]
    [InlineData("octosystem")]
    [InlineData("s6_tenant")]
    [InlineData("s16_ab10583e")]
    [InlineData("prod1_customer-a")]
    [InlineData("abc/x")]
    [InlineData("abc.x")]
    [InlineData("abc x")]
    [InlineData("abc\0x")]
    [InlineData("abc\tx")]
    [InlineData("ä")]
    public void TenantCreation_AcceptsExactlyWhatItAcceptedBefore(string name)
    {
        // Tenant creation now uses these rules instead of its own copy. It always received a non-empty name (the
        // argument check runs first), so the only addition, "empty", never reaches it there. For every other name the
        // outcome must equal the rule tenant creation had before (AB#4762 copy), prefixed names and the byte limit
        // on the full name included.
        Assert.Equal(OldTenantCreationRuleAccepts(name), MongoDatabaseNameRules.TryValidate(name, out _));
        foreach (var length in new[] { 62, 63, 64 })
        {
            var prefixed = "s16_" + new string('a', length - 4);
            Assert.Equal(OldTenantCreationRuleAccepts(prefixed), MongoDatabaseNameRules.TryValidate(prefixed, out _));
        }
    }

    private static bool OldTenantCreationRuleAccepts(string normalizedDatabaseName)
    {
        char[] oldInvalid = ['/', '\\', '.', ' ', '"', '$', '*', '<', '>', ':', '|', '?'];
        var byteLength = System.Text.Encoding.UTF8.GetByteCount(normalizedDatabaseName);
        return !(byteLength > 63 || normalizedDatabaseName.Any(c => oldInvalid.Contains(c) || char.IsControl(c)));
    }

    [Fact]
    public void TheForbiddenCharacters_AreExactlyMongoDbsSetPlusNul()
    {
        Assert.Equal("/\\. \"$*<>:|?\0", new string(MongoDatabaseNameRules.InvalidCharacters));
    }
}
