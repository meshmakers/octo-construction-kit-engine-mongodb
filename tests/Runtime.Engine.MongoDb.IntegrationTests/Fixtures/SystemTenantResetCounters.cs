using System.Diagnostics;
using System.Globalization;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     How often the fixtures of this test process bootstrapped a system tenant, restored one from its snapshot, and had
///     to fall back from the snapshot to a full re-create, and what the snapshot restores cost per phase. Reported once
///     at the end of the run (<see cref="RunHeartbeatFixture" />), so the cost model of <see cref="SystemFixture" /> is
///     measured on every run and not only once.
/// </summary>
internal static class SystemTenantResetCounters
{
    private static readonly Lock PhaseLock = new();
    private static int _bootstraps;
    private static int _snapshotRestores;
    private static int _fallbacks;
    private static RestorePhases _phases;

    /// <summary>A full system tenant bootstrap: create, System CK model import (and the fixture's own imports).</summary>
    internal static int Bootstraps => Volatile.Read(ref _bootstraps);

    /// <summary>A reset served by <see cref="SystemTenantSnapshot.TryRestoreAsync" />.</summary>
    internal static int SnapshotRestores => Volatile.Read(ref _snapshotRestores);

    /// <summary>A reset the snapshot refused, served by a full re-create instead.</summary>
    internal static int Fallbacks => Volatile.Read(ref _fallbacks);

    internal static void CountBootstrap() => Interlocked.Increment(ref _bootstraps);

    internal static void CountSnapshotRestore() => Interlocked.Increment(ref _snapshotRestores);

    internal static void CountFallback() => Interlocked.Increment(ref _fallbacks);

    /// <summary>Adds the phase costs of one <see cref="SystemTenantSnapshot.TryRestoreAsync" /> call, refused or not.</summary>
    internal static void AddRestorePhases(RestorePhases phases)
    {
        lock (PhaseLock)
        {
            _phases += phases;
        }
    }

    internal static string Describe()
    {
        RestorePhases phases;
        lock (PhaseLock)
        {
            phases = _phases;
        }

        var text = string.Format(CultureInfo.InvariantCulture,
            "system tenant bootstraps {0}, snapshot restores {1}, snapshot fallbacks {2}", Bootstraps, SnapshotRestores,
            Fallbacks);
        return phases.Calls == 0 ? text : text + "; " + phases.Describe();
    }

    /// <summary>
    ///     The cost of snapshot restores split by phase: the pre-restore check (collection listing and type-exact
    ///     checksum), the index comparison, the writes, and the post-restore verification, with the documents the two
    ///     checksums read.
    /// </summary>
    internal readonly record struct RestorePhases(
        int Calls,
        long PreCheckTicks,
        long PreCheckDocuments,
        long IndexScanTicks,
        long ActTicks,
        long VerifyTicks,
        long VerifyDocuments,
        long VerifiedCollections,
        long TouchedCollections)
    {
        public static RestorePhases operator +(RestorePhases a, RestorePhases b) => new(
            a.Calls + b.Calls,
            a.PreCheckTicks + b.PreCheckTicks,
            a.PreCheckDocuments + b.PreCheckDocuments,
            a.IndexScanTicks + b.IndexScanTicks,
            a.ActTicks + b.ActTicks,
            a.VerifyTicks + b.VerifyTicks,
            a.VerifyDocuments + b.VerifyDocuments,
            a.VerifiedCollections + b.VerifiedCollections,
            a.TouchedCollections + b.TouchedCollections);

        internal string Describe()
        {
            var calls = (double)Calls;
            static double Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
            double PerCall(double value) => value / calls;
            return string.Format(CultureInfo.InvariantCulture,
                "restore phases over {0} calls (total s / per call ms): pre-check {1:F1} / {2:F1} ({3:F0} documents per call), "
                + "index scan {4:F1} / {5:F1}, act {6:F1} / {7:F1}, verify {8:F1} / {9:F1} ({10:F0} documents and {11:F1} "
                + "collections per call), touched collections per call {12:F1}",
                Calls,
                Ms(PreCheckTicks) / 1000, PerCall(Ms(PreCheckTicks)), PerCall(PreCheckDocuments),
                Ms(IndexScanTicks) / 1000, PerCall(Ms(IndexScanTicks)),
                Ms(ActTicks) / 1000, PerCall(Ms(ActTicks)),
                Ms(VerifyTicks) / 1000, PerCall(Ms(VerifyTicks)), PerCall(VerifyDocuments), PerCall(VerifiedCollections),
                PerCall(TouchedCollections));
        }
    }
}
