---
description: What a tenant restore takes over from an archive and what it strips, the identity data of own and foreign archives
applies_to: ["src/Runtime.Engine.MongoDb/Services/RestoreSanitizing/**", "src/Runtime.Engine.MongoDb/Services/TenantBackupService.cs", "tests/Runtime.Engine.MongoDb.IntegrationTests/RestoreSanitizing/**", "tests/StreamData.UnitTests/RestoreSanitizing/**"]
---

# What a tenant restore takes over

`mongorestore` writes the archive's documents straight into the tenant database, past every write rule of the engine
(read-only and hidden attributes, write channels, ownership). A restore is allowed to anyone who administers the tenant,
so it must not become a way to set values that only the platform may write. `RestoredTenantSanitizer`
(`Services/RestoreSanitizing/`) therefore strips the restored database while it is still unattached: the staging
database of a restore that replaces an existing tenant (before the system-model check and before the drop), otherwise
the target database right after `mongorestore` (before the system-model check and the attach).

When the stripping fails, the restore fails closed: the tenant is not attached, a database this restore created is
dropped again, and the error names the database (`RestoreSanitizeFailureTests`). A restore without staging into a
database that already existed and is not registered leaves that database with the unstripped archive content,
unattached; the operator drops it or restores into it again.

## Never taken over

Whatever the archive is, these are removed or cleared. An attribute is matched under both key spellings the
repository reads it from (`userName` and `UserName`): the repository maps a stored key to its attribute
by upper-casing the first character only.

| What | Collection / field | Why |
|---|---|---|
| Shadow users (`xt_` user name, any case) and their associations | `RtEntity_SystemIdentityUser` | Only identity creates them on a cross-tenant sign-in; a planted one would claim a user of another tenant. |
| Shadow clients (`xt_` client id, any case) and their associations | `RtEntity_SystemIdentityClient` | Same, for service accounts of another tenant. |
| Users whose `userName` or `normalizedUserName`, and clients whose `clientId`, is stored as anything but a plain string (a plain null aside; an array always counts, also one holding a null), with their associations | `RtEntity_SystemIdentityUser`, `RtEntity_SystemIdentityClient` | The attribute serializer unwraps a value stored as `{ "_v": … }` on read (and reads a discriminated `{ "_t": …, "_v": … }`), so a wrapped `xt_` name would pass a string match and come back as a shadow principal. The rule fails closed: no shape check, every non-string name goes. |
| Client mirror copies (a client with `provisionedByParentTenantId`) and their associations | `RtEntity_SystemIdentityClient` | The parent tenant owns them. Identity's mirror reconciliation re-creates every tracked mirror from the parent's rows at its next pass (`ClientMirrorReconciliationInterval`, every 5 minutes by default), so the client is missing in the child for up to one interval after a restore. |
| Client mirror rows naming a tenant outside the restored tenant's subtree, and their associations | `RtEntity_SystemIdentityClientMirror` (`attributes.childTenantId`) | A row tells identity's mirror reconciliation to copy a client with its secrets into the tenant it names, and that pass does not check the subtree. A row is kept only when the platform registry (system database) records its tenant as a descendant of the restored tenant, at any depth, compared without case; when the registry cannot be read, every row is removed. A row whose `childTenantId` is not a plain string (for example `{ "_v": … }`) is removed too, also when the wrapped value names a registered descendant: the rule fails closed. A row removed this way leaves its child's mirror untracked: it no longer follows the parent client. |
| Persisted OAuth tokens, authorizations, grants and server-side sessions | `RtEntity_SystemIdentityOAuthToken`, `…OAuthAuthorization`, `…PersistedGrant`, `…ServerSideSession` | Runtime state; a restored session or refresh token would revive a sign-in. Everybody signs in again. |
| Secret defaults | `RtEntity_SystemCommunicationSecretDefault` | Platform-owned; a tenant dump leaves the collection out, an edited archive could carry it. The communication controller projects the defaults again. |
| Data protection keys and verified external identifiers, and their associations | `RtEntity_SystemIdentityDataProtectionKey`, `RtEntity_SystemIdentityVerifiedExternalIdentifier` | Only the identity service writes them. A data protection key belongs to the system tenant's key ring; a planted verified identifier would bind an e-mail address or phone number to a user without enrollment. Not copied from the target either, so after any restore users enroll their channel identifiers again; a user's preferred channel then names a removed binding, which identity reads as no preference (`PreferredChannelService`). |
| `System.Ai` credentials: entities of the types `AiTokenLease`, `AiCredentialBinding` (every kind, `DevSshAuthorizedKey` included) and `AiCredentialTicket` themselves, and every association naming one | Matched by `ckTypeId` (any model version) in every `RtEntity_*` collection, not by collection: a binding shares `RtEntity_SystemConfiguration` with the agent configurations, which stay | A lease or binding carries a subscription token or a key that authenticates as the tenant's worker; a ticket authorises a credential registration. The AI service never re-creates them: register them again after a restore. Also from an own archive and with `keepIdentity`. The restore output counts them. Known limitation: a type a tenant's own CK model derives from one of them is not removed yet, because the inheritance rows store versioned type ids (`System.Ai-4.11.0/AiCredentialBinding-1`) that the lookup does not match; fixed in the follow-up change (branch `arek/AB#9381_restore-counters`). |
| Sync origins a restore does not keep (see "Sync origin of a copy") | `attributes.rtSyncOrigin`, `attributes.RtSyncOrigin` of any entity | The origin hands the entity to the master-data sync of the tenant it names. |

