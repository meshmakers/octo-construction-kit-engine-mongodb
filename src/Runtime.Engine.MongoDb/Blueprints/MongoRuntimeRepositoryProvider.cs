using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Blueprints;

/// <summary>
/// MongoDB implementation of <see cref="IRuntimeRepositoryProvider"/> that retrieves
/// runtime repositories for tenants using the system context.
/// </summary>
/// <remarks>
/// This implementation uses the existing <see cref="ISystemContext"/> infrastructure
/// to retrieve tenant repositories, leveraging the built-in caching mechanisms
/// and multi-tenant architecture.
/// </remarks>
public class MongoRuntimeRepositoryProvider : IRuntimeRepositoryProvider
{
    private readonly ISystemContext _systemContext;
    private readonly ILogger<MongoRuntimeRepositoryProvider> _logger;
    private readonly IReadOnlyCollection<IServiceManagedCkModelDescriptor> _serviceManagedDescriptors;
    private readonly ICatalogService? _catalogService;

    /// <summary>
    /// The stream-data CK model is installed by EnableStreamData only (AB#7991); it is never installed as a transitive
    /// dependency (AB#10065).
    /// </summary>
    internal const string StreamDataModelName = "System.StreamData";

    /// <summary>
    /// Upper bound of the transitive dependency walk (AB#10065). Real CK chains are a handful deep; the bound only stops a
    /// broken catalog from recursing without end.
    /// </summary>
    internal const int MaxTransitiveDepth = 16;

    /// <summary>
    /// Creates a new instance of <see cref="MongoRuntimeRepositoryProvider"/>
    /// </summary>
    /// <param name="systemContext">The system context for accessing tenant repositories</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="serviceManagedDescriptors">
    /// Host-registered service-managed CK model descriptors. Empty for hosts that ship none.
    /// </param>
    /// <param name="catalogService">
    /// The CK model catalogs, used to resolve and install missing transitive CK model dependencies before a model
    /// (AB#10065). Without it only the requested model is installed (the behaviour before AB#10065).
    /// </param>
    public MongoRuntimeRepositoryProvider(
        ISystemContext systemContext,
        ILogger<MongoRuntimeRepositoryProvider> logger,
        IEnumerable<IServiceManagedCkModelDescriptor> serviceManagedDescriptors,
        ICatalogService? catalogService = null)
    {
        _systemContext = systemContext;
        _logger = logger;
        _serviceManagedDescriptors = serviceManagedDescriptors.ToList();
        _catalogService = catalogService;
    }

