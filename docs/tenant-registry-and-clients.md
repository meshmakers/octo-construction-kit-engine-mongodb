---
description: Tenant registry vs. hierarchy, resolving a tenant, connection names, repository client release, write and read concern
applies_to: src/Runtime.Engine.MongoDb/Repositories/MongoDb/**, src/Runtime.Engine.MongoDb/Services/**, src/Runtime.Contracts.MongoDb/Services/**
---

## Tenant Registry vs. Tenant Hierarchy

The system tenant's database doubles as the **platform-wide routing registry**: every tenant of
the installation has an `RtTenant` row there (with `ParentTenantId` naming its logical parent),
and per-request tenant resolution (`SystemContext.TryFindTenantContextAsync`) is a single-level
lookup against that registry. A child of a **non-system** tenant additionally has an `RtTenant`
row in the parent tenant's own database (written without `ParentTenantId`).

Two enumeration APIs with distinct semantics:

| API | Semantics | Use for |
|---|---|---|
| `ITenantContext.GetChildTenantsAsync` | **Direct children only** — filters `ParentTenantId == own id` (unset only in the system tenant) | Logical hierarchy: child-tenant listings (`GetTenants`), client-mirror backfill |
| `ISystemContext.GetAllTenantsAsync` | **Full registry**, unfiltered | Installation-wide concerns: token cleanup, CORS, health checks, observability, rollup orchestration, tenant discovery |

Only the system tenant attaches an existing database (AB#10583). Another tenant's `AttachChildTenantAsync` gets
the generic "database name not available" conflict: the detach removes the ownership marker and both registry
rows, so nothing proves that the caller was the database's last parent, and an attached database becomes a
child the caller may delete (a tenant administrator could otherwise adopt any detached database, or one whose
tenant lost its platform row, and drop it). A tenant detached from any parent (`Detach`, requires tenant
capabilities disabled) is therefore re-attached by an operator through the system tenant and becomes a child of
the system tenant. Re-parenting below another non-system tenant has no API yet. Routing keeps working because
the system registry always holds every tenant.

**Registry reconcile:** a tenant can be listed by its parent's own registry (and so by the recursive
`GET tenants/descendants` / `GetTenants -r`) yet lack its system registry row (`GetTenants -a`) — then client mirror
provisioning, token cleanup, CORS and health checks never see it. `ISystemContext.ReconcileTenantRegistryAsync(session,
apply)` walks the tree through the parent-local registries (detached contexts, no CK import or ownership stamp) and
inserts the missing system rows with the system tenant as parent (a parent-local row is only a claim, see below)
and id/database normalized. Dry run by default (`apply = false`);
it never deletes a row and changes only the parent id of legacy rows (below): a row that disagrees (other database, other parent, database used by another
tenant) or a parent registry that cannot be read is returned as a conflict. Idempotent. It is an explicit admin
operation, not run at start-up; `TenantRegistryReconcileResult.Summary` is the one-line report (walked, inserted /
to insert, already present, conflicts).

**Parent-local rows are an index, the platform registry is the authority.** Outside the system tenant a child
resolve (`TryGetChildTenantContextAsync`), the listings (`GetChildTenantsAsync`, `GetDirectChildTenantsAsync`), the
probes (`IsChildTenantExistingAsync`, `TryGetChildTenantAsync`) and detach, clear and delete follow a row of the
tenant's own registry only when the platform registry holds the same tenant id with the same database and names this
tenant as the parent (`IsRegisteredChildRowAsync`). Otherwise the row resolves to nothing, is left out of the listings
and the operations refuse with "tenant does not exist" before any event or write; the child context's side effects
(System model import, ownership stamp) never run for it. A tenant administrator could write `System/Tenant` rows into
its own registry until System 2.11.0 closed the type, and a resolve opens the named database with the admin client.
Not confirmed are also a platform row without a parent id (written before the field existed) and a database
registered to nobody (a tenant that lost its platform row): the reconcile restores the lost row under the system
tenant (marker check below); the claiming parent reaches the tenant again only after an operator re-parents it. It sets the parent id of a legacy row only to the system
tenant, and only when no other tenant's registry names the row; a legacy row another tenant's registry claims is
reported as "unconfirmed parent" and stays as it is, because the claim could be a planted row. Such a tenant stays reachable from the system tenant only; there is no
automated re-parent yet. Do not detach it to move it: the detach removes the platform row and the ownership marker,
and the attach then refuses the claiming parent's remaining row as a lost-row case (the read-only cluster check of
AB#10583 found no legacy rows on any cluster). Only `RemoveStaleChildTenantEntryAsync` keeps the old
lenient rule (`MayBeLiveChildRowAsync`), so it never removes the row the reconcile needs; it removes nothing else.
The reconcile inserts a missing platform row only when the database's ownership marker names this installation and
that tenant id ("unverified entry" otherwise), and only when the claim is unambiguous: it first walks the whole tree
and collects the missing rows, then inserts a row only when exactly one parent registry names the id, with one
database, no other missing id names that database, and the parent is registered (before the run or by it, so a lost
child below a lost parent comes back in the same run). The row is inserted with the **system tenant** as parent, never
the claiming parent: the marker proves the tenant id, not the parent, and a row planted before System 2.11.0 as a copy
of a lost tenant's row is indistinguishable from the real parent's row when it is the only claim. The claim of the
non-system parent is reported as "unproven parent claim" (dry run and apply), so no non-system tenant gains a tenant
from the reconcile. Two registries naming the same missing tenant are reported as
"ambiguous claim" for each claim and nothing is inserted: a tenant that lost its platform row keeps its marker, so a
row another tenant planted before System 2.11.0 by copying the real row passes the marker check, and a first-claim-wins
insert would hand the tenant to whichever parent the walk reached first. A missing tenant whose only claiming parent
stayed unregistered is reported as "unregistered parent". Several platform rows of one id (duplicates) are reported
once as "duplicate platform row" and none of them gets a parent id. So that no claim is missed, the walk reads the
registry of every platform row (also of tenants no parent-local row leads to, and of each database of a tenant with
duplicate rows), and it fails closed: when any registry cannot be read, nothing is inserted and no legacy parent id is
backfilled in that run, and each of those rows is reported as "incomplete walk" (the unread registry may hold the
competing claim). A platform row whose database name MongoDB refuses (empty, 64 bytes or more, or one of
`/\. "$*<>:|?` or a NUL or other control character) is never opened: the walk checks the name before any call to the
server and reports the registry as unreadable with the reason "invalid database name" (opening such a name made mongod
abort the open transactions of other sessions). The stale-entry purge that runs before a tenant create or attach
skips such a row the same way, with a warning that gives the reason. A registry that never reads (such a name, or a
database that is permanently unreachable) blocks every insert and backfill until it is fixed: the "could not be read"
conflict names the tenant; repair or remove its platform row by hand, then run the reconcile again. To clear an "ambiguous claim", an operator removes the false
row from the claiming parent's own database by hand: callers can no longer write `System/Tenant`, and
`RemoveStaleChildTenantEntryAsync` keeps the row because the database exists and no platform row names it. Then run
the reconcile again; with one claim left it restores the tenant under the system tenant and reports that claim as
"unproven parent claim".

**Re-parenting a restored tenant (operator, by hand).** For each "unproven parent claim": confirm the real parent
outside the platform (who created the tenant, the parent's records, the customer); the claiming registry alone proves
nothing. Then, with database admin access and a backup of the system database, set `ParentTenantId` of that tenant's
`System/Tenant` row in the **system** database to the confirmed parent id (one row, matched by tenant id and database
name; callers cannot write `System/Tenant`, so there is no API for it). Make sure the confirmed parent's own registry
holds the row `{tenant id, database}`; remove any other parent's row for that tenant from that parent's database. Run
the reconcile as a dry run afterwards: the tenant must show as already present and without conflict. Until then the
tenant is reachable from the system tenant only, which grants nobody else anything.

**An "unverified entry" has no automated way back.** The state is a parent-local row naming an existing database that
no platform row registers and whose marker does not name this installation and that tenant (a database of another
instance on the same server, a database that was never a tenant, or a pre-marker tenant that was never resolved since
markers were introduced). A system-tenant attach of that tenant id is refused as a lost-row case (the attach's
stale-entry purge never removes the row of a possibly live tenant), and `RemoveStaleChildTenantEntryAsync` keeps the
row for the same reason, so do not try either. Leave the row alone (it grants nothing: no resolve, listing or delete
follows it) and find out whose database it is. If it does belong to a tenant of this installation, bringing it back
is an operator task on the database (restore the platform row and the marker) that this API does not offer yet.
Tests: `TenantChildRegistryCheckTests`.

**A restore keeps the tenant's position in the tree (AB#9630).** A restore over an existing tenant
(`TenantBackupService.RestoreTenantAsync` with `dropExistingTenant`, the path of octo-cli `Restore`, Refinery Studio's
settings and child-tenant restore, MCP and the bot's `RestoreRepositoryJob`) reads the tenant's parent from its
**platform** row before anything is dropped - never from the archive or the caller. After mongorestore the system
tenant attaches the database under that parent (`TenantContext.AttachRestoredChildTenantAsync`): the platform row names
the parent again and the parent's own registry gets the row `{tenant id, database}` back, both in one transaction. A
platform row without a parent id or naming the system tenant stays top-level. A platform row naming a parent that is
not registered refuses the restore before the drop (the error names the parent; nothing is changed). When the attach
under the parent fails after mongorestore, the transaction is not committed: no registry row of the tenant is left,
the error names the parent, and the restored database stays unattached. Every failure after the drop (mongorestore,
the re-claim of the target, the attach) leaves no registry row of the tenant, so its error names the parent the tenant
had (`TenantBackupService.NameTheLostParent`) and the log names it before the drop. Neither a new restore nor an
attach puts the tenant back under that parent: both go by the registry, which no longer names it, so both make it a
system child (only the system tenant attaches, AB#10583); move it back under the parent with
`MoveChildTenantAsync` (octo-cli `MoveTenant`, AB#9631, below). A restore into a tenant
id that does not exist yet is attached under the system tenant, the context every restore runs in. A restore without
attach (`attachTenant: false`) drops the tenant and leaves the database unattached, so an attach afterwards makes it a
system child (only the system tenant attaches, AB#10583). Tests: `RestoreKeepsParentTests`.

**A tenant moves under another parent in one transaction (AB#9631).** `ITenantContext.MoveChildTenantAsync(tenantId,
newParentTenantId, dryRun)` (REST `POST {tenantId}/v1/tenants/move`, octo-cli `MoveTenant`) re-parents a registered
tenant and, with it, all its descendants. It owns its session and transaction: one read of the platform registry, the
checks, then the writes - the platform rows of the new parent, of every ancestor of the new parent and of the old
parent are confirmed by RtId and version (a version-checked replace with itself; MongoDB detects only write-write
conflicts, so a row the move merely read would not be protected), the tenant's platform row is replaced by RtId and version with the new `ParentTenantId` (the system
tenant id for a top-level tenant, as attach writes it), the old parent's row `{tenant id, database}` is deleted from
the old parent's registry and the row is inserted into the new parent's registry (no `ParentTenantId`, as create writes
it). The tenant's own database is not touched. The calling tenant must administer both parents: each is the calling
tenant itself or one of its registered children (`IsChildTenantExistingAsync`); the system tenant administers every
registered tenant. Outside the system tenant a tenant or parent that does not exist and one outside the caller's reach
get the same refusal (`TenantManagementRequired`, AB#4763). Refusals and failures throw `TenantMoveException` with a
code (`TenantMoveErrorCodes`) and the step (`TenantMoveSteps`); nothing is written. A parent detached, deleted or
re-created under the same id between the read and the writes - the race of AB#9630 - makes the confirm fail with a
version conflict, not-found or a write conflict of the transaction (`TenantMoveConcurrentChange`). Two concurrent
moves that would together close a cycle (T under N while an ancestor of N moves under a descendant of T) always share a
written row - the first confirms the ancestor the second re-parents - so one of them aborts. Duplicate platform rows of
a tenant on either chain refuse the move (`TenantMoveFailed`, step `check`), before the already-child and cycle
checks. A tenant, old parent or new parent whose database another instance owns refuses it too
(`TenantMoveOwnedByAnotherInstance`, AB#8672): the move never writes a child row into such a database. A commit that throws is decided by reading
the registry back: the platform row naming the new parent and the new parent holding the child row means moved, the old
parent still named means not moved (`TenantMoveFailed`, step `commit`) unless the commit error says its result is
unknown (the server may still apply it), anything else is `TenantMoveOutcomeUnknown`. The result names the registry writes, the former ancestors (ancestors before and not after
the move, without the system tenant) and the moved tenants; the asset repository adds the identity providers and
mirrored clients that name a former ancestor (report only). Scratch tenants are refused by the asset repository, which
holds their records. Test seams: `BeforeMoveWriteForTests`, `CommitMoveForTests`. Tests: `MoveTenantTests`,
`MoveTenantOwnershipGuardTests`.

## Resolving a tenant without the registry — the two runtime seams

A process normally answers "where does tenant X live and how do I open it" from the installation:
`SystemContext.TryFindTenantContextAsync` runs `IsSystemTenantExistingAsync` (**`listDatabases` on the
admin connection** plus a system CK-model read), then reads the tenant's registry row, and
`UserMongoRepositoryClient` builds the connection from `OctoSystemConfiguration.DatabaseUser` (a
**format string** over the database name) and the installation-wide `DatabaseUserPassword`.

🔴 **Both halves are installation-wide authority, and an adapter-pool member must have neither.** Such
a member executes work for tenants other than the one that owns it and is handed exactly one of them
at a time by a lease; a process holding the admin password — or a datasource password whose user name
is derivable for every database — makes that lease decorative.

Two optional seams, both `GetService` and both inert in any host that registers no implementation:

| Interface | Keyed by | Answers | Consulted in |
|---|---|---|---|
| `ITenantLocationSource` | tenant id | which database holds that tenant | `SystemContext.TryFindTenantContextAsync`, **before** the probe and the registry read |
| `ITenantDatabaseCredentialSource` | database name | which credential opens that database | `UserMongoRepositoryClient`, per connection build |

Before both seams, `TryFindTenantContextAsync` consults two in-process `AsyncLocal` scopes that cover exactly one tenant
id in exactly one async flow and also return a detached context: `RestoringTenantScope` (a restore raises a model of
its still unattached database, AB#9326) and `CreatingTenantScope` (`CreateChildTenantAsync` applies a blueprint while
the new registry entry is still in the caller's uncommitted transaction, AB#10060). See `docs/blueprints.md`.

Keyed differently on purpose: a process may open several databases, but asks for one tenant at a time.
Either seam alone is not enough — with only the credential the member still needs admin to *find* the
tenant, and with only the location it cannot open what it found.

🔴 **A context built from the location source is DETACHED: it manages nothing.**
`TenantContext.CreateDetachedTenantContext` performs none of the four side effects the registry route
performs — the system CK-model update, the stream-data model, the service-managed model imports and
the ownership stamp. Every one of those is a **write** into the tenant's database on behalf of the
installation that owns it, and a borrowed process running one pipeline is not that installation; an
ownership marker written by it would name the wrong owner. The tenant's own services have already done
all four.

The database name and the credential are **trusted, not verified** — verifying them against the
registry is precisely what is being avoided — so both must come from a party authorised to know them.
For a pool member that is the communication controller, which resolved both before granting the lease.

Tests: `tests/Runtime.Engine.MongoDb.IntegrationTests/DetachedTenantContextTests.cs`. 🔴 The
arrangement is the proof: the tenant's **database still exists** while its **registry row has been
deleted**, which is the one state in which the two routes disagree — the registry route answers "does
not exist", the detached route resolves and the repository opens a session. Arming the source for a
tenant the registry also knows would pass either way and would keep passing after a regression.
`TestTenantLocationSource` is registered in the shared fixture and answers nothing until a test arms
it, so every other test still exercises the registry route.

## Connection ApplicationName is clamped

Both repository clients label their connection
`OctoMesh-{database}-{instanceId:guid}-{user}` so it is identifiable in MongoDB's `currentOp` and
logs. The driver rejects an ApplicationName longer than **128 bytes**, and the database name appears
in that string **twice** — once directly and once inside the per-tenant user
(`string.Format(DatabaseUser, database)`). A database name beyond roughly 30 characters therefore
threw `ArgumentException` from `MongoUrlBuilder.set_ApplicationName` deep inside tenant provisioning:
the tenant came up half-built and then failed on every background tick forever, and a service that
iterates all tenants at startup (identity's `DynamicAuthSchemeServiceInitializer`) refused to boot at
all.

`MongoRepositoryClient.BuildApplicationName` truncates it on a UTF-8 character boundary instead.
Clamping a diagnostic label is strictly better than refusing to serve the tenant, so **do not** turn
this back into a validation rule on the database name — MongoDB's own 63-byte limit is the only one
callers should have to satisfy.

## Repository clients are released, not only dropped

Every `AdminMongoRepositoryClient` / `UserMongoRepositoryClient` is a MongoDB driver cluster of its own (own application
name, own `ClusterConfigurator`, both part of the driver's `ClusterRegistry` key): one heartbeat thread, one RTT-monitor
thread and its pooled sockets per client and database. Rules:

- **`MongoClient.Dispose()` releases nothing of that** in driver 3.x: with the default cluster source it only returns the
  cluster to the process-wide registry, which keeps sockets and monitor threads alive. `MongoRepositoryClient.Dispose` calls
  `ClusterRegistry.Instance.UnregisterAndDisposeCluster(client.Cluster)` and then disposes the client. Do not "simplify" it
  back to `_client.Dispose()` (the first attempt did; the sockets stayed open) or to `Cluster.Dispose()` alone (the
  registry entry and, through the configurator, the host's service graph stay reachable).
- **The accesses own their clients.** `RepositoryClientCache<TClient>` (behind `AdminRepositoryAccess` /
  `UserRepositoryAccess`) tracks every client it built, evicted ones included, and disposes them all when the DI container
  disposes the access (both are `IDisposable` singletons). `Invalidate` still only evicts (the FixAll /
  `CoreServerSessionPool` reason is in the code); an evicted client is released at shutdown instead of never.
- Why it mattered: no client was ever disposed, so every disposed host leaked its clients. The identity integration suite
  (one host per test class plus derived hosts, hundreds of tenants) ended with ~5,300 MongoDB connections, ~1,300 RTT-monitor
  and ~1,800 heartbeat threads and an 8-9 GB test process; on a loaded CI agent it ran out of memory and token requests
  answered 500 (identity build 65204 on r3.5.61).
- Test: `RepositoryClientDisposalTests` asserts on the **server** (`$currentOp` by application name) that a disposed access
  leaves no connection behind - an `ObjectDisposedException` on the client alone also passed with the sockets still open.

## Write and read concern of the repository clients

`MongoRepositoryClient.CreateClientSettings` sets the consistency of **every** repository client (admin and user,
system and tenant databases) in code, after `MongoClientSettings.FromUrl`:

| Setting | Value |
|---|---|
| Write concern | `w: majority`, `wtimeout` 30 s (`MongoRepositoryClient.RepositoryWriteConcern`) |
| Journal (`j`) | not set: follows the replica set's `writeConcernMajorityJournalDefault` (MongoDB default `true`), so a majority ack means journaled on a majority |
| Read concern | `majority` |
| `RetryWrites` | `true` |

No configuration can weaken it: the clients build their URL from `OctoSystemConfiguration` (there is no connection
string), and a `w` / `wtimeoutMS` / `readConcernLevel` option in a URL would be overwritten anyway. Transactions
(the handler session of a CK method, methodConsistency R3) inherit the client write concern. CK method handlers rely
on it: a success envelope is sent only for a write a majority acknowledged (methodConsistency OD-7, decided
2026-11-01: keep the defaults, document them, pin them with a test). A `MongoWriteConcernException` (majority not
reached within 30 s) does not undo the write on the primary; a method handler must report it as an unknown outcome (R3), not as "nothing happened".

Pinned by `MongoRepositoryClientConsistencySettingsTests` (no database): the live driver settings of a real
`AdminMongoRepositoryClient` and `UserMongoRepositoryClient` (`ClientSettings`, internal test seam over
`MongoClient.Settings`) and `CreateClientSettings` with a URL that asks for `w=1`, a 1 s wtimeout and read concern
`local`. Changing a value turns the test red on purpose; such a change needs a new decision on OD-7 first.
