using Xunit;

using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

// The test classes on the test CK model are spread over four collections. Each collection gets its own
// ImportTestCkModelFixture instance (its own system tenant), and the collections run in parallel: in one collection
// they ran one after another for most of the suite's wall clock, long after every other collection had finished.
// A collection costs one bootstrap of a few seconds; the resets between tests come from the fixture's snapshot.
// Spread by measured duration, so that no collection is much longer than the others; ExpectedRtVersionTests, the
// longest single class (a race repeated 50 times), has a collection of its own.
// TiebreakIndexUpgradeLockTests has a fifth collection that runs without parallel collections (a timing-dependent race).

/// <summary>
///     Shares one <see cref="ImportTestCkModelFixture" /> (with the test CK model already imported)
///     across every test class that joins it: write guards, change streams, binaries.
/// </summary>
[CollectionDefinition(Name)]
public class ImportTestCkModelCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "ImportTestCkModel";
}

/// <summary>
///     Its own <see cref="ImportTestCkModelFixture" /> for the query, paging and secret storage classes.
/// </summary>
[CollectionDefinition(Name)]
public class ImportTestCkModelQueryCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "ImportTestCkModelQuery";
}

/// <summary>
///     Its own <see cref="ImportTestCkModelFixture" /> for the index, record update and serialization classes.
/// </summary>
[CollectionDefinition(Name)]
public class ImportTestCkModelIndexCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "ImportTestCkModelIndex";
}

/// <summary>
///     Its own <see cref="ImportTestCkModelFixture" /> for <c>ExpectedRtVersionTests</c> alone, whose repeated race
///     is the longest class of the suite.
/// </summary>
[CollectionDefinition(Name)]
public class ExpectedRtVersionCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "ExpectedRtVersion";
}

/// <summary>
///     Its own <see cref="ImportTestCkModelFixture" /> for <c>TiebreakIndexUpgradeLockTests</c>, without parallel
///     collections next to it.
/// </summary>
/// <remarks>
///     The lock tests race a CK import against the index upgrade and observe the order of lock sections. Under full
///     parallelism (seven other collections busy on the same mongod) the timing shifts and
///     <c>ImportDuringUpgrade_GetsTheLockAfterTheCurrentCollection_AndTheUpgradeFinishesTheRest</c> failed now and
///     then (green alone); a known flaky test whose root cause is tracked separately. xUnit runs a collection with
///     <c>DisableParallelization</c> after all parallel collections have finished, alone; the class takes about one
///     minute, so the collection orderer cannot start it earlier.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public class TiebreakIndexUpgradeLockCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "TiebreakIndexUpgradeLock";
}
