---
description: "Runtime read guard: unbounded runtime-entity reads of pipeline nodes made visible (warning and metric) and the limits of node reads (DefaultTake, MaxResultTake, Enforce): a node read is complete or fails"
applies_to: src/Runtime.Engine.MongoDb/RuntimeQueries/RuntimeReadGuard*.cs, src/Runtime.Engine.MongoDb/RuntimeQueries/RuntimeReadCapPolicy.cs, src/Runtime.Engine.MongoDb/RuntimeQueries/HourlyLogBudget.cs, src/Runtime.Engine.MongoDb/Repositories/MongoDb/TenantRepository.cs, src/Runtime.Engine.MongoDb/Configuration/DependencyInjection/RuntimeEngineBuilderExtensions.cs
---

## Why

Pipeline nodes in the mesh adapter read runtime entities directly through the engine (`ITenantRepository` against
MongoDB). The asset repository's runtime query guard (AB#8898) sits in its GraphQL API and never sees these reads. The
runtime read guard (AB#9824) makes them visible: **it logs and counts, it never caps, refuses or changes a read** -
results, paging and errors are the same in every mode. The limits of node reads (AB#8911, AB#11347) are a separate
service on the same settings, see "Limits of node reads".

## What counts as unbounded

A read is unbounded when it may return more than `MaxTake` entities (default 1000, the page limit of the asset
repository's guard): no `take`, a `take` above `MaxTake` (`int.MaxValue` included) or a negative `take` - unless a key
list of at most `MaxTake` ids bounds it (reads by id). Covered reads of `TenantRepository`
(`RuntimeReadKinds`): `ByType` (`GetRtEntitiesByTypeAsync`), `ById`, `GraphByType`
(`GetRtEntitiesGraphByTypeAsync`, which persistent and aggregation queries use), `GraphById`, `AssociationTargets`
(`GetRtAssociationTargetsAsync`, every overload), `IndirectAssociationTargets` and `DeepGraph`. Not covered: the
interface query (its `take` is required and capped at 1000 by the engine), counts, CK reads and migration reads.

**Multiple-origin reads** (`AssociationTargets`, `IndirectAssociationTargets`) apply their `take` per origin,
and direction `Any` merges an inbound and an outbound read per origin. They count as unbounded only when they are
unbounded per origin (no `take`, or a `take` above `MaxTake`, without a bounding key list). A batch that is bounded per
origin is bounded: it raises no warning and no unbounded count, which stay the signals of a later Enforce mode.
Its effective size - the per-origin bound (the `take`, or the key count when that is smaller) x origins, x2
for `Any` - is recorded in the histogram `octo.engine.runtime_read.effective_take` when it exceeds `MaxTake`, so large
batches stay visible (see below).

## Who called: `RuntimeReadScope`

The caller comes from the ambient `RuntimeReadScope` (`Runtime.Contracts`, octo-construction-kit-engine): the pipeline
runtime (octo-communication-sdk) opens an execution scope (tenant, pipeline, data flow, execution id) and a node scope
(node type, node path, node key) around every node. Inside an execution the guard reports **one warning and one count
per execution and node**, however often the node runs (a `ForEach` over 500 items is one report). A read outside an
execution (the host's own reads) is reported with caller `unknown`, at most once per tenant, CK type and hour. The
guard remembers at most 10,000 tenant and CK type pairs for this throttle; when the table is full it drops the expired
pairs, and while it is still full of active pairs a new pair is neither remembered nor reported (counted as dropped in
the counter `octo.engine.runtime_read.unknown_caller_dropped`), so the active pairs keep their throttle and do
not warn again within the hour. Reads inside
`RuntimeReadScope.Suppress()` are deliberate batch work and not reported. A failure of the guard itself - also of the
logger it reports the failure to - never reaches the read.

**Tenant state and leases.** The per-execution marks live on the execution scope, not on the guard. The guard's only
tenant-keyed state is the hourly throttle of the `unknown` caller; `ISystemContext.InvalidateTenantResolveImportGuards`
drops it for the tenant (`RuntimeReadGuard.ForgetTenant`), which a pooled mesh adapter calls when a lease ends and the
tenant lifecycle calls before an update or delete. The counter series carry the tenant as a label and are cumulative by
design: they are kept, so `increase()` stays correct, and a read of one tenant is never counted under another.

## Opt-in per host, no double count

`AddRuntimeReadGuard()` on the runtime engine builder registers the guard; `TenantContext` hands it to every tenant
repository. The mesh adapter calls it. The asset repository does not: its API has its own guard, so a read is never
counted by both. Without the call the repositories have no guard and nothing changes.

## Configuration

Section `RuntimeReadGuard` of the host:

| Key | Values | Default |
|-----|--------|---------|
| `Mode` | `Off` (nothing is logged, counted or refused), `Warn` or `Enforce` (case ignored) | `Warn` |
| `MaxTake` | the largest `take` that counts as bounded; below 1 = default | `1000` |
| `DefaultTake` | Most entities a node read without `take` may match; `Warn`: the planned limit, no effect on results; unset or below 1 = none; never above the effective maximum | unset |
| `MaxResultTake` | Largest `take` of a node read and most entities of an aggregation; `Warn`: the planned limit, no effect on results; unset or below 1 = none (aggregations: 10000, AB#11308) | unset |
| `MaxGroups` | AB#8917: most groups a grouping aggregation through the engine may yield; below 1 = default | `1000` |

The guard itself never caps or refuses; in `Enforce` it reports the reads it observes as in `Warn`. Only the node reads
that ask `RuntimeReadCapPolicy` fail or are refused (next section). A `Mode` that names none of the values (for
example `enforce,off` or `2`) is logged once per value as a warning (event 41002, `RuntimeReadGuard.InvalidConfiguration`,
naming the invalid and the valid values) and the guard runs as `Warn` with the configured `MaxTake`; a
misconfiguration never turns the guard off silently. A section that cannot be bound is described in "Invalid section
in Enforce: fail-closed" below. A
`take` of `int.MaxValue` always counts as unbounded, whatever `MaxTake` is - unless a key list of at most `MaxTake` ids
bounds it (reads by id). An empty target id list does not bound an association read: the repository adds no id
filter for it, so the read returns every target and counts as a read without key list (a read by id with an empty list
returns nothing before it reads). Engine-internal lookups run suppressed and are never attributed to a node: the registry reads
`ISystemContext.GetAllTenantsAsync`, `GetChildTenantsAsync` and `GetDirectChildTenantsAsync`, the tenant lookups
behind `TryGetChildTenantAsync` and the platform-wide tenant lookup, the tenant configuration reads
(`GetConfigurationAsync`, the read in `SetConfigurationAsync`), the stream-data archive and rollup archive
enumerations (`MongoArchiveRuntimeStore.EnumerateAsync`, `MongoRollupArchiveRuntimeStore.EnumerateAsync` and
`CountActiveRollupsForSourceAsync`, read by series resolution and the stream-data hosted services), the recompute
jobs of an archive (`MongoRecomputeJobStore`, read by the computed-column backfill drain every tick), the
data-policy table load and the engine's whole-registry walks: the stale-row purge on tenant create and attach
(the system registry and the registry rows of every owner) and the registry walk of
`ISystemContext.ReconcileTenantRegistryAsync`. The mesh adapter chart sets the section from `runtimeReadGuard.mode` / `runtimeReadGuard.maxTake` and, only when
set, `runtimeReadGuard.defaultTake` / `runtimeReadGuard.maxResultTake`.

## Limits of node reads (AB#8911, AB#11347, AB#11348)

`AddRuntimeReadGuard` also registers `RuntimeReadCapPolicy`. The mesh adapter asks it in `RtReadPaging` before a read of
`GetRtEntitiesByType@1`, `GetQueryById@1` (simple queries) and `GetAssociationTargets@1`, and reports the read to it when
the number of hits is known. `GetRtEntitiesByWellKnownName@1` and the internal reads of other nodes are not judged: they
must stay complete.

**Invariant:** a node read without `take` returns the complete result or fails; it never returns a part. A `take` set by
the author returns at most that many entities, as asked. `Off` and `Warn` never change a read, whatever the limits are.

The **effective maximum** is `MaxResultTake` when it is set, otherwise `MaxTake`. `DefaultTake` is bounded by it.

| Node take | `Enforce` | Case in `Warn` with planned limits |
|-----------|-----------|------------------------------------|
| none (null, negative or `int.MaxValue`), `DefaultTake` set | complete up to `DefaultTake`; above it the node fails (`RUNTIME_READ_LIMIT_EXCEEDED`) | `ok` / `paged`, above it `would_fail` |
| none, no `DefaultTake` | refused, nothing is read (`RUNTIME_READ_UNBOUNDED`) | `would_refuse` |
| above the effective maximum | refused, nothing is read (`RUNTIME_READ_UNBOUNDED`) | `would_refuse` |
| at or below it, or 0 | unchanged | `ok` / `paged` |
| association targets (no take option) | limit per origin: `DefaultTake`, else the effective maximum; never refused | `ok` / `paged` / `would_fail` |

The hits are the entities that match after `skip`; for association targets the targets of one origin, both directions of
`Any` together. The first page already counts the total, so the check costs no extra query.

`Warn` without `DefaultTake` and `MaxResultTake` has no planned limit: a read without `take` or with a `take` above
`MaxTake` is `not_configured`, every other read `ok` / `paged`. With only one of the two set, the missing one is judged as
`Enforce` would judge it.

**Signals.** Each read is reported once per execution, node, tenant, CK type and case (outside an execution once per
tenant, CK type, case and hour); `failed` and `refused` every time.

| Case | Mode | Event |
|------|------|-------|
| `ok`, `paged` | `Warn`, `Enforce` | 41009 `WithinLimits`, information, logged at most once per hour for a pipeline node, tenant and CK type, per process and lease |
| `would_fail` | `Warn` | 41007 `WouldFailRead`, warning |
| `would_refuse` | `Warn` | 41005 `WouldRefuseRead`, warning |
| `not_configured` | `Warn` | 41008 `LimitsNotConfigured`, information, logged as often as 41009 |
| `failed` | `Enforce` | 41003 `LimitExceeded`, warning |
| `refused` | `Enforce` | 41004 `RefusedRead`, warning |

- The events of the table have `NodeType`, `NodePath`, `CkTypeId`, `TenantId`, `PipelineId` and `ExecutionId`; all but
  41004 also `Case` and `Hits`; the limit is `Limit` (41003, 41004) or `EnforceLimit` (41005, 41007, 41009). 41010 below
  is about the process, not about a node; its only field is `MaxLines`.
- **Log volume:** 41008 and 41009 together are at most 5000 lines per adapter process and hour, however many pipelines,
  executions and `ForEach@1` iterations it has. When that is reached, the warning 41010 `InformationIncomplete` (once per
  hour) says that the log no longer proves every node; the metric and the other events are not affected.
- **One report per execution:** the metric and the events count a node, tenant, CK type and case once per execution, not
  every read. In a loop `Hits` is the value of the first read with that case, not the largest (41003 and 41004 report
  every read).
- **"Once per hour" holds per adapter process and lease.** Every replica logs its own line, and a restart or the end of
  a tenant's lease starts again. So the number of 41008 or 41009 lines says nothing about the number of nodes.
- Two nodes of the same type in one sequence have the same `NodePath`. Each logs its own events, but the fields do not
  tell them apart.
- The events carry identifiers, the take, the limit and counts, never attribute values or filter values.
- Metric: counter `octo.engine.runtime_read.node_reads` (Prometheus `octo_engine_runtime_read_node_reads_total`), labels
  `tenant`, `ck_type`, `node_type` and `case`, observable and bounded like the unbounded counter (2000 series plus one
  overflow series per further case). The pipeline is only in the log, so the number of series stays small. `refused` and `would_refuse` also count
  `octo.engine.runtime_read.unbounded` with `mode=enforce` / `mode=would_refuse`, as before.
- A `DefaultTake` or `MaxResultTake` below 1 counts as unset and is logged once (event 41002); an invalid `Mode` runs
  as `Warn`, never as `Off` or `Enforce`.
- A `DefaultTake` above the effective maximum is logged once per value as a warning (event 41002, fields
  `DefaultTake`, `EffectiveMaximum`, `Bound` = `MaxResultTake` or `MaxTake`, `Mode`) - at startup, when the host first
  resolves the guard, and again after a configuration change to another such value - and the maximum is used.
  `Off` reports nothing; `Warn` without `MaxResultTake` does not log it, but judges with `MaxTake` as `Enforce` would.
- Every decision reads the options once (one snapshot): a configuration change while a decision runs cannot mix the
  mode of the old settings with the limits of the new ones.

### A host declares that it handles `Limited`

`Limited` bounds a read only when the host counts the hits and fails the node above the limit. A host that does not know
the outcome would run the read without a bound. It therefore says so with
`RuntimeReadCapPolicy.Apply(..., handlesLimited)`:

- `true`: a read without `take` gets `Limited`, as described above.
- `false`: in `Enforce` a read without `take` is `Refused` (event 41004), never unbounded and never cut. In `Warn` the
  read is unchanged and reported as `would_refuse`.

The overload without `handlesLimited` still answers `Limited`; a later version refuses there too. `DecidePerOrigin` has no
declaration: it is as old as `Limited`, and each of its callers must handle it.

### Gate for the switch to Enforce

1. Every mesh and EDA adapter of the cluster runs a version in which **both** this engine and `Sdk.MeshAdapter` have
   AB#11347. **An older version cuts results in `Warn` as soon as `DefaultTake` or `MaxResultTake` is set**, and cuts them
   in `Enforce`. An older `Sdk.MeshAdapter` with this engine does not cut, but has no limit in `Enforce` and logs none of
   the events below for reads within or above the limit. The symptom of such a mismatch: limits are set, pipelines run,
   and neither 41009 nor 41007 nor 41005 appears. Adapters with and without the fix can run side by side; only the
   limits must wait.
2. Set the planned `DefaultTake` **and** `MaxResultTake` in `Warn`. With `DefaultTake` alone the limit is at most
   `MaxTake` (1000), and `Warn` logs no configuration warning about it.
3. Observe. On a **staging or production cluster** at least 7 days with the limits set, and at least one full cycle of the
   slowest scheduled pipeline (a monthly billing or export run counts); every pipeline in scope must have run in this
   time. The **test cluster** is the rehearsal and has no minimum time. It needs instead step 1 for all its mesh and EDA
   adapters, and a recorded run of real pipelines (a read below and above the limit, a read with a `take` of the
   author, an aggregation above its bound) in `Warn` and in `Enforce`. The `Enforce` part may come from a development
   stack with the same versions. Then judge two things separately.
   - **Would a read fail or be refused?** Any 41005, 41007 or 41006 (aggregations) in the log is one, with its node and
     pipeline. These warnings are never left out for volume, so none of them means that no judged read *that ran* was
     above its limit. 41006 names only the first overrun of an aggregation: above both bounds it names the entities, not
     the groups. The counter `node_reads` must agree: no `would_fail` and no `would_refuse`. It counts per tenant,
     node type and CK type, not per pipeline, and has no aggregations. A 41008 means that the adapter has no limits: its
     reads were not judged.
   - **Did the read run at all?** At least one 41009 for a `PipelineId` and `NodePath` proves that a read at this path ran
     within its limit, for the logged tenant and CK type. Never count the lines: replicas, restarts and the end of a
     lease log the same node again.

   The log does **not** prove:
   - which of several nodes of one type in the same sequence ran: they share a `NodePath`, so a 41009 there proves only
     that one of them ran;
   - that an aggregation ran within its bound, or that a read that is not judged ran (`GetRtEntitiesByWellKnownName@1`,
     internal reads): they never log 41009;
   - that a node did not run: a missing 41009 can also mean one of the two cases above, or a line left out after a 41010.

   For these, use the pipeline executions. An execution counts only when all of this holds: it **completed successfully**,
   on an adapter that logs 41009 (step 1), and the node demonstrably reached its read. Then the absence of 41005, 41006
   and 41007 says that this read stayed within its limit (not for a read that is not judged; it has no limit). An
   execution proves nothing about a node in a branch it did not take (`If@1`, `Switch@1`), in a loop without elements, or
   with empty input (`GetAssociationTargets@1` without origins returns before the read). Every such node is **not
   proven**.
4. Change the named nodes: a narrower filter, or a `take` **and** paging through the whole result. A bare `take` is no
   fix: the node then returns only the first entities, as asked, without a warning; its 41009 shows `Hits` above
   `Take`. A `take` has no effect on `GetAssociationTargets@1`, which has none, or on the bound of an aggregation.
   Observe a changed node again. For a node that is not proven, run the pipeline so that the node reads. Only a `take`
   of at most the limit, with paging, replaces that run; a narrower filter does not, because it bounds no hits.
5. Switch. The way back is `Warn`; the limits may stay.

### Invalid section in Enforce: fail-closed

A section that cannot be bound - for example a non-integer `DefaultTake` (`250.5`, `abc`) or a `MaxResultTake` above
`2147483647` - makes the options binding throw. Decision: **in `Enforce` the node reads fail closed; the
service does not refuse to start.** Reasons: the options are reloaded at runtime (`IOptionsMonitor`), so a check at
startup would not catch a later reload; a mesh adapter that does not start stops every pipeline of every tenant it
serves, also the reads that are within any limit; and the mesh adapter chart
refuses such values when it renders (`helm` fails), which catches them at deploy time.

- The guard then reads the raw `Mode` of the section from the host's `IConfiguration` (`RuntimeReadGuard:Mode`; the
  guard takes `IConfiguration` when the host registers it, as every ASP.NET Core and generic host does). When it is
  `Enforce`, the guard stays in `Enforce` with the strictest limits (this needs the host to bind the options from the
  root section `RuntimeReadGuard`, as the mesh adapter does; a host that binds another section path gets `Warn`): no `DefaultTake`, no `MaxResultTake`, and as limit
  the raw `MaxTake` when it is a whole number from 1 to 1000, otherwise 1000. Node reads without take or with a take
  above that limit are refused (`RUNTIME_READ_UNBOUNDED`, event 41004); reads with a take at or below it run
  unchanged. The error is logged once per distinct binding error as an **error** (event 41002, field
  `FallbackMaxTake`).
- When the raw `Mode` is `Off`, `Warn`, invalid or cannot be read (no `IConfiguration`), the guard runs as `Warn` with
  the default limit 1000 and without planned limits; a warning (event 41002) names the error. `Off` and `Warn`
  tenants are unaffected by this fallback.
- **Hot reload:** every decision reads the options again. Once the section is valid again, the next node read uses the
  valid settings, with no restart; a section that becomes invalid at runtime fails closed from the next read on.
- **Rollout:** see "Gate for the switch to Enforce" above. Each switch is a configuration change with the usual go.

## Aggregation bounds (AB#8917)

An aggregation (`ResultAggregation`, `FieldAggregation` / group-by) is computed from the entities the engine loads
(`CalculateAggregations` of `SingleOriginRtQuery` and `MultipleOriginDirectAssociationsRtQuery`; a MongoDB `$group`
push-down is a follow-up). `RuntimeAggregationBound` bounds it:

- **Scope first.** A caller sets the bounds of its unit of work with `RuntimeAggregationBound.Use(limits)` (an
  `AsyncLocal`: child tasks inherit it, parallel requests do not see each other's). The asset repository does this per
  GraphQL request from `RuntimeQueryGuard:MaxAggregationEntityCount` / `MaxGroups` (error `ASSET1009` there).
- **Read guard as fallback.** Without a scope, a host with `AddRuntimeReadGuard` (mesh adapter) uses
  `RuntimeReadGuard.ResolveAggregationLimits`: entities bounded by `MaxResultTake` (unset: 10000, as in the asset
  repository, AB#11308), groups by `MaxGroups`; `Off` returns no bounds. The bounds are never counted twice: a scope replaces the fallback.
  `Use(null)` sets no bounds of its own: the fallback applies within it, as without a scope.
- **Neither:** not bounded, as before (engine-direct callers without a host guard, for example the MCP tools - known
  gap until they use the engine bound; their interim pre-count is AB#10356).

The bounds are captured when `TenantRepository` builds the query (`Query.AggregationLimits`). Before any value is
computed the loaded entities are counted against `MaxEntities`, the groups (with the grouping's own key equality) against
`MaxGroups` (in `Enforce` the group count stops at the limit + 1; in `Warn` every group is counted). In `Enforce` the
unpaged load of an aggregation reads at most `MaxEntities` + 1 documents (`$limit`; for an association navigation per
origin, after the filters including the data-permission filter), and an aggregation above a bound throws `RuntimeAggregationLimitExceededException` (`CkTypeId` -
the runtime CK type id, for a navigation the target types joined by `,` -, `Kind` `Entities`/`Groups`, `Limit`). In
`Warn` it runs unchanged. Both call `RuntimeAggregationLimits.OnExceeded`: the read guard logs a warning (event 41006,
`RuntimeReadGuard.AggregationAboveLimit`, fields `CkTypeId`, `TenantId`, `LimitKind`, `Limit`, `Found`, `Mode`,
`Refused`, `NodeType`, `NodePath`, `PipelineId`, `ExecutionId`) and counts `octo.engine.runtime_aggregation.above_limit` (labels `limit_kind` `entities`/`groups`, `mode`
`warn`/`enforce`).

A single-origin aggregation (`ByType`, `ById`, `GraphByType`, `GraphById`) within its bounds is not an unbounded read,
although it has no `take`: no event 41001 and no `octo.engine.runtime_read.unbounded`. This needs an entity bound; with
a group bound alone the read is still reported. Above a bound 41006 is the signal, and in `Warn` 41001 is logged too,
because the read loaded everything.

Secret attributes (AB#5533) are refused in `Query.AddFieldAggregation` before the query runs, with or without bounds.

Tests: `tests/Runtime.Engine.MongoDb.IntegrationTests/Repositories/Query/RuntimeAggregationBoundTests.cs` (loaded-document
count = limit + 1, warn/enforce for entities and groups, association navigation, unchanged below the limit, no scope,
read-guard fallback, parallel scopes and child tasks), `SecretAttributeStorageTests` (Secret under the bound),
`RuntimeReadGuardTests` (fallback limits).

## Warning and metric

- Log: warning, event id 41001 (`RuntimeReadGuard.UnboundedRead`), message starting with
  `Unbounded runtime-entity read`, with the structured fields `ReadKind`, `CkTypeId`, `TenantId`, `Take` (`null`,
  the number or `int.MaxValue`), `ReturnedCount` (`unknown` when the result cannot be counted without enumerating it),
  `MaxTake`, `NodeType`, `NodePath`, `PipelineId`, `PipelineName` (only when the host knows it; the mesh adapter
  passes only the ids), `DataFlowId`, `ExecutionId`. `ReturnedCount` is `unknown` by design for a lazy result: the
  guard never enumerates a result, so it never runs a lazy query twice.
- Metric: counter `octo.engine.runtime_read.unbounded` (Prometheus `octo_engine_runtime_read_unbounded_total`) on the
  meter `Meshmakers.Octo.MongoDb`, labels `tenant`, `ck_type`, `node_type` (`unknown` outside a node) and `mode`
  (`warn`, `enforce`, `would_refuse`). It is observable: a new series is exported as 0 at the first
  collection after its first hit and with its value from the next one, so the first hit is an increase. At most 2000
  series plus one overflow series per further mode, also when many new combinations arrive at the same time; further
  combinations count under `other`.
- Metric: histogram `octo.engine.runtime_read.effective_take` (unit entities), labels `tenant`, `ck_type`,
  `node_type` and `read_kind`: the effective size of a bounded multiple-origin read above `MaxTake` (see "What counts
  as unbounded"). At most 2000 series, the overflow series (`other` in every label) included. Bucket boundaries
  (advised to the SDK): 1,000, 2,000, 5,000, 10,000, 20,000, 50,000, 100,000, 200,000, 500,000 and 1,000,000 entities;
  a `MaxTake` above 1,000 leaves the lower buckets empty. Unlike the unbounded counter the histogram is not
  observable: a new series starts with its first batch, so `increase()` over its `_count` shows 0 for that batch.
- Metric: counter `octo.engine.runtime_read.unknown_caller_dropped`, no labels: reads without execution not
  reported because the unknown-caller table was full of active pairs.
  Known limitation: the "0 first" mark is shared by all metric readers of the process. The mesh adapter registers a
  Prometheus exporter and an OTLP exporter, but the Prometheus endpoint is served only with
  `Observability:PrometheusPort` above 0 (chart default 0; the mesh adapter sets none), so in the clusters only the OTLP
  reader collects. A host that is scraped by Prometheus and exports OTLP at the same time may see the 0 in only one of
  them and miss the first hit there.

Dash0 (logs of the mesh adapters): filter the log body for `Unbounded runtime-entity read` and group by the
attributes `TenantId`, `PipelineId` and `NodeType`; metric: `increase(octo_engine_runtime_read_unbounded_total[1h])` by
`tenant`, `node_type`, `ck_type`; large batches: the series that existed an hour ago plus the series that started
within the hour, whose value is the number of their batches (an `increase()` over all series would count the later batches of a new
series twice):
`(sum(increase(octo_engine_runtime_read_effective_take_count[1h]) and octo_engine_runtime_read_effective_take_count offset 1h) or vector(0)) + (sum(octo_engine_runtime_read_effective_take_count unless octo_engine_runtime_read_effective_take_count offset 1h) or vector(0))`.
Each term needs its `or vector(0)`: `sum()` over no series is empty, not 0, and an empty side empties the sum. Without
it the query shows nothing in the steady state (no series started within the hour) and nothing while only new series
exist. Buckets: `octo_engine_runtime_read_effective_take_bucket` by `tenant`, `node_type`, `read_kind`.
