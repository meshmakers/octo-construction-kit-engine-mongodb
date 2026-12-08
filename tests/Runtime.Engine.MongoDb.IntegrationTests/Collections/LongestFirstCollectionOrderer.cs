using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.CkModelImportGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.InterfaceQuery;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RestoreSystemModel;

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
///     ones first lets the short ones fill the remaining threads. The list holds the collections that took about 60 s or
///     more, longest measured first; a collection not in the list starts after them, in name order (stable from run to
///     run). A collection of a minute or more left out of the list starts last and stretches the end of the run: measured,
///     three of them started between 484 s and 506 s and ended up to 90 s after every listed collection. Update the list
///     when a collection grows past that or shrinks well below it.
/// </remarks>
public sealed class LongestFirstCollectionOrderer : ITestCollectionOrderer
{
    /// <summary>Collection names, longest measured collection first.</summary>
    internal static readonly string[] LongestFirst =
    [
        "CrateStagingCopy",
        BlueprintServiceCollection.Name,
        AutoIncrementReleaseCollection.Name,
        CkModelImportMigrationCollection.Name,
        AutoIncrementCollection.Name,
        CkModelImportGuardCollection.Name,
        TwoInstanceCollection.Name,
        "TenantNamespace",
        ImportTestCkModelCollection.Name,
        ImportTestCkModelIndexCollection.Name,
        RestoreSystemModelCollection.Name,
        RestoreSystemModelStagedRestoreCollection.Name,
        SystemCollection.Name,
        InterfaceQueryCollection.Name,
        RestoreSystemModelClosureCollection.Name,
        DataPermissionCollection.Name,
        TenantNotificationCollection.Name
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
