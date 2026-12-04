using System.Net;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9787: which errors <c>DatabaseCkModelRepository.RunInTransactionWithRetryAsync</c> retries. Only an error MongoDB
///     labelled retryable for a whole transaction counts, also when a repository collection wrapped it (build 67261: the
///     WriteConflict reached the import inside an <see cref="OperationFailedException" />). No database needed.
/// </summary>
public class RetryableTransactionErrorTests
{
    [Theory]
    [InlineData("TransientTransactionError")]
    [InlineData("UnknownTransactionCommitResult")]
    public void A_labelled_MongoDB_error_is_retryable(string label)
    {
        var error = CommandException(112, "WriteConflict", label);

        Assert.Same(error, DatabaseCkModelRepository.FindRetryableTransactionError(error));
    }

    [Fact]
    public void A_labelled_error_wrapped_by_a_repository_collection_is_found_in_the_inner_exception_chain()
    {
        var error = CommandException(112, "WriteConflict", "TransientTransactionError");
        var wrapped = new InvalidOperationException("outer", new WrappingException("insert failed", error));

        Assert.Same(error, DatabaseCkModelRepository.FindRetryableTransactionError(wrapped));
    }

    [Theory]
    [InlineData(388, "TransactionTooLargeForCache")]
    [InlineData(11000, "DuplicateKey")]
    [InlineData(112, "WriteConflict")]
    public void A_MongoDB_error_without_a_retry_label_is_not_retryable(int code, string codeName)
    {
        // The label decides, not the code: mongod labels a WriteConflict inside a transaction, a bare one is not retried.
        var error = CommandException(code, codeName, label: null);

        Assert.Null(DatabaseCkModelRepository.FindRetryableTransactionError(error));
        Assert.Null(DatabaseCkModelRepository.FindRetryableTransactionError(new WrappingException("wrapped", error)));
    }

    [Fact]
    public void An_error_that_is_not_from_MongoDB_is_not_retryable()
    {
        Assert.Null(DatabaseCkModelRepository.FindRetryableTransactionError(
            new InvalidOperationException("TransientTransactionError", new TimeoutException())));
    }

    private static MongoCommandException CommandException(int code, string codeName, string? label)
    {
        var connectionId = new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));
        var result = new BsonDocument { { "ok", 0 }, { "code", code }, { "codeName", codeName }, { "errmsg", "test" } };
        var exception = new MongoCommandException(connectionId, "test", new BsonDocument("insert", "c"), result);
        if (label != null)
        {
            exception.AddErrorLabel(label);
        }

        return exception;
    }

    private sealed class WrappingException(string message, Exception inner) : OperationFailedException(message, inner);
}
