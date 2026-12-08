namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     How the memory-pressure stress tests put load on CrateDB. A breaker trips only when the statements of several
///     writers overlap; on a cold JVM or a busy machine writers that start one after the other serialise and nothing
///     trips. So every writer prepares its data first and all of them are released together, and rounds go on until a
///     round tripped the breaker or the round window is used up.
/// </summary>
internal static class StressRounds
{
    public sealed record RoundsResult(int Rounds, int Trips);

    /// <summary>
    ///     Runs <paramref name="prepare" /> for every worker, each on a thread-pool thread, and starts
    ///     <paramref name="work" /> of all workers only once every one of them prepared. The results come back in worker
    ///     order.
    /// </summary>
    public static async Task<TResult[]> ReleaseTogetherAsync<TPrepared, TResult>(int workers,
        Func<int, TPrepared> prepare, Func<int, TPrepared, Task<TResult>> work)
    {
        var prepared = new TPrepared[workers];
        await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Run(() => prepared[worker] = prepare(worker))));

        var startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workTasks = Enumerable.Range(0, workers).Select(async worker =>
        {
            await startSignal.Task;
            return await work(worker, prepared[worker]);
        }).ToArray();
        startSignal.SetResult();
        return await Task.WhenAll(workTasks);
    }

    /// <summary>
    ///     Runs at least <paramref name="minimumRounds" /> rounds and then more, one after the other, until the breaker
    ///     tripped (each round returns its trips) or <paramref name="window" /> has passed since the first round started.
    ///     No round beyond the minimum starts once <paramref name="ct" /> is cancelled.
    /// </summary>
    public static async Task<RoundsResult> RunUntilTrippedAsync(int minimumRounds, TimeSpan window,
        Func<int, CancellationToken, Task<int>> round, TimeProvider timeProvider, CancellationToken ct)
    {
        var startedAt = timeProvider.GetUtcNow();
        var trips = 0;
        var rounds = 0;
        while (rounds < minimumRounds || (trips == 0 && WindowOpen() && !ct.IsCancellationRequested))
        {
            trips += await round(rounds, ct);
            rounds++;
        }

        return new RoundsResult(rounds, trips);

        bool WindowOpen() => timeProvider.GetUtcNow() - startedAt < window;
    }
}
