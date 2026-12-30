# Changelog

## Unreleased

- AB#5373 New: `ITenantContext.GetIndexStatesAsync` reads per CK type which declared indexes are applied, failed or missing.
  The indexes in the database decide, so an index is missing also when no state was ever recorded; the recorded states add
  the error and the time. The number of queries does not depend on the number of types, plus one index list per collection.
  The error texts hold no entity values: a duplicate key error ends at the key, for every caller. Read-only, no CK model
  change, the import and its log line for a failed build are unchanged. Docs: `docs/index-states.md`. Tests:
  `CkIndexStatesTests`, `IndexErrorTextTests`, `IndexStateServiceLogTests`.
- AB#11587 New: a host declares with `RuntimeReadCapPolicy.Apply(..., handlesLimited)` whether it handles
  `RuntimeReadCapOutcome.Limited`. With `false` a read without `take` is refused in `Enforce` instead of running without a
  bound. The existing `Apply` is unchanged; a later version refuses there too, so hosts should move to the new overload.
- AB#11586 Fix: an aggregation within its entity and group bound is no longer reported as an unbounded read (event 41001,
  counter `octo.engine.runtime_read.unbounded`), in `Warn` and in `Enforce`. Above a bound nothing changes: 41006 is
  logged, and in `Warn` 41001 as well.
- AB#11302 New: the content of a blueprint backup (`snapshotJson` of `System/BlueprintBackup`) is masked in every
  rendered MongoDB command (Debug command log, slow-query WARN line and buffer, explain preview), before truncation and
  case-insensitively, as a known credential name (`MongoCommandSensitiveAttributeNames`). A backup can hold the plain
  text of an attribute that the same update turns into a Secret. Integration tests against MongoDB cover the backup of
  the engine (changed, added and deleted entities, base and derived types, associations, parts, an aborted save, one
  update at a time, a backup that is too large); the backup stays `Off` by default.
- AB#11317 Fix (**behaviour change**): an archived (deleted) entity can no longer be updated or replaced through a tenant
  repository. The write is refused with `EntityNotFoundException`, with the same message as for an id that does not
  exist, for every caller (system sessions included); the entity is unchanged and gets no auto-increment number. In a
  transaction no number is consumed at all.
  Before, releasing a deleted draft by its rtId took a number, so the released documents got a gap, and a replace without
  an `rtState` silently made the entity active again. Filter updates and replaces select active entities only. A change
  set with one archived entity is refused as a whole, like one with a missing entity. Each refusal is logged as a
  warning with the code `ARCHIVED_ENTITY_WRITE_REFUSED`, tenant, CK type and rtId. Unchanged: deletes of an archived
  entity (archive, erase), an update that archives an active entity, bulk import and blueprint seeds, the maintenance
  repository, the `ForMigrationAsync` methods and the tenant restore. The recompute state of a deleted stream data archive is no longer
  written. Details and the remaining gaps without a transaction:
  `docs/runtime-write-semantics.md`, "Updating an archived entity". **Release order:** the communication controller and
  octo-ai-services with their parts of AB#11317 run first; on prod-1 AB#11342 runs before.
- AB#11347 Fix (breaking in Enforce): the limits of node reads no longer cut a result. In `Enforce` a read without `take`
  is complete up to `RuntimeReadGuard:DefaultTake` and the host must fail it above
  (`RuntimeReadCapOutcome.Limited`, `RuntimeReadCapDecision.IsLimitExceeded`); `RuntimeReadCapOutcome.Capped` is no longer
  produced. `DecidePerOrigin` decides association targets. Event 41003 (`LimitExceeded`, before `CappedRead`) now means
  that a node failed, never that a read was complete. The constant `RuntimeReadCapPolicy.CappedModeLabel` and the metric
  label `mode=capped` are gone, and so are `RuntimeReadCapEvents.CappedRead` and the `init` accessor of
  `RuntimeReadCapDecision.WouldRefuseInEnforce`: hosts built against an earlier version must be rebuilt. Every host must
  handle `Limited` with `IsLimitExceeded` before a cluster runs `Enforce`; a host that does not runs a read without `take`
  unbounded.
- AB#11348 Fix: in `Warn` `DefaultTake` and `MaxResultTake` are the planned limits and change no result. The host reports
  each read when the hits are known (`RuntimeReadCapPolicy.Report`); the cases `ok`, `paged`, `would_fail` (event 41007),
  `would_refuse` (41005), `not_configured` (41008), `failed` and `refused` are the label `case` of the new counter
  `octo.engine.runtime_read.node_reads`. Event 41009 proves that a read at a node path ran within its
  limit (at most once per hour, process and lease; never count the lines); 41008 and 41009 together are at most 5000 lines per process and hour, 41010 says when that is reached.
  Set the limits on a cluster in `Warn` only when all its adapters have this version and the `Sdk.MeshAdapter` with
  AB#11347: older ones cut.
- AB#11308 New: an aggregation through the engine loads at most 10000 entities while `MaxResultTake` is unset (`Enforce`
  refuses, `Warn` only reports). Event 41006 names node and pipeline.
