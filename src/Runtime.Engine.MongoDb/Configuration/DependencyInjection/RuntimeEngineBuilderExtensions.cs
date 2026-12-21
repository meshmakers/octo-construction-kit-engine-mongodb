using Meshmakers.Common.Metrics.Context;
using Meshmakers.Octo.ConstructionKit.Engine.ModelRepositories;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.Configuration.DependencyInjection;
using Meshmakers.Octo.Runtime.Engine.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.PreDocumentModifications;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.Defaults;

using Microsoft.Extensions.DependencyInjection;
using Meshmakers.Octo.Runtime.Engine.MongoDb.UpgradeGuard;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using IMongoTenantBackupService = Meshmakers.Octo.Runtime.Contracts.MongoDb.Services.ITenantBackupService;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Service collection extensions for the MongoDb runtime repository
/// </summary>
public static class RuntimeEngineBuilderExtensions
{
    /// <summary>
    ///     Add the MongoDb runtime repository to the runtime engine builder
    /// </summary>
    /// <param name="builder"></param>
    /// <param name="setupSystemConfigurationAction"></param>
    /// <returns></returns>
    public static IRuntimeEngineBuilder AddMongoDbRuntimeRepository(
        this IRuntimeEngineBuilder builder,
        Action<OctoSystemConfiguration>? setupSystemConfigurationAction = null)
    {
        if (setupSystemConfigurationAction != null)
        {
            builder.Services.Configure(setupSystemConfigurationAction);
        }

        // Add basic construction kits. Hopefully we can leave it at one.
        builder.Services.AddCkModelSystemV2();

        // StreamData CK model (concept §5). The package reference brings the embedded model in,
        // but it only enters the catalog once the source-generated extension method is invoked.
        // Without this call, EnableStreamDataAsync's ImportCkModelAsync(System.StreamData-1.0.0)
        // surfaces as ResolveFailed because the catalog never sees it.
        builder.Services.AddCkModelSystemStreamDataV1();

        // Add services of Persistence module
        builder.Services.AddTransient<IDatabaseCkModelRepository, DatabaseCkModelRepository>();
        builder.Services.AddTransient<IModelRepository>(sp => sp.GetRequiredService<IDatabaseCkModelRepository>());
        // Tenant upgrade guard (CK v2 F2.5, AB#6867): read-only; uses the checker/diff/classifier of the CK engine.
        builder.Services.AddTransient<ITenantUpgradeGuard, TenantUpgradeGuard>();
        builder.Services.AddSingleton<ISystemContext, SystemContext>();
        builder.Services.AddSingleton<IModelLoaderService, ModelLoaderService>();
        builder.Services.AddSingleton<IMetricsContext, MetricsContext>();
        builder.Services.TryAddSingleton<ITenantNotifications, DefaultTenantNotifications>();

        // Shared mXparser formula engine (concept-computed-columns §7), now in the
        // Meshmakers.Octo.Runtime.Engine.Formulas package. Consolidates the formula glue formerly
        // duplicated in the mesh-adapter node and the communication-controller validation service;
        // used by archive computed-column ingest and validation.
        builder.Services.AddFormulaEngine();
        builder.Services.AddTransient<IRepositoryOpsService, RepositoryOpsService>();
        builder.Services.AddTransient<IMongoTenantBackupService, TenantBackupService>();
        // The restore check of service-managed models (System, System.*) between mongorestore and attach.
        builder.Services.AddTransient<RestoreSystemModelGuard>();
        builder.Services.AddTransient<Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing.RestoredTenantSanitizer>();

        builder.Services.AddSingleton<IUserRepositoryAccess, UserRepositoryAccess>();
        builder.Services.AddSingleton<IAdminRepositoryAccess, AdminRepositoryAccess>();

        // Stage 3 / AB#4224 unused-index analysis. Resolves the tenant's IMongoDatabase via
        // ISystemContext + admin client and runs $indexStats on demand — live-query design,
        // no background polling. Singleton because its dependencies are singletons; per-tenant
        // database lookups happen inside each call.
        builder.Services.AddSingleton<IIndexUsageService, IndexUsageService>();

        // AB#4348 durable tenant-lifecycle state. Persists one document per tenant in a non-CK
        // tenant_lifecycle collection in the system database, resolved via ISystemContext + admin client
        // (same pattern as IndexUsageService). Singleton because its dependencies are singletons and the
        // per-call system-database lookup is cheap.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle.ITenantLifecycleStore,
                Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantLifecycle.TenantLifecycleStore>();

        // AB#4690 durable per-service retry queue for tenant setup. Unlike the lifecycle store above (single
        // writer: the asset repository), every service records its own setup failures here so the background
        // retry can drive them to completion instead of losing them with the process that observed them.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle.ITenantSetupRetryStore,
                Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantLifecycle.TenantSetupRetryStore>();

        // AB#5671 persisted CK method handler registry snapshot (F3.2): lets a restarted dispatcher host answer
        // without waiting for the next heartbeat round. Consumed optionally by octo-common-services.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.Methods.ICkMethodHandlerSnapshotStore,
                Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Methods.CkMethodHandlerSnapshotStore>();

        // AB#4945 tenant-database ownership marker (Epic AB#4944). Engine-internal: TenantContext
        // stamps it on create/attach/resolve and the namespace gate consults it on attach so a
        // second OctoMesh instance on the same MongoDB server cannot adopt a database this
        // instance still owns.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.TenantOwnershipStore>();

        // AB#8796 cross-instance view of the tenant registries on the server: which system databases
        // register a tenant database. Read-only; used by the attach guard, the restore guard and the
        // ownership list/stamp operation.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.TenantDatabaseRegistrationLookup>();
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.TenantOwnershipReview>();

        // AB#8672 system-database marker: lets the lookup recognise the system database of an instance
        // that has no tenant yet. Stamped by the system context on create and on EnsureSystemCkModelAsync.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.SystemDatabaseMarkerStore>();

        // AB#8796 ownership conflicts seen on tenant resolve (a marker of another instance); the
        // system context health check reports Degraded while there is one.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.TenantOwnershipConflictTracker>();
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership.ITenantOwnershipConflicts>(sp =>
                sp.GetRequiredService<Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.TenantOwnership.TenantOwnershipConflictTracker>());

        // AB#4812 durable display-rule backfill sweep tasks. The import hook (TenantContext) enqueues a
        // task per type whose display rules changed; the sweep background service (opt-in via
        // AddDisplayRuleSweepBackgroundService) drains them lease-protected.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules.IDisplayRuleSweepStore,
                Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.DisplayRules.DisplayRuleSweepStore>();
        // AB#5945 operator-triggered recompute: enqueues the same sweep tasks for all rule-bearing types.
        builder.Services
            .AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules.IDisplayRuleRecomputeService,
                Meshmakers.Octo.Runtime.Engine.MongoDb.DisplayRules.DisplayRuleRecomputeService>();

        // Stage 2B explain cache — singleton, shared between admin and user MongoDB
        // connections so a tenant query's explain finishes wherever the listener that
        // dispatched it ran, and is reachable from the Diagnostics read endpoint. Disabled
        // when SlowQueryExplainEnabled=false (the cache is still constructed with capacity 0
        // so the buffer-join wiring stays uniform; ShouldCapture short-circuits and Set is a
        // no-op, so no probe ever fires).
        builder.Services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IOptions<OctoSystemConfiguration>>().Value;
            var capacity = cfg.SlowQueryExplainEnabled ? cfg.SlowQueryExplainCacheCapacity : 0;
            return new SlowQueryExplainCache(
                capacity,
                TimeSpan.FromSeconds(cfg.SlowQueryExplainCooldownSeconds));
        });

        // Slow-query ring buffer — one per service process, shared between admin and user
        // MongoDB connections so the Refinery Studio Diagnostics surface sees every slow
        // command regardless of which connection issued it. Capacity is locked at startup;
        // changing OctoSystemConfiguration.SlowQueryBufferSize requires a service restart.
        // The buffer is joined with the explain cache at construction so GetSnapshot and
        // GetGroupedSnapshot stamp each entry's Explain field automatically.
        builder.Services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IOptions<OctoSystemConfiguration>>().Value;
            var explainCache = sp.GetRequiredService<SlowQueryExplainCache>();
            return new SlowQueriesBuffer(cfg.SlowQueryBufferSize, explainCache);
        });

        // Add pre-document modification services, once each: a second registration of the repository must not run
        // the number modifier twice (it would take the number it handed out for one the caller supplied). The range
        // validator runs first: a number range that is
        // not valid is refused before anything is numbered or written in the batch.
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Transient<IPreDocumentModification<RtEntity>, AutoIncrementRangeValidator>());
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Transient<IPreDocumentModification<RtEntity>, AutoIncrementModifier>());
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Transient<IPreDocumentModification<RtEntity>, DisplayNameModifier>());

        // AB#9755: partial updates of a number range are checked by the same rules before anything is written.
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Transient<IPreDocumentUpdateValidation<RtEntity>, AutoIncrementRangeValidator>());

        // An update that releases a document of a range with release configuration numbers it in the same write.
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Transient<IPreDocumentUpdateModification<RtEntity>, AutoIncrementModifier>());

        // Register MongoDB-specific CK model migration support by default
        // This enables automatic migration detection when CK models are updated
        builder.Services.AddSingleton<IRuntimeRepositoryProvider, MongoRuntimeRepositoryProvider>();

        // AB#7997: the runtime import adds a column a seed declares for an activated archive through the archive
        // lifecycle of the tenant instead of writing the definition without its storage.
        builder.Services.TryAddSingleton<IArchiveLifecycleServiceProvider, Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.TenantArchiveLifecycleServiceProvider>();

        // AB#7991: blueprint install and update activate the archives a seed creates and queue the backfill of new rollups.
        builder.Services.TryAddSingleton<IStreamDataTenantServicesProvider, Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.TenantStreamDataServicesProvider>();

        MongoRepositoryClient.RegisterSerializers();

        return builder;
    }

    /// <summary>
    /// Adds MongoDB-specific blueprint support to the runtime engine.
    /// This enables creating tenants with blueprints and managing blueprint history.
    /// </summary>
    /// <param name="builder">The runtime engine builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// Replaces the default in-memory <see cref="ITenantBlueprintHistory"/> and
    /// <see cref="ITenantBlueprintInstallations"/> registrations with the
    /// CK-entity-backed implementations from the Engine assembly. Those store
    /// blueprint registry rows as <c>System/BlueprintHistory</c> and
    /// <c>System/BlueprintInstallation</c> entities inside the tenant's own
    /// runtime repository, so the rows live in the same Mongo database as the
    /// seed entities they describe (no cross-tenant writes to the system DB).
    ///
    /// You must also call <c>AddBlueprints()</c> from the Engine assembly to
    /// register <c>IBlueprintService</c> and related services.
    ///
    /// Usage:
    /// <code>
    /// services.AddRuntimeEngine()
    ///     .AddBlueprints()                // From Engine assembly
    ///     .AddMongoDbRuntimeRepository()
    ///     .AddMongoBlueprintSupport();    // From MongoDB assembly
    /// </code>
    /// </remarks>
    public static IRuntimeEngineBuilder AddMongoBlueprintSupport(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddTransient<ITenantBlueprintHistory, EntityTenantBlueprintHistory>();
        builder.Services.AddTransient<ITenantBlueprintInstallations, EntityTenantBlueprintInstallations>();

        return builder;
    }

    /// <summary>
    /// Adds MongoDB-specific CK model migration support to the runtime engine.
    /// This enables migration of CK models across tenants using MongoDB persistence.
    /// </summary>
    /// <param name="builder">The runtime engine builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// Note: This method is no longer required to be called explicitly.
    /// The IRuntimeRepositoryProvider is now automatically registered by AddMongoDbRuntimeRepository().
    /// This method is kept for backwards compatibility but is essentially a no-op.
    ///
    /// The ICkModelMigrationService, ICkMigrationParser, and ICkModelMigrationPathProvider
    /// are already registered in Runtime.Engine.
    /// </remarks>
    [Obsolete("IRuntimeRepositoryProvider is now registered automatically by AddMongoDbRuntimeRepository(). This method is kept for backwards compatibility.")]
    public static IRuntimeEngineBuilder AddMongoCkModelMigrationSupport(this IRuntimeEngineBuilder builder)
    {
        // Override the default RuntimeRepositoryProvider with MongoDB-specific implementation
        builder.Services.AddSingleton<IRuntimeRepositoryProvider, MongoRuntimeRepositoryProvider>();

        return builder;
    }

    /// <summary>
    /// Registers the rollup orchestrator background service (rollup-archives concept §5) and a
    /// default <see cref="IRollupTenantSource"/> backed by
    /// <see cref="RollupOrchestratorOptions.TenantIds"/>. Composition roots that need dynamic
    /// tenant discovery (Mongo-driven, RabbitMQ-event-cached) should call this method and then
    /// register their own <see cref="IRollupTenantSource"/> after it — the last registration wins
    /// because the default uses <see cref="ServiceLifetime.Singleton"/> with
    /// <c>TryAddSingleton</c>.
    /// </summary>
    /// <remarks>
    /// Bind options from your configuration root like
    /// <c>configuration.GetSection("StreamData:Rollup")</c> before calling this method, or rely
    /// on the defaults (30 s tick, 30 s startup delay, empty tenant list).
    /// </remarks>
    public static IRuntimeEngineBuilder AddRollupOrchestratorBackgroundService(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RollupOrchestratorOptions>();
        builder.Services.TryAddSingleton<
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource,
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ConfigBasedRollupTenantSource>();
        builder.Services.AddHostedService<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RollupOrchestratorHostedService>();

        return builder;
    }

    /// <summary>
    /// Registers the recompute orchestrator background service (AB#4184). Reuses the same
    /// <see cref="Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource"/> as the
    /// rollup orchestrator for the active tenant set; bind options from
    /// <c>StreamData:Recompute</c> or rely on the defaults (60 s tick, 60 s startup delay). Call
    /// <see cref="AddRollupOrchestratorBackgroundService"/> as well so a tenant source is wired.
    /// </summary>
    public static IRuntimeEngineBuilder AddRecomputeOrchestratorBackgroundService(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RecomputeOrchestratorOptions>();
        builder.Services.TryAddSingleton<
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource,
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ConfigBasedRollupTenantSource>();
        builder.Services.AddHostedService<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RecomputeOrchestratorHostedService>();

        return builder;
    }

    /// <summary>
    /// Registers the computed-column backfill background service (AB#8002). Adding a computed column
    /// or changing its formula only queues the backfill; this service runs the queued backfills one
    /// after the other, outside any request. Reuses the
    /// <see cref="Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource"/> of the rollup
    /// orchestrator for the tenant set; bind options from <c>StreamData:ComputedColumnBackfill</c> or rely
    /// on the defaults (15 s tick, 30 s startup delay). Every host that serves the computed-column
    /// mutations must call it, or queued backfills never run.
    /// </summary>
    public static IRuntimeEngineBuilder AddComputedColumnBackfillBackgroundService(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ComputedColumnBackfillOptions>();
        builder.Services.TryAddSingleton<
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource,
            Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ConfigBasedRollupTenantSource>();
        builder.Services.AddHostedService<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ComputedColumnBackfillHostedService>();

        return builder;
    }

    /// <summary>
    /// Registers the display-rule backfill sweep background service (AB#4812). It drains the
    /// durable sweep tasks that CK model imports enqueue when a type's display rules change and
    /// recomputes rtDisplayName/rtDisplayDescription for the affected entities. Bind options from
    /// <c>DisplayRules:Sweep</c> or rely on the defaults (60 s tick, 60 s startup delay, page size
    /// 500, 10 attempts).
    /// </summary>
    public static IRuntimeEngineBuilder AddDisplayRuleSweepBackgroundService(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<Meshmakers.Octo.Runtime.Engine.MongoDb.DisplayRules.DisplayRuleSweepOptions>();
        builder.Services.AddHostedService<Meshmakers.Octo.Runtime.Engine.MongoDb.DisplayRules.DisplayRuleSweepHostedService>();

        return builder;
    }

    /// <summary>
    /// Applies the server-side time limit to the runtime-entity queries of this host (AB#8897): every query and count
    /// by type, by id, by type with navigation and by CK interface is sent to MongoDB with <c>maxTimeMS</c> =
    /// <see cref="RuntimeQueryOptions.MaxTimeMs" /> (default 120 s, 0 = off). A query that exceeds it ends with
    /// <see cref="RuntimeQueryTimeoutException" />; one that completes after more than 80 % of it is logged as a warning.
    /// Batch paths override the limit at the call site with <see cref="RuntimeQueryTimeLimit" />.
    /// </summary>
    /// <remarks>
    /// Without this call runtime queries run without a limit (opt-in per host). Bind the options from your
    /// configuration, e.g. the <c>RuntimeQuery</c> section (<see cref="RuntimeQueryOptions.SectionName" />); unbound
    /// they keep the default. Association and deep-graph queries are not covered yet.
    /// </remarks>
    public static IRuntimeEngineBuilder AddRuntimeQueryTimeLimit(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<RuntimeQueryOptions>();
        builder.Services.TryAddSingleton<RuntimeQueryTimeLimitSettings>();

        return builder;
    }

    /// <summary>
    /// Makes unbounded runtime-entity reads of this host visible (AB#9824): every read by type, by id (above the
    /// limit), by type with navigation, of association targets and of deep graphs without <c>take</c> or with a
    /// <c>take</c> above <see cref="RuntimeReadGuardOptions.MaxTake" /> (default 1000, <c>int.MaxValue</c> included)
    /// logs one warning (event id 41001, <c>RuntimeReadGuard.UnboundedRead</c>) per pipeline execution and node and
    /// counts <c>octo.engine.runtime_read.unbounded</c>. The caller comes from
    /// <see cref="Meshmakers.Octo.Runtime.Contracts.Repositories.RuntimeReadScope" />; reads outside a pipeline are
    /// reported with caller <c>unknown</c>, at most once per tenant, CK type and hour. The guard itself never caps,
    /// refuses or changes a read; AB#8911 registers <see cref="RuntimeReadCapPolicy" />, which the node reads with a
    /// configured take ask before they read (<c>DefaultTake</c>, <c>MaxResultTake</c>, mode <c>Enforce</c>).
    /// </summary>
    /// <remarks>
    /// Opt-in per host; the mesh adapter calls it for its pipeline nodes. The asset repository does not: its GraphQL
    /// API has its own runtime query guard, so a read is never counted twice. Bind the options from your
    /// configuration, e.g. the <c>RuntimeReadGuard</c> section (<see cref="RuntimeReadGuardOptions.SectionName" />:
    /// <c>Mode</c> <c>Off</c> | <c>Warn</c> | <c>Enforce</c>, <c>MaxTake</c>, <c>DefaultTake</c>, <c>MaxResultTake</c>);
    /// unbound they keep the defaults (<c>Warn</c>, 1000, no caps). When the section cannot be bound, the
    /// guard reads the raw <c>RuntimeReadGuard:Mode</c> and <c>:MaxTake</c> from the host's registered
    /// <c>IConfiguration</c> and fails closed in <c>Enforce</c>; that needs the options bound from the root section
    /// <c>RuntimeReadGuard</c> (a host that binds another path, or registers no <c>IConfiguration</c>, gets <c>Warn</c>).
    /// The counter is exported on the meter of <c>AddObservability()</c>.
    /// </remarks>
    public static IRuntimeEngineBuilder AddRuntimeReadGuard(this IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions<RuntimeReadGuardOptions>();
        builder.Services.AddMetrics();
        builder.Services.TryAddSingleton<RuntimeReadGuardMetrics>();
        builder.Services.TryAddSingleton<RuntimeReadGuard>();
        // AB#8911, AB#11347: the limits of the node reads, on the guard's settings, metrics and log.
        builder.Services.TryAddSingleton(sp => new RuntimeReadCapPolicy(sp.GetRequiredService<RuntimeReadGuard>()));

        return builder;
    }
}
