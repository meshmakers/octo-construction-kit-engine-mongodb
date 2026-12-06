using System.Diagnostics;
using System.Text.RegularExpressions;

using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelRepositories;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers.Repository;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.CkCache;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Entities;

using Microsoft.Extensions.Logging;

using MongoDB.Driver;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     Wrapper for session lifecycle management.
///     Only disposes the session if it was created by this scope (not passed from outside).
///     Also manages transactions - only starts/commits if we own the session.
/// </summary>
internal readonly struct SessionScope : IAsyncDisposable
{
    private readonly IOctoSession _session;
    private readonly bool _ownsSession;

    private SessionScope(IOctoSession session, bool ownsSession)
    {
        _session = session;
        _ownsSession = ownsSession;
    }

    public IOctoSession Session => _session;

    /// <summary>
    ///     Indicates whether this scope owns the session (created it).
    ///     If true, the session will be disposed when this scope is disposed.
    ///     Transaction management should only be done when this is true.
    /// </summary>
    public bool OwnsSession => _ownsSession;

    public static async Task<SessionScope> CreateAsync(TenantDatabaseSourceIdentifier sourceIdentifier)
    {
        if (sourceIdentifier.Session != null)
        {
            return new SessionScope(sourceIdentifier.Session, ownsSession: false);
        }

        var session = await sourceIdentifier.MongoDbRepositoryDataSource.CreateSessionAsync();
        return new SessionScope(session, ownsSession: true);
    }

    /// <summary>
    ///     Starts a transaction if this scope owns the session.
    /// </summary>
    public void StartTransactionIfOwned()
    {
        if (_ownsSession)
        {
            _session.StartTransaction();
        }
    }

    /// <summary>
    ///     Commits the transaction if this scope owns the session.
    /// </summary>
    public async Task CommitTransactionIfOwnedAsync()
    {
        if (_ownsSession)
        {
            await _session.CommitTransactionAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsSession)
        {
            _session.Dispose();
        }

        await ValueTask.CompletedTask;
    }
}

