using Xunit;

using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;

/// <summary>
///     Shares one <see cref="ServiceManagedDescriptorFixture" /> across every test class that joins it. Its tests arm
///     and check the process-wide static service-managed import guard of the system tenant, which other collections
///     clear in parallel (<c>InvalidateTenantResolveImportGuards</c> of the same system tenant id, e.g.
///     <c>RuntimeReadGuardWiringTests</c>; AB#10586). xunit runs a collection with <c>DisableParallelization</c> after
///     all parallel collections and alone, so no other test clears the guard between the first and the second attempt.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class ServiceManagedDescriptorCollection : ICollectionFixture<ServiceManagedDescriptorFixture>
{
    public const string Name = "ServiceManagedDescriptor";
}
