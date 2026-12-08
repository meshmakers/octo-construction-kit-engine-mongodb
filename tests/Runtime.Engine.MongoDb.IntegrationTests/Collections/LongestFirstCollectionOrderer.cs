using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.CkModelImportGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestCollectionOrderer(typeof(LongestFirstCollectionOrderer))]

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

/// <summary>
///     Starts the longest collections first, then the rest in name order.
/// </summary>
/// <remarks>
///     Collections run in parallel on <c>maxParallelThreads</c> threads (<c>xunit.runner.json</c>), and a collection
///     starts when a thread is free. xUnit's default orderer is random, so a long collection could start after most of
///     the short ones, when only a few threads were still busy, and stretch the run by its whole length. Measured on a full
///     local run: the longest collection started after 138 s and ended last, at 570 s of a 598 s run. Starting the long
///     ones first lets the short ones fill the remaining threads. The list holds the collections that took more than about
///     150 s, longest first; a collection not in the list starts after them, in name order (stable from run to run).
///     Update the list when a collection grows past that or shrinks well below it.
/// </remarks>
public sealed class LongestFirstCollectionOrderer : ITestCollectionOrderer
{
    /// <summary>Collection names, longest measured collection first.</summary>
    internal static readonly string[] LongestFirst =
    [
        "CrateStagingCopy",
        BlueprintServiceCollection.Name,
        "RestoreSystemModel",
        ImportTestCkModelIndexCollection.Name,
        AutoIncrementCollection.Name,
        CkModelImportMigrationCollection.Name,
        CkModelImportGuardCollection.Name,
        AutoIncrementReleaseCollection.Name,
        TwoInstanceCollection.Name,
        "TenantNamespace",
        ImportTestCkModelCollection.Name
    ];

    public IReadOnlyCollection<TTestCollection> OrderTestCollections<TTestCollection>(
        IReadOnlyCollection<TTestCollection> testCollections)
        where TTestCollection : notnull, ITestCollection
    {
        return testCollections
            .OrderBy(c => Rank(c))
            .ThenBy(c => c.TestCollectionDisplayName, StringComparer.Ordinal)
            .ToList();
    }

    private static int Rank(ITestCollection collection)
    {
        var index = Array.IndexOf(LongestFirst, collection.TestCollectionDisplayName);
        return index < 0 ? LongestFirst.Length : index;
    }
}
