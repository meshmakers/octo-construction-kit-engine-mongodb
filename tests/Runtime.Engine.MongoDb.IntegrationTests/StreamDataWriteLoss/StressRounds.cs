namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     How the memory-pressure stress tests put load on CrateDB. The archive tests set the breaker limit below one
///     shard request, so every request trips it on its own. Releasing the writers together is the secondary measure:
///     every writer prepares its data first, all of them start at once, and rounds go on until a round tripped the
///     breaker or the round window is used up, for limits above one request and for the warm-up.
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
    ///     Runs the rounds as the overload with a guard does, without the guard: only the trips, the window and the
    ///     token decide on further rounds.
    /// </summary>
    public static Task<RoundsResult> RunUntilTrippedAsync(int minimumRounds, TimeSpan window,
        Func<int, CancellationToken, Task<int>> round, TimeProvider timeProvider, CancellationToken ct)
        => RunUntilTrippedAsync(minimumRounds, window, round, _ => Task.FromResult(true), timeProvider, ct);

    /// <summary>
    ///     Runs at least <paramref name="minimumRounds" /> rounds and then more, one after the other, until the breaker
    ///     tripped (each round returns its trips) or <paramref name="window" /> has passed since the first round started.
    ///     No round beyond the minimum starts once <paramref name="ct" /> is cancelled or
    ///     <paramref name="mayStartAnotherRound" /> refuses, which the tests use to stop before CrateDB's heap runs full.
    /// </summary>
    public static async Task<RoundsResult> RunUntilTrippedAsync(int minimumRounds, TimeSpan window,
        Func<int, CancellationToken, Task<int>> round, Func<CancellationToken, Task<bool>> mayStartAnotherRound,
        TimeProvider timeProvider, CancellationToken ct)
    {
        var startedAt = timeProvider.GetUtcNow();
        var trips = 0;
        var rounds = 0;
        while (rounds < minimumRounds || await MayGoOnAsync())
        {
            trips += await round(rounds, ct);
            rounds++;
        }

        return new RoundsResult(rounds, trips);

        async Task<bool> MayGoOnAsync()
        {
            var windowOpen = timeProvider.GetUtcNow() - startedAt < window;
            return trips == 0 && windowOpen && !ct.IsCancellationRequested && await mayStartAnotherRound(ct);
        }
    }
}
