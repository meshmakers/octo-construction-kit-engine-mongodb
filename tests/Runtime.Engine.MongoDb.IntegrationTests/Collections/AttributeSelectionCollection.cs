using Xunit;

using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

/// <summary>
///     The attribute selection tests on entities with large attributes (AB#8902). An own
///     <see cref="ImportTestCkModelFixture" /> (own system database), so that their large test data and resets touch no
///     other collection, and without parallel collections, because one test lowers the process-wide static
///     <c>ReverseNavigationOptions.EdgeThreshold</c> to reach the reversed path of dense origins.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class AttributeSelectionCollection : ICollectionFixture<ImportTestCkModelFixture>
{
    public const string Name = "AttributeSelection";
}
