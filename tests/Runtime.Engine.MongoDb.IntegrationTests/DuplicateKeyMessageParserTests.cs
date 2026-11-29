using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;


using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>AB#7018: the text of an E11000 is the only place the driver puts the index name and the key.</summary>
public class DuplicateKeyMessageParserTests
{
    [Fact]
    public void Parse_PrimaryKeyViolation_ReturnsIndexNameAndKey()
    {
        var parsed = DuplicateKeyMessageParser.Parse(
            "E11000 duplicate key error collection: db.RtEntities index: _id_ dup key: { _id: ObjectId('66803ecf4aa85720dda96a97') }");

        Assert.Equal("_id_", parsed.IndexName);
        Assert.Equal("{ _id: ObjectId('66803ecf4aa85720dda96a97') }", parsed.DupKey);
    }

    [Fact]
    public void Parse_BusinessKeyViolation_ReturnsIndexNameAndKey()
    {
        var parsed = DuplicateKeyMessageParser.Parse(
            "E11000 duplicate key error collection: db.RtEntities index: ItemCode_1 dup key: { attributes.ItemCode: \"ITEM-0001\" }");

        Assert.Equal("ItemCode_1", parsed.IndexName);
        Assert.Equal("{ attributes.ItemCode: \"ITEM-0001\" }", parsed.DupKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something else failed")]
    public void Parse_NoDuplicateKeyText_ReturnsNothing(string? message)
    {
        var parsed = DuplicateKeyMessageParser.Parse(message);

        Assert.Null(parsed.IndexName);
        Assert.Null(parsed.DupKey);
    }

    [Fact]
    public void BuildKeyFilter_QuotesDottedFieldNames()
    {
        var filter = DuplicateKeyMessageParser.BuildKeyFilter<BsonDocument>("{ attributes.ItemCode: \"ITEM-0001\" }");

        Assert.NotNull(filter);
        var rendered = filter.Render(new RenderArgs<BsonDocument>(
            BsonSerializer.SerializerRegistry.GetSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry));
        Assert.Equal("ITEM-0001", rendered["attributes.ItemCode"].AsString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json at all")]
    public void BuildKeyFilter_UnreadableKey_ReturnsNull(string? dupKey)
    {
        Assert.Null(DuplicateKeyMessageParser.BuildKeyFilter<RtEntity>(dupKey));
    }

    [Theory]
    [InlineData("{ attributes.ItemCode: \"ITEM-0001\" }", true)]
    [InlineData("{ attributes.ItemCode: \"AAAAAAAAAA...\" }", false)]
    [InlineData(@"{ attributes.ItemCode: ""C:\temp\new"" }", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void KeyTextRoundTrips_OnlyForTextThatReadsBackToTheStoredValue(string? dupKey, bool expected)
    {
        Assert.Equal(expected, DuplicateKeyMessageParser.KeyTextRoundTrips(dupKey));
    }

    private static BsonDocument Render(FilterDefinition<BsonDocument> filter) =>
        filter.Render(new RenderArgs<BsonDocument>(
            BsonSerializer.SerializerRegistry.GetSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry));

    [Fact]
    public void FromWrittenDocument_TakesTheValuesAtTheIndexKey_AndNullForAMissingField()
    {
        var written = new BsonDocument
        {
            { "ckTypeId", "Model/Type" },
            { "attributes", new BsonDocument { { "path", @"C:\temp\new" }, { "long", new string('A', 200) } } }
        };
        var indexKey = new BsonDocument
        {
            { "attributes.path", 1 }, { "attributes.long", 1 }, { "attributes.missing", -1 }
        };

        var filter = DuplicateKeyBlockerFilter.FromWrittenDocument<BsonDocument>(written, indexKey);

        Assert.NotNull(filter);
        var rendered = Render(filter);
        Assert.Equal(@"C:\temp\new", rendered["attributes.path"].AsString);
        Assert.Equal(new string('A', 200), rendered["attributes.long"].AsString);
        Assert.True(rendered["attributes.missing"].IsBsonNull);
    }

    [Theory]
    [InlineData("{ }")]
    [InlineData("{ \"attributes.path\": \"text\" }")]
    [InlineData("{ \"attributes.tags\": 1 }")]
    public void FromWrittenDocument_NoEqualityKey_ReturnsNull(string indexKey)
    {
        var written = new BsonDocument("attributes",
            new BsonDocument { { "path", "x" }, { "tags", new BsonArray { "a", "b" } } });

        Assert.Null(DuplicateKeyBlockerFilter.FromWrittenDocument<BsonDocument>(written,
            BsonDocument.Parse(indexKey)));
    }

    [Fact]
    public void WithPartialFilter_CombinedWithAnotherStateCondition_LeavesTheCachedPartialFilterUnchanged()
    {
        // A partial filter with an rtState condition of another operator: the driver can merge a further rtState
        // condition into that sub-document when it renders the combined filter.
        var cachedPartialFilter = BsonDocument.Parse(
            "{ \"ckTypeId\": { \"$in\": [\"Model/Type\"] }, \"rtState\": { \"$ne\": 1 } }");
        var before = cachedPartialFilter.ToJson();
        var keyFilter = Builders<BsonDocument>.Filter.Eq("attributes.code", "ITEM-0001");

        var lookup = Builders<BsonDocument>.Filter.And(
            DuplicateKeyBlockerFilter.WithPartialFilter(keyFilter, cachedPartialFilter),
            Builders<BsonDocument>.Filter.In("rtState", new int?[] { null, 0 }));
        var rendered = Render(lookup);

        Assert.Equal(before, cachedPartialFilter.ToJson());
        Assert.Contains("attributes.code", rendered.ToJson());
    }
}
