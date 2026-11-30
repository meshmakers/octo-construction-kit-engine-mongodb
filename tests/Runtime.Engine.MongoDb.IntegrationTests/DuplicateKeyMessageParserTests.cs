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
    public void Parse_UniqueIndexWithCollation_ReturnsNothing()
    {
        // For an index with a collation the server writes the collation between the index name and the key, and
        // string values as collation keys. The parser does not read that form: no index is named and no lookup runs.
        var parsed = DuplicateKeyMessageParser.Parse(
            "E11000 duplicate key error collection: db.RtEntities index: ItemCode_ci " +
            "collation: { locale: \"de\", strength: 2 } dup key: { attributes.ItemCode: \"CollationKey(0x2d2f)\" }");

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
    public void CopyFor_TheActiveFirstQuery_LeavesTheFallbackQueryWithoutTheActiveCondition()
    {
        // A lookup filter with an rtState condition of another operator: the driver can merge the active condition
        // of the first query into that sub-document when it renders the combined filter.
        var lookup = BsonDocument.Parse(
            "{ \"attributes.code\": \"ITEM-0001\", \"ckTypeId\": { \"$in\": [\"Model/Type\"] }, " +
            "\"rtState\": { \"$ne\": 1 } }");
        var before = lookup.ToJson();

        Render(Builders<BsonDocument>.Filter.And(DuplicateKeyBlockerFilter.CopyFor<BsonDocument>(lookup),
            Builders<BsonDocument>.Filter.In("rtState", new int?[] { null, 0 })));
        var fallback = Render(DuplicateKeyBlockerFilter.CopyFor<BsonDocument>(lookup));

        Assert.Equal(before, lookup.ToJson());
        Assert.Equal(before, fallback.ToJson());
    }

    private const string IndexName = "ItemCode_1";
    private const string BlockerId = "66803ecf4aa85720dda96a97";

    [Theory]
    [InlineData(nameof(UniquePartialFilter.Unique), "Active")]
    [InlineData(nameof(UniquePartialFilter.Unique), "unknown")]
    [InlineData(nameof(UniquePartialFilter.UniqueNotDeleted), "Active")]
    [InlineData(nameof(UniquePartialFilter.UniqueNotDeleted), "Archived")]
    [InlineData(nameof(UniquePartialFilter.Foreign), "Archived")]
    public void Describe_BlockerFoundAndIndexKnown_NamesTheBlockingDocumentWithoutTheAdvice(string kind, string state)
    {
        var text = DuplicateKeyBlockerMessage.Describe(IndexName, Enum.Parse<UniquePartialFilter>(kind), BlockerId,
            state, true);

        Assert.Equal($"The blocking document '{BlockerId}' is in state {state}.", text);
    }

    [Fact]
    public void Describe_ArchivedBlockerOfAPlainUniqueIndex_AddsTheAdvice()
    {
        var text = DuplicateKeyBlockerMessage.Describe(IndexName, UniquePartialFilter.Unique, BlockerId, "Archived",
            true);

        Assert.Equal(
            $"The blocking document '{BlockerId}' is in state Archived. Index '{IndexName}' is a plain Unique " +
            "index: it also blocks values of archived (deleted) entities. Erase the archived entity (delete with " +
            "strategy Erase) or let the CK type declare the index as UniqueNotDeleted.", text);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Archived")]
    public void Describe_BlockerFoundAndIndexDefinitionUnknown_SaysTheDocumentHasTheValueWithoutTheAdvice(string state)
    {
        var text = DuplicateKeyBlockerMessage.Describe(IndexName, null, BlockerId, state, false);

        Assert.Equal($"Document '{BlockerId}' has this value and is in state {state}.", text);
    }

    [Theory]
    [InlineData(nameof(UniquePartialFilter.Unique))]
    [InlineData(nameof(UniquePartialFilter.UniqueNotDeleted))]
    public void Describe_NoneFoundWithAnExactKeyOfACkUniqueIndex_PointsAtAnUncommittedWrite(string kind)
    {
        var text = DuplicateKeyBlockerMessage.Describe(IndexName, Enum.Parse<UniquePartialFilter>(kind), null, null,
            true);

        Assert.Equal(
            "No committed document holds this value in the index: the conflicting entity is probably written " +
            "earlier in the same import or transaction, or by a concurrent write that is not visible yet.", text);
    }

    [Theory]
    [InlineData(nameof(UniquePartialFilter.Unique), false)]
    [InlineData(nameof(UniquePartialFilter.UniqueNotDeleted), false)]
    [InlineData(nameof(UniquePartialFilter.Foreign), true)]
    [InlineData(nameof(UniquePartialFilter.Foreign), false)]
    [InlineData(null, false)]
    public void Describe_NoneFoundOtherwise_SaysTheStateIsUnknown(string? kind, bool keyIsExact)
    {
        UniquePartialFilter? indexKind = kind == null ? null : Enum.Parse<UniquePartialFilter>(kind);

        var text = DuplicateKeyBlockerMessage.Describe(IndexName, indexKind, null, null, keyIsExact);

        Assert.Equal("The blocking document is in state unknown.", text);
    }
}
