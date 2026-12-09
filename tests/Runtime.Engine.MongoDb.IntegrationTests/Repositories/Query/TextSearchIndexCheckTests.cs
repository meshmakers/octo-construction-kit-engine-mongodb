using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Query;

using System.Net;

using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     The text-index check of a runtime-entity text search: which index is a text index, and the warning about a
///     missing one only once per tenant and CK type. In the collection of the integration tests that forget the
///     warnings, so that they never run at the same time.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class TextSearchIndexCheckTests
{
    [Fact]
    public void HasTextIndex_FindsTheTextIndexAmongOthers()
    {
        var idIndex = new BsonDocument { { "name", "_id_" }, { "key", new BsonDocument("_id", 1) } };
        var ascendingIndex = new BsonDocument
            { { "name", "name_1" }, { "key", new BsonDocument("attributes.name", 1) } };
        var textIndex = new BsonDocument
        {
            { "name", "text" },
            { "key", new BsonDocument { { "_fts", "text" }, { "_ftsx", 1 } } }
        };

        Assert.True(TextSearchIndexCheck.HasTextIndex([idIndex, textIndex]));
        Assert.False(TextSearchIndexCheck.HasTextIndex([idIndex, ascendingIndex]));
        Assert.False(TextSearchIndexCheck.HasTextIndex([]));
    }

    [Fact]
    public void GetTextIndexState_PresentMissingOrUnknown()
    {
        var textIndex = new BsonDocument
        {
            { "name", "text" },
            { "key", new BsonDocument { { "_fts", "text" }, { "_ftsx", 1 } } }
        };
        var idIndex = new BsonDocument { { "name", "_id_" }, { "key", new BsonDocument("_id", 1) } };

        Assert.Equal(TextIndexState.Present, TextSearchIndexCheck.GetTextIndexState([idIndex, textIndex]));
        Assert.Equal(TextIndexState.Missing, TextSearchIndexCheck.GetTextIndexState([idIndex]));
        Assert.Equal(TextIndexState.Unknown, TextSearchIndexCheck.GetTextIndexState(null));
    }

    [Theory]
    [InlineData(27, "IndexNotFound", "text index required for $text query", true)]
    [InlineData(27, "", "text index required for $text query", true)]
    [InlineData(0, "IndexNotFound", "text index required for $text query", true)]
    [InlineData(27, "IndexNotFound", "index not found with name [name_1]", false)]
    [InlineData(2, "BadValue", "text index required for $text query", false)]
    public void IsMissingTextIndex_NeedsIndexNotFoundAndATextIndexMessage(int code, string codeName,
        string errorMessage, bool expected)
    {
        var reply = new BsonDocument
        {
            { "ok", 0 }, { "code", code }, { "codeName", codeName }, { "errmsg", errorMessage }
        };
        var connectionId = new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));
        var exception = new MongoCommandException(connectionId, errorMessage, new BsonDocument("aggregate", 1), reply);

        Assert.Equal(expected, TextSearchIndexCheck.IsMissingTextIndex(exception));
    }

    [Fact]
    public void ShouldWarn_OncePerTenantAndCkType()
    {
        var tenantId = "warn-" + Guid.NewGuid().ToString("N");
        var otherTenantId = "warn-" + Guid.NewGuid().ToString("N");

        var firstWarnings = Enumerable.Range(0, 3)
            .Select(_ => TextSearchIndexCheck.ShouldWarn(tenantId, "Test/Continent"))
            .ToList();

        Assert.Equal([true, false, false], firstWarnings);
        Assert.True(TextSearchIndexCheck.ShouldWarn(tenantId, "Test/Country"));
        Assert.True(TextSearchIndexCheck.ShouldWarn(otherTenantId, "Test/Continent"));
    }
}