    /// <inheritdoc />
    public async Task<IRuntimeRepository?> GetRepositoryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        try
        {
            // The engine maintenance services (CK model migrations, blueprints, secret maintenance) also reach the
            // copies of synced master data, so they get the maintenance repository (SyncOriginWriteRules).
            var tenantContext = await _systemContext.TryFindTenantContextAsync(tenantId);
            var repository = tenantContext is TenantContext concrete
                ? concrete.GetMaintenanceTenantRepository()
                : tenantContext?.GetTenantRepository();

            if (repository == null)
            {
                _logger.LogDebug("No repository found for tenant {TenantId}", tenantId);
            }

            return repository;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving repository for tenant {TenantId}", tenantId);
            return null;
        }
    }

    /// <inheritdoc />
    public bool IsRepositoryAvailable(string tenantId)
    {
        // We need to check synchronously, so we try to find the tenant context first
        // This is a quick check that doesn't require async database operations
        try
        {
            var task = _systemContext.TryFindTenantContextAsync(tenantId);
            task.Wait();
            return task.Result != null;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task EnsureCkModelInstalledAsync(
        string tenantId,
        CkModelId modelId,
        OperationResult operationResult,
        CancellationToken cancellationToken = default)
    {
        var tenantContext = await _systemContext.TryFindTenantContextAsync(tenantId);
        if (tenantContext == null)
        {
            _logger.LogError(
                "Cannot install CK model {ModelId}: no tenant context found for tenant {TenantId}",
                modelId, tenantId);
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error, null, 24,
                $"Tenant '{tenantId}' not found; cannot install CK model '{modelId}'"));
            return;
        }

        await EnsureCkModelInstalledCoreAsync(tenantContext, tenantId, modelId, null, operationResult,
                new HashSet<string>(StringComparer.Ordinal), 0, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <param name="requirement">
    /// AB#10065: for a transitive dependency the range the needing model asks for; the descriptor redirect below then
    /// applies only when the descriptor version satisfies it. <c>null</c> for a model the blueprint declares.
    /// </param>
    private async Task EnsureCkModelInstalledCoreAsync(
        ITenantContext tenantContext,
        string tenantId,
        CkModelId modelId,
        CkModelIdVersionRange? requirement,
        OperationResult operationResult,
        HashSet<string> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        visited.Add(modelId.Name);

        // Service-managed CK models (e.g. System.UI) are owned by an IServiceManagedCkModelDescriptor,
        // NOT by the blueprint's ckModelDependencies floor. The blueprint engine passes the range's
        // LOWER BOUND as modelId (e.g. "System.UI-2.2.0" for "[2.2.0,3.0)"), but that exact version is
        // often no longer published/embedded — only the descriptor's current embedded version is
        // (AB#4294). Redirect the install target to the descriptor version so the floor stays a pure
        // satisfiability floor; keep the requested version if the descriptor is (unexpectedly) older, so
        // this never downgrades below what the blueprint asked for.
        var descriptor = _serviceManagedDescriptors.FirstOrDefault(d =>
            string.Equals(d.CkModelId.Name, modelId.Name, StringComparison.Ordinal));
        if (descriptor != null && descriptor.CkModelId.Version.CompareTo(modelId.Version) >= 0
            && (requirement == null || requirement.ModelVersionRange.IsSatisfiedBy(descriptor.CkModelId.Version)))
        {
            if (descriptor.CkModelId.Version.CompareTo(modelId.Version) != 0)
            {
                _logger.LogDebug(
                    "Redirecting service-managed CK model install for tenant '{TenantId}' from blueprint floor '{RequestedModelId}' to descriptor version '{DescriptorModelId}'",
                    tenantId, modelId, descriptor.CkModelId);
            }

            modelId = descriptor.CkModelId;
        }

        // Pre-check by model name + version. Two scenarios this guards against:
        //
        // 1. **Silent downgrade**: the blueprint engine passes the LOWER BOUND of a
        //    version range as modelId (e.g. "System-2.0.0" for the range
        //    "System-[2.0,3.0)"). ImportCkModelAsync's IsExistingAsync gate uses
        //    EXACT-id match — so when a higher satisfying version (e.g. "System-2.2.0")
        //    is installed, the exact-id check misses, and ImportCkModelAsync proceeds
        //    to import the lower bound. That import calls InsertModelWithImportingState
        //    which deletes every CkModel row sharing the model name, including the
        //    higher version — a silent DOWNGRADE that wipes the actually-installed
        //    schema. Skip the import whenever a satisfying-or-higher version is
        //    already present.
        //
        // 2. **Missed additive upgrade**: when the installed version is STRICTLY OLDER
        //    than the requested one (e.g. installed 3.20.0, requested 3.21.0) the
        //    schema must be re-imported — UpgradeModelsAsync only runs data migrations
        //    and is a no-op when no migration script bridges the gap, so without this
        //    fall-through the CkModel collection stays at the older version and any
        //    seed-data dependency on the new version fails ValidateCkModels with
        //    "No models satisfying '<name>-<new-version>' found in tenant". Skipping
        //    by name alone (the previous behaviour) silently swallowed every
        //    additive-only CK bump and broke startup on the first tenant that already
        //    had a prior version installed.
        //
        // The post-import verification block below still runs by-name (see comment
        // there) to cover the case where the import path was taken and partially
        // failed.
        var repository = tenantContext.GetTenantRepository();
        var session = await repository.GetSessionAsync().ConfigureAwait(false);
        var installedModels = await repository.GetCkModelsAsync(session, null, RtEntityQueryOptions.Create())
            .ConfigureAwait(false);
        var satisfyingInstalled = installedModels.Items.Any(m =>
            m.ModelState == ModelState.Available
            && m.Id.Name == modelId.Name
            && m.Id.Version.CompareTo(modelId.Version) >= 0);
        if (satisfyingInstalled)
        {
            _logger.LogDebug(
                "CK model '{ModelName}' already installed for tenant '{TenantId}' at a satisfying-or-higher version (requested {ModelId}); skipping import",
                modelId.Name, tenantId, modelId);
            return;
        }

        // AB#10065: ImportCkModelAsync skips a model whose CK dependencies are missing. A blueprint declares only its
        // direct dependencies, so a dependency of a dependency (System.Communication for System.Ai) reached a tenant
        // only when another service installed it - after the commit of a one-call create, too late. Install the
        // missing ones first, in dependency order. A dependency the tenant already has in any version is left alone.
        await InstallMissingTransitiveDependenciesAsync(tenantContext, tenantId, modelId, installedModels.Items.ToList(),
                operationResult, visited, depth, cancellationToken)
            .ConfigureAwait(false);
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            return;
        }

        // ImportCkModelAsync is idempotent: it short-circuits when the exact model id is
        // already present (only retries pending migrations), otherwise it fetches the
        // compiled model from a catalog, writes the schema, runs migrations, and unloads
        // the in-memory CK cache so the next access reloads it.
        await tenantContext.ImportCkModelAsync(modelId, operationResult);

        // The CkModelId overload of ImportCkModelAsync swallows ModelValidationException
        // (missing dependencies) without surfacing an error — intentional for the
        // parallel-startup auto-import path, but it breaks the "Ensure" contract that
        // blueprint application relies on. Verify by name (not exact CkModelId): the
        // blueprint engine passes a representative CkModelId derived from a version
        // range (typically the lower bound, e.g. "System-2.0.0"), but the catalog
        // resolves the range to whatever satisfying version is actually available
        // (e.g. "System-2.2.0"). An exact match would spuriously report missing.
        installedModels = await repository.GetCkModelsAsync(session, null, RtEntityQueryOptions.Create())
            .ConfigureAwait(false);
        var anyInstalled = installedModels.Items.Any(m =>
            m.ModelState == ModelState.Available && m.Id.Name == modelId.Name);

        if (!anyInstalled)
        {
            _logger.LogError(
                "CK model {ModelId} is still not installed for tenant {TenantId} after import; " +
                "dependencies are likely missing or still importing",
                modelId, tenantId);
            // CK v2 F1.0 (G-M1): name the installed row when there is one — e.g. a newer ResolveFailed version the
            // embedded-import guard does not replace — instead of only guessing at missing dependencies.
            var installedRow = installedModels.Items.FirstOrDefault(m => m.Id.Name == modelId.Name);
            var unmetDependencies = installedRow == null
                ? await DescribeUnmetInstalledDependenciesAsync(modelId, installedModels.Items.ToList(),
                    cancellationToken).ConfigureAwait(false)
                : null;
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error, null, 25,
                $"CK model '{modelId}' could not be installed for tenant '{tenantId}'; " +
                (installedRow != null
                    ? $"the tenant has '{installedRow.Id}' in state {installedRow.ModelState}"
                    : unmetDependencies ?? "required CK model dependencies may be missing or still importing")));
        }
    }

    /// <summary>
    /// AB#10065: after a failed import, names the dependencies of <paramref name="modelId" /> the tenant has, but not in
    /// a version inside the requirement or not Available - the walk leaves those alone, so the import skipped the model.
    /// <c>null</c> when there is none or the model cannot be read from the catalogs.
    /// </summary>
    private async Task<string?> DescribeUnmetInstalledDependenciesAsync(CkModelId modelId,
        IReadOnlyList<CkModel> installedModels, CancellationToken cancellationToken)
    {
        if (_catalogService == null)
        {
            return null;
        }

        var compiledModel = await TryGetFromCatalogAsync(modelId, cancellationToken).ConfigureAwait(false);
        if (compiledModel == null)
        {
            return null;
        }

        var unmet = new List<string>();
        foreach (var requirement in compiledModel.GetResolutionRanges())
        {
            var installed = installedModels
                .Where(m => string.Equals(m.Id.Name, requirement.Name, StringComparison.Ordinal))
                .ToList();
            if (installed.Count > 0 && !IsSatisfiedOrMissing(requirement, installedModels))
            {
                unmet.Add($"it needs '{requirement}', the tenant has " +
                          string.Join(", ", installed.Select(m => $"'{m.Id}' in state {m.ModelState}")));
            }
        }

        return unmet.Count > 0 ? string.Join("; ", unmet) : null;
    }

    /// <summary>
    /// AB#10065: installs the CK model dependencies of <paramref name="modelId" /> the tenant does not have in any
    /// version, depth first, so every dependency is installed before the model that needs it.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A dependency the tenant already has (any version, any state) is never touched: an existing tenant is not
    /// upgraded behind the blueprint's back, and an out-of-range one still fails the import with its state named.</item>
    /// <item>The stream-data model is skipped: EnableStreamData owns it (AB#7991).</item>
    /// <item>The version is the host's service-managed descriptor version when it satisfies the requirement, else the
    /// highest catalog version inside the requirement whose own installed dependencies satisfy it.</item>
    /// <item>A model visited in this call is not installed again (cycles, diamonds).</item>
    /// </list>
    /// </remarks>
    private async Task InstallMissingTransitiveDependenciesAsync(
        ITenantContext tenantContext,
        string tenantId,
        CkModelId modelId,
        IReadOnlyList<CkModel> installedModels,
        OperationResult operationResult,
        HashSet<string> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        if (_catalogService == null)
        {
            return;
        }

        if (depth >= MaxTransitiveDepth)
        {
            operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 25,
                $"CK model '{modelId}' could not be installed for tenant '{tenantId}': its CK model dependencies " +
                $"are nested deeper than {MaxTransitiveDepth} levels"));
            return;
        }

        // A model no catalog offers is reported by the import below (ModelNotFoundInACatalog), as before.
        var compiledModel = await TryGetFromCatalogAsync(modelId, cancellationToken).ConfigureAwait(false);
        if (compiledModel == null)
        {
            return;
        }

        foreach (var requirement in compiledModel.GetResolutionRanges())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (visited.Contains(requirement.Name)
                || string.Equals(requirement.Name, StreamDataModelName, StringComparison.Ordinal)
                || installedModels.Any(m => string.Equals(m.Id.Name, requirement.Name, StringComparison.Ordinal)))
            {
                continue;
            }

            var target = await SelectTransitiveTargetAsync(requirement, installedModels, cancellationToken)
                .ConfigureAwait(false);
            if (target == null)
            {
                _logger.LogError(
                    "CK model {ModelId} needs {Requirement}, which tenant {TenantId} does not have and no catalog offers",
                    modelId, requirement, tenantId);
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 25,
                    $"CK model '{modelId}' could not be installed for tenant '{tenantId}': it needs " +
                    $"'{requirement}', which the tenant does not have and no catalog offers"));
                return;
            }

            _logger.LogInformation(
                "Installing CK model {DependencyId} into tenant {TenantId} first: {ModelId} needs {Requirement}",
                target, tenantId, modelId, requirement);

            await EnsureCkModelInstalledCoreAsync(tenantContext, tenantId, target, requirement, operationResult,
                    visited, depth + 1, cancellationToken)
                .ConfigureAwait(false);
            if (operationResult.HasErrors || operationResult.HasFatalErrors)
            {
                return;
            }
        }
    }

    private async Task<CkModelId?> SelectTransitiveTargetAsync(
        CkModelIdVersionRange requirement,
        IReadOnlyList<CkModel> installedModels,
        CancellationToken cancellationToken)
    {
        var range = requirement.ModelVersionRange;

        var descriptor = _serviceManagedDescriptors.FirstOrDefault(d =>
            string.Equals(d.CkModelId.Name, requirement.Name, StringComparison.Ordinal));
        if (descriptor != null && range.IsSatisfiedBy(descriptor.CkModelId.Version))
        {
            return descriptor.CkModelId;
        }

        var candidates = (await _catalogService!.ListVersionsAsync(requirement.Name, null, cancellationToken)
                .ConfigureAwait(false))
            .Select(item => item.ModelId)
            .Where(id => string.Equals(id.Name, requirement.Name, StringComparison.Ordinal)
                         && range.IsSatisfiedBy(id.Version))
            .OrderByDescending(id => id.Version)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // Prefer the highest version whose dependencies the tenant either lacks (installed next) or has in a satisfying
        // version: a version that needs a newer installed model than the tenant runs would only be skipped by the import.
        foreach (var candidate in candidates)
        {
            var compiled = await TryGetFromCatalogAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (compiled != null && compiled.GetResolutionRanges().All(r => IsSatisfiedOrMissing(r, installedModels)))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    private static bool IsSatisfiedOrMissing(CkModelIdVersionRange requirement, IReadOnlyList<CkModel> installedModels)
    {
        var installed = installedModels
            .Where(m => string.Equals(m.Id.Name, requirement.Name, StringComparison.Ordinal))
            .ToList();
        return installed.Count == 0
               || installed.Any(m => m.ModelState == ModelState.Available
                                     && requirement.ModelVersionRange.IsSatisfiedBy(m.Id.Version));
    }

    private async Task<CkCompiledModelRoot?> TryGetFromCatalogAsync(CkModelId modelId, CancellationToken cancellationToken)
    {
        try
        {
            return await _catalogService!.GetAsync(modelId, new OperationResult(), null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "CK model {ModelId} could not be read from the catalogs", modelId);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetSchemaVersionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var versions = new Dictionary<string, string>();

        try
        {
            var tenantContext = await _systemContext.TryFindTenantContextAsync(tenantId);
            if (tenantContext == null)
            {
                _logger.LogDebug("No tenant context found for tenant {TenantId}", tenantId);
                return versions;
            }

            var repository = tenantContext.GetTenantRepository();
            var session = await repository.GetSessionAsync().ConfigureAwait(false);

            // Get all available CK models from the schema
            var queryOptions = RtEntityQueryOptions.Create();
            var ckModels = await repository.GetCkModelsAsync(session, null, queryOptions).ConfigureAwait(false);

            foreach (var model in ckModels.Items)
            {
                // Only include available models (not importing or failed)
                if (model.ModelState == ModelState.Available)
                {
                    // Use the version from the CkModelId
                    versions[model.Id.Name] = model.Id.Version.ToString();
                    _logger.LogDebug("Found schema version {Version} for CK model {ModelName} in tenant {TenantId}",
                        model.Id.Version, model.Id.Name, tenantId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting schema versions for tenant {TenantId}", tenantId);
        }

        return versions;
    }
}
