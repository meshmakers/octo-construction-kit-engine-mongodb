using System.Globalization;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     The wall-clock budget of one memory-pressure stress test. Under a tight query breaker a CrateDB statement can
///     stay in <c>sys.jobs</c> long after its client gave up, and a test that waits for it hangs the pipeline instead of
///     failing. The budget ends such a test with a <see cref="TimeoutException" /> that names what ran out and which
///     CrateDB statements were still running.
/// </summary>
/// <remarks>
///     Two mechanisms, because the hanging call may or may not honour cancellation: the token handed to the body is
///     cancelled when the budget runs out (statements that honour it end with <see cref="OperationCanceledException" />),
///     and the wait for the body ends a short grace later in any case, even while a call ignores the token. The body
///     task is then abandoned; <c>onTimeout</c> cleans up (kills the remaining CrateDB jobs, resets the breaker) so the
///     next test of the collection starts on a quiet CrateDB.
/// </remarks>
internal static class StressTestBudget
{
    /// <summary>
    ///     Default budget per stress test: several times the three minutes a rollup stress test takes on a loaded
    ///     developer machine. <c>OCTO_TEST_CRATE_STRESS_BUDGET</c> (a <see cref="TimeSpan" />, e.g. <c>00:30:00</c>)
    ///     overrides it.
    /// </summary>
    public static readonly TimeSpan Default =
        Environment.GetEnvironmentVariable("OCTO_TEST_CRATE_STRESS_BUDGET") is { Length: > 0 } value
            ? TimeSpan.Parse(value, CultureInfo.InvariantCulture)
            : TimeSpan.FromMinutes(15);

    /// <summary>How long the wait goes on after the token was cancelled, for a body that honours it to unwind.</summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(30);

    /// <summary>The longest the clean-up after an exceeded budget may take before the failure is reported anyway.</summary>
    internal static readonly TimeSpan CleanupBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     Runs a clean-up step of a stress test (dropping its tables) with a token of its own, bounded by
    ///     <see cref="CleanupBudget" />, never with the test's budget token: when the budget ran out that token is
    ///     cancelled, and a clean-up running with it would drop nothing and leave the tables' heap use to the next test.
    /// </summary>
    public static Task RunCleanupAsync(Func<CancellationToken, Task> cleanup) => RunCleanupAsync(cleanup, CleanupBudget);

    internal static async Task RunCleanupAsync(Func<CancellationToken, Task> cleanup, TimeSpan bound)
    {
        using var cts = new CancellationTokenSource(bound);
        await cleanup(cts.Token);
    }

    /// <summary>
    ///     Runs <paramref name="body" /> within the <see cref="Default" /> budget. A body that finishes in time, fails or skips
    ///     is passed through unchanged. A body that runs out of the budget fails the test with a
    ///     <see cref="TimeoutException" /> after <paramref name="onTimeout" /> ran; the text it returns (the statements
    ///     it found still running) goes into the message.
    /// </summary>
    public static Task RunAsync(string what, Func<CancellationToken, Task> body, Func<Task<string>> onTimeout,
        CancellationToken testToken)
        => RunAsync(what, Default, CancelGrace, body, onTimeout, testToken);

    internal static async Task RunAsync(string what, TimeSpan budget, TimeSpan cancelGrace,
        Func<CancellationToken, Task> body, Func<Task<string>> onTimeout, CancellationToken testToken)
    {
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        budgetCts.CancelAfter(budget);
        var work = Task.Run(() => body(budgetCts.Token), CancellationToken.None);
        try
        {
            await work.WaitAsync(budget + cancelGrace, testToken);
        }
        catch (Exception ex) when (budgetCts.IsCancellationRequested && !testToken.IsCancellationRequested)
        {
            // The budget ran out: the wait timed out, or the body ended (in whatever way) after its token was
            // cancelled. Either way the test did not finish in time, which is the failure to report.
            string cleanup;
            try
            {
                cleanup = await onTimeout().WaitAsync(CleanupBudget, CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                cleanup = $"clean-up failed: {cleanupError.GetType().Name}: {cleanupError.Message}";
            }

            throw new TimeoutException(
                $"{what} did not finish within its budget of {budget} (OCTO_TEST_CRATE_STRESS_BUDGET); " +
                $"{(work.IsCompleted ? "the body ended after its token was cancelled" : "the body was still waiting and is abandoned")}. " +
                $"{cleanup}", ex);
        }
    }
}