## Sync origin of a copy

A copy written by the master-data sync carries `RtSyncOrigin` (stored as `attributes.rtSyncOrigin`, with
`attributes.sourceTenantId` and `attributes.sourceRtId`); the write guard then refuses every write but the sync writer's
of that tenant (`SyncOriginWriteRules`). The origin is kept only when all of these hold, otherwise it is unset and the
entity stays (`SyncOriginStripper`):

- the archive is the tenant's own (`KeptFromOwnArchive`);
- it is stored under the camel key `rtSyncOrigin` and the entity carries no `RtSyncOrigin` next to it;
- the entity is not a `System.Identity` entity: an origin there is always removed, also with `keepIdentity`;
- `sourceTenantId` names a tenant other than the restored one;
- `sourceRtId` is the entity's own id.

The restore output names every removed origin (entity id, CK type, source tenant). After a foreign restore the tenant
owns the copies: a plain session changes and deletes them, and the first sync of the former source is refused with
`SYNC_OWNED_ENTITY` until the unmarked entities are removed (`RestoreSyncOriginTests`).

## Identity data: own or foreign archive

The identity data are every `RtEntity_SystemIdentity*` collection (users, roles, groups, permission roles, clients,
identity providers, external tenant user mappings, data policies and permissions, resources) and the associations with
a `System.Identity` type at either end.

The source of an archive is the ownership marker (`tenant_ownership`, see `tenant-database-safety.md`) that every
tenant database carries into its dump: tenant id and system database of the installation. The restore restores only
that marker into a scratch database (`<prefix>restoresource_<id>`, dropped again) and reads it there. The dump format
does not change. That restore is limited to the one collection (`--nsInclude <source>.tenant_ownership`) and writes one
document, but mongorestore still reads and decompresses the whole archive file once to find it: a restore reads the
archive one more time than before. A marker read that fails (mongorestore error or exception) does not abort the restore:
the archive counts as foreign, which only takes its identity data away, and the failure is logged as a warning
(`RestoreMarkerReadFailureTests`).

| Archive | `RestoredIdentityHandling` | Identity data after the restore |
|---|---|---|
| Records the restoring tenant id and this installation | `KeptFromOwnArchive` | The archive's, minus what is never taken over. |
| Records another tenant or installation, or **no source at all** | `DroppedForeignArchive` | None of the archive's. A restore over an existing tenant keeps that tenant's identity data: it is copied from the tenant's database into the staging database before the drop (identity collections and the associations between identity entities). A new tenant has no users afterwards. |
| Foreign, restored with `keepIdentity: true` | `TakenOverByKeepIdentity` | The archive's, minus what is never taken over. Logged as a warning. |

The result carries the handling in `CommandResult.IdentityHandling` and a sentence in `CommandResult.Output`.
References from data to identities of a dropped archive (`createdBy`, recipients) stay as they are and point nowhere.
`CloneTenantToTempAsync` dumps a live tenant of this installation and restores it under another id with `keepIdentity`,
so the clone keeps the source's users, roles and clients (`TakenOverByKeepIdentity`). The clone, and any archive
dumped from it, carries no sync origins, `AiTokenLease`, `AiCredentialBinding` or `AiCredentialTicket` entities,
client mirror rows, data protection keys or verified external identifiers: they are stripped like every other value
under "Never taken over" (entities of a type derived from the AI credential types are the known limitation named
there).

