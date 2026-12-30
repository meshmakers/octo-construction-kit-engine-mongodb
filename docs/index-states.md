---
description: "Index states: which index a CK type declares exists, failed or is missing; matching rules, cost, removal of entity values from error texts"
applies_to: ["src/Runtime.Engine.MongoDb/Repositories/MongoDb/MongoDbRepositoryDataSource.IndexStates.cs", "src/Runtime.Engine.MongoDb/Repositories/MongoDb/IndexErrorText.cs", "src/Runtime.Contracts.MongoDb/Repositories/CkIndexStates.cs", "tests/Runtime.Engine.MongoDb.IntegrationTests/CkIndexStatesTests.cs"]
---

# Index states of the CK types

A failed index build does not fail a CK model import. `ITenantContext.GetIndexStatesAsync` tells afterwards which declared
index a tenant does not have. It reads only: no lock, no build, no write.

## What the states mean

| State | Meaning |
|---|---|
| `Applied` | The database holds an index that serves the definition. |
| `Failed` | It does not, and `CkType.IndexStates` holds a failed build under the expected or the alternate name. |
| `Missing` | It does not, and no failed build is recorded. Also when no state was ever recorded. |
| null | It cannot be told: no collection stores the type, or the indexes of a collection could not be read. |

- **The database decides.** The recorded states (`docs/runtime-query-paging.md`, "Index states name the indexes that exist")
  only add the error and the time. A stale `Applied` of an index somebody dropped is `Missing`; a stale `Failed` of an
  index that exists is `Applied`.
- **Same definition as the index update.** `ResolveIndexDefinition` and `RegularIndexesOf` are shared with
  `UpdateIndexesForCollectionRoot`, and `FindServingIndex` applies its rules: keys in order, no foreign options, the exact
  type set of a unique index, any name (types with the same keys share one index). Change them only together;
  `RightAfterTheImport_EveryDeclaredIndexIsApplied` fails when the two differ.
- **An index that does less than declared is not applied**, whatever its name: `Failed` when a rebuild failed, otherwise
  `Missing`. Less is: not unique where the model says unique, `UniqueNotDeleted` instead of `Unique`, other or additional
  keys, another type set, a foreign option (sparse, hidden, collation, TTL, any filter the engine does not set). A failed
  build keeps the index of the earlier model version, so such a leftover is common after an update that tightens an index
  (`TightenedIndexThatCannotBeBuilt_IsFailed_ThoughTheEarlierIndexStays`,
  `IndexThatDoesLessThanTheDeclaredOne_IsNotApplied`).
- **One difference is harmless and counts as applied:** an Ascending index in the earlier shape, without the paging
  tiebreak `_id`. It covers the same entities and fields and enforces nothing; only the order of a page needs a sort. Every
  tenant has such indexes until its paging upgrade. When the rebuild failed, the entry is `Applied` with an error text.
- **Text indexes** of all types of a collection are built as one that belongs to the collection root. A declared one is
  applied when the text index of the collection contains its fields. Weights and language are not compared.
- **The owner attribute** of a type (`OwnerAttributePath`) counts as a declared index, as the index update builds one.
- **A type, many collections.** An index of a base type exists once per collection. An entry shows the worst state (failed,
  missing, unknown, applied) and lists the collections that are not applied.
- **Only `Available` models.** Index updates leave out the types of other models; so does this read. Such a type is not part
  of the result.
- An index whose fields are all Secret or Hidden is never built. It is `Missing` with an error text that says so.

## Cost

One query for the selected types, then the CK metadata an index update reads (a fixed number of queries), then one
`listIndexes` per collection that stores a selected type, eight at a time. MongoDB has no index list for a whole database.
Nothing is read per type (`NumberOfQueries_DoesNotDependOnTheNumberOfTypes`). A selection without any declared index ends
after the first query. Read several types with one call (`CkIndexStateFilter`), not with one call per type.

## No entity values in error texts

MongoDB names the duplicate value in the error of a unique index. The caller of this read may not be allowed to read the
entity, and the value can belong to entities of several types, so it is removed for **every** caller, in the engine
(`IndexErrorText.WithoutValues`). The value is free text, may contain quotes and braces and may be cut by the server, so its
end cannot be found safely: the text ends at `dup key:` or at the first rendered document. `CkType.IndexStates` and the
warning in the service log keep the full text; do not return `CkIndexState.ErrorMessage` from a service.