/// <summary>
///     Implements a CK model repository that stores the CK model in a (octo) database.
/// </summary>
public class DatabaseCkModelRepository : IDatabaseCkModelRepository, IRepositoryVersionLister,
    IRepositoryInstalledVersionLister
{
    private readonly IRepositoryModelResolver _repositoryModelResolver;
    private readonly ICkModelImportAuditTrail _importAuditTrail;
    private readonly ILogger<DatabaseCkModelRepository> _logger;
    private readonly CkModelImportLockCache _importLockCache;

    /// <summary>
    ///     Creates a new instance of the <see cref="DatabaseCkModelRepository" /> class.
    /// </summary>
    public DatabaseCkModelRepository(ILogger<DatabaseCkModelRepository> logger,
        IRepositoryModelResolver repositoryModelResolver,
        ICkModelImportAuditTrail importAuditTrail)
        : this(logger, repositoryModelResolver, importAuditTrail, CkModelImportLockCache.Shared)
    {
    }

    /// <summary>Test seam (AB#8947): a cache of the running imports with its own clock and lifetime.</summary>
    internal DatabaseCkModelRepository(ILogger<DatabaseCkModelRepository> logger,
        IRepositoryModelResolver repositoryModelResolver,
        ICkModelImportAuditTrail importAuditTrail,
        CkModelImportLockCache importLockCache)
    {
        _logger = logger;
        _repositoryModelResolver = repositoryModelResolver;
        _importAuditTrail = importAuditTrail;
        _importLockCache = importLockCache;
    }

    /// <inheritdoc />
    public async Task<ModelExistingResult> IsExistingAsync(CkModelIdVersionRange modelIdVersionRange,
        object? sourceIdentifier = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var session = scope.Session;
        var dataSource = sourceIdentifierObject.MongoDbRepositoryDataSource;

        // AB#8677: an import or in-place upgrade of the model replaces its installed version: the old CkModel row is
        // removed first, its element rows later, and the new version becomes Available only at the end. A reader that
        // resolved the model in between would see no Available version, or an Available row whose elements are being
        // replaced. So while the model's import lock is held, wait for the import to finish and read afterwards.
        // Not inside a transaction: its snapshot never sees the end of the import (the cache load retries its
        // transaction instead, see TenantRepository.RefreshCkCacheServiceAsync), and the importer's own re-validation
        // of the dependents runs in one.
        // AB#8947: this runs on every tenant lookup of every request (SystemContext.IsSystemTenantExistingAsync), so the
        // held import locks come from CkModelImportLockCache (one query per tenant database, process and 2 s, dropped
        // at once when this process acquires or releases an import lock), not from a query on the lock collection per
        // call. That answer may be up to 2 s old when the import runs in another process, or in a service on an older
        // package that does not signal the cache. So when no matching version is found, the lock collection is asked
        // directly before the miss is believed: a running import of the model is then waited for as above, and the
        // model is read once more. A hit is never re-checked. Remaining race, unchanged since AB#8677: a reader that found the Available row just before
        // an import took the lock can still read elements while they are replaced (the cache load retry or the
        // caller's retry applies). The wait itself and the failure paths read the lock collection directly.
        var outsideTransaction = session is not IOctoSessionInternal { IsTransactionActive: true };
        if (outsideTransaction)
        {
            var running = await _importLockCache.GetModelsBeingImportedAsync(dataSource,
                sourceIdentifierObject.CancellationToken);
            await WaitIfBeingImportedAsync(running, modelIdVersionRange, sourceIdentifierObject);
        }

        var satisfiedModels = await FindSatisfyingModelsAsync(dataSource, session, modelIdVersionRange,
            sourceIdentifierObject.IncludeResolveFailedModels);

        if (!satisfiedModels.Any() && outsideTransaction)
        {
            // Also after a wait above: another import of the model may have started before the read. Read the model
            // again even when no import runs any more: it may have finished between the first read and the direct check.
            var running = await dataSource.GetModelsBeingImportedAsync(sourceIdentifierObject.CancellationToken);
            await WaitIfBeingImportedAsync(running, modelIdVersionRange, sourceIdentifierObject);
            satisfiedModels = await FindSatisfyingModelsAsync(dataSource, session, modelIdVersionRange,
                sourceIdentifierObject.IncludeResolveFailedModels);
        }

        if (!satisfiedModels.Any())
        {
            return new ModelExistingResult { Exists = false };
        }

        // Return the latest satisfied version
        var latestSatisfiedModel = satisfiedModels
            .OrderByDescending(m => m.Id.Version)
            .First();

        return new ModelExistingResult { Exists = true, ModelId = latestSatisfiedModel.Id };
    }

    /// <summary>
    ///     AB#8677: waits for the import of the model of <paramref name="modelIdVersionRange" /> when
    ///     <paramref name="running" /> names it. Returns whether it waited.
    /// </summary>
    private async Task<bool> WaitIfBeingImportedAsync(IReadOnlyList<string> running,
        CkModelIdVersionRange modelIdVersionRange, TenantDatabaseSourceIdentifier sourceIdentifier)
    {
        if (!running.Contains(modelIdVersionRange.Name, StringComparer.Ordinal))
        {
            return false;
        }

        _logger.LogInformation(
            "Dependency '{Dependency}' is resolved while CK model '{CkModelName}' is being imported; waiting for the import",
            modelIdVersionRange, modelIdVersionRange.Name);
        // One deadline for the whole resolve, cancelled with its caller (AB#8677).
        await CkModelImportInProgress.WaitUntilFinishedAsync(sourceIdentifier.MongoDbRepositoryDataSource,
            name => name == modelIdVersionRange.Name, sourceIdentifier.ImportWaitDeadline,
            sourceIdentifier.CancellationToken);
        return true;
    }

    private static async Task<List<CkModel>> FindSatisfyingModelsAsync(ICkMongoDbRepositoryDataSource dataSource,
        IOctoSession session, CkModelIdVersionRange modelIdVersionRange, bool includeResolveFailed)
    {
        // AB#5901: the post-import re-validation also resolves ResolveFailed models (and their dependencies).
        var ckModels = await dataSource.CkModels.FindManyAsync(session,
            e => e.ModelId == modelIdVersionRange.Name && (e.ModelState == ModelState.Available ||
                                                           (includeResolveFailed &&
                                                            e.ModelState == ModelState.ResolveFailed)));

        return ckModels
            .Where(m => modelIdVersionRange.IsSatisfiedBy(m.Id))
            .ToList();
    }

    /// <summary>
    ///     AB#4468: the versions of <paramref name="ckModelName" /> that <c>IsExistingAsync(range)</c> considers (state
    ///     <c>Available</c>, plus <c>ResolveFailed</c> during the post-import re-validation), ascending. The engine's
    ///     <c>RepositoryDependencyResolver</c> names them in the rejection of an unsatisfiable dependency range.
    /// </summary>
    public async Task<IReadOnlyList<CkModelId>> ListVersionsAsync(string ckModelName, object? sourceIdentifier = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var includeResolveFailed = sourceIdentifierObject.IncludeResolveFailedModels;
        var ckModels = await sourceIdentifierObject.MongoDbRepositoryDataSource.CkModels.FindManyAsync(scope.Session,
            e => e.ModelId == ckModelName && (e.ModelState == ModelState.Available ||
                                              (includeResolveFailed && e.ModelState == ModelState.ResolveFailed)));
        return ckModels.Select(m => m.Id).OrderBy(id => id.Version).ToList();
    }

    /// <summary>
    ///     AB#7381: every version of <paramref name="ckModelName" /> the tenant holds with its state (<c>Available</c>,
    ///     <c>ResolveFailed</c>, <c>Importing</c>), ascending. Only used to explain a rejected dependency: the resolver
    ///     itself still considers <c>Available</c> models (<see cref="ListVersionsAsync" />).
    /// </summary>
    public async Task<IReadOnlyList<RepositoryModelVersion>> ListInstalledVersionsAsync(string ckModelName,
        object? sourceIdentifier = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var ckModels = await sourceIdentifierObject.MongoDbRepositoryDataSource.CkModels.FindManyAsync(scope.Session,
            e => e.ModelId == ckModelName);
        return ckModels.OrderBy(m => m.Id.Version)
            .Select(m => new RepositoryModelVersion(m.Id, m.ModelState.ToString())).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> IsExistingAsync(CkModelId modelId, object? sourceIdentifier = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var session = scope.Session;

        var ckModel = await sourceIdentifierObject.MongoDbRepositoryDataSource.CkModels
            .FindSingleOrDefaultAsync(session, e => e.Id == modelId && e.ModelState == ModelState.Available);

        return ckModel != null;
    }

    /// <inheritdoc />
    public async Task UpdateModelAsync(CkCompiledModelRoot ckCompiledModel,
        object? sourceIdentifier = null, CancellationToken? cancellationToken = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        OperationResult operationResult = new();
        var transientCkModel = new TransientCkModel(new CkModel
        {
            Id = ckCompiledModel.ModelId,
            Description = ckCompiledModel.Description,
            Dependencies = ckCompiledModel.Dependencies?.ToArray(),
            // AB#5665: range retention — persisted next to the exact closure.
            DependencyRanges = ckCompiledModel.DependencyRanges?.Select(CkModelDependency.FromDto).ToArray(),
            // CK v2 (AB#5584)
            CkLanguage = ckCompiledModel.CkLanguage,
            // CK v2 (AB#5909)
            MinEngineVersion = ckCompiledModel.MinEngineVersion
        });
        await ExecuteImport(ckCompiledModel, transientCkModel,
            sourceIdentifierObject.MongoDbRepositoryDataSource,
            operationResult, sourceIdentifier, sourceIdentifierObject.TenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ValidateModelAsync(CkCompiledModelRoot ckCompiledModel, OperationResult operationResult,
        object? sourceIdentifier = null)
    {
        ArgumentValidation.Validate(nameof(ckCompiledModel), ckCompiledModel);
        ArgumentValidation.Validate(nameof(operationResult), operationResult);
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        // The same checks the import runs before it writes (ExecuteImport), in the same order, but nothing is written:
        // no import lock, no Importing row, no element rows, no re-validation of installed models.
        var engineRefusal = FindEngineRefusal(ckCompiledModel);
        if (engineRefusal != null)
        {
            operationResult.AddMessage(engineRefusal);
            return;
        }

        var modelName = ckCompiledModel.ModelId.Name;
        if (modelName != "System" && !modelName.StartsWith("System.", StringComparison.Ordinal))
        {
            var mismatch = await FindSystemReferenceMismatchAsync(ckCompiledModel,
                sourceIdentifierObject.MongoDbRepositoryDataSource);
            if (mismatch != null)
            {
                operationResult.AddMessage(mismatch);
            }
        }

        // Dependencies are resolved against the models installed in the tenant. Element errors come back as messages;
        // a dependency the tenant does not have (or cannot satisfy) is thrown by the resolver - here it becomes an
        // error message too, so the caller gets one list and never a failed call.
        var originFileResolver = new OriginFileResolver("-");
        try
        {
            await _repositoryModelResolver.HardResolveAsync(ckCompiledModel, originFileResolver, operationResult,
                sourceIdentifier);
        }
        catch (CkModelException e)
        {
            operationResult.AddMessage(
                CkModelValidationMessages.DependencyResolutionRefused(ckCompiledModel.ModelId, e.Message));
        }
    }

    public async Task<CkCompiledModelRoot?> TryLookupCkModelAsync(CkModelId ckModelId, OperationResult operationResult,
        object? sourceIdentifier = null,
        CancellationToken? cancellationToken = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var session = scope.Session;

        // AB#5901: see IsExistingAsync(CkModelIdVersionRange) — re-validation only.
        var includeResolveFailed = sourceIdentifierObject.IncludeResolveFailedModels;
        var ckModel = await sourceIdentifierObject.MongoDbRepositoryDataSource.CkModels
            .FindSingleOrDefaultAsync(session, e => e.Id == ckModelId && (e.ModelState == ModelState.Available ||
                                                                          (includeResolveFailed &&
                                                                           e.ModelState == ModelState.ResolveFailed)));
        if (ckModel == null)
        {
            return null;
        }

        return await BuildCompiledModelAsync(session, sourceIdentifierObject.MongoDbRepositoryDataSource, ckModel);
    }

    /// <summary>
    ///     Reads every model row of a service-managed model (System, System.*) in <paramref name="dataSource" />, in any
    ///     state, and the compiled form of each built from its element rows exactly like
    ///     <see cref="TryLookupCkModelAsync" /> builds it for the runtime CK cache. The restore check of service-managed
    ///     models compares that form with the catalog's; the state is deliberately not filtered, so a model in another
    ///     state than <c>Available</c> cannot escape the comparison.
    /// </summary>
    internal static async Task<IReadOnlyList<(CkModel Row, CkCompiledModelRoot Compiled)>> ReadServiceManagedModelsAsync(
        ICkMongoDbRepositoryDataSource dataSource)
    {
        using var session = await dataSource.CreateSessionAsync();
        // A model row carries its name twice: in its id and in ModelId, which the by-name lookups of the import guard
        // use. A row that names a service-managed model in either is read, so a row whose two names differ is seen.
        var rows = (await dataSource.CkModels.FindManyAsync(session, _ => true))
            .Where(m => ServiceManagedCkModels.IsServiceManaged(m.Id.Name) ||
                        ServiceManagedCkModels.IsServiceManaged(m.ModelId))
            .ToList();
        var result = new List<(CkModel, CkCompiledModelRoot)>(rows.Count);
        foreach (var row in rows)
        {
            result.Add((row, await BuildCompiledModelAsync(session, dataSource, row)));
        }

        return result;
    }

    /// <summary>
    ///     Rows that touch a service-managed model but are not part of the compiled form the restore check compares:
    ///     <list type="bullet">
    ///         <item>a model row whose id and <c>ModelId</c> name different models (the by-name lookups use
    ///         <c>ModelId</c>);</item>
    ///         <item>an element row whose model id or own element id names a service-managed model but does not carry the
    ///         same model id in both, or whose model has no model row in <paramref name="models" />;</item>
    ///         <item>link rows (type and record inheritance, type associations, interface implementations) of such a model
    ///         that its compiled form does not consume - the data source reads every link row, the read-back keeps one per
    ///         element.</item>
    ///     </list>
    ///     Such rows would reach the runtime CK cache beside the model the check compared. Returns one line per finding
    ///     (collection and ids, never content).
    /// </summary>
    internal static async Task<IReadOnlyList<string>> FindForeignServiceManagedElementRowsAsync(
        ICkMongoDbRepositoryDataSource dataSource,
        IReadOnlyCollection<(CkModel Row, CkCompiledModelRoot Compiled)> models)
    {
        using var session = await dataSource.CreateSessionAsync();
        var known = models.Select(m => m.Row.Id).ToHashSet();
        var findings = new List<string>();
        foreach (var (row, _) in models)
        {
            if (!string.Equals(row.ModelId, row.Id.Name, StringComparison.Ordinal))
            {
                findings.Add($"CkModel row '{row.Id}' names the model '{row.ModelId}'");
            }
        }

        var linkRows = new Dictionary<(string Collection, CkModelId Model), int>();

        void CountLink(string collection, CkModelId rowModel)
        {
            if (ServiceManagedCkModels.IsServiceManaged(rowModel.Name))
            {
                linkRows[(collection, rowModel)] = linkRows.GetValueOrDefault((collection, rowModel)) + 1;
            }
        }

        void Check(string collection, CkModelId rowModel, CkModelId elementModel, string elementId)
        {
            if (!ServiceManagedCkModels.IsServiceManaged(rowModel.Name) &&
                !ServiceManagedCkModels.IsServiceManaged(elementModel.Name))
            {
                return;
            }

            if (rowModel != elementModel)
            {
                findings.Add($"{collection} row '{elementId}' is filed under model '{rowModel}'");
            }
            else if (!known.Contains(rowModel))
            {
                findings.Add($"{collection} row '{elementId}' belongs to model '{rowModel}', which has no model row");
            }
        }

        foreach (var r in await dataSource.CkTypes.FindManyAsync(session, _ => true))
        {
            Check("CkType", r.CkModelId, r.CkTypeId.ModelId, r.CkTypeId.FullName);
        }

        foreach (var r in await dataSource.CkAttributes.FindManyAsync(session, _ => true))
        {
            Check("CkAttribute", r.CkModelId, r.CkAttributeId.ModelId, r.CkAttributeId.FullName);
        }

        foreach (var r in await dataSource.CkEnums.FindManyAsync(session, _ => true))
        {
            Check("CkEnum", r.CkModelId, r.CkEnumId.ModelId, r.CkEnumId.FullName);
        }

        foreach (var r in await dataSource.CkRecords.FindManyAsync(session, _ => true))
        {
            Check("CkRecord", r.CkModelId, r.CkRecordId.ModelId, r.CkRecordId.FullName);
        }

        foreach (var r in await dataSource.CkAssociationRoles.FindManyAsync(session, _ => true))
        {
            Check("CkAssociationRole", r.CkModelId, r.RoleId.ModelId, r.RoleId.FullName);
        }

        foreach (var r in await dataSource.CkInterfaces.FindManyAsync(session, _ => true))
        {
            Check("CkInterface", r.CkModelId, r.CkInterfaceId.ModelId, r.CkInterfaceId.FullName);
        }

        foreach (var r in await dataSource.CkTypeInheritances.FindManyAsync(session, _ => true))
        {
            Check("CkTypeInheritance", r.CkModelId, r.InheritorCkTypeId.ModelId, r.InheritorCkTypeId.FullName);
            CountLink("CkTypeInheritance", r.CkModelId);
        }

        foreach (var r in await dataSource.CkTypeAssociations.FindManyAsync(session, _ => true))
        {
            Check("CkTypeAssociation", r.CkModelId, r.OriginCkTypeId.ModelId, r.OriginCkTypeId.FullName);
            CountLink("CkTypeAssociation", r.CkModelId);
        }

        foreach (var r in await dataSource.CkRecordInheritances.FindManyAsync(session, _ => true))
        {
            Check("CkRecordInheritance", r.CkModelId, r.InheritorCkRecordId.ModelId, r.InheritorCkRecordId.FullName);
            CountLink("CkRecordInheritance", r.CkModelId);
        }

        foreach (var r in await dataSource.CkTypeInterfaceImplementations.FindManyAsync(session, _ => true))
        {
            Check("CkTypeInterfaceImplementation", r.CkModelId, r.CkTypeId.ModelId, r.CkTypeId.FullName);
            CountLink("CkTypeInterfaceImplementation", r.CkModelId);
        }

        // Every link row of a compared model must be one its compiled form consumed.
        foreach (var (row, compiled) in models)
        {
            var types = compiled.Types ?? [];
            var expected = new Dictionary<string, int>
            {
                ["CkTypeInheritance"] = types.Count(t => t.DerivedFromCkTypeId != null),
                ["CkTypeAssociation"] = types.Sum(t => t.Associations?.Count ?? 0),
                ["CkRecordInheritance"] = (compiled.Records ?? []).Count(r => r.DerivedFromCkRecordId != null),
                ["CkTypeInterfaceImplementation"] = types.Sum(t => t.Implements?.Count ?? 0)
            };
            foreach (var (collection, count) in expected)
            {
                var stored = linkRows.GetValueOrDefault((collection, row.Id));
                if (stored != count)
                {
                    findings.Add($"{collection} holds {stored} rows of model '{row.Id}', its compiled form uses {count}");
                }
            }
        }

        return findings;
    }

    private static async Task<CkCompiledModelRoot> BuildCompiledModelAsync(IOctoSession session,
        ICkMongoDbRepositoryDataSource dataSource, CkModel ckModel)
    {
        var ckModelId = ckModel.Id;
        var ckEnums = await dataSource.CkEnums
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckRecords = await dataSource.CkRecords
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckRecordInheritances = await dataSource.CkRecordInheritances
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckAttributes = await dataSource.CkAttributes
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckTypes = await dataSource.CkTypes
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckTypeInheritances = await dataSource.CkTypeInheritances
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckTypeAssociations = await dataSource.CkTypeAssociations
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckAssociationRoles = await dataSource.CkAssociationRoles
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        // CK v2 (AB#5667): interfaces of this model and the implements rows of its types.
        var ckInterfaces = await dataSource.CkInterfaces
            .FindManyAsync(session, e => e.CkModelId == ckModelId);
        var ckTypeInterfaceImplementations = await dataSource
            .CkTypeInterfaceImplementations.FindManyAsync(session, e => e.CkModelId == ckModelId);

        var ckCompiledModelRoot = new CkCompiledModelRoot
        {
            ModelId = ckModel.Id,
            Description = ckModel.Description,
            Dependencies = ckModel.Dependencies?.ToList(),
            // AB#5665: range retention read-back (the runtime cache is rebuilt from here, AB#4589 lesson).
            DependencyRanges = ckModel.DependencyRanges?.Select(d => d.ToDto()).ToList(),
            // CK v2 (AB#5584): null for classic models, exactly like the compiled DTO.
            CkLanguage = ckModel.CkLanguage,
            // CK v2 (AB#5909): the cache rebuild and the dependency resolver check it against the running engine.
            MinEngineVersion = ckModel.MinEngineVersion,
            // CK v2 (AB#5667): null when the model declares none, matching the compiled DTO.
            Interfaces = ckInterfaces.Count == 0
                ? null
                : ckInterfaces.Select(i => new CkInterfaceDto
                {
                    InterfaceId = i.CkInterfaceId.ElementId,
                    Description = i.Description,
                    Attributes = i.Attributes.Select(a => new CkInterfaceAttributeDto
                    {
                        CkAttributeId = a.AttributeId,
                        AttributeName = a.AttributeName,
                        IsOptional = a.IsOptional
                    }).ToList(),
                    // CK v2 Phase 1 (AB#5915): completed interface meta-model.
                    Extends = i.Extends,
                    Associations = i.Associations,
                    Methods = i.Methods,
                    Deprecated = i.Deprecated,
                    Visibility = i.Visibility
                }).ToList(),
            Enums = ckEnums.Select(e => new CkEnumDto
            {
                EnumId = e.CkEnumId.ElementId,
                Description = e.Description,
                // CK v2 Phase 1 (AB#5915)
                Visibility = e.Visibility,
                UseFlags = e.UseFlags,
                IsExtensible = e.IsExtensible,
                Values =
                    e.Values.Select(v => new CkEnumValueDto
                    {
                        Key = v.Key, Name = v.Name, Description = v.Description, IsExtension = v.IsExtension
                    }).ToList()
            }).ToList(),
            Records = ckRecords.Select(r => new CkRecordDto
            {
                RecordId = r.CkRecordId.ElementId,
                Description = r.Description,
                // AB#5533: the record key must survive the round-trip into the runtime CK cache.
                RecordKey = r.RecordKey,
                // CK v2 Phase 1 (AB#5915)
                Visibility = r.Visibility,
                Derivable = r.Derivable,
                IsAbstract = r.IsAbstract,
                IsFinal = r.IsFinal,
                Attributes = r.Attributes.Select(a => new CkTypeAttributeDto
                {
                    AttributeName = a.AttributeName,
                    CkAttributeId = a.AttributeId,
                    AutoCompleteValues = a.AutoCompleteValues?.ToList(),
                    AutoIncrementReference = a.AutoIncrementReference,
                    IsOptional = a.IsOptional,
                    // AB#5187: per-assignment ownership override; null = inherit from the definition.
                    Ownership = a.Ownership,
                    // CK v2 (AB#5668): per-assignment access; null = ReadWrite.
                    Access = a.Access
                }).ToList(),
                DerivedFromCkRecordId = ckRecordInheritances.FirstOrDefault(x => x.InheritorCkRecordId == r.CkRecordId)
                    ?.BaseCkRecordId
            }).ToList(),
            Attributes = ckAttributes.Select(a => new CkAttributeDto
            {
                AttributeId = a.CkAttributeId.ElementId,
                ValueType = a.AttributeValueType,
                ValueCkEnumId = a.ValueCkEnumId,
                ValueCkRecordId = a.ValueCkRecordId,
                DefaultValues = a.DefaultValues?.ToList(),
                Description = a.Description,
                // AB#5187: the declared ownership wins; IsRuntimeState stays the fallback for
                // documents written before it existed (Ownership == null there).
                Ownership = a.Ownership,
                IsRuntimeState = a.IsRuntimeState,
                // CK v2 Phase 1 (AB#5915)
                Visibility = a.Visibility,
                // CK v2 (AB#6269)
                SecuritySensitive = a.SecuritySensitive,
                MetaData = a.MetaData?.Select(m =>
                    new CkAttributeMetaDataDto { Key = m.Key, Value = m.Value, Description = m.Description }).ToList()
            }).ToList(),
            Types = ckTypes.Select(t => new CkCompiledTypeDto
            {
                TypeId = t.CkTypeId.ElementId,
                Description = t.Description,
                IsAbstract = t.IsAbstract,
                IsFinal = t.IsFinal,
                IsCollectionRoot = t.IsCollectionRoot,
                EnableChangeStreamPreAndPostImages = t.EnableChangeStreamPreAndPostImages,
                DisplayNameRule = t.DisplayNameRule,
                DisplayDescriptionRule = t.DisplayDescriptionRule,
                OwnerAttributePath = t.OwnerAttributePath,
                // CK v2 Phase 1 (AB#5915)
                Visibility = t.Visibility,
                Derivable = t.Derivable,
                // CK v2 (AB#5669): the declared methods, embedded verbatim.
                Methods = t.Methods,
                // AB#8574: the declared write restriction, embedded verbatim; null when none.
                WriteAccess = t.WriteAccess,
                // AB#7125: the declared indexes; null when none, matching the compiled DTO. Without them the installed
                // baseline of the upgrade guard has no indexes and every index of the new version looks ADDED.
                Indexes = IndexesOf(t.Indexes),
                // CK v2 (AB#5667): the declared implements entries; null when none, matching the compiled DTO.
                Implements = ImplementsOf(t.CkTypeId, ckTypeInterfaceImplementations),
                Attributes = t.Attributes.Select(a => new CkTypeAttributeDto
                {
                    AttributeName = a.AttributeName,
                    CkAttributeId = a.AttributeId,
                    AutoCompleteValues = a.AutoCompleteValues?.ToList(),
                    AutoIncrementReference = a.AutoIncrementReference,
                    IsOptional = a.IsOptional,
                    // AB#5187: per-assignment ownership override; null = inherit from the definition.
                    Ownership = a.Ownership,
                    // CK v2 (AB#5668): per-assignment access; null = ReadWrite.
                    Access = a.Access
                }).ToList(),
                Associations = ckTypeAssociations.Where(x => x.OriginCkTypeId == t.CkTypeId).Select(a =>
                    new CkTypeAssociationDto
                    {
                        CkRoleId = a.RoleId,
                        TargetCkTypeId = a.TargetCkTypeId,
                        // CK v2 Phase 1 (AB#5915): interface target.
                        TargetCkInterfaceId = a.TargetCkInterfaceId,
                        TargetCkAttributeIds = a.TargetCkAttributeIds?.ToList()
                    }).ToList(),
                DerivedFromCkTypeId = ckTypeInheritances.FirstOrDefault(x => x.InheritorCkTypeId == t.CkTypeId)
                    ?.BaseCkTypeId
            }).ToList(),
            AssociationRoles = ckAssociationRoles.Select(ar => new CkAssociationRoleDto
            {
                AssociationRoleId = ar.RoleId.ElementId,
                Description = ar.Description,
                InboundMultiplicity = ar.InboundMultiplicity,
                OutboundMultiplicity = ar.OutboundMultiplicity,
                InboundName = ar.InboundName,
                OutboundName = ar.OutboundName,
                // CK v2 Phase 1 (AB#5915)
                Visibility = ar.Visibility,
                Attributes = ar.Attributes.Select(a => new CkTypeAttributeDto
                {
                    AttributeName = a.AttributeName,
                    CkAttributeId = a.AttributeId,
                    AutoCompleteValues = a.AutoCompleteValues?.ToList(),
                    AutoIncrementReference = a.AutoIncrementReference,
                    IsOptional = a.IsOptional,
                    // AB#5187: per-assignment ownership override; null = inherit from the definition.
                    Ownership = a.Ownership,
                    // CK v2 (AB#5668): per-assignment access; null = ReadWrite.
                    Access = a.Access
                }).ToList()
            }).ToList()
        };

        return ckCompiledModelRoot;
    }

    /// <summary>
    ///     CK v2 (AB#5667): the declared <c>implements</c> entries of a type from its implementation rows;
    ///     <c>null</c> when it declares none (the compiled DTO omits the key then).
    /// </summary>
    private static List<CkId<CkInterfaceId>>? ImplementsOf(CkId<CkTypeId> ckTypeId,
        IEnumerable<CkTypeInterfaceImplementation> implementations)
    {
        // Review L20: declared order (Position), interface id (ordinal) as the tie-break for rows without a position.
        var implements = implementations.Where(x => x.CkTypeId == ckTypeId)
            .OrderBy(x => x.Position)
            .ThenBy(x => x.CkInterfaceId.FullName, StringComparer.Ordinal)
            .Select(x => x.CkInterfaceId).ToList();
        return implements.Count == 0 ? null : implements;
    }

    /// <inheritdoc />
    public async Task CustomizeCkEnumAsync(CkId<CkEnumId> ckEnumId, ICollection<CkEnumUpdate> ckEnumUpdates,
        object? sourceIdentifier = null, CancellationToken? cancellationToken = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);

        await using var scope = await SessionScope.CreateAsync(sourceIdentifierObject);
        var session = scope.Session;

        try
        {
            scope.StartTransactionIfOwned();
            var dbCkEnum = await sourceIdentifierObject.MongoDbRepositoryDataSource.CkEnums.FindSingleOrDefaultAsync(
                session,
                @enum => @enum.CkEnumId == ckEnumId);

            if (dbCkEnum == null)
            {
                throw DatabaseCkModelRepositoryException.CkEnumNotFound(ckEnumId);
            }

            if (!dbCkEnum.IsExtensible)
            {
                throw DatabaseCkModelRepositoryException.CkEnumNotExtensible(ckEnumId);
            }

            // System enum values cannot be customized, we store it in a separate list to know them
            var systemValues = dbCkEnum.Values.Where(x => !x.IsExtension).ToList();

            // Let's build a new list of enum values
            var newEnumValueList = dbCkEnum.Values.ToList();

            // Remove all enums that are marked for deletion, except system defined.
            foreach (var enumValueToRemove in
                     ckEnumUpdates.Where(x => x.Operation == CkExtensionUpdateOperations.Delete))
            {
                if (systemValues.Any(x => x.Key == enumValueToRemove.Value.Key))
                {
                    throw DatabaseCkModelRepositoryException.CkEnumValueIsSystem(ckEnumId, enumValueToRemove.Value.Key);
                }

                newEnumValueList.RemoveAll(x => x.Key == enumValueToRemove.Value.Key);
            }

            // Add all new enums
            foreach (var enumValueToAdd in ckEnumUpdates.Where(x => x.Operation == CkExtensionUpdateOperations.Insert))
            {
                if (enumValueToAdd.Value.Key < 0)
                {
                    throw DatabaseCkModelRepositoryException.CkEnumValueKeyInvalid(ckEnumId, enumValueToAdd.Value.Key);
                }

                if (newEnumValueList.Any(x => x.Key == enumValueToAdd.Value.Key))
                {
                    throw DatabaseCkModelRepositoryException.CkEnumValueAlreadyExists(ckEnumId,
                        enumValueToAdd.Value.Key);
                }

                if (string.IsNullOrWhiteSpace(enumValueToAdd.Value.Name))
                {
                    throw DatabaseCkModelRepositoryException.CkEnumValueNameCannotBeEmpty(ckEnumId,
                        enumValueToAdd.Value.Key);
                }

                if (!Regex.IsMatch(enumValueToAdd.Value.Name, "^[_a-zA-Z][_a-zA-Z0-9]*$"))
                {
                    throw DatabaseCkModelRepositoryException.CkEnumValueNameInvalid(ckEnumId, enumValueToAdd.Value.Key,
                        enumValueToAdd.Value.Name);
                }

                if (newEnumValueList.Any(x => x.Name == enumValueToAdd.Value.Name))
                {
                    throw DatabaseCkModelRepositoryException.CkEnumNameAlreadyExists(ckEnumId,
                        enumValueToAdd.Value.Key, enumValueToAdd.Value.Name);
                }

                newEnumValueList.Add(new CkEnumValue
                {
                    Key = enumValueToAdd.Value.Key,
                    Name = enumValueToAdd.Value.Name,
                    Description = enumValueToAdd.Value.Description,
                    IsExtension = true
                });
            }

            var updateDefinition = Builders<CkEnum>.Update.Set(x => x.Values, newEnumValueList);
            await sourceIdentifierObject.MongoDbRepositoryDataSource.CkEnums.UpdateOneAsync(session, ckEnumId,
                updateDefinition);

            await scope.CommitTransactionIfOwnedAsync();
        }
        catch (Exception e)
        {
            throw DatabaseCkModelRepositoryException.ErrorDuringUpdateOfCkEnumExtensions(ckEnumId, e);
        }
    }

    private async Task ExecuteImport(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource, OperationResult operationResult,
        object? sourceIdentifier,
        string? tenantId,
        CancellationToken? cancellationToken)
    {
        _logger.LogInformation("Executing import of CK model '{CkModelId}' to database", compiledModel.ModelId);

        // CK v2 (AB#5584, message 91 CkLanguageNotSupported) and review M-M2 (G3, message 126 minEngineVersion):
        // refuse a model this engine cannot hold before anything is written — persisting an unknown CK language would
        // drop the unknown constructs silently, and the resolver's own engine check runs only after
        // InsertModelWithImportingState deleted the installed rows of the model name. The same check backs the
        // read-only ValidateModelAsync (AB#8492).
        var engineRefusal = FindEngineRefusal(compiledModel);
        if (engineRefusal != null)
        {
            throw new ModelValidationException(engineRefusal.MessageText);
        }

        // Acquire distributed lock to prevent parallel imports of the same model.
        // Pass the caller's cancellation token so the polling loop is interruptable.
        await using var importLock = await mongoDbRepositoryDataSource.AcquireModelImportLockAsync(
            compiledModel.ModelId.Name, cancellationToken ?? CancellationToken.None);

        // Link the caller's token with the lock's LockLostToken: if the heartbeat detects we no
        // longer own the lock (e.g. our TTL expired under load and another service claimed it),
        // the import must abort to prevent split-brain writes against shared CK collections.
        using var linkedImportCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken ?? CancellationToken.None, importLock.LockLostToken);
        cancellationToken = linkedImportCts.Token;

        var guardedIdentifier = sourceIdentifier as TenantDatabaseSourceIdentifier;
        if (guardedIdentifier is { GuardAgainstDowngrade: true })
        {
            // CK v2 F1.0-S1 (AB#5900, G-H1): an embedded/startup import repeats the by-name decision under the
            // lock. The caller decided before waiting for the lock; meanwhile another service may have installed
            // this or a newer version (parallel stack start, rolling update, fresh tenant set up by two services).
            // Without this check the exact-id re-check below misses the newer row, and InsertModelWithImportingState
            // deletes it — the downgrade the guard exists to prevent.
            var installed = await EmbeddedCkModelImportGuard.FindInstalledAsync(mongoDbRepositoryDataSource,
                compiledModel.ModelId.Name);
            var decision = EmbeddedCkModelImportGuard.Decide(compiledModel.ModelId, installed?.ModelId);
            if (decision != EmbeddedImportDecision.Import)
            {
                EmbeddedCkModelImportGuard.Report(decision, compiledModel.ModelId, installed, tenantId, _logger,
                    underLock: true);
                guardedIdentifier.ImportOutcome.SkippedUnderLock = true;
                guardedIdentifier.ImportOutcome.InstalledModelId = installed!.ModelId;
                return;
            }
        }
        else
        {
            // Re-check after acquiring the lock: another service may have already imported
            // the model while we were waiting for the lock
            using var checkSession = await mongoDbRepositoryDataSource.CreateSessionAsync();
            var existingModel = await mongoDbRepositoryDataSource.CkModels
                .FindSingleOrDefaultAsync(checkSession,
                    e => e.Id == compiledModel.ModelId && e.ModelState == ModelState.Available);
            if (existingModel != null)
            {
                _logger.LogInformation(
                    "CK model '{CkModelId}' was already imported by another service while waiting for the lock, skipping import",
                    compiledModel.ModelId);
                return;
            }
        }

        // Insert model with Importing state (now safe because we have the lock)
        // AB#7381: the installed row(s) of the model name are deleted by the insert; keep them so that a failed
        // import (system reference validation, dependency resolution, ...) puts the installed version back.
        // AB#9787: only the lock-lost signal stops a retry of this insert. A caller cancellation between two attempts
        // would leave the method outside the try below after an attempt that may have committed (unknown commit
        // result), and the installed row it deleted would not be restored; a later CheckCancellation inside the try
        // still ends the import with the restore. On a lock loss the restore is skipped anyway.
        var replacedModels = await InsertModelWithImportingState(compiledModel, mongoDbRepositoryDataSource,
            importLock.LockLostToken);

        // G-L3: once the element rows are committed, a failure of the post-work must not delete the CkModel row
        // (that would orphan the committed rows). The row then stays Importing; the next import of the model name
        // replaces it.
        var elementsCommitted = false;
        try
        {
            // Pre-validate that all system CkTypeId references in the compiled model
            // match actually installed system model versions.  Compiled models contain
            // exact versioned references (e.g. System-2.0.7/Entity-1) that must exist
            // in the database; a minor version mismatch will cause the import to fail.
            // Skip this check for system models themselves (they are the root models
            // being installed and don't depend on a previously installed version).
            var modelName = compiledModel.ModelId.Name;
            if (modelName != "System" && !modelName.StartsWith("System.", StringComparison.Ordinal))
            {
                await ValidateSystemReferencesAsync(compiledModel, mongoDbRepositoryDataSource);
            }

            _logger.LogInformation("Validating of CK model '{CkModelId}'", compiledModel.ModelId);
            var originFileResolver = new OriginFileResolver("-");
            // AB#8677: a wait for a running import of a dependency ends with the import's caller.
            var resolveSource = sourceIdentifier is TenantDatabaseSourceIdentifier tenantSource
                ? tenantSource with { CancellationToken = cancellationToken ?? CancellationToken.None }
                : sourceIdentifier;
            await _repositoryModelResolver.HardResolveAsync(compiledModel, originFileResolver, operationResult,
                resolveSource);
            if (operationResult.HasErrors || operationResult.HasFatalErrors)
            {
                _logger.LogInformation("Import of CK model '{CkModelId}' failed, model is not valid",
                    compiledModel.ModelId);
                operationResult.WriteMessagesToLogger(_logger);
                throw OperationFailedException.ValidationErrors();
            }

            _logger.LogInformation("Starting import of CK model '{CkModelId}'", compiledModel.ModelId);

            CheckCancellation(cancellationToken);

            ProcessCkRecords(compiledModel, transientCkModel);
            ProcessCkEnums(compiledModel, transientCkModel);
            ProcessCkAttributes(compiledModel, transientCkModel);
            ProcessCkAssociationRoles(compiledModel, transientCkModel);
            // CK v2 (AB#5667): before the types, whose implements rows refer to the interfaces.
            ProcessCkInterfaces(compiledModel, transientCkModel);
            ProcessCkTypesAndAssociations(compiledModel, transientCkModel);

            // ValidateAsync
            Debug.Assert(_repositoryModelResolver != null, nameof(_repositoryModelResolver) + " != null");

            // AB#9787: the element import is one transaction, re-run as a whole (bounded, RunInTransactionWithRetryAsync)
            // when MongoDB aborts it as retryable (TransientTransactionError, e.g. the WriteConflict mongod raises when
            // WiredTiger rolls a transaction back because of cache overflow under load). An attempt has no side effect
            // outside its transaction: it starts from the same in-memory model, collections are created idempotently,
            // and the audit events of overridden enum values are recorded only after the commit.
            var extensibleEnumValues = SnapshotExtensibleEnumValues(transientCkModel);
            var enumValueOverrides = await RunInTransactionWithRetryAsync(mongoDbRepositoryDataSource,
                session => ImportElementsInTransactionAsync(session, compiledModel, transientCkModel,
                    extensibleEnumValues, mongoDbRepositoryDataSource, cancellationToken),
                $"import of CK model '{compiledModel.ModelId}'", cancellationToken ?? CancellationToken.None);
            elementsCommitted = true;
            await RecordExtensibleEnumValueOverridesAsync(enumValueOverrides, tenantId, compiledModel.ModelId);

            _logger.LogDebug("Pos-work of CK model import");
            // Attention! This operation is critical. It forces an exclusive write lock on the database.
            // Scope to the imported model to avoid re-indexing all collection roots in the tenant.
            // AB#9787: retried like the element import. The transaction only reads the index plan; the index builds
            // run outside it and are idempotent (an existing index with the same definition is left alone), so a
            // re-run after a retryable abort repeats nothing that is not already in place.
            await RunInTransactionWithRetryAsync(mongoDbRepositoryDataSource, async indexUpdateSession =>
            {
                _logger.LogDebug("Updating index");
                await mongoDbRepositoryDataSource.UpdateIndexAsync(indexUpdateSession, true, compiledModel.ModelId,
                    cancellationToken ?? CancellationToken.None);
                CheckCancellation(cancellationToken);
                return true;
            }, $"index update of CK model '{compiledModel.ModelId}'", cancellationToken ?? CancellationToken.None);

            // State flip + re-validation of all models in one transaction, retried on transient transaction errors
            // (G-L3: parallel imports by several services re-validate the same models and can write-conflict).
            var revalidation = await RunInTransactionWithRetryAsync(mongoDbRepositoryDataSource, async sessionComplete =>
            {
                _logger.LogDebug("Updating model state");
                await UpdateModelStateAsync(sessionComplete, mongoDbRepositoryDataSource, compiledModel.ModelId,
                    ModelState.Available);

                _logger.LogDebug("Validating dependencies of other CK models");
                var result = await ValidateDependencies(sessionComplete, mongoDbRepositoryDataSource);
                CheckCancellation(cancellationToken);
                return result;
            }, $"state update and re-validation after the import of '{compiledModel.ModelId}'");

            ReportRevalidation(revalidation);
            await RestoreCollectionsOfRecoveredModelsAsync(mongoDbRepositoryDataSource, revalidation.Recovered,
                cancellationToken);
            if (guardedIdentifier != null)
            {
                guardedIdentifier.ImportOutcome.RecoveredModelIds = revalidation.Recovered;
            }

            _logger.LogInformation("Import of CK model {CkModelId} to database succeeded", compiledModel.ModelId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import of CK model {CkModelId}  to database failed", compiledModel.ModelId);

            // AB#8677: a dependency that is being imported by another service right now (the wait in IsExistingAsync
            // ran out) is not a defect of this model; mark the failure so that the caller retries instead of failing.
            if (ex is ModelValidationException)
            {
                await MarkIfOtherImportsRunAsync(ex, mongoDbRepositoryDataSource, compiledModel.ModelId.Name);
            }

            if (elementsCommitted)
            {
                _logger.LogError(
                    "The elements of CK model '{CkModelId}' were already committed; its CkModel row is kept (state " +
                    "Importing) and is replaced by the next import of the model",
                    compiledModel.ModelId);
                throw;
            }

            // AB#7381 (review): without the model import lock another importer may already own the model name and its
            // Importing row; touching the rows now could delete its row or insert the old row next to its version.
            if (importLock.LockLostToken.IsCancellationRequested)
            {
                _logger.LogError(
                    "The import lock of CK model '{CkModelName}' was lost; the CkModel rows are left to the importer that owns the lock",
                    compiledModel.ModelId.Name);
                throw;
            }

            using var session = await mongoDbRepositoryDataSource.CreateSessionAsync();

            // AB#7381 (review): a commit call that threw does not prove the transaction failed. When the new version's
            // element rows are in the database, the commit went through: restoring the old row would point it at
            // replaced elements, so keep the Importing row like the committed case above.
            if (replacedModels.Any(r => r.Id != compiledModel.ModelId) &&
                await HasElementRowsAsync(mongoDbRepositoryDataSource, session, compiledModel.ModelId))
            {
                _logger.LogError(
                    "The elements of CK model '{CkModelId}' are in the database although the import failed; its CkModel row is kept (state " +
                    "Importing) and is replaced by the next import of the model",
                    compiledModel.ModelId);
                throw;
            }

            session.StartTransaction();

            _logger.LogDebug("Rolling back CK model import transaction");
            await mongoDbRepositoryDataSource.CkModels.DeleteOneAsync(session, compiledModel.ModelId);

            // AB#7381: nothing of the installed version was touched before the element rows were committed (its
            // elements are replaced only inside the transaction that did not commit), so putting its CkModel row
            // back restores the tenant exactly as it was: version, state, dependencies, ranges and reason.
            foreach (var replaced in replacedModels)
            {
                _logger.LogWarning(
                    "Import of CK model {CkModelId} failed; restoring the previously installed '{InstalledModelId}' (state {ModelState})",
                    compiledModel.ModelId, replaced.Id, replaced.ModelState);
                await mongoDbRepositoryDataSource.CkModels.TryDeleteOneAsync(session, e => e.Id == replaced.Id);
                await mongoDbRepositoryDataSource.CkModels.InsertOneAsync(session, replaced);
            }

            await session.CommitTransactionAsync();

            throw;
        }
    }

    private async Task MarkIfOtherImportsRunAsync(Exception exception, ICkMongoDbRepositoryDataSource dataSource,
        string ownModelName)
    {
        try
        {
            var running = (await dataSource.GetModelsBeingImportedAsync())
                .Where(name => name != ownModelName)
                .ToList();
            if (running.Count > 0)
            {
                CkModelImportInProgress.Mark(exception, running);
            }
        }
        catch (Exception lookupException)
        {
            // The lookup only classifies the failure; it must never replace it.
            _logger.LogWarning(lookupException, "Could not read the running CK model imports");
        }
    }

    /// <summary>AB#7381: whether any element row (type, attribute, enum, record, role, interface) of the model exists.</summary>
    private static async Task<bool> HasElementRowsAsync(ICkMongoDbRepositoryDataSource dataSource,
        IOctoSession session, CkModelId modelId)
    {
        return (await dataSource.CkTypes.FindManyAsync(session, e => e.CkModelId == modelId)).Any() ||
               (await dataSource.CkAttributes.FindManyAsync(session, e => e.CkModelId == modelId)).Any() ||
               (await dataSource.CkEnums.FindManyAsync(session, e => e.CkModelId == modelId)).Any() ||
               (await dataSource.CkRecords.FindManyAsync(session, e => e.CkModelId == modelId)).Any() ||
               (await dataSource.CkAssociationRoles.FindManyAsync(session, e => e.CkModelId == modelId)).Any() ||
               (await dataSource.CkInterfaces.FindManyAsync(session, e => e.CkModelId == modelId)).Any();
    }

    /// <summary>Upper bound of <see cref="CkModel.ResolveFailedReason" /> (names and versions only, a few entries).</summary>
    private const int MaxReasonLength = 1000;

    private static async Task UpdateModelStateAsync(IOctoSession sessionComplete,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        CkModelId ckModelId, ModelState modelState, string? resolveFailedReason = null)
    {
        await mongoDbRepositoryDataSource.CkTypeAssociations.UpdateManyAsync(sessionComplete,
            Builders<CkTypeAssociation>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkTypeAssociation>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkRecordInheritances.UpdateManyAsync(sessionComplete,
            Builders<CkRecordInheritance>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkRecordInheritance>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkTypeInheritances.UpdateManyAsync(sessionComplete,
            Builders<CkTypeInheritance>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkTypeInheritance>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkRecords.UpdateManyAsync(sessionComplete,
            Builders<CkRecord>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkRecord>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkTypes.UpdateManyAsync(sessionComplete,
            Builders<CkType>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkType>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkAttributes.UpdateManyAsync(sessionComplete,
            Builders<CkAttribute>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkAttribute>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkEnums.UpdateManyAsync(sessionComplete,
            Builders<CkEnum>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkEnum>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkAssociationRoles.UpdateManyAsync(sessionComplete,
            Builders<CkAssociationRole>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkAssociationRole>.Update.Set(x => x.ModelState, modelState));
        // CK v2 (AB#5667)
        await mongoDbRepositoryDataSource.CkInterfaces.UpdateManyAsync(sessionComplete,
            Builders<CkInterface>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkInterface>.Update.Set(x => x.ModelState, modelState));
        await mongoDbRepositoryDataSource.CkTypeInterfaceImplementations.UpdateManyAsync(sessionComplete,
            Builders<CkTypeInterfaceImplementation>.Filter.Eq(x => x.CkModelId, ckModelId),
            Builders<CkTypeInterfaceImplementation>.Update.Set(x => x.ModelState, modelState));

        // AB#6674: the reason travels with the state: set while ResolveFailed, unset otherwise.
        var reason = modelState == ModelState.ResolveFailed ? Truncate(resolveFailedReason) : null;
        await mongoDbRepositoryDataSource.CkModels.UpdateOneAsync(sessionComplete, ckModelId,
            reason == null
                ? Builders<CkModel>.Update.Set(x => x.ModelState, modelState).Unset(x => x.ResolveFailedReason)
                : Builders<CkModel>.Update.Set(x => x.ModelState, modelState).Set(x => x.ResolveFailedReason, reason));
    }

    private static string? Truncate(string? reason) =>
        reason == null ? null : reason.Length <= MaxReasonLength ? reason : reason.Substring(0, MaxReasonLength - 1) + "…";

    /// <summary>
    ///     AB#6674: the plain-text, self-contained reason stored with a <c>ResolveFailed</c> model. For an unmet
    ///     requirement it names the dependency, the declared range (and floor) or the exact pin and the installed
    ///     version (<see cref="DescribeUnmetDependencies" />); for a propagated or inheritance failure the short cause
    ///     of <see cref="ComputeFailedModels" />. Names and versions only — no paths, no secrets.
    /// </summary>
    internal static string BuildReason(CkModel model, IEnumerable<CkModel> installedModels, string computedReason)
    {
        var text = computedReason.StartsWith("missing dependency", StringComparison.Ordinal)
            ? "Unmet dependency: " + DescribeUnmetDependencies(model, installedModels.ToList())
            : char.ToUpperInvariant(computedReason[0]) + computedReason.Substring(1);
        return Truncate(text)!;
    }

    /// <summary>
    ///     Outcome of one re-validation pass (CK v2 F1.0-S2, AB#5901). Logged and counted by
    ///     <see cref="ReportRevalidation" /> only after the transaction committed, so a retried transaction is not
    ///     reported twice.
    /// </summary>
    internal sealed record RevalidationResult(
        IReadOnlyCollection<CkModelId> Recovered,
        IReadOnlyCollection<(CkModelId ModelId, string Reason)> NewlyFailed,
        IReadOnlyCollection<(CkModelId ModelId, string Reason)> StillFailed,
        IReadOnlyDictionary<CkModelId, CkModelId[]> Dependencies);

    /// <summary>
    ///     Re-validates every installed model after an import (end of <c>ExecuteImport</c>, inside the transaction
    ///     that flips the imported model to <c>Available</c>) or on its own (<see cref="RevalidateAsync" />).
    ///     CK v2 F1.0-S2 (AB#5901): <c>ResolveFailed</c> models are resolved too, so a model whose dependencies became
    ///     satisfiable again (an upgrade, an explicit downgrade, a missing dependency imported) returns to
    ///     <c>Available</c> without manual action — before, only <c>Available</c> models were checked and
    ///     <c>ResolveFailed</c> never recovered (R2-3). <c>Importing</c> models are never touched.
    /// </summary>
    private async Task<RevalidationResult> ValidateDependencies(IOctoSession session,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource)
    {
        // The resolver may load ResolveFailed models for this call only (see TenantDatabaseSourceIdentifier).
        var sourceIdentifier = new TenantDatabaseSourceIdentifier(session, mongoDbRepositoryDataSource,
            IncludeResolveFailedModels: true);
        OperationResult operationResult = new();
        var ckModels =
            await mongoDbRepositoryDataSource.CkModels.FindManyAsync(session,
                m => m.ModelState == ModelState.Available || m.ModelState == ModelState.ResolveFailed);
        var originFileResolver = new OriginFileResolver("-");
        var resolveResult = await _repositoryModelResolver.SoftResolveAsync(ckModels.Select(x => x.Id).ToList(),
            originFileResolver, operationResult, sourceIdentifier);

        // Review I2: range-retaining models are judged by their persisted ranges (+ floor), classic models by their
        // exact pins — the same requirements the engine's RepositoryDependencyResolver uses. With exact pins only, a
        // range-retaining model went ResolveFailed on every additive System bump.
        var failed = ComputeFailedModels(ckModels.Select(m => (m.Id, RequirementsOf(m))).ToList(),
            resolveResult.SkippedModelIds, resolveResult.FailedModelIds);

        var recovered = new List<CkModelId>();
        var newlyFailed = new List<(CkModelId, string)>();
        var stillFailed = new List<(CkModelId, string)>();
        foreach (var ckModel in ckModels)
        {
            var isFailed = failed.ContainsKey(ckModel.Id);
            if (ckModel.ModelState == ModelState.Available && isFailed)
            {
                await UpdateModelStateAsync(session, mongoDbRepositoryDataSource, ckModel.Id, ModelState.ResolveFailed,
                    BuildReason(ckModel, ckModels, failed[ckModel.Id]));
                newlyFailed.Add((ckModel.Id, failed[ckModel.Id]));
            }
            else if (ckModel.ModelState == ModelState.ResolveFailed && !isFailed)
            {
                await UpdateModelStateAsync(session, mongoDbRepositoryDataSource, ckModel.Id, ModelState.Available);
                recovered.Add(ckModel.Id);
            }
            else if (ckModel.ModelState == ModelState.ResolveFailed)
            {
                // AB#6674: the reason follows the installed versions (a dependency moved but still does not satisfy);
                // written only when it changed, so an unrelated import does not rewrite every failed model.
                var reason = Truncate(BuildReason(ckModel, ckModels, failed[ckModel.Id]));
                if (!string.Equals(ckModel.ResolveFailedReason, reason, StringComparison.Ordinal))
                {
                    await mongoDbRepositoryDataSource.CkModels.UpdateOneAsync(session, ckModel.Id,
                        Builders<CkModel>.Update.Set(x => x.ResolveFailedReason, reason));
                }

                stillFailed.Add((ckModel.Id, failed[ckModel.Id]));
            }
        }

        return new RevalidationResult(recovered, newlyFailed, stillFailed,
            ckModels.ToDictionary(m => m.Id, m => m.Dependencies ?? []));
    }

    private void ReportRevalidation(RevalidationResult result)
    {
        foreach (var (modelId, reason) in result.NewlyFailed)
        {
            _logger.LogWarning(
                "CK model '{CkModelId}' no longer resolves and is marked as ResolveFailed: {Reason}. " +
                "It is re-validated after every CK model import and returns to Available once it resolves",
                modelId, reason);
        }

        foreach (var modelId in result.Recovered)
        {
            _logger.LogInformation(
                "CK model '{CkModelId}' resolves again (dependencies {Dependencies} satisfied) and is Available",
                modelId, string.Join(", ", result.Dependencies.TryGetValue(modelId, out var d) ? d : []));
            CkModelImportDiagnostics.RecordRevalidation(CkModelImportDiagnostics.ResultRecovered);
        }

        foreach (var (modelId, reason) in result.StillFailed)
        {
            // Still failing: no log spam on every import, the reason was logged when it failed.
            _logger.LogDebug("CK model '{CkModelId}' still does not resolve: {Reason}", modelId, reason);
            CkModelImportDiagnostics.RecordRevalidation(CkModelImportDiagnostics.ResultStillFailed);
        }
    }

    /// <summary>
    ///     G-M2: a recovered model gets its collection roots and indexes back. While it was <c>ResolveFailed</c> its
    ///     types were not part of collection/index maintenance, and the collections of a model that went
    ///     <c>ResolveFailed</c> before they were ever created do not exist; MongoDB would auto-create them on the
    ///     first insert without the model's (unique) indexes and without <c>changeStreamPreAndPostImages</c>.
    /// </summary>
    private async Task RestoreCollectionsOfRecoveredModelsAsync(ICkMongoDbRepositoryDataSource dataSource,
        IReadOnlyCollection<CkModelId> recovered, CancellationToken? cancellationToken)
    {
        if (recovered.Count == 0)
        {
            return;
        }

        using (var session = await dataSource.CreateSessionAsync())
        {
            session.StartTransaction();
            await dataSource.UpdateCollectionsAsync(session, includeModelsInStateImporting: false, skipCleanup: true);
            await session.CommitTransactionAsync();
        }

        foreach (var modelId in recovered)
        {
            using var indexSession = await dataSource.CreateSessionAsync();
            indexSession.StartTransaction();
            await dataSource.UpdateIndexAsync(indexSession, false, modelId, cancellationToken ?? CancellationToken.None);
            await indexSession.CommitTransactionAsync();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<CkModelId>> RevalidateAsync(object? sourceIdentifier = null,
        CancellationToken? cancellationToken = null)
    {
        var sourceIdentifierObject =
            ArgumentValidation.ValidateAndCastToObject<TenantDatabaseSourceIdentifier>(nameof(sourceIdentifier),
                sourceIdentifier);
        var dataSource = sourceIdentifierObject.MongoDbRepositoryDataSource;

        var result = await RunInTransactionWithRetryAsync(dataSource,
            session => ValidateDependencies(session, dataSource), "re-validation of the CK models");
        ReportRevalidation(result);
        await RestoreCollectionsOfRecoveredModelsAsync(dataSource, result.Recovered, cancellationToken);
        return result.Recovered;
    }

    /// <summary>
    ///     Runs <paramref name="work" /> in its own transaction and retries it (3 attempts) on the MongoDB labels
    ///     <c>TransientTransactionError</c> / <c>UnknownTransactionCommitResult</c> — write conflicts between services
    ///     that import or re-validate in parallel (G-L3), and aborts under cache pressure (AB#9787). The repository
    ///     collections wrap some driver errors (<c>OperationFailedException</c>), so the labels are read from the
    ///     MongoDB exception in the inner-exception chain. Any other error, and the last attempt's error, reaches the
    ///     caller unchanged; a non-transient abort such as <c>TransactionTooLargeForCache</c> carries no such label and is
    ///     never retried. <paramref name="cancellationToken" /> (for an import: the caller's token linked with the
    ///     import lock's <c>LockLostToken</c>) is checked before every attempt and ends the backoff, so no retry starts
    ///     after a cancellation or a detected lock loss (AB#9787; a loss the heartbeat has not detected yet is not
    ///     covered).
    /// </summary>
    private async Task<T> RunInTransactionWithRetryAsync<T>(ICkMongoDbRepositoryDataSource dataSource,
        Func<IOctoSession, Task<T>> work, string what, CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 3;
        for (var attempt = 1;; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var session = await dataSource.CreateSessionAsync();
                session.StartTransaction();
                var result = await work(session);
                await session.CommitTransactionAsync();
                return result;
            }
            catch (Exception ex) when (attempt < maxAttempts && FindRetryableTransactionError(ex) != null)
            {
                var mongoException = FindRetryableTransactionError(ex)!;
                // AB#9787: code and labels in the log, so a real abort under load shows what MongoDB answered.
                _logger.LogWarning(
                    "Transient transaction error during {What} (attempt {Attempt}/{MaxAttempts}, code {Code} {CodeName}, labels {Labels}), retrying: {Message}",
                    what, attempt, maxAttempts, (mongoException as MongoCommandException)?.Code,
                    (mongoException as MongoCommandException)?.CodeName, string.Join(",", mongoException.ErrorLabels),
                    mongoException.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken);
            }
            catch (Exception ex) when (attempt == maxAttempts && FindRetryableTransactionError(ex) != null)
            {
                // AB#9787: say that the retries are used up; the error itself reaches the caller unchanged.
                _logger.LogWarning("Transient transaction error during {What} on the last attempt ({Attempt}/{MaxAttempts}), giving up",
                    what, attempt, maxAttempts);
                throw;
            }
        }
    }

    /// <summary>
    ///     AB#9787: the MongoDB exception in the chain of <paramref name="exception" /> that MongoDB labelled as
    ///     retryable for a whole transaction (<c>TransientTransactionError</c>, <c>UnknownTransactionCommitResult</c>),
    ///     or <c>null</c>.
    /// </summary>
    internal static MongoException? FindRetryableTransactionError(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is MongoException mongoException &&
                (mongoException.HasErrorLabel("TransientTransactionError") ||
                 mongoException.HasErrorLabel("UnknownTransactionCommitResult")))
            {
                return mongoException;
            }
        }

        return null;
    }

    /// <summary>
    ///     AB#5901: the set of models that do not resolve, with a reason. Seeds: models with an exact dependency
    ///     that is not installed, and the models the resolver skipped (missing dependency) or failed (inheritance).
    ///     Then the failure is propagated to every model with an exact dependency on a failed model, until nothing
    ///     changes — with ResolveFailed models visible to the resolver, a dependent of a model that fails only
    ///     its inheritance would otherwise be judged on a dependency that is not usable.
    /// </summary>
    internal static Dictionary<CkModelId, string> ComputeFailedModels(
        IReadOnlyCollection<(CkModelId Id, IReadOnlyCollection<CkModelIdVersionRange> Requirements)> models,
        IEnumerable<CkModelId> skippedModelIds, IEnumerable<CkModelId> inheritanceFailedModelIds)
    {
        var installedIds = models.Select(m => m.Id).ToList();
        var failed = new Dictionary<CkModelId, string>();

        foreach (var model in models)
        {
            var missing = model.Requirements.Where(r => !installedIds.Any(r.IsSatisfiedBy)).ToList();
            if (missing.Count > 0)
            {
                failed[model.Id] = "missing dependency " + string.Join(", ", missing.Select(m => m.ToString())) +
                                   InstalledVersions(missing.Select(m => m.Name), installedIds);
            }
        }

        foreach (var id in skippedModelIds.Where(installedIds.Contains))
        {
            failed.TryAdd(id, "a dependency does not resolve");
        }

        foreach (var id in inheritanceFailedModelIds.Where(installedIds.Contains))
        {
            failed.TryAdd(id, "inheritance resolution failed (typically a dependency changed its major version)");
        }

        // A requirement that only failed models satisfy is unmet: propagate until nothing changes.
        bool changed;
        do
        {
            changed = false;
            foreach (var model in models)
            {
                if (failed.ContainsKey(model.Id))
                {
                    continue;
                }

                var unusable = model.Requirements.FirstOrDefault(r =>
                    !installedIds.Any(id => r.IsSatisfiedBy(id) && !failed.ContainsKey(id)));
                if (unusable != null)
                {
                    var failedDependency = installedIds.First(id => unusable.IsSatisfiedBy(id));
                    failed[model.Id] = $"dependency '{failedDependency.FullName}' is ResolveFailed";
                    changed = true;
                }
            }
        } while (changed);

        return failed;
    }

    /// <summary>
    ///     Review I2: what a persisted model requires — its dependency ranges (effective range incl. floor) when it is
    ///     range-retaining, otherwise its exact pins.
    /// </summary>
    internal static IReadOnlyCollection<CkModelIdVersionRange> RequirementsOf(CkModel model) =>
        model.DependencyRanges != null
            ? model.DependencyRanges.Select(d => d.ToDto().GetEffectiveRange()).ToList()
            : (model.Dependencies ?? []).Select(d => d.ToVersionRange()).ToList();

    private static string InstalledVersions(IEnumerable<string> missingNames, IReadOnlyCollection<CkModelId> installed)
    {
        var details = missingNames
            .Select(name => installed.FirstOrDefault(i => i.Name == name))
            .Where(i => i != null)
            .Select(i => i!.FullName)
            .Distinct()
            .ToList();
        return details.Count == 0 ? " (not installed)" : $" (installed: {string.Join(", ", details)})";
    }

    /// <summary>
    ///     AB#5665: names, per unmet dependency, what the model requires (range + floor, or the exact pin of a
    ///     classic model) and which version is installed, e.g.
    ///     <c>System-[2.5,3.0) (floor 2.5.0): installed System-2.4.0</c>.
    /// </summary>
    internal static string DescribeUnmetDependencies(CkModel model, IReadOnlyCollection<CkModel> installedModels)
    {
        string Installed(string name) =>
            installedModels.FirstOrDefault(m => m.Id.Name == name)?.Id.FullName ?? "none";

        var unmet = new List<string>();
        if (model.DependencyRanges != null)
        {
            foreach (var dependency in model.DependencyRanges.Select(d => d.ToDto()))
            {
                var installed = installedModels.FirstOrDefault(m => m.Id.Name == dependency.Range.Name);
                if (installed == null || !dependency.IsSatisfiedBy(installed.Id))
                {
                    unmet.Add($"{dependency.Range} (floor {dependency.Floor}): installed {Installed(dependency.Range.Name)}");
                }
            }
        }
        else
        {
            foreach (var pin in model.Dependencies ?? [])
            {
                if (installedModels.All(m => m.Id != pin))
                {
                    unmet.Add($"exact pin {pin}: installed {Installed(pin.Name)}");
                }
            }
        }

        return unmet.Count == 0 ? "a transitive dependency failed" : string.Join("; ", unmet);
    }

    /// <summary>
    ///     AB#9787: the element rows of an import in the transaction of <paramref name="session" /> (run by
    ///     <see cref="RunInTransactionWithRetryAsync{T}" />, which may run it again after a retryable abort). Returns the
    ///     extensible enum values the tenant overrides, for the audit trail after the commit.
    /// </summary>
    private async Task<IReadOnlyList<ExtensibleEnumValueOverride>> ImportElementsInTransactionAsync(
        IOctoSession session, CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel,
        IReadOnlyDictionary<CkEnum, List<CkEnumValue>> extensibleEnumValues,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource, CancellationToken? cancellationToken)
    {
        _logger.LogDebug("Preparing import of CK model to database");

        // Create basic collections first (later this method is called again to create CkType document collections)
        await mongoDbRepositoryDataSource.UpdateCollectionsAsync(session);
        CheckCancellation(cancellationToken);

        // Preserve extension values from extensible enums before deleting the old version. AB#9787: every attempt
        // starts from the enum values of the compiled model, so a re-run does not merge the values twice.
        RestoreExtensibleEnumValues(extensibleEnumValues);
        var enumValueOverrides = await PreserveExtensibleEnumValues(session, compiledModel.ModelId,
            mongoDbRepositoryDataSource, transientCkModel);
        CheckCancellation(cancellationToken);

        _logger.LogDebug("Deleting previous version of CK model");

        // Delete the old version
        await DeletePreviousVersion(session, compiledModel.ModelId, mongoDbRepositoryDataSource, cancellationToken);
        CheckCancellation(cancellationToken);

        _logger.LogDebug("Importing CK model to database");
        if (transientCkModel.CkEnums.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkEnums.BulkImportAsync(session,
                    transientCkModel.CkEnums.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkRecords.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkRecords.BulkImportAsync(session,
                    transientCkModel.CkRecords.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkAttributes.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkAttributes.BulkImportAsync(session,
                    transientCkModel.CkAttributes.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkAssociationRoles.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkAssociationRoles.BulkImportAsync(session,
                    transientCkModel.CkAssociationRoles.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkTypes.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkTypes.BulkImportAsync(session,
                    transientCkModel.CkTypes.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkTypeAssociations.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkTypeAssociations.BulkImportAsync(session,
                    transientCkModel.CkTypeAssociations, BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkTypeInheritances.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkTypeInheritances.BulkImportAsync(session,
                    transientCkModel.CkTypeInheritances, BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkRecordInheritances.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkRecordInheritances.BulkImportAsync(session,
                    transientCkModel.CkRecordInheritances, BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        // CK v2 (AB#5667)
        if (transientCkModel.CkInterfaces.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkInterfaces.BulkImportAsync(session,
                    transientCkModel.CkInterfaces.ToArray(), BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        if (transientCkModel.CkTypeInterfaceImplementations.Any())
        {
            ValidateAndThrow(
                await mongoDbRepositoryDataSource.CkTypeInterfaceImplementations.BulkImportAsync(session,
                    transientCkModel.CkTypeInterfaceImplementations, BulkOperationOptions.Default));
            CheckCancellation(cancellationToken);
        }

        _logger.LogDebug("Updating collections");
        // This operation is critical. It forces an exclusive write lock on the database.
        // Skip cleanup on the second call - it was already done in the first call and is
        // expensive on large tenants (counts documents in orphaned collections).
        // includeModelsInStateImporting: the types we just bulk-inserted are still in
        // ModelState.Importing — they flip to Available later in sessionComplete. Without
        // opting in, UpdateCollectionsAsync would filter them out and their RtEntity_*
        // collections would only be auto-created by MongoDB on first insert, without the
        // changeStreamPreAndPostImages option applied.
        await mongoDbRepositoryDataSource.UpdateCollectionsAsync(
            session, includeModelsInStateImporting: true, skipCleanup: true);
        CheckCancellation(cancellationToken);

        return enumValueOverrides;
    }

    /// <summary>AB#9787: the values of the extensible enums of the compiled model, before any attempt merges into them.</summary>
    private static Dictionary<CkEnum, List<CkEnumValue>> SnapshotExtensibleEnumValues(TransientCkModel transientCkModel) =>
        transientCkModel.CkEnums.Where(e => e.IsExtensible).ToDictionary(e => e, e => e.Values.ToList());

    /// <summary>AB#9787: puts the values of the snapshot back, so a re-run attempt merges into the compiled values.</summary>
    private static void RestoreExtensibleEnumValues(IReadOnlyDictionary<CkEnum, List<CkEnumValue>> snapshot)
    {
        foreach (var (ckEnum, values) in snapshot)
        {
            ckEnum.Values.Clear();
            foreach (var value in values)
            {
                ckEnum.Values.Add(value);
            }
        }
    }

    /// <summary>
    ///     AB#9787: records the overrides after the element rows are committed. A failure of the audit sink (it writes to
    ///     the database and can fail under the same load) is logged and never fails the import: the elements are already
    ///     committed, and a throw here would leave the model <c>Importing</c> without its index update and state flip.
    /// </summary>
    private async Task RecordExtensibleEnumValueOverridesAsync(IEnumerable<ExtensibleEnumValueOverride> overrides,
        string? tenantId, CkModelId ckModelId)
    {
        foreach (var o in overrides)
        {
            try
            {
                await _importAuditTrail.RecordExtensibleEnumValueOverrideAsync(tenantId, ckModelId, o.CkEnumId,
                    o.CkEnumValueName, o.ExtensionValueName, o.ExtensionValueKey);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Audit of the extensible enum value override {CkEnumId}.{CkEnumValueName} -> {ExtensionValueName} " +
                    "({ExtensionValueKey}) of CK model {CkModelId} could not be recorded; the import goes on",
                    o.CkEnumId, o.CkEnumValueName, o.ExtensionValueName, o.ExtensionValueKey, ckModelId);
            }
        }
    }

    /// <summary>An extensible enum value of the compiled model the tenant's extension value replaces (audit trail).</summary>
    private sealed record ExtensibleEnumValueOverride(CkId<CkEnumId> CkEnumId, string CkEnumValueName,
        string ExtensionValueName, int ExtensionValueKey);

    /// <summary>
    /// Inserts the model with Importing state into the database.
    /// This method should only be called after acquiring the distributed lock.
    /// </summary>
    private async Task<IReadOnlyList<CkModel>> InsertModelWithImportingState(CkCompiledModelRoot compiledModel,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Inserting CK model '{ModelId}' with Importing state", compiledModel.ModelId);

        // AB#9787: re-run as a whole on a retryable abort. The rows to restore are the ones the first attempt read:
        // after UnknownTransactionCommitResult the first attempt may have committed, and a re-run would then read this
        // import's own Importing row instead of the installed version (AB#7381 would lose that row on a later failure).
        // The import lock is held, so nothing else changes the rows between the attempts.
        List<CkModel>? replacedBeforeThisImport = null;
        await RunInTransactionWithRetryAsync(mongoDbRepositoryDataSource, async session =>
        {
            // AB#7381: remember what is replaced, so a failed import can restore it.
            var replaced = (await mongoDbRepositoryDataSource.CkModels.FindManyAsync(session,
                e => e.ModelId == compiledModel.ModelId.Name)).ToList();
            replacedBeforeThisImport ??= replaced;

            // Delete any existing model with the same name (regardless of version)
            await mongoDbRepositoryDataSource.CkModels.TryDeleteOneAsync(session,
                e => e.ModelId == compiledModel.ModelId.Name);

            // Insert the new model with Importing state
            await mongoDbRepositoryDataSource.CkModels.InsertOneAsync(session,
                new CkModel
                {
                    Id = compiledModel.ModelId,
                    ModelId = compiledModel.ModelId.Name,
                    Dependencies = compiledModel.Dependencies?.ToArray(),
                    // AB#5665: range retention — without it the read-back would fall back to the exact pins.
                    DependencyRanges = compiledModel.DependencyRanges?.Select(CkModelDependency.FromDto).ToArray(),
                    // CK v2 (AB#5584): absent for classic models.
                    CkLanguage = compiledModel.CkLanguage,
                    // CK v2 (AB#5909): absent for v1 models.
                    MinEngineVersion = compiledModel.MinEngineVersion,
                    Description = compiledModel.Description,
                    ModelState = ModelState.Importing
                });
            return true;
        }, $"insert of CK model '{compiledModel.ModelId}' with state Importing", cancellationToken);

        _logger.LogInformation("CK model '{ModelId}' inserted with Importing state", compiledModel.ModelId);
        return replacedBeforeThisImport!;
    }

    private void ProcessCkEnums(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel)
    {
        if (compiledModel.Enums != null)
        {
            foreach (var ckEnumDto in compiledModel.Enums)
            {
                var ckEnumValues = new List<CkEnumValue>();
                foreach (var ckEnumValueDto in ckEnumDto.Values)
                {
                    var ckEnumValue = new CkEnumValue
                    {
                        Key = ckEnumValueDto.Key,
                        Name = ckEnumValueDto.Name,
                        Description = ckEnumValueDto.Description,
                        IsExtension = ckEnumValueDto.IsExtension
                    };

                    ckEnumValues.Add(ckEnumValue);
                }

                var ckEnum = new CkEnum
                {
                    CkModelId = compiledModel.ModelId,
                    ModelState = ModelState.Importing,
                    CkEnumId = new CkId<CkEnumId>(compiledModel.ModelId, ckEnumDto.EnumId),
                    Description = ckEnumDto.Description,
                    UseFlags = ckEnumDto.UseFlags,
                    IsExtensible = ckEnumDto.IsExtensible,
                    // CK v2 Phase 1 (AB#5915)
                    Visibility = ckEnumDto.Visibility,
                    Values = ckEnumValues
                };
                transientCkModel.CkEnums.Add(ckEnum);
            }
        }
    }

    private void ProcessCkRecords(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel)
    {
        if (compiledModel.Records != null)
        {
            foreach (var ckRecordDto in compiledModel.Records)
            {
                var ckTypeAttributes = ProcessCkTypeAttributes(ckRecordDto.Attributes);

                if (ckRecordDto.DerivedFromCkRecordId != null)
                {
                    var ckRecordInheritance = new CkRecordInheritance
                    {
                        CkModelId = compiledModel.ModelId,
                        ModelState = ModelState.Importing,
                        BaseCkRecordId = ckRecordDto.DerivedFromCkRecordId,
                        InheritorCkRecordId = new CkId<CkRecordId>(compiledModel.ModelId, ckRecordDto.RecordId)
                    };
                    transientCkModel.CkRecordInheritances.Add(ckRecordInheritance);
                }

                var recordDto = new CkRecord
                {
                    CkModelId = compiledModel.ModelId,
                    ModelState = ModelState.Importing,
                    CkRecordId = new CkId<CkRecordId>(compiledModel.ModelId, ckRecordDto.RecordId),
                    Description = ckRecordDto.Description,
                    // AB#5533: persist the declared record key (the inherited one is resolved by the graph).
                    RecordKey = string.IsNullOrWhiteSpace(ckRecordDto.RecordKey) ? null : ckRecordDto.RecordKey,
                    IsFinal = ckRecordDto.IsFinal,
                    IsAbstract = ckRecordDto.IsAbstract,
                    // CK v2 Phase 1 (AB#5915)
                    Visibility = ckRecordDto.Visibility,
                    Derivable = ckRecordDto.Derivable,
                    Attributes = ckTypeAttributes
                };
                transientCkModel.CkRecords.Add(recordDto);
            }
        }
    }

    private void ProcessCkAssociationRoles(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel)
    {
        if (compiledModel.AssociationRoles != null)
        {
            foreach (var modelAssociationRole in compiledModel.AssociationRoles)
            {
                var ckTypeAttributes = ProcessCkTypeAttributes(modelAssociationRole.Attributes);

                var associationRole = new CkAssociationRole
                {
                    CkModelId = compiledModel.ModelId,
                    ModelState = ModelState.Importing,
                    RoleId = new CkId<CkAssociationRoleId>(compiledModel.ModelId,
                        modelAssociationRole.AssociationRoleId),
                    Description = modelAssociationRole.Description,
                    InboundName = modelAssociationRole.InboundName,
                    OutboundName = modelAssociationRole.OutboundName,
                    InboundMultiplicity = modelAssociationRole.InboundMultiplicity,
                    OutboundMultiplicity = modelAssociationRole.OutboundMultiplicity,
                    // CK v2 Phase 1 (AB#5915)
                    Visibility = modelAssociationRole.Visibility,
                    Attributes = ckTypeAttributes
                };
                transientCkModel.CkAssociationRoles.Add(associationRole);
            }
        }
    }

    private static List<CkTypeAttribute> ProcessCkTypeAttributes(List<CkTypeAttributeDto>? typeAttributes)
    {
        var ckTypeAttributes = new List<CkTypeAttribute>();
        if (typeAttributes != null)
        {
            foreach (var attribute in typeAttributes)
            {
                var ckTypeAttribute = new CkTypeAttribute
                {
                    AttributeId = attribute.CkAttributeId,
                    AttributeName = attribute.AttributeName,
                    AutoCompleteValues = attribute.AutoCompleteValues,
                    AutoIncrementReference = attribute.AutoIncrementReference,
                    IsOptional = attribute.IsOptional,
                    // AB#5187: the per-assignment override has NO boolean fallback — dropping it
                    // here would silently disable the override for every type, record and
                    // association-role attribute (they all pass through this one method).
                    Ownership = attribute.Ownership,
                    // CK v2 (AB#5668): same single writer for type, record and association-role assignments.
                    Access = attribute.Access,
                };

                ckTypeAttributes.Add(ckTypeAttribute);
            }
        }

        return ckTypeAttributes;
    }

    /// <summary>
    ///     The MongoDB pattern that selects the element rows of every version of the model <paramref name="modelName" />
    ///     (their <c>ckModelId</c> is <c>Name-Version</c>). The name is escaped: it can come from a caller's compiled model,
    ///     and an unescaped <c>Sy.tem.Identity</c> (<c>.</c> is the only regex metacharacter a model name may hold) matched
    ///     the rows of System.Identity - a caller import of an ordinary model then deleted the element rows of a
    ///     service-managed one (AB#9325). The version must start with a
    ///     digit, so the name <c>Foo</c> never selects a model named <c>Foo-Bar</c>.
    /// </summary>
    internal static string ModelElementsPattern(string modelName) => $"^{Regex.Escape(modelName)}-[0-9]";

    /// <summary>
    /// This method deletes the previous version of the model.
    /// </summary>
    /// <remarks>
    /// We want to check if there is a ck model of ANY version is existing here. We retrieve the model version
    /// and delete everything that belongs to this model. This is necessary because we want to be able to
    /// import a model with a different version. 
    /// </remarks>
    /// <param name="session"></param>
    /// <param name="ckModelId"></param>
    /// <param name="mongoDbRepositoryDataSource"></param>
    /// <param name="cancellationToken"></param>
    private async Task DeletePreviousVersion(IOctoSession session, CkModelId ckModelId,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        CancellationToken? cancellationToken)
    {
        var ckModel =
            await mongoDbRepositoryDataSource.CkModels.FindSingleOrDefaultAsync(session, model =>
                model.ModelId == ckModelId.Name);
        if (ckModel == null)
        {
            return;
        }

        await mongoDbRepositoryDataSource.CkRecords.DeleteManyAsync(session,
            Builders<CkRecord>.Filter.Regex(nameof(CkRecord.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkEnums.DeleteManyAsync(session,
            Builders<CkEnum>.Filter.Regex(nameof(CkEnum.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkAttributes.DeleteManyAsync(session,
            Builders<CkAttribute>.Filter.Regex(nameof(CkAttribute.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkAssociationRoles.DeleteManyAsync(session,
            Builders<CkAssociationRole>.Filter.Regex(nameof(CkAssociationRole.CkModelId).ToCamelCase(),
                ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkTypes.DeleteManyAsync(session,
            Builders<CkType>.Filter.Regex(nameof(CkType.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkTypeAssociations.DeleteManyAsync(session,
            Builders<CkTypeAssociation>.Filter.Regex(nameof(CkTypeAssociation.CkModelId).ToCamelCase(),
                ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkTypeInheritances.DeleteManyAsync(session,
            Builders<CkTypeInheritance>.Filter.Regex(nameof(CkTypeInheritance.CkModelId).ToCamelCase(),
                ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkRecordInheritances.DeleteManyAsync(session,
            Builders<CkRecordInheritance>.Filter.Regex(nameof(CkRecordInheritance.CkModelId).ToCamelCase(),
                ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        // CK v2 (AB#5667)
        await mongoDbRepositoryDataSource.CkInterfaces.DeleteManyAsync(session,
            Builders<CkInterface>.Filter.Regex(nameof(CkInterface.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);

        await mongoDbRepositoryDataSource.CkTypeInterfaceImplementations.DeleteManyAsync(session,
            Builders<CkTypeInterfaceImplementation>.Filter.Regex(
                nameof(CkTypeInterfaceImplementation.CkModelId).ToCamelCase(), ModelElementsPattern(ckModel.ModelId)));
        CheckCancellation(cancellationToken);
    }

    /// <summary>
    ///     Preserves extension values from extensible enums before the old version is deleted.
    ///     Extension values (IsExtension = true) are custom values added via the API that should
    ///     survive model imports/updates. Custom values take precedence over construction kit
    ///     defined values with the same key. Key collisions are reported via
    ///     <see cref="ICkModelImportAuditTrail"/> so they surface in the platform event log
    ///     (WI #3324 AC3).
    /// </summary>
    private async Task<IReadOnlyList<ExtensibleEnumValueOverride>> PreserveExtensibleEnumValues(IOctoSession session,
        CkModelId ckModelId, ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource,
        TransientCkModel transientCkModel)
    {
        var overrides = new List<ExtensibleEnumValueOverride>();
        // Find all existing extensible enums for this model
        var existingEnums = await mongoDbRepositoryDataSource.CkEnums.FindManyAsync(session,
            Builders<CkEnum>.Filter.And(
                Builders<CkEnum>.Filter.Regex(nameof(CkEnum.CkModelId).ToCamelCase(), ModelElementsPattern(ckModelId.Name)),
                Builders<CkEnum>.Filter.Eq(x => x.IsExtensible, true)));

        if (existingEnums.Count == 0)
        {
            return overrides;
        }

        // Key the extension values by the version-less enum id (element name and element version, without the
        // model version). CkId equality includes the model version, so a versioned key matched only a re-import of the
        // same version, and every version change (upgrade or downgrade) lost the tenant's values when
        // DeletePreviousVersion removed the old rows. Should rows of several versions of the model name exist, the row
        // of the imported version comes first and each key is taken once.
        var extensionValuesMap = existingEnums
            .Where(e => e.CkEnumId.ModelId.Name == ckModelId.Name)
            .GroupBy(e => e.CkEnumId.ElementId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(e => e.CkEnumId.ModelId.Equals(ckModelId))
                    .SelectMany(e => e.Values.Where(v => v.IsExtension))
                    .DistinctBy(v => v.Key)
                    .ToList());

        // Merge preserved extension values into the new enums
        // Custom values (extensions) take precedence over CK-defined values with the same key
        foreach (var newEnum in transientCkModel.CkEnums.Where(e => e.IsExtensible))
        {
            if (extensionValuesMap.TryGetValue(newEnum.CkEnumId.ElementId, out var extensionValues) &&
                extensionValues.Count > 0)
            {
                foreach (var extensionValue in extensionValues)
                {
                    // Check if CK model defines a value with the same key
                    var existingValue = newEnum.Values.FirstOrDefault(v => v.Key == extensionValue.Key);

                    if (existingValue != null)
                    {
                        // Remove the CK-defined value and replace with the custom extension value
                        newEnum.Values.Remove(existingValue);
                        newEnum.Values.Add(extensionValue);
                        // AB#9787: recorded by the caller after the commit (an aborted attempt records nothing).
                        overrides.Add(new ExtensibleEnumValueOverride(newEnum.CkEnumId, existingValue.Name,
                            extensionValue.Name, extensionValue.Key));
                    }
                    else
                    {
                        // Add new extension value
                        newEnum.Values.Add(extensionValue);
                        _logger.LogDebug(
                            "Preserved extension enum value '{EnumValueName}' (key: {EnumValueKey}) for enum '{CkEnumId}'",
                            extensionValue.Name, extensionValue.Key, newEnum.CkEnumId);
                    }
                }
            }
        }

        return overrides;
    }

    private static void CheckCancellation(CancellationToken? cancellationToken)
    {
        if (cancellationToken is { IsCancellationRequested: true })
        {
            cancellationToken.Value.ThrowIfCancellationRequested();
        }
    }

    private void ProcessCkAttributes(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel)
    {
        if (compiledModel.Attributes != null)
        {
            foreach (var ckAttributeDto in compiledModel.Attributes)
            {
                var ckAttribute = new CkAttribute
                {
                    CkModelId = compiledModel.ModelId,
                    ModelState = ModelState.Importing,
                    CkAttributeId = new CkId<CkAttributeId>(compiledModel.ModelId, ckAttributeDto.AttributeId),
                    AttributeValueType = ckAttributeDto.ValueType,
                    ValueCkEnumId = ckAttributeDto.ValueCkEnumId,
                    ValueCkRecordId = ckAttributeDto.ValueCkRecordId,
                    DefaultValues = ckAttributeDto.DefaultValues?.Select(dv =>
                        AttributeValueConverter.ConvertAttributeValue(ckAttributeDto.ValueType, dv)!).ToList(),
                    Description = ckAttributeDto.Description,
                    // AB#5187: persist BOTH — Ownership is the truth, IsRuntimeState is the
                    // computed mirror (CkAttributeDto.IsRuntimeState == Ownership.IsPreservedOnUpsert())
                    // that an engine which does not know Ownership yet still reads correctly.
                    Ownership = ckAttributeDto.Ownership,
                    IsRuntimeState = ckAttributeDto.IsRuntimeState,
                    // CK v2 Phase 1 (AB#5915)
                    Visibility = ckAttributeDto.Visibility,
                    // CK v2 (AB#6269)
                    SecuritySensitive = ckAttributeDto.SecuritySensitive,
                    MetaData = ckAttributeDto.MetaData?.Select(m =>
                        new CkAttributeMetaData { Key = m.Key, Value = m.Value, Description = m.Description }).ToList()
                };
                transientCkModel.CkAttributes.Add(ckAttribute);
            }
        }
    }

    /// <summary>
    ///     CK v2 (AB#5667): one <see cref="CkInterface" /> document per interface the model declares.
    /// </summary>
    private static void ProcessCkInterfaces(CkCompiledModelRoot compiledModel, TransientCkModel transientCkModel)
    {
        if (compiledModel.Interfaces == null)
        {
            return;
        }

        foreach (var ckInterfaceDto in compiledModel.Interfaces)
        {
            transientCkModel.CkInterfaces.Add(new CkInterface
            {
                CkModelId = compiledModel.ModelId,
                ModelState = ModelState.Importing,
                CkInterfaceId = new CkId<CkInterfaceId>(compiledModel.ModelId, ckInterfaceDto.InterfaceId),
                Description = ckInterfaceDto.Description,
                Attributes = (ckInterfaceDto.Attributes ?? []).Select(a => new CkInterfaceAttribute
                {
                    AttributeId = a.CkAttributeId,
                    AttributeName = a.AttributeName,
                    IsOptional = a.IsOptional
                }).ToList(),
                // CK v2 Phase 1 (AB#5915): completed interface meta-model; empty lists are stored as absent, matching
                // the compiled DTO (which omits them).
                Extends = ckInterfaceDto.Extends is { Count: > 0 } ? ckInterfaceDto.Extends : null,
                Associations = ckInterfaceDto.Associations is { Count: > 0 } ? ckInterfaceDto.Associations : null,
                Methods = ckInterfaceDto.Methods is { Count: > 0 } ? ckInterfaceDto.Methods : null,
                Deprecated = ckInterfaceDto.Deprecated,
                Visibility = ckInterfaceDto.Visibility
            });
        }
    }

    /// <summary>
    ///     Maps the persisted <see cref="CkTypeIndex" /> rows back to the compiled DTO (inverse of the mapping in
    ///     <see cref="ProcessCkTypesAndAssociations" />, AB#7125); <c>null</c> when the type declares none.
    /// </summary>
    internal static List<CkTypeIndexDto>? IndexesOf(ICollection<CkTypeIndex>? indexes)
    {
        if (indexes == null || indexes.Count == 0)
        {
            return null;
        }

        return indexes.Select(i => new CkTypeIndexDto
        {
            IndexType = (IndexTypeDto)i.IndexType,
            Language = i.Language,
            Fields = (i.Fields ?? [])
                .Select(f => new CkIndexFieldsDto { Weight = f.Weight, AttributePaths = f.AttributeNames.ToList() })
                .ToList()
        }).ToList();
    }

    private void ProcessCkTypesAndAssociations(CkCompiledModelRoot compiledModel,
        TransientCkModel transientCkModel)
    {
        if (compiledModel.Types == null)
        {
            return;
        }

        foreach (var ckTypeDto in compiledModel.Types)
        {
            var ckTypeAttributes = ProcessCkTypeAttributes(ckTypeDto.Attributes);

            var textSearchDefinitions = new List<CkTypeIndex>();
            if (ckTypeDto.Indexes != null)
            {
                foreach (var typeIndexDto in ckTypeDto.Indexes)
                {
                    var typeIndex = new CkTypeIndex
                    {
                        IndexType = (IndexTypes)typeIndexDto.IndexType,
                        Language = typeIndexDto.Language,
                        Fields = typeIndexDto.Fields
                            .Select(x => new CkIndexFields { Weight = x.Weight, AttributeNames = x.AttributePaths })
                            .ToList()
                    };

                    textSearchDefinitions.Add(typeIndex);
                }
            }


            var ckType = new CkType
            {
                CkModelId = compiledModel.ModelId,
                ModelState = ModelState.Importing,
                CkTypeId = new CkId<CkTypeId>(compiledModel.ModelId, ckTypeDto.TypeId),
                Description = ckTypeDto.Description,
                IsFinal = ckTypeDto.IsFinal,
                IsAbstract = ckTypeDto.IsAbstract,
                IsCollectionRoot = ckTypeDto.IsCollectionRoot,
                EnableChangeStreamPreAndPostImages = ckTypeDto.EnableChangeStreamPreAndPostImages,
                DisplayNameRule = ckTypeDto.DisplayNameRule,
                DisplayDescriptionRule = ckTypeDto.DisplayDescriptionRule,
                OwnerAttributePath = ckTypeDto.OwnerAttributePath,
                // CK v2 (AB#5669): declared methods, embedded verbatim; null keeps the pre-v2 document shape.
                Methods = ckTypeDto.Methods is { Count: > 0 } ? ckTypeDto.Methods : null,
                // AB#8574: declared write restriction, embedded verbatim; null keeps the document shape.
                WriteAccess = ckTypeDto.WriteAccess,
                // CK v2 Phase 1 (AB#5915)
                Visibility = ckTypeDto.Visibility,
                Derivable = ckTypeDto.Derivable,
                Attributes = ckTypeAttributes,
                Indexes = textSearchDefinitions
            };

            if (ckTypeDto.DerivedFromCkTypeId != null)
            {
                var ckTypeInheritance = new CkTypeInheritance
                {
                    CkModelId = compiledModel.ModelId,
                    ModelState = ModelState.Importing,
                    BaseCkTypeId = ckTypeDto.DerivedFromCkTypeId,
                    InheritorCkTypeId = new CkId<CkTypeId>(compiledModel.ModelId, ckTypeDto.TypeId)
                };
                transientCkModel.CkTypeInheritances.Add(ckTypeInheritance);
            }

            // CK v2 (AB#5667): one row per declared implements entry, persisted verbatim (like the inheritance row).
            if (ckTypeDto.Implements != null)
            {
                foreach (var (ckInterfaceId, position) in ckTypeDto.Implements.Select((id, i) => (id, i)))
                {
                    transientCkModel.CkTypeInterfaceImplementations.Add(new CkTypeInterfaceImplementation
                    {
                        CkModelId = compiledModel.ModelId,
                        ModelState = ModelState.Importing,
                        CkTypeId = new CkId<CkTypeId>(compiledModel.ModelId, ckTypeDto.TypeId),
                        CkInterfaceId = ckInterfaceId,
                        // Review L20: keeps the declared order across the round trip.
                        Position = position
                    });
                }
            }

            if (ckTypeDto.Associations != null)
            {
                foreach (var association in ckTypeDto.Associations)
                {
                    var ckTypeAssociation = new CkTypeAssociation
                    {
                        CkModelId = compiledModel.ModelId,
                        ModelState = ModelState.Importing,
                        RoleId = association.CkRoleId,
                        OriginCkTypeId = new CkId<CkTypeId>(compiledModel.ModelId, ckType.CkTypeId.ElementId),
                        TargetCkTypeId = association.TargetCkTypeId,
                        // CK v2 Phase 1 (AB#5915): interface target (TargetCkTypeId is null then).
                        TargetCkInterfaceId = association.TargetCkInterfaceId,
                        TargetCkAttributeIds = association.TargetCkAttributeIds
                    };
                    transientCkModel.CkTypeAssociations.Add(ckTypeAssociation);
                }
            }

            transientCkModel.CkTypes.Add(ckType);
        }
    }

    private void ValidateAndThrow(IBulkImportResult bulkImportResult)
    {
        if (bulkImportResult.HasError())
        {
            throw OperationFailedException.BulkImportError();
        }
    }

    /// <summary>
    ///     Validates that all system CkTypeId references in the compiled model's types
    ///     match system models that are actually installed in the database.
    ///     Compiled models contain exact versioned references (e.g. System-2.0.7/Entity-1);
    ///     if the installed system model has a different version, the import would fail
    ///     during inheritance resolution with a confusing "unknown CkTypeId" error.
    /// </summary>
    private async Task ValidateSystemReferencesAsync(
        CkCompiledModelRoot compiledModel,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource)
    {
        var mismatch = await FindSystemReferenceMismatchAsync(compiledModel, mongoDbRepositoryDataSource);
        if (mismatch != null)
        {
            throw new ModelValidationException(mismatch.MessageText);
        }
    }

    /// <summary>
    ///     Pre-validates that the system <c>CkTypeId</c> references of a compiled model match the installed system model
    ///     versions. Compiled models contain exact versioned references (e.g. <c>System-2.0.7/Entity-1</c>) that must
    ///     exist in the database. Returns the first mismatch, or null. Read-only; shared by the import and
    ///     <see cref="ValidateModelAsync" /> (AB#8492).
    /// </summary>
    private static async Task<OperationMessage?> FindSystemReferenceMismatchAsync(
        CkCompiledModelRoot compiledModel,
        ICkMongoDbRepositoryDataSource mongoDbRepositoryDataSource)
    {
        if (compiledModel.Types == null) return null;

        // Collect all distinct system model versions referenced in the compiled types
        var referencedSystemVersions = new Dictionary<string, CkModelId>();
        foreach (var type in compiledModel.Types)
        {
            if (type.DerivedFromCkTypeId?.ModelId == null) continue;

            var refModelId = type.DerivedFromCkTypeId.ModelId;
            // AB#5665: a major-qualified reference (System@2/Entity-1) has no version to compare; it is
            // bound to the installed version of that major by the resolver, which fails if there is none.
            if (refModelId.IsMajorQualified) continue;
            if (refModelId.Name == "System" || refModelId.Name.StartsWith("System.", StringComparison.Ordinal))
            {
                referencedSystemVersions.TryAdd(refModelId.Name, refModelId);
            }
        }

        if (referencedSystemVersions.Count == 0) return null;

        // Check each referenced system model against the database.
        // Query by exact CkModelId to avoid LINQ serializer issues with sub-properties.
        using var session = await mongoDbRepositoryDataSource.CreateSessionAsync();
        foreach (var (name, referencedId) in referencedSystemVersions)
        {
            // Try to find the exact referenced version first
            var exactModel = await mongoDbRepositoryDataSource.CkModels
                .FindSingleOrDefaultAsync(session,
                    e => e.Id == referencedId && e.ModelState == ModelState.Available);

            if (exactModel != null) continue; // Exact version is installed, all good

            // Exact version not found — check if a different version is installed
            // by looking for any available model with the same CkModelId
            var anyModels = await mongoDbRepositoryDataSource.CkModels
                .FindManyAsync(session, e => e.ModelState == ModelState.Available);
            var installedModel = anyModels.FirstOrDefault(m => m.Id.Name == name);

            if (installedModel == null) continue; // Not installed at all, let HardResolveAsync handle it

            return CkModelValidationMessages.SystemReferenceMismatch(compiledModel.ModelId, referencedId, name,
                installedModel.Id.Version);
        }

        return null;
    }

    /// <summary>
    ///     The engine refusals that do not depend on the tenant: a CK language this engine does not understand
    ///     (message 91) and a <c>minEngineVersion</c> above this engine (message 126). Null when the engine can hold the
    ///     model. Shared by the import and <see cref="ValidateModelAsync" /> (AB#8492).
    /// </summary>
    internal static OperationMessage? FindEngineRefusal(CkCompiledModelRoot compiledModel)
    {
        if (compiledModel.CkLanguage > CkModelPropertiesDto.MaxSupportedCkLanguage)
        {
            return CkModelValidationMessages.CkLanguageNotSupported(compiledModel.ModelId, compiledModel.CkLanguage,
                CkModelPropertiesDto.MaxSupportedCkLanguage);
        }

        if (!CkEngineVersion.IsSatisfiedBy(compiledModel.MinEngineVersion, CkEngineVersion.Current))
        {
            return CkModelValidationMessages.RequiresNewerEngine(compiledModel.ModelId, compiledModel.MinEngineVersion,
                CkEngineVersion.Current?.ToString(3) ?? "unknown");
        }

        return null;
    }
}