- AB#11227 Fix (breaking in Enforce): the two read paths outside the query filter honour the caller's read rule (data
  policies and the default reader rule of AB#10501), a precondition for switching any cluster to Enforce.
  - Subscriptions: new `ITenantRepository` overloads `WatchRtEntitiesAsync(IOctoSession, …)` and
    `WatchToRtAssociationsAsync(IOctoSession, …)` judge the caller once, at subscribe time (change events bypass the
    read filter). The caller must fully read the watched type and every type derived from it (an association: its
    origin and its target type); otherwise the subscription is refused with the new `ReadAccessDeniedException`
    (`DeniedCkTypeId` names the type). A type a policy grants only owned-only refuses too. In AuditOnly the subscription
    starts and the would-deny read is published as `DataPermissions.DefaultReadViolation`. System sessions are not
    judged. The overloads without a session stay for system-owned watches (mesh adapter triggers); every caller-requested
    subscription must use the session overload. The decision is taken at subscribe time: a role removed later does not
    end a running subscription.
  - Autocomplete: `ExtractAutoCompleteValuesAsync` applies the caller's read filter before it groups the attribute
    values (each row judged by its stored type), so a caller without a reader role gets no value in Enforce; system
    sessions and unrestricted callers keep the unfiltered pipeline. Known limitation: the grouped result is still not
    mapped onto `AutoCompleteText` (`Text` null, `OccurrenceCount` 0). Mapping it waits for a type-level read check in
    the bot's attribute value aggregator, which runs on a system session and stores the values in the CK model.
  - Point reads by id: `GetRtEntityByRtIdAsync` (both overloads) applies the caller's read filter like every query
    (enforced data policies and the default reader rule in Enforce). An entity the caller may not read is returned as
    `null`, exactly as a missing id; services that answer `null` with NotFound now do so for a hidden entity. Before, the
    document was read by its id alone, so any caller who knew an id read it (Tyr's finding on AB#10501, CVSS 6.5). In
    AuditOnly the entity is returned and the would-deny read is published. System sessions are not judged. Write checks
    read raw with `GetRawRtEntitiesByRtIdAsync` (engine).
  - Tests `DefaultReaderRuleSubscriptionTests`: role-less client and unrelated role refused / no value, reader role and
    system subscribe and get every value, AuditOnly subscribes and reports.
  - Known limitation: the mesh adapter's `FromWatchRtEntity` trigger stays on the sessionless overload as a
    system-owned watch, so the read rule does not judge it. Pipelines are configured only with privileged roles
    (communication management), which read every open type anyway (decision for AB#11219, tracked on S6). Details in
    octo-construction-kit-engine `docs/data-permissions.md`.

- AB#8917 New: aggregation bound of the runtime queries (Feature AB#10603). `RuntimeAggregationBound.Use(new
  RuntimeAggregationLimits(maxEntities, maxGroups, enforce) { OnExceeded = ... })` sets the bounds of an asynchronous
  flow (AsyncLocal; the asset repository sets them per GraphQL request); a query captures them when it is built. A
  scalar or grouping aggregation (also on association targets) above `MaxEntities` or `MaxGroups` is reported to
  `OnExceeded` and, with `enforce`, refused with `RuntimeAggregationLimitExceededException` (`CkTypeId`: the runtime CK
  type id, without version) before any value or group
  is computed; an unpaged aggregation then reads at most `MaxEntities + 1` documents (an association navigation per
  origin, after the data-permission filter). Groups are counted with the grouping's own key equality; with `enforce`
  the count stops at `MaxGroups + 1`. Without a scope the host's runtime
  read guard (`AddRuntimeReadGuard`, mesh adapter) supplies the bounds: entities `RuntimeReadGuard:MaxResultTake`
  (unset: not bounded), groups the new `RuntimeReadGuard:MaxGroups` (default 1000); Warn reports (event 41006, metric
  `octo.engine.runtime_aggregation.above_limit`), Enforce refuses, Off is unbounded. **No scope and no read guard: no
  bound, as before** (e.g. octo-mcp-service, which keeps its interim check of AB#10356). Results below the bounds are
  unchanged. The grouping is not pushed into MongoDB (`$group`); that is a follow-up. Docs: `docs/runtime-read-guard.md`,
  section "Aggregation bounds".

- AB#10501 Fix (breaking in Enforce): the read filter applies the default reader rule of the engine
  (`DataPermissions:DefaultReaders`, AuditOnly by default). With a default deny (`RtDataSecurityQueryFilter.DefaultDeny`,
  a caller outside the broad reader set) `DataSecurityFilterRenderer` leaves out the "unprotected type" branch: a row
  passes only when its stored type is allowed, or owned-only and owned by the caller; with nothing readable the
  predicate matches no row. The deep-graph pruning, the association count criteria and the interface query judge
  types through the filter's `IsFullyReadable`, `IsProtected` and `IsAlwaysDenied`. In AuditOnly
  `TenantRepository` publishes `DataPermissions.DefaultReadViolation` when the queried type or a derived type would be
  denied (aggregated per tenant, subject, type and path), and also for the types the query reaches beyond its root:
  direct association targets (`GetRtAssociationTargetsAsync`, both directions), the navigation targets of graph-by-type
  queries and counts (`GetRtEntitiesGraphByTypeAsync`, `CountRtEntitiesGraphByTypeAsync`, nested navigations included)
  and of graph-by-id queries (`GetRtEntitiesGraphByIdAsync`), and every node of a deep graph (both overloads, also
  when an enforced data policy of the tenant prunes it). Each reached type that would be denied is reported once per
  read under its own `CkTypeId`; with the rule `Off` or `Enforce` nothing is computed for it. Known limitations of the
  survey: a legacy inbound navigation names its declared target type, not the origin type the query resolves; a
  deep-graph association without a target type is not reported (`Enforce` denies it); a `GraphDirections.Any`
  association read counts each target type twice in `octo.datapermissions.audit.violations` (the aggregated events are
  not doubled). **Not covered yet:** watch subscriptions (`WatchRtEntitiesAsync`, association watch) apply no read filter; closing them is
  part of the service wiring (AB#11219 S2) and a precondition for `Enforce` on any cluster. Needs the engine package of
  the same change; merge the engine PR first. No CK model change.

- AB#9629 New: optional `OctoSystemConfiguration.HeartbeatIntervalMs` (environment variable
  `OCTO_System__HeartbeatIntervalMs`, 500..3,600,000 ms) sets the heartbeat interval of the MongoDB driver for both
  repository clients (admin and user). Absent (the default), the driver's own default (10 s) applies, so production
  behaviour is unchanged. Test hosts set 500 ms: the driver arms the next heartbeat delay as a timer that is not
  cancelled when the client is disposed, and that timer keeps the execution context it was created in - and with it a
  disposed test host - alive until it fires (up to 10 s). Covered by `MongoRepositoryClientHeartbeatIntervalTests`.

- AB#10878 Fix: a CK cache load that meets an import or in-place upgrade of a CK model (its row replaced by an
  `Importing` row, not yet flipped to `Available`) no longer publishes a cache without that model. Before, a model no
  other Available model depends on (a leaf such as `System.Identity`) was silently left out, and every lookup of its
  types failed with "RtCkTypeId '...' not found in CkCache" until the next reload (the stale-cache self-heal reloads at
  most once a minute) - on a replica whose cache was dropped by the pre-update notification of another replica's
  upgrade, e.g. the identity data protection key ring. `ModelLoaderService` now refuses such a snapshot
  (`CkModelsImportingException`) when asked to by the new overload `IModelLoaderService.LoadAsync(...,
  refuseWhileModelsImport)`; it is a default interface member that calls the unchanged three-parameter `LoadAsync`, so
  existing implementers of `IModelLoaderService` need no change (they never refuse). `TenantRepository` waits for the
  running import of those models within the AB#8677 budget (2 min) and loads again. When the import still runs at the
  end of the budget (or the wait fails), the load throws the `CkModelsImportingException` marked as
  `CkModelImportInProgress` (callers such as tenant setup retry); when the running imports cannot be read, it looks once
  more and then throws it unmarked - a cache without the model is never published while its import may run. Only an
  `Importing` row confirmed to have no running import (a failed import's leftover) is looked at once more and then
  loaded as before, without the model. New `ICkCacheService.TryUnloadTenant` extension: drops a tenant's
  cache without the "CkCache for tenant not found" race of two concurrent invalidations (`IsTenantLoaded` + `Unload`);
  used at every invalidation in this repository. Covered by `CkCacheLoadDuringImportTests`,
  `TenantRepositoryCacheLoadDuringImportTests` and `ModelLoaderServiceCompatibilityTests`.

- AB#8902 New: runtime queries read only the attributes the caller selects (`RtEntityQueryOptions.SelectedAttributes`
  of the engine). The by-type, by-id, graph-by-type and graph-by-id queries end every pipeline that returns entities
  (page, items, enrichment, the enrichment of cached ids) with a `$project` that excludes the CK attributes of the
  queried types the caller did not select and the query does not name itself (field filters, attribute search, sort,
  geospatial filters, aggregations). The stage comes after every `$match`, `$sort`, `$skip` and `$limit`; the number and
  kind of the pipelines and the count pipelines are unchanged. An exclusion cannot drop a system field, a top-level
  data-permission field or `_associations`; an attribute stored outside the CK model is still read. A CK owner attribute
  (AB#4978) is a CK attribute: the data-permission `$match` compares it before the `$project`, and the returned entity
  holds it only when it is selected. Without a selection
  nothing changes. Navigation targets embedded by a graph query are not narrowed. No CK model change.
  The direct association targets (sorted, standard and reversed path of dense origins), the indirect targets and the
  interface query (over the attributes of every implementer) project the selection too, again after every `$match`
  (the data-permission filter included), `$sort` and `$limit` - the standard direct path as its last stage, not inside
  its per-edge target lookup; their count-only forms are unchanged. Projected entities are read models: saved as an update
  they keep the unselected attributes. Every query that applied an exclusion marks its entities, and the engine
  refuses a replace or insert of a marked entity with a `RuntimeRepositoryException` before anything is written
  (fail closed); a replace needs an entity read without a selection.

- AB#10748 New: dry run of the node read cap in mode `Warn`. A `GetRtEntitiesByType@1` or `GetQueryById@1` read
  that mode `Enforce` would refuse with the same settings (no take and no `DefaultTake`, or a take above
  `MaxResultTake`, else `MaxTake`) now logs a warning (event 41005, `RuntimeReadGuard.WouldRefuseRead`: tenant, node
  type and path, CK type, take, Enforce limit) once per execution and node, outside an execution once per tenant, CK
  type and hour, and counts `octo.engine.runtime_read.unbounded` with `mode=would_refuse`. A read that `Warn` caps
  (event 41003) and `Enforce` would refuse reports both. No read changes in `Off`, `Warn` or `Enforce`;
  `RuntimeReadCapDecision` gets `WouldRefuseInEnforce` and `EnforceLimit` (`docs/runtime-read-guard.md`, "Dry run
  of Enforce", with the Dash0 query of the 7-day gate). No CK model change.

- AB#11129 Fix: an indirect association navigation (`GetIndirectRtAssociationTargetsAsync`, GraphQL
  `includeIndirect: true`) returned its targets in an order that could change between identical calls, also with a
  sort order, so pages repeated or skipped targets. `MultipleOriginIndirectAssociationsRtQuery` grouped the targets
  with `$addToSet` (no order) and applied the caller's sort only inside the `$lookup`, where it orders one target per
  association. The targets of each origin are now sorted after the group and before `$slice`: by the caller's keys and
  then by rtId, or by rtId ascending without a sort (`docs/runtime-query-paging.md`, "Order of an indirect
  association navigation"). Count-only, a page past the end, totals and the direct navigations are unchanged; no
  further read. `$sortArray` needs MongoDB 5.2 or later (FCV 5.2+), which the query already required. No CK model
  change.

- AB#9381 Fix: a tenant restore no longer takes over another tenant's identities or platform-owned values
  (`docs/tenant-restore-takeover.md`). `RestoredTenantSanitizer` strips the restored, unattached database of shadow
  users and clients (`xt_`, or a name stored as anything but a plain string, such as `{ "_v": "xt_…" }`), client
  mirror copies and foreign mirror rows, OAuth tokens, grants and sessions, data
  protection keys, verified external identifiers, secret defaults, `System.Ai` credentials and every
  sync origin not kept from the own archive. An archive whose ownership marker does not name the restoring tenant of
  this installation is foreign: its `System.Identity` data is dropped unless the new optional `keepIdentity` is set
  (`ITenantBackupService`/`ISystemContext.RestoreTenantAsync`; clones use it, so a clone and any archive dumped from it
  carry no sync origins, `AiTokenLease`, `AiCredentialBinding` or `AiCredentialTicket` entities, client mirror rows,
  data protection keys or verified external identifiers). New `CommandResult.IdentityHandling`. Known limitations, fixed in the follow-up change: `System.Ai`
  credentials are removed by the types `AiTokenLease`, `AiCredentialBinding` and `AiCredentialTicket` themselves, not
  by a type a tenant model derives from them; the sealed caller and caller access token of a pipeline execution, the
  MCP server address of an AI configuration (`McpServerUrl`) and the AutoIncrement counters are taken over as-is. Also the restore side of AB#10773. No CK model change.

- AB#10448 Fix: an indirect association navigation (`GetIndirectRtAssociationTargetsAsync`, GraphQL
  `includeIndirect: true`) returned no target and a total of 0 for every target type of a CK model at major version 2
  or higher. `MultipleOriginIndirectAssociationsRtQuery` compared the stored association type id (`RtCkId`, no model
  version) with the versioned `CkId` (`Basic-2/TreeNode`); it now compares with `ToRtCkId()`. Models at major
  version 1 matched by chance and keep their results. No other query in `Repositories/Query` compares an association
  type id with a `CkId`. No CK model change.

- AB#10588 Test: `ImportDuringUpgrade_GetsTheLockAfterTheCurrentCollection_AndTheUpgradeFinishesTheRest` is
  deterministic. It awaited the imports only at the release of a later section, so the section before it could read
  the metadata while the import's model was still Importing (the import sets it Available after it released the lock);
  then the remaining collections of that model were left for the next run and the same-run assertion failed under load.
  The barrier now sits at the yield of the section the import waited for, outside the lock and before the next section
  reads the metadata; every assertion is unchanged. `docs/runtime-query-paging.md` no longer says that a collection an
  import created meanwhile is always upgraded in the same run. No engine change.

- AB#10955 New: the CK method caller keys `authorization.allowParentTenantAdministration` and
  `authorization.anyTenantCaller` (engine) are persisted in the method's embedded authorization document only when set
  (`SetIgnoreIfDefault`), so documents of models without them stay byte-identical, and a document written before the
  fields reads back as `false` (no caller is admitted that the model did not declare). Covered by the reflection
  round-trip gate (kitchen sink) and `CkMetaModelLegacyDocumentTests`.

- AB#10868 Fix (breaking for implementers of `IRepositoryOpsService`): `IRepositoryOpsService.ExecuteMongoShellCommandAsync`
  and its implementation are removed. It ran an arbitrary `mongosh --eval` string with the service's MongoDB admin
  account and had no caller in any OctoMesh repository; keeping it only left an unused path to admin rights. An
  implementation of the interface outside this repository drops the method; nothing else changes.

- AB#10655 Fix: a page of association records of several origins (`GetRtAssociationsAsync` with `Take > 0`, the asset
  repository's `associations { definitions(first: N) }`) holds and returns at most `Skip + Take` records per origin and
  direction (`n`, the largest limit of the call's origins; an origin with a smaller limit is cut to it when read). The
  data source overrides the engine's new `GetRtAssociationParentPagesAsync` with one aggregate per CK type and direction
  (`$match` → `$group` with `$firstN` → `$unwind`, no hint and no sort, so the planner keeps the order of the previous
  read, an aggregate with the same `$match`); before, every matching record of every origin was loaded and paged in
  memory. No more commands than before; items, order and totals unchanged. The server still examines every matching
  record of the origins; only the records it holds and returns are bounded. Needs the engine package with `GetRtAssociationParentPagesAsync` and MongoDB 5.2 or later
  (`$firstN`). `docs/runtime-query-paging.md` ("Association records of several origins").

- AB#10662 Test: an integration test proves that the count-only form (`Take = 0`) counts on the server: every
  association read is an aggregate whose `$group` only counts and returns one document per origin, with the totals of
  the item form, for every direction and filter.
- AB#10609 Test: the `TenantLifecycleStore` tests no longer depend on the tenants other tests leave in the shared
  system database. Each test runs against a store on an empty database of its own, dropped after the test also when it
  fails, so a reconcile claim can only hand out the test's own records and one failure no longer cascades into the next
  claim tests. Minimum age and created time are checked with stored timestamps an hour apart instead of a delay racing
  a 200 ms threshold, and a new test covers the takeover of an expired lease. No product change.

- AB#10764 Test: `RecordValueImportRejectionTests` run the import's refusal of a bad Record value against MongoDB: a
  seed with plain text for `Test/Contacts.Name` is refused with the record-rejection error, a record with a member that
  does not belong to it is refused with the unknown-attribute error, and neither import writes any entity of the seed;
  a control imports the same seed with a readable record. The test seeds themselves were fixed by AB#10652 (#326).

- AB#10458 Fix (docs only): the large-batch query of `docs/runtime-read-guard.md` adds each `sum(...)` term
  with `or vector(0)`.
  `sum()` over no series is empty and an empty term emptied the whole query, so it showed nothing in the steady state
  (no effective-take series started within the hour) and nothing while only new series existed. The remark of
  `RuntimeReadGuardMetrics` says the same. Checked with promtool unit tests (only old, only new, both, no series).
  No behaviour changed (only the XML remark of the class).

- AB#10713 Fix: the runtime read cap of `AddRuntimeReadGuard` is consistent and fails closed in `Enforce`
  (`docs/runtime-read-guard.md`). `DefaultTake` is bounded by the effective maximum (`MaxResultTake`, else in `Enforce`
  `MaxTake`), so a read without take gets the same bound as an explicit take; a larger `DefaultTake` is logged once
  (warning 41002, also at startup). A section that cannot be bound (e.g. `DefaultTake` `250.5`) no longer degrades to
  `Warn` when its raw `Mode` is `Enforce`: the guard reads `RuntimeReadGuard:Mode` and `:MaxTake` from the host's
  `IConfiguration` (new optional constructor parameter) and refuses node reads without take or above the raw `MaxTake`
  (at most 1000, else 1000), error 41002 once; `Off`/`Warn` are unchanged. Every cap decision reads the options once.
  Capped reads outside an execution log 41003 and count `mode=capped` at most once per tenant, CK type and hour. New
  overload `RuntimeReadCapPolicy.Create(options, logger, meterFactory, rawSetting)`. No CK model change.

- AB#9631 New: `ITenantContext.MoveChildTenantAsync(tenantId, newParentTenantId, dryRun)` moves a registered tenant under
  another parent, keeping its database untouched: the platform registry row names the new parent, the old parent's
  child row goes and the new parent gets one, in one transaction the method owns. The calling tenant must administer
  both parents (itself or a registered child; the system tenant administers all). Refusals and failures throw
  `TenantMoveException` with a stable code (`TenantMoveErrorCodes`) and the step; nothing is written, except that
  after `TenantMoveOutcomeUnknown` the commit may have applied (check the registry before retrying). The rows of the
  new parent, its ancestors and the old parent are confirmed by RtId and version and the tenant's row is written by RtId
  and version, so a parent detached or re-created during the move (race carried over from AB#9630) and a concurrent move
  that would close a cycle abort it; duplicate platform rows on either chain refuse it; a tenant or parent whose database another instance owns
  refuses it (AB#8672); a commit that throws is decided by reading the
  registry back (moved / not moved / outcome unknown). The result lists the registry writes, the former ancestors and
  the tenants that move with it. No CK model change.

- AB#8911 New: read cap of pipeline node reads (Feature AB#8793, part 2 of AB#9824). The runtime read guard section
  `RuntimeReadGuard` gets mode `Enforce` and the options `DefaultTake` and `MaxResultTake` (both unset by default, so
  nothing changes); `AddRuntimeReadGuard` registers `RuntimeReadCapPolicy`, which a host asks before a node read with a
  node-configured take: without take it uses `DefaultTake`, above `MaxResultTake` it cuts the take in `Warn` and refuses
  in `Enforce` (also without take and without `DefaultTake`, and above `MaxTake` when `MaxResultTake` is unset). Capped
  reads log event 41003 once per execution and node and count `octo.engine.runtime_read.unbounded` with
  `mode=capped`; refusals log event 41004 and count with `mode=enforce`. A cap below 1 is unset and logged (41002). The
  guard's own reads (internal reads of the host) stay warn-only in `Enforce`. Docs: `docs/runtime-read-guard.md`
  ("Read cap of node reads"). Tests: `RuntimeReadCapPolicyTests`.

- AB#9630 Fix: a restore over an existing child tenant keeps the tenant's parent. `RestoreTenantAsync` reads the
  parent from the tenant's platform registry row before the drop and attaches the restored database under that parent
  (platform row and the parent's own child row in one transaction) instead of under the system tenant. A platform row
  naming a parent that is not registered refuses the restore before anything is dropped; a failure after the drop
  (mongorestore, re-claim, attach) writes no registry row and its error names the parent (a new restore or an attach
  would make the tenant a system child). Top-level tenants and restores into a new tenant id are
  unchanged (system tenant). No CK model change.
- AB#10703 Test: the engine-mongodb integration suite runs faster again, with the same reset isolation. After a
  snapshot restore `SystemTenantSnapshot` verifies only the collections it wrote (the collection set, and the
  type-exact checksum and the index specs of every collection it re-created, refilled or changed an index of); the
  checksums and index specs read before the writes prove the others unchanged. The run's last line now also gives the
  restore cost per phase. The measurement showed that the restores cost only about 47 s of test work per run; the long
  pole was `RestoreSystemModelCheckTests`, about 570 s run one test at a time. Its tests are split by measured duration
  into three classes on collections of their own (`RestoreSystemModelCheckTests`, `RestoreSystemModelClosureCheckTests`,
  `RestoreSystemModelStagedRestoreTests`), each with its own fixture. `LongestFirstCollectionOrderer` is ranked by the
  new measurement and also lists the collections of about a minute or more, which otherwise started last and stretched
  the end of the run. `SystemTenantSnapshotRestoreTests` covers the restore of non-CK documents and indexes. No
  production code changed.
- AB#10595 Test: the archive memory-pressure stress tests no longer skip because their writers happened not to overlap
  (both skipped in Performance run 164461 and in local runs on a cold JVM or a loaded machine: 0 breaker trips in runs
  of 13 to 21 s). Each test now runs an uncounted warm-up round at the default limits, builds every writer's data points
  before a round starts, releases all writers together, and repeats rounds (at least three) until the breaker tripped or
  half the stress budget has passed or CrateDB's heap is above 75 %; only then does it skip. That still left the trip to
  timing: Performance run 166277 on the CI agent pool tripped nothing in 8 rounds at 128 MB guarded and 8 MiB unguarded.
  CrateDB accounts each shard request of an insert against the query breaker on its own, and one request of these writes
  is below 1 MB, so a trip needed several requests at once. Both tests now set 256 KiB, below one shard request, so
  every request trips whatever the timing and every write of a round must fail with `StreamDataWriteIncompleteException`
  after the client's one retry (a write that reports success with rows missing, or any other error, fails the test). The
  rounds therefore no longer exercise a partial trip (some shard requests stored, the retry recovering or losing a
  subset) or the precedence check of a second write; a partial trip is covered only by
  `ArchiveWriteShortfallIntegrationTests` and the unit tests (test README, *Known limitations*).
  `LoneArchiveWriteBreakerIntegrationTests` pins this with one writer alone and checks that the same write stores every
  row once the limit is reset. With the former 25.5 MB unguarded limit the extra rounds once ran CrateDB out of heap. A
  CrateDB that runs out of heap now fails the test naming that reason instead of a refused connection. The rollup stress
  tests seed their source inside the guarded block, so a seed that runs out of the budget leaves no tables behind. Test
  and docs change only.
- AB#10622 Test: the engine-mongodb integration suite runs in less time. A fixture that resets its
  system tenant before every test (`ImportTestCkModelFixture.ClearCollectionAsync` and the fixtures derived from it)
  now restores a snapshot taken right after its bootstrap (`Fixtures/SystemTenantSnapshot.cs`: collections, documents
  and indexes, checked with a type-exact checksum per collection). The old reset dropped the database and bootstrapped it again, about one second
  each, several hundred times per run. A change the snapshot cannot undo cheaply (a CK model collection, collection
  options, a view) falls back to the full re-create. The longest collections are split by measured duration: the test
  CK model classes into four collections, with `ExpectedRtVersionTests` on its own, and auto-increment and data
  permission into two each. `LongestFirstCollectionOrderer` starts the longest collections first; xUnit's default
  collection order is random. The run reports its bootstrap, snapshot restore and fallback counts at the end.
  `SystemTenantSnapshotIsolationTests` proves that a reset leaves nothing of the previous test.
  `TiebreakIndexUpgradeLockTests` runs in a collection of its own without parallel collections (timing-dependent race,
  known flaky as AB#10588, root cause not fixed here). `CkTypeQueryTests`, `SingleOriginRtQueryTests` and
  `MultipleOriginIndirectAssociationsRtQueryTests` dispose their sessions, so no open transaction delays a reset or a
  teardown drop. No production code changed.
- AB#10599 Fix (tests only): a failed system tenant reset no longer leaves an integration test fixture without its
  system tenant for the rest of the run. Fixture resets go through `SystemFixture.ResetSystemTenantAsync`, which
  creates a missing system tenant again instead of refusing like `ClearSystemTenantAsync`, and first drops the cached
  repository clients whose database user the failed attempt's rollback removed; one ~69 s mongod stall had
  turned into 393-431 failures. Fixtures now also drop their system and child tenant databases on teardown against the
  shared Testcontainer, not only against a local MongoDB. No production code changed.
- AB#10636 Fix (security): the AuditOnly read violations of `TenantRepository` pass the session's client id to the
  engine's `DataPermissionAudit`, so their log form (`AuditEvent.LogMessage`) and the counter
  `octo.datapermissions.audit.violations` (tag `client_id`, formerly `subject`) name the client, never the `sub`. The
  audit trail keeps the subject. Needs the engine package of AB#10636.
- AB#8914 Fix (behaviour change): a runtime-entity query by CK type (`GetRtEntitiesByTypeAsync`,
  `CountRtEntitiesByTypeAsync`, the graph queries by type and by id, GraphQL `runtime` type queries) filters by its text
  search when the collection of the type has a Text index. Before, `SingleOriginRtQuery` replaced the text-search stages
  by a second caller sort, so the text search was silently ignored: every entity of the type came back and the total
  count was the count of all of them. Now only matching entities are returned, best match first (sorted by text score)
  unless the caller sorts, and the total count, the count-only form and every page agree; field filters, attribute
  search and a caller sort apply on top. Results and counts of such queries change: today only `System.Ai/KnowledgePage`
  (MCP `knowledge_search`) and the `Octo.Sdk.Demo` customer declare a Text index; the check is per collection, so
  every CK type stored in the collection root of such a type filters too. A CK type without a Text index keeps
  the unfiltered result it returned before (MongoDB refuses a text search without one), and the repository logs one
  warning per tenant and CK type and process ("Text search ignored ... has no text index"). The same answer comes
  outside a transaction when the server refuses the text search because another process dropped the text index while
  this one still had it cached: the cached indexes are forgotten and the read runs once more without the text search.
  Indexes that cannot be listed count as unknown, not as missing: the text search runs and the server decides (a refusal
  for want of a text index is answered as above); only inside a transaction, where no read can be repeated, the query
  keeps its unfiltered result with the warning "Text search ignored: the indexes ... could not be read". GraphQL treats a
  `searchFilter` without `type` as a text search, so callers that mean an attribute search should send
  `ATTRIBUTE_FILTER`. A text search together with a near (geospatial) filter is refused with
  `TextSearchWithGeospatialFilterException` (code `RT_TEXT_SEARCH_WITH_GEOSPATIAL_FILTER`): MongoDB runs each only as the
  first stage. A page read with navigation enrichment keeps the order of the page (text score, distance). Apart from
  the blank term below, the multiple-origin association and deep-graph queries are unchanged. **Behaviour change for
  every query with a text search:** a blank search term (empty or whitespace only, as a list view sends after its
  search box was cleared) is no text search in the runtime queries by CK type, the multiple-origin association
  queries, the deep-graph queries and the CK model queries: they return their unfiltered result, as without a term
  (the queries by CK type also next to a near filter). Before, a blank term became a `$text` search for an empty
  string wherever a query sent its text stage: no entity (or a total of 0) on a collection with a text index, a
  server error on one without. Integration tests `RtTypeQueryTextSearchTests`, `TextSearchIndexCheckTests`.
- AB#10648 Fix: a tenant restore no longer refuses every genuine dump of a tenant that platform-services set up.
  The restore check of service-managed models compared the compiler-stamped `minEngineVersion` exactly: the catalog
  publishes System.UI-2.12.0 and System.Files-1.1.0 with the 3.5.1 of their first publish, platform-services embeds
  them compiled against System-2.11.0 with 3.5.71, so the restore answered `RESTORE_SYSTEM_MODEL_REFUSED`
  (`content_differs`). The stamp is now left out of the exact comparison and validated instead
  (`RestoreSystemModelEngineStamp`): it must be exactly the compiler's stamp for the restored closure (the highest of the
  published stamp, or the model's own derived requirement when it is published without one, and the catalog stamps of
  the closure entries) and satisfied by the running engine; a higher, lower,
  removed or unparsable stamp and a restamp next to any other change stay `content_differs`.
- AB#10552 Fix: tenant extension values of extensible enums (added with `CustomizeCkEnumAsync`) were lost on every CK
  model version change. `PreserveExtensibleEnumValues` of `DatabaseCkModelRepository` matched the installed enum rows by
  the versioned enum id (`CkId` equality includes the model version), so only a re-import of the same version matched;
  on an upgrade or downgrade the values were not carried over and `DeletePreviousVersion` deleted the old rows with them.
  The rows are now matched by the version-less enum id (element name and element version within the model name). As on
  the same-version path, an extension value wins over a value the new model version defines with the same key, the key is
  stored once and the override is audited once. Values already lost by earlier version changes are not restored. An enum
  whose element version changes (`Shade-1` to `Shade-2`) is a different enum and keeps no values.

- AB#10583 Fix (security, behaviour change): only the system tenant attaches an existing database.
  `AttachChildTenantAsync` from any other tenant answers the generic "database name not available" conflict
  before any check or write. Before, a tenant administrator could attach a database no tenant claims (a detached
  tenant, or one whose tenant lost its platform row) as its own child and then delete it. A detached tenant is
  re-attached by an operator through the system tenant and becomes a system child; re-parenting below another
  non-system tenant has no API yet. The asset-repo `POST {tenantId}/v1/tenants/attach` of a non-system tenant
  therefore answers 409.
- AB#10583 Fix (security): a child tenant is reached only through the platform registry. Outside the system tenant,
  `TryGetChildTenantContextAsync`, `GetChildTenantsAsync`, `GetDirectChildTenantsAsync`, `IsChildTenantExistingAsync`,
  `TryGetChildTenantAsync` and detach, clear and delete follow a row of the tenant's own registry only when the
  platform registry holds the same tenant id with the same database and names this tenant as the parent. Before, a
  `System/Tenant` row a tenant administrator wrote into its own registry made the engine open another tenant's database
  with the admin client (tree walk, System model import, ownership stamp, recompute scope), and the delete check
  accepted a platform row without a parent id or a database registered to nobody, so a planted row could drop such a
  database. Both fallbacks are gone; `RemoveStaleChildTenantEntryAsync` alone keeps the lenient rule so it never removes
  the row of a tenant that lost its platform row. `ReconcileTenantRegistryAsync` sets the parent id of legacy
  platform rows that no other tenant's registry names to the system tenant (`TenantRegistryReconcileResult.ParentBackfilled`;
  a legacy row another tenant claims is an "unconfirmed parent" conflict, never adopted) and inserts a missing platform row only when the
  database's ownership marker names this installation and that tenant ("unverified entry" otherwise; no automated step
  restores such a row, the reason no longer advises an attach) and exactly one parent registry claims it: the missing
  rows are collected over the whole walk, and two registries naming the same missing tenant are an "ambiguous claim"
  conflict with nothing inserted (before, the first parent walked won, so a row planted before System 2.11.0 as a copy
  of a lost tenant's row could make the reconcile insert that tenant under the planting parent). A parent that stays
  unregistered gives its claimed children an "unregistered parent" conflict, and several platform rows of one id are
  one "duplicate platform row" conflict and are never backfilled. The walk reads the registry of every platform
  row, also of a tenant no parent-local row leads to and of each database of a tenant with duplicate rows, and fails
  closed: when any registry cannot be read, nothing is inserted and no legacy parent id is backfilled, and those rows
  are "incomplete walk" conflicts, so a missed or unreadable parent cannot leave a planted copy as the only claim.
  A platform row whose database name MongoDB refuses is never opened: the walk checks the name first (shared
  `MongoDatabaseNameRules`, also used by tenant creation) and counts the registry as unreadable with the reason
  "invalid database name" (opening such a name made mongod abort the open transactions of other sessions). The
  stale-entry purge of a tenant create or attach skips such a platform row the same way (logged with that reason).
  **Behaviour change:** the reconcile restores a lost platform row with the system tenant as parent, never the
  claiming parent, and reports the claim as "unproven parent claim": a single parent-local claim is no proof (a copy
  planted before System 2.11.0 passes the marker check). An operator re-parents the row by hand once the real parent
  is confirmed (`docs/tenant-registry-and-clients.md`).
  Operators: run the
  reconcile (dry run, then apply) after the rollout. A parent cannot list or delete a child whose platform row lacks
  the parent id; the reconcile gives such a row the system tenant as parent only when no other registry claims it,
  and a claimed row stays reachable from the system tenant only (no automated re-parent yet). Details: `docs/tenant-registry-and-clients.md`.

- AB#10571 Fix (tests): the CrateDB rollup stress tests no longer lose rows while they prepare their baseline
  generation (Performance CI runs 163169, 154713, 151995, 149935: 10,000 of 20,000 rows written after the retry, before the
  stress limit was set). The stress container's 512 MiB heap left too little room under CrateDB's parent breaker; it now
  uses the same 1 GiB heap as the other CrateDB fixtures. The query breaker budgets of the pressure phase are absolute
  and keep the earlier pressure (rollup 80,530,636 bytes, guarded archive write 128 MiB, unguarded 26,843,545 bytes,
  the former 15 %, 25 % and 5 % of 512 MiB), and the rollup tests count breaker trips only during the pressure phase of
  each round, so a trip in the baseline cannot stand in for one under pressure. Every memory-pressure test now runs
  within a wall-clock budget (15 minutes, `OCTO_TEST_CRATE_STRESS_BUDGET`): a statement that never returns under the
  tight breaker (one sat in `sys.jobs` for more than 50 minutes in a local run) fails the test with a `TimeoutException`
  naming the statements still running, which are killed, instead of hanging the Performance pipeline. Test and docs
  change only.

- AB#10578 Fix: the archive delete of an entity with two or more associations failed with E11000 on
  `RtAssociation_uniqueActiveEdge_1`. `RtAssociationMongoDataSourceMapper` wrote the five key fields on every
  association update and never the state, so the archive step of the delete (a partial update that sets only
  `rtState` on every edge of the entity) overwrote origin, target, ck type ids and role with empty values; the active
  edges, removed by id afterwards in the same batch, collided on the unique index first. The mapper now writes only the
  fields the update sets, including `rtState`; an update that sets no field is refused. Already archived edges blanked
  by earlier deletes stay as they are (detection filter in `docs/runtime-write-semantics.md`).

- AB#10586 Fix (tests): `ServiceManagedCkModelDescriptorTests.EnsureServiceManagedCkModelsImported_SecondAttempt_IsGuardedNoOp`
  failed at random because parallel collections (e.g. `RuntimeReadGuardWiringTests`) cleared the process-wide
  service-managed import guard of the shared system tenant id between its two attempts. Its collection now runs
  without parallelization (after all parallel collections and alone).

- AB#9787 Fix: three transactions of the CK model import (the `Importing` row insert, the element import and the
  scoped index update) retry when MongoDB aborts them as retryable. Under cache pressure mongod rolls a
  multi-document transaction back as `WriteConflict` (112) with the label `TransientTransactionError` ("transaction
  rolled back because of cache overflow ... Please retry"); the element import and the `Importing` row insert of
  `DatabaseCkModelRepository` committed without retry, so tenant creation failed (CI builds 137225, 70685, 67261, and the
  same can hit a production tenant under load). Both now run through `RunInTransactionWithRetryAsync`, and so does the
  index update transaction after them (it only reads the index plan; the index builds are idempotent): the whole
  transaction is re-run, at most 3 attempts with a short backoff, each retry logged at Warning with the error code and
  labels. Only errors labelled `TransientTransactionError` or `UnknownTransactionCommitResult` are retried, also when a
  repository collection wrapped the driver error; `TransactionTooLargeForCache` and every other error reach the caller
  unchanged on the first attempt, as does the last attempt's error. The re-run is idempotent: extensible enum values are
  restored before each attempt, the import audit is recorded after the commit, and the installed `CkModel` rows a
  failed import restores are the ones the first attempt read (after `UnknownTransactionCommitResult` that attempt may
  have committed, and a re-run would read the import's own `Importing` row). No retry starts after a detected loss of
  the import lock: the element import and the index update check the import's cancellation token (linked with the
  lock-lost signal) before every attempt and during the backoff, the `Importing` row insert checks the lock-lost
  signal only (a caller cancellation there is noticed inside the import, where a failed import restores the installed
  row). The collection and index restore of models a re-validation recovers
  (`RestoreCollectionsOfRecoveredModelsAsync`) is not retried. Behaviour change in production:
  bounded retries instead of an immediate failure; the final failure is unchanged. The integration tests' MongoDB runs
  with `enableTestCommands=1`, and `CkModelImportTransientRetryIntegrationTests` injects the abort into both import
  transactions with the `failCommand` fail point, and into the element import of a re-import whose extensible enum
  holds tenant extension values (each value stored once, the override audited once against the compiled value).

- AB#10489 Fix (security): filter writes match only the named type. `UpdateOneRtEntityAsync`,
  `UpdateManyRtEntityAsync`, `ReplaceOneRtEntityAsync`, `DeleteOneRtEntityAsync` and `DeleteManyRtEntitiesAsync` with a
  filter now carry the `ckTypeId` pre-filter of the named type and its derived types, exactly as a read of that type
  does. Before, a filter write that named a type matched every record of its collection root, so a sibling type could
  update or delete entities of a guarded type. A record without a stored type never matches. Ships with
  octo-construction-kit-engine PR 411 (the stored-type step of the write funnel, bulk import and RT import); release
  both together. A MongoDB integration test pins the raw reads that step relies on: an archived record is read with its
  stored type, so an upsert over it under a sibling type is refused. Another one, on the real graph validation, shows
  that an association end stored as a sibling type gets exactly the answer of a missing end.

- AB#10442 Docs: the integration test README says how to run the suite in WSL through octo-devstack on Windows
  (no dropped container connections, faster than on Windows) and keeps `testHost: "windows"` as the fallback.
- AB#9959 Fix: the runtime read guard keeps its warning for reads that are unbounded per origin and makes large bounded
  batches visible without counting them as unbounded: a multiple-origin association read (direct, indirect, `Any`)
  bounded per origin records its effective size (take x origins, x2 for `Any`) above `MaxTake` in the new histogram
  `octo.engine.runtime_read.effective_take` (bucket boundaries 1,000 to 1,000,000 advised to the SDK; a new series misses
  its first batch in `increase()`, the doc names the query for new series). The engine's whole-registry walks
  (stale-row purge on tenant create and attach, the registry-row lookup, the reconcile walk) run suppressed and raise no unknown-caller warning. Both labelled
  instruments never exceed 2000 series, also under concurrent first hits; the unknown-caller reports left out because
  the table is full are exported as `octo.engine.runtime_read.unknown_caller_dropped`. Known limitations documented:
  the "0 first" mark is shared by all metric readers, `ReturnedCount` is `unknown` for lazy results by design. Unit
  tests `RuntimeReadGuardTests`, integration tests `RuntimeReadGuardCoverageTests` (indirect targets, both deep-graph
  overloads, graph by id, the cached graph-by-type page, direction `Any`), `DeepGraphDataPermissionTests` (prune path)
  and `RuntimeReadGuardWiringTests` (registry walks). Docs `docs/runtime-read-guard.md`.
- AB#10286 Fix: the count-only form (take 0) of an indirect association read (`GetIndirectRtAssociationTargetsAsync`)
  returns the total and no target: every matched target is reduced to its `_id` inside the lookup, so no target document
  is grouped or returned. Before, take 0 ran into Mongo's refusal of `$slice: [x, skip, 0]`. Filters and totals are
  unchanged. Integration tests `IndirectAssociationCountOnlyTests`.

- AB#9869 Fix: a nested direct association with a `NearGeospatialFilter` (`GetRtAssociationTargetsAsync`, GraphQL
  nested connection) returned and counted every target of the origin; the filter was collected but never added to the
  pipeline. It now returns and counts what the top-level near query returns for those targets: only targets with a
  position between minDistance and maxDistance metres, nearest first unless the caller sorts, also for a page and for
  `take: 0`. The targets are filtered after the join with a computed distance (`NearDistanceStages`), because
  `$geoNear` cannot run per edge inside a `$lookup`; no 2dsphere index is needed there. A path through a record array
  (an array of positions) is kept by its nearest point; a position that is no point with valid coordinates (also NaN
  or an infinity) is ignored, and a target without any is dropped instead of failing the aggregation. Integration tests `NestedAssociationNearFilterTests`,
  `NearDistanceStagesTests`.

- AB#9860 Fix: both paths of a nested direct association that split a batch of origins into dense and sparse ones -
  the count-only form (take 0) and the sorted, limited page - decide it with one covered aggregate on the association
  collection (`$match` on the origins, role and far-side types, `$group` by the connect field) instead of one capped
  edge count per origin plus a full count per dense origin, so a nested `totalCount` or sorted page on a list of 1000
  origins no longer makes 1000 sequential round trips. Dense/sparse split, totals, pages and the target-filter rules are
  unchanged (count-only: with a security, id, field or geospatial filter always the exact count pipeline; sorted page:
  no split with a geospatial filter, exact filtered totals with a field filter). Integration tests
  `NestedAssociationCountOnlyTests.CountOnly_OfABatchOfOrigins_TakesTheSameRoundTripsForTwoOrEightOrigins` and
  `MultipleOriginDirectAssociationsRtQueryTests.SortedPage_OfABatchOfOrigins_TakesTheSameRoundTripsForTwoOrEightOrigins`
  count the database commands of a batch of two and of eight origins.
- AB#9436 New: owned-only reads on a type with a StringArray owner attribute (an owner set) match when the caller is in
  the list: the renderer's equality on the owner field matches any array element and the implicit owner index becomes a
  multikey index, so no query shape changes. Integration tests `OwnerSetEnforcementTests` (reads by type, id and count,
  the owner index and the array equality on the stored field, inbound navigation, the export path - deep graph and
  by-id load on a caller-scoped session -, owner-list writes refused for owner-scoped writers, a non-owner's writes and
  TreatedBy links to the record refused (generic write as not found; inverted edge 11/12; import 4973) with the owner
  set unchanged after the handler, an owner's link to a foreign account accepted (known limitation, the app's duty),
  the inverted edge's answer still revealing whether a guessed id exists (known limitation, engine; both in
  `docs/ck-meta-model-persistence.md`), relink without the
  maintenance handler stays stale, the handler on a system session recomputes the list); own test CK model
  `TestOwnerSet-1.0.0` (`tests/TestCkModelOwnerSet`: `CaseFile`, `TherapistAccount`, role `TreatedBy`), so the shared
  Test model keeps its `minEngineVersion` and golden files; it joins the reflection round-trip gate.
- AB#10148 Fix (security): an association is stored once. Unique index `RtAssociation_uniqueActiveEdge_1` on
  (originRtId, originCkTypeId, associationRoleId, targetRtId, targetCkTypeId) of the active association documents
  (partial filter `{rtState: {$in: [null, 0]}}`, like `UniqueNotDeleted`; archived copies are not indexed), so concurrent
  writers and imports can no longer store a second copy that would keep a revoked role or permission effective. The
  full index update builds it only in a tenant without duplicates; otherwise it logs a warning with tenant and counts and
  deletes nothing. New explicit, idempotent `ITenantContext.DeduplicateRtAssociationsAsync(adminSession, dryRun)`: keeps
  the oldest copy, logs surplus counts per role, then builds the index (default interface method, other implementations
  throw `NotSupportedException`). `BulkImportAsync` skips stored associations with `InsertOnly` too and writes an
  association named twice in one import once; only active copies count as stored, so the archived edges of an
  archived entity no longer block the edges of its re-import (also with Upsert). A CK model migration that rewrites
  association role or ck type ids first removes the old-version copy of an association already stored under the new
  id (logged per tenant and field), so it cannot fail on the index; a rewrite to the same normalized id deletes
  nothing. The import's existence lookup runs in chunks of 1000 (16 MiB command limit), and the index update counts
  duplicates without loading document ids. Needs the engine fix of the same work item (a delete removes every copy).
  No CK model change; data changes only through the explicit deduplication and, in a CK model migration, the removal
  of old-version twins of an edge already stored under the new id. Tests: `AssociationDuplicateTests`,
  `AssociationUniqueIndexTests`; docs: `docs/runtime-write-semantics.md`.
- AB#9763 Fix: the gap report (second review of #292) reads a number whose `{yyyy}` and `{yy}` show two different
  years as irregular instead of skipping it as one of another fiscal year; locates the year between a repeated
  counter (`{counter}{yyyy}{counter}`); reads the documents of the duplicate values in batches of at most 10,000 per
  `$in`, so many duplicates stay below the BSON document limit; and lists each document of a duplicate value once, so
  one document with the same number in two attributes is no duplicate. Two updates of one batch with one id in two
  collection roots are numbered each from its own range (before, the second took the first one's number). Tests:
  `AutoIncrementNumberReaderTests`, `NumberRangeGapReportTests`, `AutoIncrementReleaseTests`.
- AB#9763 Fix: the gap report (review of #292) skips a number of another fiscal year when the year stands after the
  counter (`RE-{counter:D5}-{yyyy}`) instead of listing it as irregular; reads every String number of a range without
  periods, so a malformed one without the prefix is irregular; reads a format that shows the counter twice; refuses a
  legacy format whose specifier writes more than digits (`{0:N0}`) instead of reporting false gaps; lists at most 1000
  missing intervals (`NumberRangeGapReportLimits.MaxMissing`, new `NumberRangeGapReport.MissingTruncated`); and lists
  no duplicate whose second read finds fewer than two documents. A release in a tenant without the
  `System/DocumentAuditEntry` type is refused instead of written without its audit entry. Tests:
  `AutoIncrementNumberReaderTests`, `NumberRangeGapReportTests`. Docs: `docs/number-range-gap-report.md`,
  `docs/test-configuration.md` (the distributed lock tests with wall-clock bounds are `Stress`).
- AB#9758 Fix: `AutoIncrementModifier` judges a partial update by the type of the stored entity (design note D13): an
  update that names a sibling type of the stored document's collection and releases a stored draft numbers it from the
  draft's range, and one that supplies its number is refused (message 174); before, the modifier skipped such an update
  and the draft was released without a number or with one of the caller's choice. A replace that names another type
  than the stored one neither carries the stored number over nor counts it as the stored one. Reads only in a collection
  that holds more than one type and a numbered one. Two updates of one batch that release one document under two types of its collection give it one number. Tests: `AutoIncrementReleaseTests.AnUpdateNamingASiblingType_*`, `TwoUpdatesOfOneDocumentUnderTwoTypes_GiveItOneNumber`, `AReplaceNamingAnotherTypeOfTheCollection_DoesNotTakeOverTheStoredNumber`, `AnUpdateNamingANumberedTypeForAStoredSibling_TakesNoNumber`.

- AB#9759 Fix: a second `AddMongoDbRuntimeRepository()` (a host or test fixture that registers the runtime repository
  twice) adds no second pre-document modification: `AutoIncrementRangeValidator`, `AutoIncrementModifier` and
  `DisplayNameModifier` are registered with `TryAddEnumerable`. With two number modifiers the second took the number
  the first handed out for a caller-supplied one and refused the release (message 174). Tests:
  `AutoIncrementModifierRegistrationTests`.
- AB#9759 Fix: on a number range with a release configuration the number is never supplied by the caller (design note
  D13). `AutoIncrementModifier` refuses an insert, replace or partial update through `BulkRtMutation` whose number
  attribute carries a value other than the stored number (`ReleasedDocumentLockedException`, code
  `RELEASED_DOCUMENT_LOCKED`, message 174); before, a caller could release a draft with a number of its choice, without
  advancing the counter and without a `Release` audit entry. Repeating the stored number passes; the bulk import keeps
  the number from its file (D10); a range without release configuration keeps a supplied value as before. Tests:
  `AutoIncrementReleaseTests.ACallerSuppliedNumber_IsRefused_OnInsertReleaseUpdateAndDraftUpdate`.
- AB#9763 New: `ITenantRepository.GetNumberRangeGapReportAsync(session, numberRange, fiscalYear)` - the gap report of a
  number range per fiscal year: the counter values from `StartValue` (or 1) to the fiscal year's current value (of the
  range without periods) that no released document carries (as intervals), the values more than one document carries
  with every document id, and numbers outside the interval or without the range's format. Read-only, in the caller's
  session with the caller's data-permission read filter (a hidden document counts as missing); one aggregation per
  numbered type through the index on the number attribute the document model declares (anchored prefix of the fiscal
  year; explain plan in the tests), drafts are not read. `AutoIncrementNumberFormat.CreateReader` reads a number back
  into its counter value. Interface change: `ITenantRepository` gains the method. Docs:
  `docs/number-range-gap-report.md`. Tests: `NumberRangeGapReportTests`, `AutoIncrementNumberReaderTests`.
- AB#9762 New: `AutoIncrementModifier` writes a `Release` entry of the document audit trail (`System/DocumentAuditEntry`)
  for every number a document gets on release - document, the caller's subject, the UTC time of the numbering, the
  number as written, the fiscal year and the counter value - in the session of the write, so an aborted transaction
  leaves no entry; a range without release configuration writes none. A new document gets its `RtId` there when it has
  none. Tests against a real MongoDB: the `Release` entry (also on insert in a released state), none after an aborted
  release, the two `Storno` entries of a released storno, no caller (also no system session) creates, changes or
  deletes an entry (message 173), an RT import of a new entry is refused, and `Denied` entries carry no `Source`.
  Tests: `ReleasedDocumentLockIntegrationTests`.
- AB#9761 Test: storno rules against a real MongoDB. A credit note that cancels a released invoice (`System/Cancels`)
  is numbered from its own range when it is released, the invoice stays byte for byte the same and finds it through
  `CancelledBy`; a storno of a draft (169), a second released storno - new, or a second draft released later - (170)
  and a storno without a configured storno type (172) are refused. The test model of `AutoIncrementReleaseTests`
  gains the storno type `CreditNote`. Tests: `ReleasedDocumentLockIntegrationTests`.
- AB#8676 Test: the distributed lock tests with real contention and wall-clock bounds (`ConcurrentAcquire`, heartbeat
  loss, cancellation while polling) are `Category=Stress` and `LoadSensitive`, out of the normal run.

- AB#9759 Test: D11 against a real MongoDB - once a range with `Release` has handed out a number, removing `Release`,
  changing `StateAttribute` or `StornoCkTypeId`, removing a released value, adding a changeable attribute and deleting
  the range are refused with message 168 and a Denied entry, the range unchanged; before the first number every change
  is written; changes that lock more are written; an `importrt` Upsert of the range keeps the tenant's configuration and
  counter (TenantOwned). The container limit checks of CrateDB and mongod are removed (AB#8676).

- AB#9759 Test: the lock of released documents (engine `ReleasedDocumentLock`) against a real MongoDB. Every write path
  of the tenant repository (`ApplyChanges`, update/replace/delete by id and by filter, archive, insert with a stored id)
  and the RT import (`ImportTextAsync` Upsert and Insert, `ImportModelAsync` as used by the blueprint seed and re-apply)
  is refused on a released document with message 168, the raw BSON document stays the same, and a `Denied` audit entry
  is written although the refused transaction is aborted; drafts are written as before; an import of the stored content
  is a no-op; an import of a new released document keeps the number of the file and leaves the counter; a tenant dump
  restored with mongorestore and attached brings documents, counter and audit entries back, and the next released
  document gets the next number. `AutoIncrementReleaseTests` (re-update of a released document) now changes only an
  attribute the range keeps changeable. Tests: `ReleasedDocumentLockIntegrationTests`.

- AB#9758 New: a number range with a release configuration (`System/AutoIncrement.Release`, System 2.9.0) numbers a
  document only when it reaches a released state. `AutoIncrementModifier` gives a document of such a range its number
  in the write that puts its `StateAttribute` to one of the `ReleasedValues`: an insert directly in that state, a
  replace, or a partial update (the modifier now also implements the engine hook `IPreDocumentUpdateModification`,
  registered by `AddMongoDbRuntimeRepository`; the number goes out with the update statement). A draft is written without
  a number and the counter is not touched, so deleting a draft leaves no gap; a document that already has a number keeps
  it and does not advance the counter. The fiscal year of a fiscal-year range is that of the release time in the range's
  `ReferenceTimeZone`. A range without release configuration numbers on insert exactly as before (one allocation
  statement, which now matches only ranges without `Release`); a partial update of a document of an auto-increment type
  reads its counters once per batch to tell. The range rules refuse a `Release` without `StateAttribute` or
  `ReleasedValues` when the range is configured, and a `StateAttribute` that the document type does not have when a
  document is numbered. Tests: `AutoIncrementReleaseTests`.
- AB#9824 New: runtime read guard - unbounded runtime-entity reads become visible, no behaviour change. A host that
  calls `AddRuntimeReadGuard()` (the mesh adapter; not the asset repository, whose API has its own guard, so nothing is
  counted twice) gets one warning (event 41001 `RuntimeReadGuard.UnboundedRead`, "Unbounded runtime-entity read") per
  pipeline execution and node and one count of `octo.engine.runtime_read.unbounded` (labels tenant, ck_type,
  node_type, mode; meter `Meshmakers.Octo.MongoDb`; a new series is exported as 0 first, so the first hit is countable)
  for every read by type, by id above the limit, by type with navigation, of association targets, indirect association
  targets and deep graphs without `take` or with a `take` above `RuntimeReadGuard:MaxTake` (default 1000,
  `int.MaxValue` included). The caller (pipeline, data flow, node type and path) comes from `RuntimeReadScope`
  (octo-construction-kit-engine); reads outside a pipeline are reported with caller `unknown`, at most once per tenant,
  CK type and hour. `RuntimeReadGuard:Mode` is `Off` or `Warn` (default); an invalid value is logged once (event 41002)
  and the guard runs as `Warn`. Reads, results, paging and errors are unchanged in every mode.
  `ISystemContext.InvalidateTenantResolveImportGuards` (lease end on a pooled adapter, tenant update/delete) also drops
  the guard's unknown-caller throttle of the tenant, its only tenant-keyed state. A `take` of `int.MaxValue` is
  always unbounded, whatever `MaxTake` is, unless a key list of at most `MaxTake` ids bounds it (reads by id). The
  registry reads (`GetAllTenantsAsync`, `GetChildTenantsAsync`, `GetDirectChildTenantsAsync`, the tenant lookups) and
  the tenant configuration reads run suppressed (`RuntimeReadScope.Suppress()`), so a cross-tenant node - also one
  whose cross-tenant guard reads the registry first - is reported for its own read. The stream-data archive and
  rollup archive enumerations (series resolution of a downsampling query, stream-data hosted services) and the
  recompute-job reads of the computed-column backfill drain run suppressed too, so a `GetQueryById@1` node is not
  reported for the engine's `RollupArchive` read and the drain gives no hourly `unknown` warning. An empty target id list
  (association and indirect association targets) adds no id filter and so counts as no key list, not as a bound of 0. The throttle table of the `unknown` caller (at most 10,000 tenant and CK type pairs) drops only expired
  pairs when full; while it stays full a new pair is not reported, so active pairs do not warn again. A logger that
  throws while the guard reports its own failure no longer escapes into the read. Docs: `docs/runtime-read-guard.md`.

- AB#10065 Fix: a blueprint whose CK model needs a model the blueprint does not declare (System.Ai needs
  System.Communication, as in `System.Ai.Starter`) failed in the one-call create (`CreateChildTenantAsync` with a
  `BlueprintId`, POST tenants with `blueprintId`) with "CK model ... could not be installed; required CK model dependencies
  may be missing" and the tenant was rolled back. `MongoRuntimeRepositoryProvider.EnsureCkModelInstalledAsync` now installs
  the missing transitive dependencies from the catalogs first, depth first (service-managed ones at the host's descriptor
  version, others at the highest catalog version inside the range the tenant can take). A dependency the tenant already
  has in any version is never touched, `System.StreamData` is never installed this way (AB#7991), a dependency no catalog
  offers fails the apply naming it. The provider takes `ICatalogService` as an optional constructor parameter (DI fills
  it); without it nothing changes. Tests: `MongoRuntimeRepositoryProviderTests`, `TransitiveCkDependencyIntegrationTests`.
  Docs: `docs/ck-model-import.md`, "Transitive CK model dependencies on blueprint apply".
- AB#10070 Fix: the message of a bulk import rejected by a unique CK index now names a document the violated index
  really holds. The lookup in `MongoDbDataSourceCollection.DescribeBulkDuplicateKeyAsync` used the key alone and took
  the first match, so with an archived and an active entity on one `UniqueNotDeleted` key it could name the archived
  one, call the index plain Unique and advise erasing it, which removes history and does not free the key. The violated
  index is now read by name from a fresh `listIndexes` (not from `CollectionIndexCache`, whose list can be out of date)
  and classified by its partial filter (`TiebreakIndexShape.ClassifyUniquePartialFilter`). The key values are taken
  from the written document, serialized with the collection's document serializer, at the fields of the index key (a
  missing field is null); the key text of the server, which shortens long strings, prints backslashes and quotes raw
  and doubles with limited precision, is only the fallback of the lookup. The
  lookup adds the partial filter to the key, so it meets only documents of the indexed types (for `UniqueNotDeleted`
  only active ones) and can use the index, and otherwise prefers an active document; each of its queries gets its own
  copy of the rendered filter. The plain-Unique sentence and the Erase advice appear only for an index classified
  `Unique` whose found blocker is Archived. When no committed document holds the value of a `Unique` or
  `UniqueNotDeleted` index and the key came from the written document, the message says the conflicting entity is
  probably written earlier in the same import or transaction, or by a concurrent write that is not visible yet;
  otherwise the state is unknown. When the index definition is not available the key alone is used and the message
  says only which document has this value and its state, no advice. The state is compared numerically: missing, null or
  0 is Active, 1 is Archived, any other value is unknown (a Decimal128 is compared exactly, not through a double). The
  lookup sees committed documents only, so the state is the
  last committed one. A unique index with a collation, which the engine never builds, is not diagnosed: the parser does
  not read the server's message for it, as before. Message text only: no change to indexes, write behaviour or
  public contracts. Tests: `ImportAfterArchiveTests`
  (`UniqueNotDeleted_ActiveAndArchivedShareTheKey_MessageNamesTheActiveBlockerWithoutEraseAdvice`,
  `UniqueNotDeleted_TwoNewEntitiesOfOneImportShareTheKey_MessagePointsAtTheSameImport`,
  `PlainUnique_ActiveEntityOfAnotherTypeSharesTheValue_MessageNamesTheArchivedBlockerWithTheAdvice`,
  `PlainUnique_ArchivedBlockerWithNumberLongState_IsReportedAsArchivedWithTheAdvice`,
  `PlainUnique_KeyValueOverTheServersTextLimit_NamesTheArchivedBlockerWithTheAdvice`,
  `PlainUnique_KeyValueWithBackslashes_NamesTheArchivedBlockerWithTheAdvice`,
  `PlainUnique_ViolatedIndexMissingFromTheCachedIndexList_IsReadFreshAndNamesTheArchivedBlocker`,
  `PlainUnique_BlockerWithAnRtStateNoStateHas_IsReportedAsUnknownWithoutTheAdvice`,
  `PlainUnique_BlockerWithADecimal128RtState_IsComparedExactly`),
  `DuplicateKeyMessageParserTests` (`FromWrittenDocument_*`,
  `CopyFor_TheActiveFirstQuery_LeavesTheFallbackQueryWithoutTheActiveCondition`,
  `Parse_UniqueIndexWithCollation_ReturnsNothing`, and `Describe_*` for the sentences about the blocker, which
  `DuplicateKeyBlockerMessage.Describe` builds). Docs:
  `docs/runtime-write-semantics.md`, "Re-importing an archived entity".

- AB#9933 Fix: an archive restored from a dump that names its columns (a Hidden column or a leftover of a removed
  computed column, AB#9932) no longer holds NULL in `rtcreationdatetime` / `rtchangeddatetime`, and reading such rows no
  longer fails. After a load into an empty table, `StagingCopyRunner` sets every NULL of a column with a DEFAULT to that
  default (read from the table's `information_schema`, nullable columns), like a whole-row dump gives it, with one UPDATE
  per data slice; a fill statement that fails is a WARN, never a failed load; a load into a table with rows leaves them
  alone. `CrateDatabaseClient` reads a NULL timestamp as the property default instead of throwing
  `InvalidCastException` (archives restored before this fix). Tests: `ArchiveComputedColumnLeftoverBackupIntegrationTests`
  (real CrateDB), `CrateDatabaseClientRowMappingTests`. Docs: `docs/streamdata-write-path.md`.
- AB#10017 Fix: a tenant restore that replaces an existing tenant (`dropExistingTenant: true`) no longer leaves the tenant
  dropped when the System-model check or the raise of a genuine older model fails at run time (migration error, catalog
  gone between the checks). The whole dump is restored into a staging database (`<prefix>restorestage_<id>`), checked
  and raised there, dumped into a temp archive, and only then is the existing tenant dropped and the checked copy restored
  into the target; no catalog read, check or raise runs after the drop. On every outcome the staging database and the
  database user the raise created for it are dropped, the tenant's CK cache in this process is unloaded and the temp
  archive is deleted; a refusal names "The existing tenant '...' was not changed." A CK migration of the raise that
  reports a failure (until now only logged) refuses the restore (`upgrade_failed`). A database user the check kept for
  the attach is dropped again when the attach fails (review of #290). Restores into a new tenant keep the two-check flow.
  The staged flow needs a second archive's disk space in the temp folder and copies the data three times. No public
  contract changes. Tests: `RestoreSystemModelCheckTests` (staged flow with failure injection). Docs:
  `docs/ck-model-import.md`, "Restore check of service-managed models".

- AB#10060 Fix: creating a child tenant with a blueprint in one call (`CreateChildTenantAsync` with a `BlueprintId`,
  POST tenants with `blueprintId`) failed for every blueprint with "Tenant '<id>' not found; cannot install CK model": the
  tenant's registry entry is still in the caller's uncommitted transaction (AB#8796) while the blueprint's CK install
  resolves the tenant in its own session. `CreatingTenantScope` now makes exactly that tenant id resolve to its new
  database in the creating async flow while the blueprint is applied; the transaction boundary is unchanged.
- AB#9326 Fix (Bug AB#10061): the restore check no longer refuses a genuine dump because the resolved dependency closure
  (`dependencies`) of a service-managed model differs from the catalog's. That closure is written by the compiler from the
  dependency versions the build saw, so the same model version exists with several closures (published System.UI-2.12.0
  lists `System-2.8.0`, services built from main embed it with `System-2.10.0`), and every genuine dump of a fresh tenant
  was refused as `content_differs` for System.UI and System.Files - on shared environments too, the published catalog
  carries the same skew. For a range-retaining model (every published System.* model) the closure is now validated
  instead of compared (`RestoreSystemModelClosure`, the rule of the engine's `CkClosureMove`, AB#5435): same model names,
  every differing entry of the same major and inside the declared range and floor, and published in the catalog (new
  refusal reason `dependency_unpublished`). Element rows, `writeAccess` and the declared `dependencyRanges` stay compared
  exactly; classic models keep their exact pins. The raise target is judged the same way. No public contract change.
  Tests: `RestoreSystemModelCheckTests` (MongoDB, mongodump; published System.UI, System.Notification and System.Files files as
  test data), `RestoreSystemModelClosureTests`,
  `RestoreSystemModelDeciderTests`. Docs: `docs/ck-model-import.md`, "Resolved dependency closure".
- AB#9326 New: a tenant restore can no longer bring in a manipulated or outdated service-managed CK model (System,
  System.*). `TenantBackupService.RestoreTenantAsync` compares every such model of the dump (model row and element rows,
  read back like the CK cache reads them) in canonical form with the catalog's model of the same id. It runs once on the
  dump's `Ck*` collections in a scratch database before anything destructive, and once on the restored database before
  the attach. Refused, with an error starting with `RESTORE_SYSTEM_MODEL_REFUSED` that names model, version and reason:
  content that differs from the published model of the same id (also for an older version), an unpublished version, a
  higher major than published, an unknown model name, a model row whose id and `ModelId` differ, element or link rows that
  the compared form does not hold (filed under another model, without a model row, extra link rows), two versions of one model,
  a version below the security floor (System.Identity 3.6.0), and an unreadable catalog or system tenant (fail closed).
  A genuine older model is raised to the platform's version (the system tenant's, which must be published with identical
  content) through the guarded system import with migrations, while the database is still unattached
  (`RestoringTenantScope`). A refused restore attaches nothing and drops the restored database when it created it; an
  existing target tenant stays as it was. WARN log per refused model and counters `octo.ck.restore_system_model.refused`
  (tag `reason`) and `octo.ck.restore_system_model.raised` (tag `model`). The per-process memo of the service-managed
  auto-import is now keyed by the tenant's registry record, so a re-attached tenant is checked again on its next resolve.
  The round-trip gate of the tests and the restore check share one canonical form (`CkCompiledModelCanonicalizer`), which
  now converts attribute default values to their value type like the import (a `TimeSpan` default is stored as ticks).
  Behaviour change: a dump with an unpublished System version (e.g. from a dev lane) is no longer restorable, and a restore
  needs the CK catalog. No public contract changes. Tests: `RestoreSystemModelCheckTests`,
  `PublishedSystemModelRoundTripTests`, `ServiceManagedImportMemoReattachTests`, `RestoreSystemModelDeciderTests`,
  `RestoreSystemModelContentTests`, `RestoringTenantScopeTests`. Docs: `docs/ck-model-import.md`, "Restore check of
  service-managed models".

- AB#9932 Fix: a native dump of an archive without Hidden columns or leftovers of computed columns copies the whole row
  again, so the restore gives a NULL in a column with a DEFAULT its default (`rtcreationdatetime`, `was_updated`;
  AB#5490, AB#6647). Since AB#9837 every dump named its columns (`format = 'json_object'`), which writes a NULL as an
  explicit `null` that `COPY FROM` keeps. That turned the CrateDB version matrix of `octo-asset-repo-services` red
  (`Format2_ANullInAColumnWithADefault_IsRestoredWithTheDefault`). `StagingCopyRunner.DumpedColumns` now names columns
  only when the target excludes Hidden columns or the source table really holds leftovers; the AB#9837 rules are
  unchanged. Tests: `StagingCopyRunnerTests`, `ArchiveComputedColumnLeftoverBackupIntegrationTests`. Docs:
  `docs/streamdata-write-path.md`.
- AB#9837 Fix: a native dump of an archive whose table still holds the leftovers of computed columns now restores. A
  removed computed column leaves its physical column in the table, with the `{base}__v{N}` versions of its formula
  changes, and a formula change leaves the earlier version behind. The dump copied them, and the restore refused the
  archive ("has no column ... that the dump contains. Nothing was loaded."), so the archive ended Disabled without rows.
  The dump now leaves these leftovers out (`Copy/ArchiveColumnOwnership`, `ArchiveCopyTarget.Ownership`, a warning names
  them). Their values are derived from a formula the archive no longer has, or from an earlier formula, and nothing reads
  them. A column is left out only on positive evidence: it has a computed column's type, and it is a stored version of a
  computed column, or it carries a versioned name, or it maps to no attribute path of the CK type. Every other column the
  definition does not own stays in the dump and is still refused by the restore. That covers undeclared ingested columns,
  `text`/`object` columns, and plain unknown columns while the CK type cannot be read. `EnsureArchiveCreatedAsync` now
  provisions a computed column under its active name (and its pending name during a formula change), not under its base
  name. Before, a restored archive whose formula had changed lacked the column its values live in. Behaviour change: a dump
  made before this fix still carries the leftovers, and its restore is still refused. The refusal now says that the columns
  are leftovers and that a new dump leaves them out. The restore never creates them, because `COPY FROM` cannot skip a JSON
  key. Tests: `ArchiveComputedColumnLeftoverBackupIntegrationTests`, `ArchiveColumnOwnershipTests`, `StagingCopyRunnerTests`.
  Docs: `docs/streamdata-write-path.md`, "Backups leave the leftovers of computed columns out".

- AB#9750 Fix: the count-only form of a nested association query (`GetRtAssociationTargetsAsync` with `take: 0`, the
  form of `children(first: 0) { totalCount }` and, with the asset repository of the same change, of every nested
  selection of `totalCount` alone) counts on the server and loads no target document. Before, it ran the item pipeline
  for one item: every target document went through a per-edge `$lookup` and an unbounded `$setWindowFields`, so a large
  association (many or big targets) could run out of memory like the top-level count of AB#8895. The new sub-pipeline
  matches the edges, probes each target by `_id` in its collection with the archived and field filters inside the probe
  and keeps only `_id`, then ends with `$count`: each origin receives one count document, never an array of targets or
  target ids. The count equals the total of the unpaged item query (one per edge whose target exists and passes the
  filters). Skip and sort do not change it and are ignored. Behaviour change of `take: 0` with a sort order: before, it
  took the sorted paths and reported their total - without a field filter the number of non-archived edges, including
  edges whose target is archived or missing (also the edge count of a dense origin, AB#4369); now it reports the exact
  count, which can be lower. A sorted page (`take` above 0) without a field filter still reports the edge count.
  Dense origins (AB#4369): without a security, id, field or geospatial filter on the targets, an origin with more than
  `ReverseNavigationOptions.EdgeThreshold` edges is answered by the capped, index-only edge count and runs no target
  probe, with or without a sort order. Behaviour change: the `totalCount` of a dense origin without a field filter is
  the edge count and may include archived or missing targets (before, without a sort order it was the exact count);
  with a field filter it stays exact. With a geospatial filter `take: 0` keeps the item path for one item and drops the
  targets, so its count always equals the item query's total (that path applies the near filter since AB#9869, see
  its entry above). Every other paging (`take` null or above 0) is unchanged. Code: `MultipleOriginDirectAssociationsRtQuery`
  (`CreateCountOnlyAssociationStages`), `TenantRepository.CreateRtAssociationTargetsQueryAsync` (internal: the query
  construction of `GetRtAssociationTargetsAsync`, so tests can render the pipeline). Tests:
  `NestedAssociationCountOnlyTests` (pipeline assertion; parity with the item query for six option shapes, zero, `Any`;
  archived targets; a geospatial filter on the item path; dense origins with and without a field filter, one well above
  the threshold; a batch of dense and sparse origins), `NestedAssociationCountOnlyDataPermissionTests` (a caller with a
  restricted data permission, sparse and dense origin), `NestedAssociationCountOnlyLargeAttributeTests` (twenty targets
  of 1 MB each). The tests that lower the static `ReverseNavigationOptions.EdgeThreshold` (also
  `MultipleOriginDirectAssociationsRtQueryTests`) run in the new collection `ReverseNavigationThreshold` with
  `DisableParallelization`, so no test of a parallel collection runs while the threshold is lowered. CK compatibility: no CK model, API or
  contract change.
- AB#9702 Test: the regression test of the escaped element pattern
  (`ServiceManagedImportRefusalTests.OrdinaryModelWhoseNameIsAPatternForSystemIdentity_LeavesTheSystemIdentityRowsAlone`)
  asserts that both versions of `Sy.tem.Identity` are installed - the second import runs `DeletePreviousVersion` - and
  that the snapshot holds System.Identity element rows; with the old unescaped pattern it fails. The `S.*` case is
  gone (model names allow only letters, digits, `_` and `.`), and the test class disposes its MongoDB client.
- AB#8502 Fix: CK model validation refusals carry engine catalog numbers. `ValidateCkModelAsync` reports a system
  reference mismatch as message 145 (`CkModelSystemReferenceMismatch`: `modelId`, `referencedModelId`,
  `installedModelId`) and a refused dependency set as message 146 (`CkModelDependencyNotResolvable`: `modelId`,
  `detail`) instead of 8492 with a `reason` parameter. The import's `ModelValidationException` texts are unchanged.

- AB#9770 New: the engine refuses changes to synced master data outside the sync. An entity that carries `RtSyncOrigin`
  is changed, replaced, deleted or archived, and `RtSyncOrigin` is set or changed, only by a sync-writer session of the
  source tenant it names (`ITenantRepository.GetSyncWriterSessionAsync`); every other session of every tenant
  repository - GraphQL and REST callers, pipelines, system sessions - is refused with `RuntimeRepositoryException`,
  message 144, `code` = `SYNC_OWNED_ENTITY` (`SyncOriginWriteRules`). A sync-writer session in turn never touches an
  entity without an origin or another source's copy. The rule is folded into the write filters of the guarded funnel, so
  an update or delete that touches no copy costs no extra command; only a miss reads once to tell a refusal from "not
  found". An archive, every replace, an update that writes a linked binary and a bulk-mode insert (an upsert on the id)
  read once per type before anything is written, so a refusal deletes or uploads no GridFS bytes, also without a
  transaction. Member paths of the origin (`RtSyncOrigin.<member>`, any case) are refused like the origin; the
  `attributes: null` repair statement carries the same write filter as its update. A filter write does not select copies
  the session may not touch (silently, without a read). Entities without `RtSyncOrigin` are written exactly as
  before. Not covered: bulk import, `*ForMigrationAsync`, and the repositories of the engine maintenance services
  (`MongoRuntimeRepositoryProvider`, now handing out `TenantContext.GetMaintenanceTenantRepository`). Docs:
  `docs/runtime-write-semantics.md`, "Synced master data". Test: `SyncOriginWriteGuardTests`.
- AB#9770 Fix: an update whose attribute value is a generated record class (any CK model's `Rt<Name>Record`, also
  inside a record list) is stored as a plain record, like the insert of the same entity. The update path writes each
  attribute as a boxed `$set` value (`MongoDataSourceMapper.ApplyUpdate`), and the registered object serializer allows
  only the runtime contract types, so such an update failed with "Type … is not configured as a type that is allowed to
  be serialized". `RtRecordValueNormalizer` copies the value to `RtRecord` / `List<RtRecord>` first; values without a
  generated record are passed through unchanged; the member values of a record array item update go through the same
  step. Tests: `TypedRecordUpdateTests`, `RecordArrayItemUpdateTests`.
- AB#9770 New: opt-in delete events for runtime-entity watches. `WatchStreamFilter.IncludeDeleteEvents` (default
  `false`) keeps every existing subscription exactly as it was: before, a delete never passed the watch (its change
  event has no full document, and the watch matched on `fullDocument.ckTypeId`), and without the opt-in it still does
  not. With the opt-in and `Delete` in `UpdateTypes` a delete event is matched in an own `$or` branch: on the pre-image
  (`fullDocumentBeforeChange`: type set, RtId, field filters and before-field filters) when the collection root has
  `EnableChangeStreamPreAndPostImages` - exact for derived types sharing the collection -, otherwise on the document key
  alone (`documentKey._id` for a watched RtId), which is exact only for a watch on the collection root without field
  filters; any other combination is refused at subscription (`OperationFailedException.DeleteEventsNeedPreImages`).
  `IUpdateInfo<T>.DocumentRtId` (additive default member, `null` in other implementations) carries the RtId of the
  document key for every event; `UpdateInfo` sets it. No consumer must rebuild: implementers keep compiling, and the
  watch only changes for callers that set the opt-in. Tests: `WatchRtEntitiesDeleteEventTests` (real MongoDB).
- AB#8875 Fix: a large raw or time-range archive write no longer runs its 1,000-row statements one after another.
  `CrateDatabaseClient.InsertGroupedAsync` splits the rows of a statement shape into lanes by row key and runs the lanes at
  the same time (`InsertStatementLanes`), so two statements in flight never carry the same key and the rows of one key are
  written in the order they were sent; the conflict guard, the skipped rows (same order) and `MissingRowRetry` per
  statement are unchanged. **New setting** `StreamData:MaxConcurrentInsertStatements` (`StreamDataInstanceConfiguration`,
  default 4, not positive = 1, at most the pool size; environment variable `OCTO_STREAMDATA__MAXCONCURRENTINSERTSTATEMENTS`
  in the services, which read `OCTO_`-prefixed variables, or `StreamData__MaxConcurrentInsertStatements` in a host without
  a prefix). **`StreamData:MaxPoolSize` is now read from configuration** (`StreamDataInstanceConfiguration.MaxPoolSize`,
  environment variable `OCTO_STREAMDATA__MAXPOOLSIZE`): a positive value overrides the pool size the host sets on
  `StreamDataConfiguration`, otherwise the host's value (default 32) applies, for the tenant's data source
  (`CrateDbConnectionAccess`) and for the clamp above. Both keys are bound with the `StreamData` section by
  `AddCrateDbStreamDataRepository`, like `Enabled` and `SchemaInstancePrefix`; `AddStreamDataDatabase` (used by test
  fixtures) does not bind that section, so there the limit is 4 and the pool the host's. Without the keys nothing changes
  but the limit of 4. A write of one statement runs as before. On a failed write no new
  statement starts, the ones in flight finish and the first failure is rethrown unchanged; the set of rows already written
  can then differ from the sequential order. All of them are idempotent upserts (guarded where the archive has conflict
  precedence), so a retry of the same insert converges when no other write of the same keys comes in between; without
  conflict precedence the last write wins, and a retry can replace a newer value that another write stored meanwhile. Tests: `InsertStatementLanesTests` and `MaxConcurrentInsertStatementsBindingTests` (unit), `StreamDataWriteLoss/ArchiveWriteConcurrencyIntegrationTests`
  (real CrateDB, 130,000 guarded rows, both modes compared).
- AB#6209 Test: the contention-heavy AutoIncrement integration tests (20 parallel writers with retry loops, with and
  without transactions, also across the year boundary) are `Category=Stress` (+ `LoadSensitive`) and run in the
  performance pipeline; the regular suite keeps one small concurrency test per criterion (3 parallel creations; 2+2
  across the year boundary; no retry, no timing). The allocation decisions - retry only outside a transaction and at
  most 3 attempts, the first number of a block, the overflow guard, the numbers left from the `StartValue` floor - are
  unit tests without Docker (`AutoIncrementAllocationRulesTests`), and the format and range-rule tests moved to the unit
  test project.
- AB#6209 Fix: a legacy format that does not show the counter (no `{0}`, e.g. `INV`) would give every document the
  same text. It is refused when a range is configured - insert, a replace that changes the format, a partial update of
  the format - with an error that names the range. A range already stored with such a format keeps numbering, and a
  replace that keeps its format (a seed re-apply) is written.
- AB#8675 Fix (review of PR #283): a `PeriodKind = FiscalYear` range that was numbered without periods (`CurrentValue`
  n > 0) and has no fiscal-year period yet needs a `StartValue` above n; its first fiscal year would otherwise start
  at `StartValue` (or 1) and issue numbers again (e.g. `26-{0:D4}` becoming `{yy}-{counter:D4}`). It is a range rule,
  so it is checked on every write of the range (the switch itself, a later change of `StartValue`) and again before
  allocation, which also covers a range written past the validator and a legacy number taken between the check and
  the switch outside a transaction (the allocation then refuses until `StartValue` is above the counter, never a
  duplicate). A legacy format whose token text is escaped
  (`{{yyyy}}-{0:D4}`) stays a legacy format. An entity's numbers are all taken in one fiscal year (its creation time
  is read once). A range switched from FiscalYear to legacy after the first statement and before the read of the
  range is tried again instead of reporting end reached; a switch after that read is refused with "write again". The numbers left
  in `AutoIncrementEndReached` count from the `StartValue` floor, and the message names the refused block only. A new
  period's block whose last number would pass `long.MaxValue` is refused instead of overflowing. Breaking for direct
  callers: the `AutoIncrementModifier` constructor takes `(ICkCacheService, ILogger<AutoIncrementModifier>,
  TimeProvider? = null)`; it is registered by `AddMongoDbRuntimeRepository`, no direct caller in the services.
- AB#8675 Fix: number ranges refuse configurations that would issue a number twice. A token format without
  `{counter}` (e.g. `RE-{yyyy}`) is refused, it would give every document of a period the same number. A
  `PeriodKind = FiscalYear` range needs a token format with `{yyyy}` or `{yy}`: without a format, with a legacy
  `string.Format` format or with a token format without the year, its counter restarts every fiscal year and the numbers
  would repeat, so the range is refused with `InvalidNumberRange` (when it is configured and before any allocation);
  ranges without periods are unchanged. A FiscalYear range numbers only String attributes; an Int attribute is refused
  before anything is allocated. Every allocation statement now also bumps `rtVersion` and sets `rtChangedDateTime` like
  any engine update, so a stale copy of the counter written back with an expected `rtVersion` (outside a transaction)
  is refused instead of setting the counter back. Tests: `AutoIncrementNumberFormatTests`,
  `AutoIncrementFiscalYearTests` (`FiscalYearRange_ForAnIntAttribute_HandsOutNoNumber`,
  `Allocation_BumpsTheCounterVersion`, configuration refusals).
- AB#9755 New: a number range continues from its `StartValue` (System 2.9.0, design note D5). Every allocation takes
  its block from `max(counter, StartValue - 1) + 1` on, with and without fiscal-year periods: a range with start value
  1235 continues an external range that ended at 1234, and a start value set below a counter already in use is ignored,
  so it never produces a duplicate. The floor is part of the single allocation statement (a pipeline update instead of
  `$inc`), so allocation stays one atomic statement per counter, year and batch; without a start value the numbers are
  exactly as before. The range rules refuse a `StartValue` below 1 or above `End`, and `AutoIncrementRangeValidator`
  now also checks partial updates of a range (engine hook `IPreDocumentUpdateValidation`): the stored range with the
  update laid over it must be valid, so an update that sets `PeriodKind = FiscalYear` without a zone, an unknown zone,
  a fiscal-year token without periods or a start value outside 1..`End` is refused before anything is written (it was
  refused only at the next allocation). Updates that touch no configuration attribute read nothing. Tests:
  `AutoIncrementStartValueTests` (MongoDB: start value 1235, start value below the counter, the floor in a fiscal year
  in use, two company tenants under one group tenant in two tenant databases, seed re-apply keeps `CurrentValue`,
  `Periods` and a tenant-changed start value, partial-update refusals).
- AB#9754 New: number ranges per document type and fiscal year with format tokens (System 2.9.0). A
  `System/AutoIncrement` with `PeriodKind = FiscalYear` keeps one counter per fiscal year in `Periods` and restarts at
  `StartValue` (or 1) when a fiscal year starts. The fiscal year is taken from the creation time of each entity (an
  injected `TimeProvider`, read per entity, so a batch across the year boundary numbers each entity in its own year)
  read in the range's IANA `ReferenceTimeZone`, with `FiscalYearStartMonth` (1-12, default 1); it is named by the
  calendar year in which it starts. Allocation stays atomic: one update of the year's entry per counter, year and
  batch, bounded by `End`; the first number of a new year adds the entry with its block in one conditional update
  that matches only while the year is missing, so parallel writers never create it twice. `Format` knows the tokens
  `{yyyy}`, `{yy}` (fiscal year) and `{counter}` / `{counter:D<n>}` with literal text around them
  (`RE-{yyyy}-{counter:D5}`); every other format is passed to `string.Format` exactly as before, and a range without a
  period numbers exactly as before (same single statement, no read). A range whose configuration is not valid is
  refused with `AutoIncrementFailedException` (`InvalidNumberRange`) when it is inserted or replaced (new
  `AutoIncrementRangeValidator`) and again at allocation (a fiscal-year range before a number is taken; a range
  without periods right after its statement, so a refused block of such a range stays unused - a gap, never a
  duplicate): `FiscalYear` without a known IANA zone
  (no UTC default; Windows ids refused), a start month outside 1-12, a token format that does not parse, or
  `{yyyy}`/`{yy}` without `FiscalYear`. Tests: `AutoIncrementFiscalYearTests` (MongoDB, fake clock: restart on
  1 January and 1 July, two types, legacy `{0:D4}`, batch across midnight, 20 parallel creations across the boundary
  with and without transactions, configuration refusals) and `AutoIncrementNumberFormatTests`.
- AB#9753 New: `AutoIncrementModifier` allocates numbers atomically. Before, it read the counters once per batch,
  incremented `CurrentValue` in memory and replaced the whole counter entity, so two parallel writers outside a
  transaction could get the same number. Now one `findOneAndUpdate` per counter and batch takes a block of
  consecutive numbers; its filter holds the `End` bound (`currentValue + n <= end`), so the counter never passes `End`
  (`AutoIncrementEndReached`, also when the batch needs more numbers than are left: the batch is refused as a whole,
  nothing is taken, and the message names the range, the numbers needed and the numbers left) and `AutoIncrementReferenceNotFound` is raised as before when there is no counter. The counter is neither
  read first nor replaced. Numbers follow the batch order (with the engine's ordered `EntityRuleEngine`). The statement
  runs in the caller's session: inside a transaction it is rolled back with it, and a parallel writer of the same
  counter aborts the transaction with `TransientTransactionError`, which is passed on unretried for the transaction
  owner to run again; outside a transaction the statement runs at most 3 times (the first attempt and up to 2
  retries) on that label or a write conflict
  (committed at once, so a later failure leaves a gap). Tests: `AutoIncrementModifierTests` (20 parallel creations
  with and without transactions, injected and real transient errors, rollback, block over `End`, one findAndModify
  and no replace on the counter).
- AB#6209 Fix: `AutoIncrementModifier` numbers every new entity of a mixed batch. Before, the first type or entity
  without an auto-increment attribute ended the pass (`return`), so in a batch such as `[Note, Ticket]` the Ticket got
  no number, depending on the order. Because the pre-document modifications run on insert and on replace without
  telling them apart, the modifier now reads the stored entities of the batch's auto-increment types by RtId (one read
  per type, only when the batch has such a type): a stored entity (replace, bulk import of an existing entity) is never
  renumbered and the counter does not move; when its payload has no value, the stored number is carried over. A new
  entity is numbered only for an attribute without a value, so ImportRt/restore values are kept and do not advance the
  counter. The stored-entity check is one helper, `StoredRtEntities.GetByRtIdAsync` (read by `_id` in the session
  of the write), for the later number allocation stories to reuse. A batch without auto-increment types reads
  nothing extra. Two new entities of one batch get consecutive numbers (in batch order since AB#9753). The version-less AutoIncrement lookup (D-G1-1) stays. Tests:
  `AutoIncrementModifierTests` (MongoDB).
- AB#9524 Fix: the index update resolves index attribute paths against the inheritance chain of the index-defining type
  (its own attributes and those of its base types, the chain the update already loads; the type's own assignment wins
  over an inherited one of the same name), not only against the attributes the type assigns itself. An inherited plain
  attribute such as `Name` (Basic.Energy `EdaProcess`) no longer logs "Could not resolve attribute path ... using
  fallback" on every index update; its key spec is byte-identical to the fallback (`attributes.` + camelCase), so no
  index is rebuilt. An inherited record path (`TimeRange.From`) now resolves to the stored path
  (`attributes.timeRange.attributes.from`) and an inherited array path (`Tags[*]`) to `attributes.tags`; the fallback
  of before (`attributes.timeRange.From`, `attributes.tags[*]`) pointed at a field that is never stored, so a tenant
  with a custom model that indexes an inherited record or array path gets a one-time rebuild of that index (no shipped
  model does: every dotted index path in the monorepo's models is on the type's own attribute). The Secret guard
  (AB#5533) and the Hidden backstop consider inherited assignments the same way. A path that still does not resolve
  logs the warning and falls back as before. Known limitation: the merged text index is defined on the collection root
  and takes fields of descendants; those still resolve against the root's chain and may fall back. Code:
  `IndexAttributePaths`. Tests: `IndexAttributePathsTests` (unit), `InheritedIndexAttributePathTests` (MongoDB).
- AB#9325 Fix: the caller overload `ITenantContext.ImportCkModelAsync(CkCompiledModelRoot)` - behind every caller-initiated
  CK import (bot `ImportCk` / `ImportCkBatch` jobs, whoever queued them) - refuses every service-managed model (`System`,
  `System.*`, case-insensitive, trimmed) in every version, also when the tenant does not have it, before anything is
  written: `ServiceManagedCkModelImportRefusedException` with code `CK_SERVICE_MANAGED_MODEL` (the asset repository's REST
  code), WARN log, counter `octo.ck.explicit_import.refused`. Operators lose the explicit System downgrade of decision Q5:
  the owning service's embedded import (restart, `ClearCache`, `ReRunTenantSetup`) only brings in a missing or older
  version; a damaged model of the same version or a too new one needs a manual database repair. Non-System models
  keep the explicit downgrade with WARN. The element delete of an import (`DeletePreviousVersion`,
  `PreserveExtensibleEnumValues`) escapes the model name in its pattern (`ModelElementsPattern`): before, a caller
  import of an ordinary model named `Sy.tem.Identity` (`.` is the only regex metacharacter a model name may hold)
  deleted the element rows of System.Identity. New public predicate `ServiceManagedCkModels.IsServiceManaged` (single source;
  the tenant upgrade guard uses it). No `ITenantContext` member changed. Tests in other repositories that installed a
  System model through the caller overload must load it into a test catalog and import it by id (consumer PRs merge
  first).
- AB#9302 Fix: a CK import no longer waits for the whole tenant of a running tiebreak index upgrade: the upgrade releases
  the lock between collections and lets a waiting import take it. This reduces contention; it is no bound - the import
  keeps its 90 s wait and can still time out when one collection's builds, or several sections before it gets its turn,
  take longer. `UpgradeTiebreakIndexesAsync` holds `index_update_lock` per collection instead of for
  the whole tenant: each lock section re-reads the CK metadata, upgrades the next collection root not processed in this
  run (also one an import created meanwhile) and releases the lock. A waiting index update (CK import,
  `UpdateIndexesAsync`) keeps a short-lived waiter marker in `SysLock` (opt-in per lock, only `index_update_lock`; every
  other lock is unchanged); the upgrade gives it the chance to take the lock after the current collection (a yield of up
  to 3 s, not a guaranteed turn) and then waits up to one hour for the lock itself. Measured locally: 2.1 s for a
  collection of 1,000,000 documents with one legacy index. A section never drops or replaces an index of a collection
  holding a type of a model that is still being imported: such a collection is retried after the others and otherwise
  left for the next run (warning). Cancellation stops before the next collection; a lost lock, once detected (heartbeat,
  every 15 s), aborts the current collection and persists no more index states - also in the normal index update, which
  before stopped only between collections; the index-state write checks the loss again after reading the stored
  states and before each type it writes. A lock acquire never polls after its deadline (a delay or a slow waiter-marker
  write that overruns it ends in the `TimeoutException`, not in a late acquire), and it fails with the cancelled
  `LockLostToken` (`OperationCanceledException`) instead of returning success when the heartbeat found the lock taken
  while the waiter marker was being cleaned up. The normal index update keeps its whole-tenant lock; the public API is
  unchanged. Per-collection start/finish logs (information) and lock acquire/release (debug) name tenant and collection.
  Index states (AB#9391 follow-ups): a failed build is named after every definition of the collection was processed, so
  a failure under the alternate name is visible in the same run in either order, also when a legacy index carries the
  tiebreak name; the index a failed build would have replaced stays a candidate for the later definitions of the run;
  `ClearIndexStatesForCollectionAsync` writes only `IndexStates` (`$set`); the slot-name check of the holder log accepts
  only engine slot names. Tests: `TiebreakIndexUpgradeLockTests`, `TiebreakUpgradeSectionPerformanceTests`
  (`Category=Performance`), `RepositoryDistributedLockServiceTests`, `RepositoryDistributedLockServiceDeadlineTests`,
  `SharedIndexKeySpecTests.IndexStates.cs`.
- AB#7212 Test: `DataPermissionHiddenEqualsMissingTests` pins on real MongoDB that, for a caller with restricted read
  (owned-only for every action, Write and Delete for all with Read owned-only, or Write and Delete without Read), a
  hidden record answers exactly like a missing rtId (update, replace and delete, valid and invalid payload), also when
  it is addressed under a sibling type of the shared Location collection (then it is also not written, checked without
  a transaction; before the engine change a valid update through the sibling type wrote the hidden record) and when it
  is deleted by the abstract Location type (engine PR 383: a delete by an abstract type of a missing rtId answers not
  found instead of returning). The caller's own visible record with the same invalid payload still answers the
  validation error. No code change in this repository; the test needs the engine version that contains PR 383.
- AB#9594 Chore: NuGet packages raised to the newest versions within the .NET 10 line: MongoDB.Driver and MongoDB.Bson
  3.14.1 (same as the engine), Npgsql 10.0.4 (11.x moves with the .NET 11 line, AB#9580), Dapper 2.1.100, Polly.Core
  8.9.1, Snappier 1.3.2, Microsoft.OpenApi 2.13.1, NLog.Web.AspNetCore 6.3.0, Swashbuckle.AspNetCore.SwaggerUI 11.0.1,
  test tooling (Test.Sdk, xunit.v3, runner, coverlet, FluentAssertions, Testcontainers.MongoDb). No behaviour change.
- AB#9561 Fix: a failed transaction commit is no longer masked by "Cannot call AbortTransaction after calling
  CommitTransaction". After a commit attempt `OctoSession` never aborts the transaction (`AbortTransactionAsync` and
  `Dispose` skip the driver call), so the original commit exception (a `w:majority` wtimeout, a write concern error, a
  cancelled token) reaches the caller unchanged, also through `try { ... Commit } catch { Abort; throw; }` blocks such as
  `TenantContext.EnableStreamDataAsync`. After a failed commit the session is no longer active. Tests:
  `OctoSessionTransactionCallbackTests`.
- AB#8897 New: a runtime-entity query that runs too long is stopped by MongoDB (`maxTimeMS`) and ends with
  `RuntimeQueryTimeoutException` (tenant, CK type, limit, elapsed time) instead of keeping the database and the service
  busy. The limit applies to each MongoDB operation of a query (page and count of a paged query each get the full
  limit). **Opt-in per host:** `AddRuntimeQueryTimeLimit()` on the runtime engine builder; the host binds
  `RuntimeQueryOptions` (section `RuntimeQuery`, `MaxTimeMs`, default 120,000 ms, 0 = off). Without the call nothing
  changes. Covered: the queries by type, by id, by type with navigation and by CK interface, and their counts
  (`SingleOriginQuery`, `RtInterfaceQueryExecutor`), also the hinted deep page and the capped count of AB#9138. Not covered yet: association and deep-graph queries
  (`MultipleOrigin*`). A query that completes after more than 80 % of its limit is logged as a warning (tenant, CK type,
  duration, limit). Batch paths override the limit at the call site: `using (RuntimeQueryTimeLimit.Override(TimeSpan))`
  or `using (RuntimeQueryTimeLimit.Disable())`, an `AsyncLocal` scope that holds across `await` and for the tasks started
  inside it and falls back to the previous limit on dispose; the CK migrations of `TenantContext` and the blueprint of a
  new child tenant run inside `Disable()`. Tests: `RuntimeQueryTimeLimitTests` (unit),
  `RuntimeQueryTimeLimitIntegrationTests` and `InterfaceQueryTimeLimitTests` (real MongoDB, including a query MongoDB
  stops with `MaxTimeMSExpired`).
- AB#9391 Fix: the index states of the CK types (`CkType.IndexStates`) name the indexes that exist. At the end of
  every collection run of the index update and the tiebreak upgrade the states of all types of the collection are
  reconciled with the final index list (when that list cannot be read, a warning is logged and the run persists only
  the states it tracked; the next run that reads the list reconciles): an `Applied` state under an index that no longer exists is removed (the cleanup
  dropped a legacy index without removing its states, also when an earlier upgrade was aborted before it persisted them),
  and every index that serves a definition is recorded `Applied`, also one found under its expected name and the legacy
  index that still serves a definition whose tiebreak build failed.
  A `Failed` tiebreak build of the upgrade stays visible through later CK imports that keep the legacy index (a normal
  update removed it) until an index in the target shape serves the definition; a `Failed` state no current definition
  expects is removed after a completed run. A failure never overwrites the `Applied` state of an existing index of the same
  name any more (two definitions of one type whose existing indexes hold each other's keys): it is recorded under the
  alternate name of its slot, which stays expected while a legacy index serves the slot. An index update or upgrade that
  changes no state writes no CkType document (before, every CK import rewrote the CkType documents of types served by a
  kept, shared or adopted index); an unchanged state keeps its `AppliedAt`, and a change writes only the `IndexStates`
  field instead of replacing the CkType document. The log line of a legacy index built for another type names that type
  (by the index's slot name, else by a stored state), otherwise `(unknown)`. No index is built or dropped differently; no
  CK model, index shape, name or public API change; `CkIndexState` unchanged. Existing tenants converge on the next index
  update that reads the final index list. Tests:
  `SharedIndexKeySpecTests.IndexStates.cs`.
- AB#9342 Fix: two CK types of one collection with an Ascending index on the same attributes share one index. Both
  produce the key spec `{ckTypeId, attr..., _id, rtState}` and MongoDB holds one non-unique index per key spec, so the
  index update of the second type failed with MongoDB 85 ("Index already exists with a different name"), logged a warning
  and stored a `Failed` index state on every update; on a collection with one legacy index shared by both types the
  normal update built the tiebreak index of one type next to the legacy index of the other, which the tiebreak upgrade
  (AB#8960) could then never replace (`UpgradeTiebreakIndexesAsync` left the legacy index and ended incomplete, seen on
  test-2 `octosystem`). The index update now dedupes per collection on the key spec: the index that holds it (existing,
  or built earlier in the same collection run, also a legacy index kept without the upgrade) serves every type with
  those keys, whatever the order of the types - no createIndexes call, state `Applied` under the shared index name, one
  information line per type. On a collection that holds both the legacy index of one type and the tiebreak index of the
  other, an update without the upgrade now drops the legacy index after the other indexes (the tiebreak index serves
  both types, nothing is built), as it already did for a single type whose tiebreak index exists. Unique and UniqueNotDeleted indexes keep their per-type filter, text
  indexes are merged per collection as before; an index with foreign options (sparse, hidden) is still kept and
  reported. Existing tenants converge on the next index update or upgrade; no CK model, index shape or name changes.
  Side fix: a removed index state (an index replaced, dropped or no longer serving the type) is now removed from the
  stored states of the CK type too, not only from the states tracked in the run, so a `Failed` state an earlier run left
  disappears once the type is served; an index the run recorded as `Applied` for the type keeps that state even when a
  later definition of the type expected another index under its name (two definitions whose existing indexes hold each
  other's keys). Tests: `SharedIndexKeySpecTests`.
- AB#9250 Test: the integration test containers get a CPU limit next to their memory limit (mongod 4 CPUs, CrateDB 2 CPUs
  each; the CrateDB heap is set explicitly for every CrateDB fixture), xUnit runs at most 8 collections at once
  (`maxParallelThreads: 8`), and the CrateDB pool tests wait for their container and name it when it does not answer instead
  of failing with a bare `BrokenCircuitException`. Test project only; the test README describes the local run on Windows
  (Docker Desktop VM of at least 20 GiB / 12 CPUs).
- Fix: a restore or a backup with detach that throws after its drop or detach was committed and whose tenant-deleted
  notification failed now keeps the warning ("... run ClearCache for the tenant") in `CommandResult.Output` of its failure
  result. Before, the failure result of the throw carried only the exception message and only the WARN log named the
  recovery. A throw without a failed notification gives the same failure result as before.
- Fix: the tenant-deleted notification (`PosDeleteTenant`) of a child-tenant drop or detach is published only after the
  removal is committed. `DetachChildTenantAsync` and `DropChildTenantAsync` published it inside the caller's transaction,
  so services could tear down a tenant whose removal was later rolled back, or act before the removal was visible. Inside
  a caller's transaction it now runs as an after-commit callback (nothing on a rollback), with the same three bounded
  attempts as the tenant-created notification and then a warning naming the tenant and the recovery (ClearCache for the
  tenant, or a service restart); without a transaction it is published at once as before, and the two-phase delete
  (`DropTenantDatabaseAsync` after the committed metadata delete) is unchanged. The backup's detach and the restore's
  drop of an existing tenant publish it themselves after their commit; a failed publish keeps them successful and adds
  the warning ("... run ClearCache for the tenant") to `CommandResult.Output`. A clear in a transaction now publishes
  delete, create, update after the commit. The internal `TenantCreatedNotificationScope` is now `TenantNotificationScope`
  and collects both notifications. Details: `docs/tenant-lifecycle-stores.md`, "Tenant-deleted notification after the commit".
- AB#9177 Fix: the tenant-created notification (`PosCreateTenant`) of a child-tenant create or attach is published only
  after the registration is committed. `CreateChildTenantAsync` and `AttachChildTenantAsync` published it inside the
  caller's transaction, so every service set the tenant up before it was registered (a restore logged "Setup tenant
  failed" on every service, recovered later by the setup retry). Inside a caller's transaction the notification now runs
  as an after-commit callback (nothing on a rollback), with three attempts (250 ms, 1 s apart) and then a warning naming
  the tenant and the recovery (ClearCache for the tenant, or a service restart); without a transaction it is published at
  once as before. `ClearChildTenantAsync` inside a transaction publishes its `PosUpdateTenant` when the transaction ends,
  after the tenant-created notification. The restore (`RestoreTenantAsync` with attach) publishes it itself after its commit
  (`TenantCreatedNotificationScope`); a failed publish keeps the restore successful (the data is restored and attached) and
  is reported on the result: new `CommandResult.TenantCreatedNotificationFailed`, the warning ("... run ClearCache") in
  `Output`, a WARN log; `CloneTenantToTempAsync` passes the flag on. Every publish attempt after a commit, the restore's
  included, is bounded to 5 s. A tenant the same transaction detached or dropped again gets no tenant-created
  notification (recorded per session, no registry read needed). Details: `docs/tenant-lifecycle-stores.md`, "Tenant-created notification after the commit".
- AB#9127 Fix: a tenant dump (`TenantBackupService.BackupTenantAsync`, used by the bot's dump job, the pre-sweep dump and
  the clone to a temp tenant) leaves out platform-only collections, today `RtEntity_SystemCommunicationSecretDefault`
  (`MongoDumpOptions.PlatformOnlyTenantCollections`, `ForTenantArchive`, one `--excludeCollection` each). The secret
  defaults the communication controller projects into a tenant are platform-only and must never reach a file a tenant
  identity can read; the controller projects them again after a restore (AB#7245). `MongoDumpOptions.ExcludeCollections`
  is new and empty by default, so `ForArchive` and every other dump are unchanged.
- AB#9138 Fix: a deep sorted page of a paged runtime-entity query no longer spends its time in MongoDB's plan trial.
  Since AB#8896 the page (`$match`, `$sort`, `$skip`, `$limit`) is planned as a whole; for a deep page none of the
  candidate plans returns results early, so every request ran all candidates through the trial (909,000 entities, skip
  50,000: 56-67 s, execution ~90 ms) and the plan cache never kept the winner. The page read is now hinted to the index
  that provides its sort (`SortIndexHint`: `ckTypeId` followed by the sort keys, same or reversed directions; never a
  partial, sparse, hidden, collated, text, hashed or 2dsphere index), from skip `PagingIndexHintMinSkip` on (**new
  setting**, default 1000). When the filter has an index of its own the page is hinted only with at least
  `PagingIndexHintMinMatches` (**new setting**, default 50,000) matches, counted exactly when the total is asked for (the
  count then runs before the page and is not repeated) or with a capped count. No hint inside a transaction, for
  unsorted pages, for pipelines with stages around the match (`$geoNear`, association filters) and when no index
  provides the sort. The indexes come from `CollectionIndexCache` (one `listIndexes` per collection and process every 5
  minutes, invalidated by this process's index updates); a hint naming a dropped index is retried once without it. New
  `IMongoDbDataSourceCollection.Aggregate` overload with `AggregateOptions`. Measurements: `docs/runtime-query-paging.md`, "Deep sorted
  pages: the index hint".
- AB#9110 Fix: paged stream-data queries return every row exactly once, also without a sort order. The simple query
  (`ExecuteQueryAsync`, transient and persistent `rows`) ran LIMIT/OFFSET without ORDER BY when no sort order was given
  (`AddOrderByTiebreaker` did nothing without an existing ORDER BY), and with a sort order only `timestamp` broke ties.
  CrateDB returns the rows of a sharded table in any order per call, so the pages of a multi-node cluster repeated some
  rows and skipped others (FH VSCT, 3.5.71: 103-122 of 192 rows unique). `CrateQueryBuilder.EnsureDeterministicOrder`
  (replaces `AddOrderByTiebreaker`) appends the row key, ascending, to every page query: raw archives `timestamp, rtid,
  cktypeid`, windowed archives `window_start, window_end, rtid, cktypeid`. Without a sort order that is the default order
  (time axis, then rtId); with one, the key columns the caller did not name break its ties, in the caller's direction
  where the caller named them. The grouped aggregation (query builder and LOCF statement) now orders by its group-by
  columns; the GraphQL connection pages its groups by running it again per page. ORDER BY renders a column the
  way GROUP BY does (`QueryVariable.ToOrderByString`), so `row_origin` / `manual_count` are ordered by their
  `COALESCE(...)` expression, not by the bare name. Downsampling already ordered by bin,
  then series. **Behaviour change:** rows that had no defined order now come in the default order. **Cost:** measured on
  2,880,000 rows (3 shards, single-node test container, median of 5): first page 7 -> 17 ms unfiltered, 9 -> 8 ms for one
  day; deep page 28 -> 2650 ms unfiltered (offset 2,879,900), 10 -> 57 ms for one day (offset 95,900). Accepted by Odin
  (correctness first). Tests: `CrateQueryBuilderTests` (`EnsureDeterministicOrder_*`), `TimeWeightedQuerySqlBuilderTests`,
  `StreamDataPaging/StreamDataPagingIntegrationTests` (real CrateDB, 4 shards, 8 anchors on the same timestamps / windows,
  pages of 50 three times: raw and time-range, without sort order and with a sort on an all-ties column, full key order
  checked over all pages; grouped aggregation on both, and the LOCF path with TimeWeightedAverage on the raw archive),
  measurement `StreamDataPaging/StreamDataPagingOrderCostMeasurement` (`OCTO_PAGING_COST_DAYS`).
- AB#8960 Fix: paging through runtime entities returns every entity exactly once, also without a sort or with a
  sort key that is not unique. Before, `$skip`/`$limit` ran over an undefined order of the ties: 300 entities with the
  same `Name`, paged by 7, came back as 300 items of which only 35 were distinct. The page pipeline of
  `SingleOriginQuery` (and the enrichment read of the page) ends its `$sort` with `_id` in the direction of the last
  sort key unless the caller's sort already contains `rtId`; without a caller sort it sorts by `_id` ascending (a
  `$geoNear` or a text search without a caller sort keeps its own order). **Behaviour change:** an unsorted paged query
  is ordered by rtId, ties of a sorted paged query by rtId.
  **Index shape (new):** CK Ascending indexes are created as `{ckTypeId, attributes..., _id, rtState}` under the name
  `<Type>_<n>_id`, so that they provide the order of a page; unique, UniqueNotDeleted, text and system-level indexes are
  unchanged. Existing indexes in the legacy shape `<Type>_<n>` are **kept** by CK imports and `UpdateIndexesAsync`;
  the new `ITenantContext.UpgradeTiebreakIndexesAsync` (default interface method) rebuilds them per tenant - the new
  index is built before the legacy one is dropped, idempotent. `PagingTiebreakGate` leaves out the tiebreak only for a
  page sorted by keys whose order a legacy Ascending index provides completely, or that start with all keys of a CK
  Unique index (the tiebreak would read every matching document per page: measured 2 ms to 113 ms for the first page over 100,000 entities); it decides
  from the collection's indexes, read through the `CollectionIndexCache` of AB#9138 (5 minutes, one invalidation); a deep
  sorted page with the tiebreak is hinted only to an index that provides `_id` after the sort keys. Unsorted pages and pages sorted by other attributes
  get the tiebreak right after the deploy, also on existing tenants. Unpaged queries, the association navigations and
  the cached navigation path are unchanged; interface queries already broke ties by rtId (AB#7019). Rules and
  measurements: `docs/runtime-query-paging.md`, "Page order of runtime queries".
  **Index updates without a gap (AC 8, AC 13):** an index whose definition changed is no longer dropped before the new
  one is built. When a CK update gives an index slot other keys, its expected name is still held by the old index
  (MongoDB can neither rename an index nor build one with other keys under a taken name); the new index is built under
  `<expected name>_<6 hex digits>` (the digits from the SHA-256 of the definition, so a repeated update finds the same
  name), and the old one is dropped at the end of the collection, after the build. If the build fails, the old index
  stays (also when it is the slot's index under its alternate name). A text index is still dropped before its
  replacement is built (a collection holds only one), whatever its name. An index with the right definition under another name is kept as it is (it used to be dropped and rebuilt
  under the expected name); definitions compare their keys in order (several field groups are one key list), and a
  Unique or UniqueNotDeleted index must name exactly the definition's types in its partial filter - after a descendant
  was added it is replaced like an index with other keys. **Pre-existing:** a text index never matched its definition
  either (the default language `en` was compared with a missing one) and was dropped and rebuilt on every import. A legacy index leaves the tiebreak out only when it provides
  the complete caller sort. An index with options the engine never sets
  (collation, sparse, hidden, TTL, a partial filter on a non-unique index, a unique index without exactly the engine's
  type and state filter) is never taken for a CK index; if it blocks
  our build, it stays (warning, ours tracked as failed). **Pre-existing bug fixed:** `GetIndexListAsync` read every
  partial unique index as UniqueNotDeleted, so a CK Unique index never matched its definition and was dropped and rebuilt
  on every CK import; UniqueNotDeleted is now only an index whose partial filter has a condition on `rtState`. The paging gate counts
  an Ascending index as legacy only when it starts with `ckTypeId` (an engine-made index), so a hand-made index whose
  default name matches the CK name pattern gets the tiebreak. **Naming rule:** a CK index is `<Type>_<n>` / `<Type>_<n>_id`, or the same with
  `_<6 hex>` after an update of its slot; the name is not a contract, the paging gate and the tiebreak shape are
  decided from the keys (the gate only recognises CK indexes by the name pattern `..._<n>` with the optional hash).
- AB#8896 New: a paged runtime-entity query loads at most one page of documents. `SingleOriginQuery.ExecuteQuery`
  no longer puts count and page into one `$facet`, which pushed every matching document through the server and sorted
  the whole set in memory. A paged query now runs a page pipeline (`$match`, the association stages that navigation
  filters need, one `$sort`, `$skip`, `$limit`; the enrichment `$lookup`s afterwards on the page only) and a separate
  server-side count (the `$match` + `$count` pipeline of AB#8895, no document returned). Page and count are two reads
  on the caller's session, one after the other; outside a transaction they are not one snapshot. Items, order and
  total count stay the same (page and count parity tests per query shape and per data-permission caller). New
  additive overloads `ITenantRepository.GetRtEntitiesByTypeAsync` / `GetRtEntitiesGraphByTypeAsync` with
  `includeTotalCount`: `false` runs no count at all and returns a lower bound as `TotalCount` (skip + returned
  entities, 0 for an empty page). Exception: a paged graph query that uses the query result cache (Filter mode with
  navigation pairs) returns the exact total of the cached id list, also for an empty page beyond the cached ids.
  The existing overloads always count and are unchanged for every caller. A paged
  query with `take` 0 returns no entity without reading a page (it used to fail with `$limit` 0).
- AB#8993 Test (deferred review finding of #249, applied with AB#9016): `DownsamplingManyIdsPerformanceTests.CreateSeededArchiveAsync`
  drops the archive table when the seed or its `REFRESH TABLE` fails, so a failed seed leaves no partial multi-million-row
  table in the shared CrateDB container. A failing cleanup is reported and does not replace the seed's error.
- AB#9016 New: a late stream-data delivery refreshes the rollups only for the series it touched, and in place.
  `CrateDbStreamDataRepository` records the distinct rtIds of the late, in-reach automated rows on the dirty window. Above
  `StreamData:Recompute:MaxScopedRtIds` (**new setting**, default 200) it records none, which means every series.
  `MongoArchiveRecomputeStateStore` / `MongoRecomputeJobStore` persist the sets (System.StreamData 1.26.0).
  `CrateDbArchiveRecomputeExecutor.ExecuteScopedRefreshAsync` (the repository delegates to it) stages the buckets for those
  series only (`rtid IN (...)` in the aggregation, the expected-row count and the LOCF carry). It then upserts the staged
  rows into the live table at the generation the readers select for each (window, rtId)
  (`GenerationFilterSql.RenderActiveGeneration`, the same CASE as the read predicate). No new generation, no pointer flip,
  no generation sweep. A bucket row of the series whose source rows are gone is removed, as a full recompute removes it:
  rows at the active generation older than the refresh marker, the `rtchangeddatetime` of the oldest staged row. They are
  counted first and deleted only when there are any. A slice CrateDB stores short is written once more, then the refresh
  fails (AB#8680 rule; the check counts only rows newer than the marker). The recompute
  preparation is shared with `ExecuteAsync` (`PrepareRunAsync`); the full recompute is unchanged.
  `RecomputeLateDataOptions` (`LateDataDebounce` default 5 min, `MaxScopedRtIds` default 200) is bound from
  `StreamData:Recompute` in both registration paths. `TenantContext` hands it to the orchestrator. Needs the engine
  release of AB#9016: this package builds only against it (merge order, §2.4a: engine with or before this repository).
  Tests: `LateDeliveryScopeTests` (unit), `StreamDataLateDelivery/ScopedRefreshEquivalenceTests` (real CrateDB: scoped
  refresh and full recompute give the same reader view for every series on an hourly + daily ladder, TimeWeightedAvg
  carry bucket included; no pointer added).
- AB#8993 Test: performance budget for downsampling over many ids. `DownsamplingManyIdsPerformanceTests` (trait
  `Category=Performance`, runs only in the performance pipeline) seeds a time-range archive of 3500 entities with 15-minute
  windows into a CrateDB testcontainer and requires every downsampling call over 400 ids and 7 days to finish in under 5 s
  (limit 800 and 200, a relative window off the window grid, 10 parallel calls of 350 ids), with every bin complete.
  Measured locally: 734 ms cold, 22-58 ms warm, 10 parallel calls 409-455 ms each. The analysis behind it (prod-2 tenant
  `sbeg`, 20-65 s reported) found that the SQL shape is not the cost driver: the IN list, the `DATE_BIN` GROUP BY, the §7
  containment and the phase snap take ~50 ms and do not grow with the history outside the window. The SQL is unchanged. The
  resolver in the engine now prefers the hourly rollup for such windows (meshmakers/octo-construction-kit-engine#370,
  `MinRollupPoints`).
- AB#8947 Fix: resolving a CK model outside a transaction no longer queries the lock collection (`SysLock`) on every
  call. Since AB#8677 `DatabaseCkModelRepository.IsExistingAsync` asked for the running model imports first, and it
  runs on every tenant lookup of every request (`SystemContext.TryFindTenantContextAsync` ->
  `IsSystemTenantExistingAsync` -> `IsCkModelSatisfiedAsync`): one extra MongoDB `find` per request in every service
  (test-2: ~2 M generated spans per day). The held import locks now come from `CkModelImportLockCache`: one answer per
  tenant database and process, reused for at most 2 s, shared by concurrent readers (one query in flight, cancelled
  after 30 s), and dropped at once when this process acquires or releases a model import lock. When the resolve finds
  no matching version, it asks the lock collection directly, waits for a running import of the model as before
  (AB#8677), and reads the model once more (the import may also have finished in between). A cached answer that
  predates an import in another process, or by a service on an older package during a rolling deployment, therefore
  does not decide a miss; the importer itself does not wait. What remains is the race of AB#8677: the lock check and
  the model read are separate statements, so an import that starts between them can still make a reader see no
  Available version, or read elements while they are replaced (the cache load retry or the caller's retry applies).
  Bound: at most one `SysLock` read per tenant database, process and 2 s for resolves that find their model (at most
  43,200 per day and pod per busy tenant database, far less with normal traffic), plus one `SysLock` read and one more
  `CkModel` read per resolve that finds none. The wait loop, the CK cache load retry and the import's failure
  classification still read the lock collection directly. No interface change.
- AB#8992 Fix: the window-phase probe of a time-range downsampling query (AB#8962) no longer exhausts the tenant's
  CrateDB connection pool. On prod-2 (tenant sbeg) a MeshBoard line chart sent ~10 parallel downsampling queries on a
  time-range archive without rollup; every query ran the probe first under the resilience pipeline (retried, 30 s) and
  the pool of 32 ran dry. Now:
  - the probe runs once, outside the resilience pipeline (no retry, no circuit-breaker sample), through the new
    `IStreamDataDatabaseClient.QueryRowsOnceAsync` (default interface implementation for other implementers; none exists
    outside this repository); its wait for a pooled connection and its statement share one budget;
  - the query waits for the probe at most `StreamData:DownsamplingPhaseProbeTimeout` (**new setting**, default `5 s`),
    then logs one warning and goes on with the unsnapped axis starting at `From` (the AB#7659 behaviour);
  - a single phase is remembered per archive table, window length and filter set (ckTypeId, rtIds, field filters; the
    time bounds are not part of the key) for `StreamData:DownsamplingPhaseProbeCacheDuration` (**new setting**, default
    `00:05:00`, `0` switches the cache off). At most one probe runs per key; one its query stopped waiting for keeps
    running for at most 30 s (one pooled connection) and fills the cache for the next query. A query of another range
    takes only a single phase from a running probe (checked like a remembered phase, see below) and otherwise probes
    its own range after it. With the cache off
    every query probes and the probe ends with the wait;
  - the remembered phase ends when this process drops or (re)activates the archive's table and when it writes (ingest
    or import) a time-range window of another phase into it; a probe that answers after such a write is not
    remembered. With one window per bin, an empty result on a remembered phase (or one taken from another range's
    probe) evicts it, probes this range once more and runs the query again when the windows sit at another phase.
  Residual risk: the cache key has no time part, so a phase probed in one range is used for other ranges of the same
  filters. When a series' windows sit at different phases in different periods (for example after its delivery changed
  without a table drop), a query with several windows per bin (k > 1) can drop at most 1/k of that series' windows in
  the range whose phase differs. This can last longer than one cache duration, because a later probe of the other range
  can remember its phase again. At one window per bin (k = 1) such a query returns no row, and the empty-result check
  recovers it (evict, probe this range, run again). Not changed: the downsampling query and the bucket-count probe of raw archives still have no
  cancellation token (`IStreamDataRepository` is in the engine), so an abandoned request still finishes its main query.
- AB#8962 Fix: downsampling a time-range archive over a window that does not start on a stored window start (a
  relative "last N days" ending at now) returns the stored values again. The bin axis started at the raw `From`
  (AB#7659), so every 15-minute bin straddled two stored windows and the fully-contained predicate dropped all of them:
  resolution-aware line charts on raw time-range archives stayed empty until the resolver switched to a rollup
  (~9 days). The engine now probes the phase of the stored windows in range (`window_start` modulo the window length,
  `MIN`/`MAX` over the same source filters). When they share one phase, it snaps the origin down to the last window
  start at or before `From` (windows at :05/:20/... keep their phase). The first bin may start up to one window before
  `From` and the axis may have one bin more, as on rollups. Requests that already start on a window start, rollups and
  raw archives are unchanged. With no window in range, or with series stored at different phases, the axis starts at
  `From` as before; there, windows of a phase other than `From`'s that straddle a bin edge are still dropped. The fix
  adds one cheap aggregate query per time-range downsampling. The grain route also normalises `From`/`To` to UTC
  (`ToUniversalTime`, as the SQL literals do) before it computes the bin count.
- AB#8895 New: a runtime-entity query that asks only for the total count counts on the server without loading any
  document. `ITenantRepository.CountRtEntitiesByTypeAsync` (type query) and `CountRtEntitiesGraphByTypeAsync` (type
  query with navigation pairs, as persistent queries use) run `$match` - plus the geospatial stage and the association
  stages that navigation filters need - followed by `$count`; no sort, no `$facet`, no enrichment `$lookup`, no entity
  is materialised. The count equals the `TotalCount` of `GetRtEntitiesByTypeAsync` / `GetRtEntitiesGraphByTypeAsync`
  with the same options, data permissions of the caller included (count parity tests per query shape). Additive: two
  new interface members, implemented here; existing queries are unchanged. Before, an unpaged query that only needed
  the count loaded every matching document (ASSET1002 OUT_OF_MEMORY on large entities, AB#8793).
