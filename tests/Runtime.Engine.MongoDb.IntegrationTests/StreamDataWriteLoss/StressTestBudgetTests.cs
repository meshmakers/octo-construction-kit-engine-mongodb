using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     The budget of the memory-pressure stress tests, without CrateDB: a body that runs out of it fails loudly within a
///     bounded time, whether or not it honours its token, and a body that ends in time passes through unchanged.
/// </summary>
public class StressTestBudgetTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(200);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABodyThatIgnoresItsToken_FailsWithATimeout_AndTheCleanUpRuns()
    {
        var never = new TaskCompletionSource();
        var cleanups = 0;

        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => StressTestBudget.RunAsync("Hanging stress", Budget, Grace,
            _ => never.Task, () =>
            {
                cleanups++;
                return Task.FromResult("1 CrateDB statement(s) were still running and were killed: INSERT ...");
            }, Ct));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "the wait must end shortly after budget and grace");
        Assert.Equal(1, cleanups);
        Assert.Contains("Hanging stress did not finish within its budget", error.Message);
        Assert.Contains("still waiting and is abandoned", error.Message);
        Assert.Contains("INSERT ...", error.Message);
    }

    [Fact]
    public async Task ABodyThatHonoursItsToken_FailsWithATimeout_NotWithACancellation()
    {
        var cleanups = 0;

        var error = await Assert.ThrowsAsync<TimeoutException>(() => StressTestBudget.RunAsync("Cancellable stress", Budget,
            TimeSpan.FromSeconds(30), ct => Task.Delay(Timeout.InfiniteTimeSpan, ct), () =>
            {
                cleanups++;
                return Task.FromResult("No CrateDB statement was running.");
            }, Ct));

        Assert.Equal(1, cleanups);
        Assert.Contains("the body ended after its token was cancelled", error.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    [Fact]
    public async Task AFailingCleanUp_StillReportsTheTimeout()
    {
        var never = new TaskCompletionSource();

        var error = await Assert.ThrowsAsync<TimeoutException>(() => StressTestBudget.RunAsync("Hanging stress", Budget, Grace,
            _ => never.Task, () => Task.FromException<string>(new InvalidOperationException("CrateDB is gone")), Ct));

        Assert.Contains("clean-up failed: InvalidOperationException: CrateDB is gone", error.Message);
    }

    [Fact]
    public async Task ABodyThatEndsInTime_PassesThrough_WithoutCleanUp()
    {
        var cleanups = 0;

        await StressTestBudget.RunAsync("Quick stress", TimeSpan.FromSeconds(30), Grace, _ => Task.CompletedTask, () =>
        {
            cleanups++;
            return Task.FromResult(string.Empty);
        }, Ct);

        Assert.Equal(0, cleanups);
    }

    [Fact]
    public async Task TheCleanUp_RunsWithAFreshToken_AfterTheBudgetTokenWasCancelled()
    {
        using var budget = new CancellationTokenSource();
        await budget.CancelAsync();
        CancellationToken seen = default;

        await StressTestBudget.RunCleanupAsync(t =>
        {
            seen = t;
            return Task.CompletedTask;
        });

        Assert.True(budget.IsCancellationRequested);
        Assert.False(seen.IsCancellationRequested);
        Assert.True(seen.CanBeCanceled, "the clean-up token must be bounded");
    }

    [Fact]
    public async Task AHangingCleanUp_IsCutOffByItsOwnBound()
    {
        var started = DateTime.UtcNow;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StressTestBudget.RunCleanupAsync(t => Task.Delay(Timeout.InfiniteTimeSpan, t), TimeSpan.FromMilliseconds(200)));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ABodyThatFailsInTime_KeepsItsOwnError()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StressTestBudget.RunAsync("Failing stress",
            TimeSpan.FromSeconds(30), Grace, _ => throw new InvalidOperationException("rows lost"),
            () => Task.FromResult(string.Empty), Ct));

        Assert.Equal("rows lost", error.Message);
    }
}
