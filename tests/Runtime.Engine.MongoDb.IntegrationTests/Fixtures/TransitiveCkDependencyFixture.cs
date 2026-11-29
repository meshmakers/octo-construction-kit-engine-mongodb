using System.Collections.Concurrent;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

/// <summary>
///     AB#10065: the blueprint fixture plus <see cref="TransitiveTestCatalog" />, which publishes <c>ChainTop-1.0.0</c>, a
///     CK model that needs the Test model (<c>Test-[1.0,2.0)</c>, served by the embedded catalog). The blueprint
///     <c>TestChainBp-1.0.0</c> declares only ChainTop, so the Test model reaches a tenant only as a transitive dependency.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class TransitiveCkDependencyFixture : BlueprintServiceFixture
{
    public static readonly CkModelId ChainTop = new("ChainTop-1.0.0");

    public TransitiveCkDependencyFixture()
    {
        Catalog.Publish(ChainTop, "Test-[1.0,2.0)");
        Services.AddSingleton<ICatalog>(Catalog);
    }

    public TransitiveTestCatalog Catalog { get; } = new();
}

[CollectionDefinition(Name)]
public class TransitiveCkDependencyCollection : ICollectionFixture<TransitiveCkDependencyFixture>
{
    public const string Name = "TransitiveCkDependency";
}

/// <summary>
///     An in-memory catalog of CK models without types whose only content is their range-retaining dependencies.
/// </summary>
public sealed class TransitiveTestCatalog : ICatalog
{
    private readonly ConcurrentDictionary<CkModelId, string[]> _published = new();

    public int Order => -10;

    public string CatalogName => "TransitiveTestCatalog";

    public string Description => "CK models of the transitive dependency tests (AB#10065)";

    public bool CanWrite => false;

    public bool CanRead => true;

    public void Publish(CkModelId modelId, params string[] dependencyRanges) => _published[modelId] = dependencyRanges;

    public Task RefreshCatalogAsync(object? sourceIdentifier = null, bool forceRefresh = false) => Task.CompletedTask;

    public bool IsSupportingSourceIdentifier(object? sourceIdentifier = null) => true;

    public Task<ModelExistingResult> IsExistingAsync(CkModelIdVersionRange modelIdVersionRange,
        object? sourceIdentifier = null)
    {
        var best = _published.Keys
            .Where(id => string.Equals(id.Name, modelIdVersionRange.Name, StringComparison.OrdinalIgnoreCase) &&
                         modelIdVersionRange.ModelVersionRange.IsSatisfiedBy(id.Version))
            .OrderByDescending(id => id.Version)
            .FirstOrDefault();
        return Task.FromResult(new ModelExistingResult
        {
            Exists = best != null, ModelId = best, CatalogName = best != null ? CatalogName : null
        });
    }

    public Task<bool> IsExistingAsync(CkModelId modelId, object? sourceIdentifier = null) =>
        Task.FromResult(_published.ContainsKey(modelId));

    public Task<CkCompiledModelRoot> GetAsync(CkModelId modelId, OperationResult operationResult,
        object? sourceIdentifier = null, CancellationToken? cancellationToken = null)
    {
        if (!_published.TryGetValue(modelId, out var dependencyRanges))
        {
            throw new InvalidOperationException($"Model {modelId} is not in the test catalog.");
        }

        return Task.FromResult(new CkCompiledModelRoot
        {
            ModelId = modelId,
            Types = [],
            DependencyRanges = dependencyRanges.Select(r =>
            {
                var range = new CkModelIdVersionRange(r);
                return new CkModelDependencyDto
                {
                    Range = range, Floor = range.ModelVersionRange.MinVersion!.Value.ToString()
                };
            }).ToList()
        });
    }

    public Task PublishAsync(CkCompiledModelRoot ckCompiledModel, bool force = false, object? sourceIdentifier = null,
        CancellationToken? cancellationToken = null) => throw new NotSupportedException();

    public Task<CatalogUnpublishResult> UnpublishAsync(CkModelId modelId, string? reason = null,
        object? sourceIdentifier = null, CancellationToken? cancellationToken = null) =>
        throw new NotSupportedException();

    public async IAsyncEnumerable<CatalogResultItem> ListAsync(object? sourceIdentifier)
    {
        await Task.CompletedTask;
        foreach (var id in _published.Keys)
        {
            yield return new CatalogResultItem { ModelId = id, CatalogName = CatalogName };
        }
    }

    public async IAsyncEnumerable<CatalogResultItem> SearchAsync(string searchTerm, object? sourceIdentifier)
    {
        await foreach (var item in ListAsync(sourceIdentifier))
        {
            if (item.ModelId.Name.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
            {
                yield return item;
            }
        }
    }
}
