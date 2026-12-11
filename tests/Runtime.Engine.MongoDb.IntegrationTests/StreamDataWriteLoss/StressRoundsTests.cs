using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     How the memory-pressure stress tests start their writers and decide how many rounds to run, without CrateDB:
///     every writer prepares its data before any of them starts writing, and rounds go on until the breaker tripped or
///     the round window is used up, never fewer than the minimum.
/// </summary>
public class StressRoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReleaseTogether_StartsNoWorkBeforeEveryWorkerPrepared()
    {
        const int workers = 8;
        var prepared = 0;

        var preparedSeenAtStart = await StressRounds.ReleaseTogetherAsync(workers,
            worker =>
            {
                if (worker == workers - 1)
                {
                    Thread.Sleep(300);
                }

                Interlocked.Increment(ref prepared);
                return worker;
            },
            (_, _) => Task.FromResult(Volatile.Read(ref prepared)));

        Assert.All(preparedSeenAtStart, seen => Assert.Equal(workers, seen));
    }

    [Fact]
    public async Task ReleaseTogether_ReturnsEachWorkersResultAtItsIndex()
    {
        var results = await StressRounds.ReleaseTogetherAsync(4, worker => worker * 10,
            (worker, preparedValue) => Task.FromResult($"{worker}:{preparedValue}"));

        Assert.Equal(["0:0", "1:10", "2:20", "3:30"], results);
    }

    [Fact]
    public async Task ReleaseTogether_StartsEveryWorkBeforeAnyOfThemEnds()
    {
        const int workers = 6;
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = StressRounds.ReleaseTogetherAsync(workers, worker => worker, async (_, _) =>
        {
            if (Interlocked.Increment(ref started) == workers)
            {
                allStarted.SetResult();
            }

            await allStarted.Task;
            return true;
        });

        var finished = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(workers, finished.Length);
    }

    [Fact]
    public async Task RunUntilTripped_RunsTheMinimumRounds_EvenWhenTheFirstRoundTripped()
    {
        var clock = new SteppingTimeProvider();

        var result = await StressRounds.RunUntilTrippedAsync(3, TimeSpan.FromMinutes(5),
            (round, _) => Task.FromResult(round == 0 ? 4 : 0), clock, Ct);

        Assert.Equal(3, result.Rounds);
        Assert.Equal(4, result.Trips);
    }

    [Fact]
    public async Task RunUntilTripped_GoesOnPastTheMinimum_UntilARoundTrips()
    {
        var clock = new SteppingTimeProvider();

        var result = await StressRounds.RunUntilTrippedAsync(3, TimeSpan.FromMinutes(5), (round, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            return Task.FromResult(round == 5 ? 2 : 0);
        }, clock, Ct);

        Assert.Equal(6, result.Rounds);
        Assert.Equal(2, result.Trips);
    }

    [Fact]
    public async Task RunUntilTripped_StopsWhenTheWindowIsUsedUp_WithoutATrip()
    {
        var clock = new SteppingTimeProvider();

        var result = await StressRounds.RunUntilTrippedAsync(3, TimeSpan.FromMinutes(2), (_, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(25));
            return Task.FromResult(0);
        }, clock, Ct);

        Assert.Equal(5, result.Rounds);
        Assert.Equal(0, result.Trips);
    }

    [Fact]
    public async Task RunUntilTripped_StartsNoRoundPastTheMinimum_OnceItsTokenIsCancelled()
    {
        var clock = new SteppingTimeProvider();
        using var cancellation = new CancellationTokenSource();

        var result = await StressRounds.RunUntilTrippedAsync(2, TimeSpan.FromMinutes(5), (round, _) =>
        {
            if (round == 2)
            {
                cancellation.Cancel();
            }

            return Task.FromResult(0);
        }, clock, cancellation.Token);

        Assert.Equal(3, result.Rounds);
        Assert.Equal(0, result.Trips);
    }

    [Fact]
    public async Task RunUntilTripped_StartsNoRoundPastTheMinimum_OnceTheGuardRefuses()
    {
        var clock = new SteppingTimeProvider();
        var guardCalls = 0;

        var result = await StressRounds.RunUntilTrippedAsync(2, TimeSpan.FromMinutes(5), (_, _) =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return Task.FromResult(0);
            },
            _ =>
            {
                guardCalls++;
                return Task.FromResult(guardCalls < 3);
            }, clock, Ct);

        Assert.Equal(4, result.Rounds);
        Assert.Equal(0, result.Trips);
    }

    [Fact]
    public async Task RunUntilTripped_DoesNotAskTheGuardWithinTheMinimum()
    {
        var clock = new SteppingTimeProvider();
        var guardCalls = 0;

        var result = await StressRounds.RunUntilTrippedAsync(3, TimeSpan.FromMinutes(5), (_, _) => Task.FromResult(1),
            _ =>
            {
                guardCalls++;
                return Task.FromResult(false);
            }, clock, Ct);

        Assert.Equal(3, result.Rounds);
        Assert.Equal(0, guardCalls);
    }

    private sealed class SteppingTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan step) => _now += step;
    }
}
