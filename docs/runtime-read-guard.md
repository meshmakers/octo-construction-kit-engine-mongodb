---
description: "Runtime read guard: unbounded runtime-entity reads of pipeline nodes made visible (warning and metric) and the optional read cap of node reads (DefaultTake, MaxResultTake, Enforce)"
applies_to: src/Runtime.Engine.MongoDb/RuntimeQueries/RuntimeReadGuard*.cs, src/Runtime.Engine.MongoDb/RuntimeQueries/RuntimeReadCapPolicy.cs, src/Runtime.Engine.MongoDb/Repositories/MongoDb/TenantRepository.cs, src/Runtime.Engine.MongoDb/Configuration/DependencyInjection/RuntimeEngineBuilderExtensions.cs
---

## Why

Pipeline nodes in the mesh adapter read runtime entities directly through the engine (`ITenantRepository` against
MongoDB). The asset repository's runtime query guard (AB#8898) sits in its GraphQL API and never sees these reads. The
runtime read guard (AB#9824) makes them visible: **it logs and counts, it never caps, refuses or changes a read** -
results, paging and errors are the same in every mode. The optional cap of node reads (AB#8911) is a separate
service on the same settings, see "Read cap of node reads".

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
| `Mode` | `Off` (nothing is logged, counted or capped), `Warn` or `Enforce` (case ignored) | `Warn` |
| `MaxTake` | the largest `take` that counts as bounded; below 1 = default | `1000` |
| `DefaultTake` | Take of a capped node read without `take`; unset or below 1 = none; never above the effective maximum | unset |
| `MaxResultTake` | AB#8911: largest total a capped node read returns; unset or below 1 = none | unset |
| `MaxGroups` | AB#8917: most groups a grouping aggregation through the engine may yield; below 1 = default | `1000` |

The guard itself never caps or refuses; in `Enforce` it reports the reads it observes as in `Warn`. Only the node reads
that ask `RuntimeReadCapPolicy` are capped or refused (next section). A `Mode` that names none of the values (for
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

## Read cap of node reads (AB#8911)

`AddRuntimeReadGuard` also registers `RuntimeReadCapPolicy`. A host asks it before a node read with a node-configured
`take` (the mesh adapter does it in `RtReadPaging` for `GetRtEntitiesByType@1` and `GetQueryById@1` simple queries,
before paging; `GetRtEntitiesByWellKnownName@1` is never capped, its read is bounded by the names it resolves) and
runs the read with the take it returns, or refuses the read.

**Invariant:** with `Warn` or `Enforce` a capped node read never returns more entities than its effective limit and
never more than the node's own take, and in `Enforce` a read is never capped silently: it is within the limit or
refused. `Off` and unset caps keep the node's take unchanged (the shipped defaults keep every result).

The **effective maximum** of a node read is `MaxResultTake` when it is set, otherwise in `Enforce` the guard's bound
`MaxTake`; in `Warn` without `MaxResultTake` there is none. `DefaultTake` is bounded by it, so a read
without `take` never gets more than an explicit take may have: with `Enforce`, `MaxTake` 1000, `DefaultTake` 5000 and
no `MaxResultTake` a read without take runs with 1000, an explicit take of 5000 is refused.

| Node take | `Warn` | `Enforce` |
|-----------|--------|-----------|
| none (null, negative or `int.MaxValue`), `DefaultTake` set | capped to `DefaultTake` (never above `MaxResultTake`) | capped to `DefaultTake` (never above `MaxResultTake`, else `MaxTake`) |
| none, no `DefaultTake` | unchanged (whole result) | refused |
| above `MaxResultTake` | capped to `MaxResultTake` | refused |
| above `MaxTake`, no `MaxResultTake` | unchanged | refused (the limit is `MaxTake`) |
| at or below the limit, or 0 | unchanged | unchanged |

- A capped read logs one warning per execution and node (event 41003, `RuntimeReadGuard.CappedRead`: node type and
  path, tenant, CK type, take, capped take, limit, mode, pipeline, execution) and counts
  `octo.engine.runtime_read.unbounded` with `mode=capped`. Outside an execution (no `RuntimeReadScope` execution, e.g.
  a host's own read) the warning and the count happen at most once per tenant, CK type and hour, like the
  guard's unknown-caller reads, in a throttle table of their own (bounded the same way; `ForgetTenant` clears both).
- A refused read logs a warning every time (event 41004, `RuntimeReadGuard.RefusedRead`) and counts with
  `mode=enforce`; the host fails the node (mesh adapter: `RUNTIME_READ_UNBOUNDED`).
- In `Warn` a read that `Enforce` would refuse with the same settings logs a dry-run warning (event 41005, see
  "Dry run of Enforce" below) and counts with `mode=would_refuse`; the read itself runs as the table says.
- A `DefaultTake` or `MaxResultTake` below 1 counts as unset and is logged once (event 41002); an invalid `Mode` runs
  as `Warn`, never as `Off` or `Enforce`.
- A `DefaultTake` above the effective maximum is logged once per value as a warning (event 41002, fields
  `DefaultTake`, `EffectiveMaximum`, `Bound` = `MaxResultTake` or `MaxTake`, `Mode`) - at startup, when the host first
  resolves the guard, and again after a configuration change to another such value - and the reads use the maximum.
  `Off` reports nothing; `Warn` without `MaxResultTake` has no maximum and keeps `DefaultTake`.
- Every decision reads the options once (one snapshot): a configuration change while a decision runs cannot mix the
  mode of the old settings with the caps of the new ones.

### Dry run of Enforce (mode `Warn`)

Before a cluster switches to `Enforce`, `Warn` names the node reads that `Enforce` would refuse with the same
`MaxTake`, `DefaultTake` and `MaxResultTake`:

- a read without take (null, negative or `int.MaxValue`) when no `DefaultTake` is set;
- a read whose take is above the `Enforce` limit, `MaxResultTake` when set, else `MaxTake`. With `MaxResultTake` set,
  `Warn` also caps such a read (event 41003 as before); the dry-run event says in addition that `Enforce` would refuse
  it.

No signal in `Off`, none in `Enforce` (event 41004 covers the refusal), none for a read without take while
`DefaultTake` is set (`Enforce` runs it with the default), none for a take at or below the limit and none for a take
of 0. The read itself is unchanged: it runs with the take `Warn` decides (table above).

- Log: warning, event id 41005 (`RuntimeReadGuard.WouldRefuseRead`), message starting with
  `Runtime-entity read would be refused in mode Enforce`, fields `NodeType`, `NodePath`, `CkTypeId`, `TenantId`,
  `Take` (`null`, the number or `int.MaxValue`), `EnforceLimit`, `Mode`, `EffectiveTake` (the take the read runs
  with in `Warn`), `PipelineId`, `ExecutionId`. Logged once per execution and node; outside an execution (no
  `RuntimeReadScope` execution) at most once per tenant, CK type and hour, in a throttle table of its own (a read that
  is capped and would be refused reports both events; `ForgetTenant` clears it with the others).
- Metric: `octo.engine.runtime_read.unbounded` with `mode=would_refuse`, counted with the warning (same throttle), so
  Dash0 tells these reads apart from `capped`, `enforce` and the guard's `warn`.

Dash0 for the 7-day gate before `Enforce` on a cluster: the metric
`sum by (tenant, node_type, ck_type) (increase(octo_engine_runtime_read_unbounded_total{mode="would_refuse"}[7d]))`
must be empty or 0; the log body filtered for `Runtime-entity read would be refused`,
grouped by `TenantId`, `PipelineId`, `NodePath` and `NodeType`, names the pipelines whose
nodes need an explicit take (at most the limit, and paging) first. Because the series is observable, its first hit is
already an increase (see "Warning and metric").

### Invalid section in Enforce: fail-closed

A section that cannot be bound - for example a non-integer `DefaultTake` (`250.5`, `abc`) or a `MaxResultTake` above
`2147483647` - makes the options binding throw. Decision: **in `Enforce` the node reads fail closed; the
service does not refuse to start.** Reasons: the options are reloaded at runtime (`IOptionsMonitor`), so a check at
startup would not catch a later reload; a mesh adapter that does not start stops every pipeline of every tenant it
serves, also the reads that are within any limit; and the mesh adapter chart
refuses such values when it renders (`helm` fails), which catches them at deploy time.

- The guard then reads the raw `Mode` of the section from the host's `IConfiguration` (`RuntimeReadGuard:Mode`; the
  guard takes `IConfiguration` when the host registers it, as every ASP.NET Core and generic host does). When it is
  `Enforce`, the guard stays in `Enforce` with the strictest caps (this needs the host to bind the options from the
  root section `RuntimeReadGuard`, as the mesh adapter does; a host that binds another section path gets `Warn`): no `DefaultTake`, no `MaxResultTake`, and as limit
  the raw `MaxTake` when it is a whole number from 1 to 1000, otherwise 1000. Node reads without take or with a take
  above that limit are refused (`RUNTIME_READ_UNBOUNDED`, event 41004); reads with a take at or below it run
  unchanged. The error is logged once per distinct binding error as an **error** (event 41002, field
  `FallbackMaxTake`).
- When the raw `Mode` is `Off`, `Warn`, invalid or cannot be read (no `IConfiguration`), the guard runs as `Warn` with
  the default limit 1000 and without caps, as before; a warning (event 41002) names the error. `Off` and `Warn`
  tenants are unaffected by this fallback.
- **Hot reload:** every decision reads the options again. Once the section is valid again, the next node read uses the
  valid settings, with no restart; a section that becomes invalid at runtime fails closed from the next read on.
- **Rollout:** switch caps on for an environment only after the evidence showed which pipelines are affected and those
  got an explicit take. The paged node reads of the mesh adapter never trigger warning 41001 (every page is bounded);
  their evidence is the adapter's information event 41101 (`MeshAdapter.PagedRuntimeRead`), which names every node
  read that returned more than `MaxTake` entities - a cap of at least `MaxTake` affects only those; order: `Warn` everywhere, then `DefaultTake`/`MaxResultTake` per environment,
  `Enforce` last. Each switch is a configuration change with the usual go.

## Aggregation bounds (AB#8917)

An aggregation (`ResultAggregation`, `FieldAggregation` / group-by) is computed from the entities the engine loads
(`CalculateAggregations` of `SingleOriginRtQuery` and `MultipleOriginDirectAssociationsRtQuery`; a MongoDB `$group`
push-down is a follow-up). `RuntimeAggregationBound` bounds it:

- **Scope first.** A caller sets the bounds of its unit of work with `RuntimeAggregationBound.Use(limits)` (an
  `AsyncLocal`: child tasks inherit it, parallel requests do not see each other's). The asset repository does this per
  GraphQL request from `RuntimeQueryGuard:MaxAggregationEntityCount` / `MaxGroups` (error `ASSET1009` there).
- **Read guard as fallback.** Without a scope, a host with `AddRuntimeReadGuard` (mesh adapter) uses
  `RuntimeReadGuard.ResolveAggregationLimits`: entities bounded by `MaxResultTake` (unset: not bounded), groups by
  `MaxGroups`; `Off` returns no bounds. The bounds are never counted twice: a scope replaces the fallback.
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
`Refused`) and counts `octo.engine.runtime_aggregation.above_limit` (labels `limit_kind` `entities`/`groups`, `mode`
`warn`/`enforce`).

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
  (`warn`, `capped`, `enforce`, `would_refuse`). It is observable: a new series is exported as 0 at the first
  collection after its first hit and with its value from the next one, so the first hit is an increase. At most 2000
  series, the overflow series included, also when many new combinations arrive at the same time; further combinations count under `other`.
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
