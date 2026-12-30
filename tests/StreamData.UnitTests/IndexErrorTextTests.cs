using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests;

/// <summary>
///     The error text of a failed index build leaves the engine without the entity value MongoDB names in it.
/// </summary>
public class IndexErrorTextTests
{
    private const string Secret = "Secret-4711";

    private const string DuplicateKey =
        "Command createIndexes failed: Index build failed: 6d2f: Collection t.RtEntity_M ( 1a ) :: caused by :: " +
        "E11000 duplicate key error collection: t.RtEntity_M index: MType_0 dup key: ";

    [Theory]
    [InlineData("{ attributes.name: \"Secret-4711\" }.")]
    [InlineData("{ ckTypeId: \"M/Type\", attributes.name: \"Secret-4711\" }")]
    [InlineData("{ attributes.first: \"a\", attributes.second: \"Secret-4711\", rtState: null }")]
    [InlineData("{ attributes.address: { ckRecordId: \"M/Address\", attributes: { street: \"Secret-4711\" } } }")]
    [InlineData("{ attributes.name: \"a\\\" } dup key: { x: \\\"Secret-4711\" }")]
    [InlineData("{ attributes.name: \"line 1\nSecret-4711\" }")]
    [InlineData("{ : \"Secret-4711\" }")]
    [InlineData("{ attributes.name: CollationKey(0x5365), x: \"Secret-4711")]
    [InlineData("Secret-4711")]
    public void DuplicateKeyError_EndsAtTheKey(string key)
    {
        var text = IndexErrorText.WithoutValues(DuplicateKey + key);

        Assert.Equal(DuplicateKey + IndexErrorText.Removed, text);
        Assert.DoesNotContain(Secret, text);
    }

    [Theory]
    [InlineData("Command createIndexes failed: language override unsupported: Secret-4711",
        "Command createIndexes failed: language override unsupported: (value removed)")]
    [InlineData("WiredTigerIndex::insert: key too large to index, failing 1040 { : \"Secret-4711\" }",
        "WiredTigerIndex::insert: key too large to index, failing 1040 (value removed)")]
    [InlineData("E11000 DUPLICATE KEY error DUP KEY: { a: \"Secret-4711\" }",
        "E11000 DUPLICATE KEY error DUP KEY: (value removed)")]
    [InlineData("{ a: \"Secret-4711\" } is refused", "(value removed)")]
    public void OtherErrorsWithAValue_EndAtTheValue(string error, string expected) =>
        Assert.Equal(expected, IndexErrorText.WithoutValues(error));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Command createIndexes failed: Index already exists with a different name: MType_0_id.")]
    public void TextWithoutAValue_IsUnchanged(string? error) =>
        Assert.Equal(error, IndexErrorText.WithoutValues(error));
}