The recorded source is part of the archive and can be edited. Claiming to be the tenant's own archive, or restoring
with `keepIdentity`, brings identity data an administrator of the tenant could also create through the API (users,
roles, clients). What is listed under "Never taken over" is stripped in every case. The parent of an
`OctoTenantIdentityProvider` is taken over with the identity data; identity checks it against the platform registry
at sign-in.

## Inventory: what the platform trusts in a restored tenant

Every value a restored tenant database carries that the platform reads without re-checking, with the decision for it.

| Value | Decision | Where |
|---|---|---|
| Runtime entities and associations of the tenant's own models and configuration entities | Owned by the tenant: taken over as-is. Attribute write rules (read-only, method-only) are not re-applied; the values act only inside the tenant. | - |
| Construction kit models other than the service-managed ones | Owned by the tenant: taken over as-is. | - |
| Service-managed CK models (`System`, `System.*`) | Enforced: must be genuine published models, older ones are raised. | `RestoreSystemModelGuard` |
| Ownership marker and system-database marker | Enforced: never restored, the restore writes its own claim. | `TenantBackupService` |
| Users, roles, groups, clients, identity providers, mappings, data policies and permissions | Enforced by provenance: kept from an own archive, dropped from a foreign one unless `keepIdentity`. | `RestoredTenantSanitizer`, `RestoreIdentityDecision` |
| Everything under "Never taken over" | Enforced: removed or cleared in every case; a sync origin is kept only as "Sync origin of a copy" says. | `RestoredTenantSanitizer`, `AiCredentialStripper`, `SyncOriginStripper` |
| Parent of an `OctoTenantIdentityProvider` | Taken over with the identity data; identity re-checks it against the platform registry at sign-in. | octo-identity-services `CrossTenantAuthenticationService` |
| Blueprint installations and blueprint backups | Owned by the tenant: taken over as-is. The restore brings back the installed state; the controller checks the deployments again. | `RestoreKeepsTenantOwnedValuesTests` |
| `System.Ai` agent configurations, tool policies, quota limits, knowledge sources, prompt templates, history (jobs, sessions, session events, usage records, audit events) and knowledge pages | Owned by the tenant: taken over as-is. | `RestoreStripsAiCredentialsTests` |
| MCP server address of an AI configuration (`System.Communication/AiConfiguration`, `attributes.mcpServerUrl`) | Not yet enforced: taken over as-is, so an archive can name the address that tool calls send a service-account token and the user's delegated token to. Cleared on every restore in the follow-up change (branch `arek/AB#9381_restore-counters`). | follow-up of AB#9381 |
| Sealed caller and caller access token of a pipeline execution (`attributes.sealedCaller`, `attributes.callerAccessToken`) | Not yet enforced: taken over as-is. Decided 2026-12-15: removed on every restore, with the stored key matched after the same normalization the read side applies (`ToPascalCase` of the first character, so a key such as `ſealedCaller` cannot pass); delivered in the follow-up change (branch `arek/AB#9381_restore-counters`). | follow-up of AB#9381 |
| AutoIncrement counters | Decided 2026-12-15: recomputed on every restore (own archive, foreign archive, `keepIdentity`) from the highest number in use, so an archive cannot set a counter behind numbers that already exist. Delivered in the follow-up change (branch `arek/AB#9381_restore-counters`); until it is merged they are taken over as-is. | follow-up of AB#9381 |

The stream-data archives in CrateDB are a separate restore and not part of this inventory.

## Tests

`RestoreStripsPlatformOwnedValuesTests` (one test per stripped value, own archive restored over the tenant),
`RestoreForeignIdentityTests` (foreign archive into a new tenant, over an existing tenant, without a recorded source,
with `keepIdentity`), `RestoreClientMirrorRowTests` (mirror rows of the own archive and with `keepIdentity`),
`RestoreIdentityDecisionTests` (the own/foreign rule), `RegisteredDescendantsTests` (which tenants a mirror row may
name), `RestoreSyncOriginTests` (sync origins of own, foreign and `keepIdentity` archives),
`RestoreStripsAiCredentialsTests` (every `System.Ai` type in every mode), `RestoreKeepsTenantOwnedValuesTests`.
