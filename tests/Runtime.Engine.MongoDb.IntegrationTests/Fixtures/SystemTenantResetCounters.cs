using System.Globalization;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     How often the fixtures of this test process bootstrapped a system tenant, restored one from its snapshot, and had
///     to fall back from the snapshot to a full re-create. Reported once at the end of the run (<see cref="RunHeartbeatFixture" />),
///     so the cost model of <see cref="SystemFixture" /> is measured on every run and not only once.
/// </summary>
internal static class SystemTenantResetCounters
{
    private static int _bootstraps;
    private static int _snapshotRestores;
    private static int _fallbacks;

    /// <summary>A full system tenant bootstrap: create, System CK model import (and the fixture's own imports).</summary>
    internal static int Bootstraps => Volatile.Read(ref _bootstraps);

    /// <summary>A reset served by <see cref="SystemTenantSnapshot.TryRestoreAsync" />.</summary>
    internal static int SnapshotRestores => Volatile.Read(ref _snapshotRestores);

    /// <summary>A reset the snapshot refused, served by a full re-create instead.</summary>
    internal static int Fallbacks => Volatile.Read(ref _fallbacks);

    internal static void CountBootstrap() => Interlocked.Increment(ref _bootstraps);

    internal static void CountSnapshotRestore() => Interlocked.Increment(ref _snapshotRestores);

    internal static void CountFallback() => Interlocked.Increment(ref _fallbacks);

    internal static string Describe() => string.Format(CultureInfo.InvariantCulture,
        "system tenant bootstraps {0}, snapshot restores {1}, snapshot fallbacks {2}", Bootstraps, SnapshotRestores,
        Fallbacks);
}
