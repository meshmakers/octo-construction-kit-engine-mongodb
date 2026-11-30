using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Against real MongoDB: TestOwnerSet/CaseFile (own test model, so the shared Test model keeps its
///     minEngineVersion) declares the StringArray OwnerUserIds as its owner attribute, so a
///     case file is owned by every subject in the list. The read filter (one equality on the array field, which MongoDB
///     matches when any element equals the subject) serves queries by type, by id, counts and navigation, which every read
///     path (GraphQL, exports on a caller-scoped session) goes through; the write guard keeps an owner-scoped writer from
///     editing the list. The list is derived from the TreatedBy links by a maintenance handler with service rights: a
///     relink without that handler leaves the list (and so the visibility) unchanged.
/// </summary>
[Collection(DataPermissionCollection.Name)]
public class OwnerSetEnforcementTests(DataPermissionTestFixture fixture)
{
    private const string OwnedRole = "TestTherapist";
    private const string FullRole = "TestFrontDesk";

    private static readonly RtCkId<CkTypeId> CaseFileType = new("TestOwnerSet/CaseFile");
    private static readonly RtCkId<CkTypeId> TherapistType = new("TestOwnerSet/TherapistAccount");
    private static readonly RtCkId<CkAssociationRoleId> TreatedByRole = new("TestOwnerSet/TreatedBy");

    private static readonly RtSecurityContext T1 = RtSecurityContext.ForUser("therapist-1", [OwnedRole]);
    private static readonly RtSecurityContext T2 = RtSecurityContext.ForUser("therapist-2", [OwnedRole]);
    private static readonly RtSecurityContext T3 = RtSecurityContext.ForUser("therapist-3", [OwnedRole]);
    private static readonly RtSecurityContext FrontDesk = RtSecurityContext.ForUser("desk", [FullRole]);

    private static RtDataPolicyTable Policies() =>
        new(
        [
            new RtDataPolicyRule("test.casefiles", new HashSet<string> { CaseFileType.SemanticVersionedFullName },
                [RtDataAction.Read, RtDataAction.Write], OwnedOnly: true, AuditOnly: false,
                new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("test.casefiles", new HashSet<string> { CaseFileType.SemanticVersionedFullName },
                [RtDataAction.Read, RtDataAction.Write], OwnedOnly: false, AuditOnly: false,
                new HashSet<string> { FullRole })
        ]);

    // ---- Abuse cases 1, 2, 7: reads by type, by id, counts, navigation ----

    [Fact]
    public async Task Reads_EachOwnerSeesTheSharedCaseFile_AnotherTherapistDoesNot_TheFrontDeskSeesAll()
    {
        var repository = await ResetAsync();
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);
        var onlyT3 = await InsertCaseFileAsync(repository, "OnlyT3", T3.SubjectId!);
        var nobody = await InsertCaseFileAsync(repository, "Nobody");

        fixture.Resolver.Table = Policies();
        try
        {
            Assert.Equal(new HashSet<OctoObjectId> { shared }, await VisibleAsync(repository, T1));
            Assert.Equal(new HashSet<OctoObjectId> { shared }, await VisibleAsync(repository, T2));
            Assert.Equal(new HashSet<OctoObjectId> { onlyT3 }, await VisibleAsync(repository, T3));
            Assert.Equal(new HashSet<OctoObjectId> { shared, onlyT3, nobody }, await VisibleAsync(repository, FrontDesk));

            // By id: the record of other owners answers like a missing one.
            Assert.NotNull(await ByIdAsync(repository, T2, shared));
            Assert.Null(await ByIdAsync(repository, T3, shared));
            Assert.Null(await ByIdAsync(repository, T1, nobody));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task OwnerIndex_CoversTheOwnerList_AndTheStoredFieldMatchesAnyListedOwner()
    {
        // Abuse case 7: GraphQL renders the same filter; the owner attribute keeps its implicit index (AB#4978), which
        // becomes multikey for a list, and an equality on the stored array field matches any element (no query change).
        var repository = await ResetAsync();
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);
        var onlyT3 = await InsertCaseFileAsync(repository, "OnlyT3", T3.SubjectId!);

        // The exact database name of the system tenant (the helper lower-cases tenant ids).
        var systemContext = fixture.GetSystemContext();
        var database = ImportAfterArchiveRawMongo.TenantDatabase(fixture, systemContext.DatabaseName).Client
            .GetDatabase(systemContext.DatabaseName);
        var sharedId = new ObjectId(shared.ToString());
        IMongoCollection<BsonDocument>? collection = null;
        using (var names = await database.ListCollectionNamesAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            foreach (var name in await names.ToListAsync(TestContext.Current.CancellationToken))
            {
                var candidate = database.GetCollection<BsonDocument>(name);
                if (await candidate.CountDocumentsAsync(new BsonDocument("_id", sharedId),
                        cancellationToken: TestContext.Current.CancellationToken) > 0)
                {
                    collection = candidate;
                    break;
                }
            }
        }

        Assert.NotNull(collection);
        using var indexCursor = await collection.Indexes.ListAsync(TestContext.Current.CancellationToken);
        var ownerIndex = (await indexCursor.ToListAsync(TestContext.Current.CancellationToken))
            .SingleOrDefault(index => index["key"].AsBsonDocument.Names
                .Any(field => field.EndsWith("OwnerUserIds", StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(ownerIndex);
        var ownerField = ownerIndex["key"].AsBsonDocument.Names
            .Single(field => field.EndsWith("OwnerUserIds", StringComparison.OrdinalIgnoreCase));

        // listIndexes carries no multikey flag; MongoDB reports it with the index in the query plan (isMultiKey and
        // multiKeyPaths of the IXSCAN stage). Force the owner index and read that metadata: an array owner makes it
        // multikey on exactly the owner field.
        var explain = await database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            {
                "explain", new BsonDocument
                {
                    { "find", collection.CollectionNamespace.CollectionName },
                    { "filter", new BsonDocument(ownerField, T2.SubjectId) },
                    { "hint", ownerIndex["name"].AsString }
                }
            },
            { "verbosity", "queryPlanner" }
        }, cancellationToken: TestContext.Current.CancellationToken);
        var indexScan = FindIndexScan(explain["queryPlanner"].AsBsonDocument);
        Assert.NotNull(indexScan);
        Assert.Equal(ownerIndex["name"].AsString, indexScan["indexName"].AsString);
        Assert.True(indexScan["isMultiKey"].AsBoolean);
        Assert.NotEmpty(indexScan["multiKeyPaths"].AsBsonDocument[ownerField].AsBsonArray);

        var forT2 = await collection.Find(new BsonDocument(ownerField, T2.SubjectId))
            .Project(new BsonDocument("_id", 1)).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([sharedId], forT2.Select(d => d["_id"].AsObjectId));
        var forT3 = await collection.Find(new BsonDocument(ownerField, T3.SubjectId))
            .Project(new BsonDocument("_id", 1)).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([new ObjectId(onlyT3.ToString())], forT3.Select(d => d["_id"].AsObjectId));
    }

    [Fact]
    public async Task Navigation_FromATherapistToTheCaseFilesItTreats_ReturnsOnlyCaseFilesListingTheCaller()
    {
        // The deep-graph export and GraphQL navigation follow associations with the same per-type filter.
        var repository = await ResetAsync();
        var therapist = await InsertTherapistAsync(repository, T1.SubjectId!);
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);
        var foreign = await InsertCaseFileAsync(repository, "Foreign", T2.SubjectId!);
        await LinkAsync(repository, null, shared, therapist);
        await LinkAsync(repository, null, foreign, therapist);

        fixture.Resolver.Table = Policies();
        try
        {
            var visibleFromT1 = await TreatedCaseFilesAsync(repository, T1, therapist);
            Assert.Equal(new HashSet<OctoObjectId> { shared }, visibleFromT1);
            var visibleFromDesk = await TreatedCaseFilesAsync(repository, FrontDesk, therapist);
            Assert.Equal(new HashSet<OctoObjectId> { shared, foreign }, visibleFromDesk);
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    // ---- Abuse case 5: the export path (ExportRtModelByDeepGraphCommand / by-query export of octo-bot-services) ----

    [Fact]
    public async Task Export_DeepGraphFromATherapist_AndTheByIdLoad_ContainOnlyCaseFilesListingTheCaller()
    {
        // The export job opens a caller-scoped session, collects the graph with GetRtDeepGraphAsync and loads every
        // collected id per type with GetRtEntitiesByIdAsync; both run through the per-type read filter.
        var repository = await ResetAsync();
        var therapist = await InsertTherapistAsync(repository, T1.SubjectId!);
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);
        var foreign = await InsertCaseFileAsync(repository, "Foreign", T2.SubjectId!);
        await LinkAsync(repository, null, shared, therapist);
        await LinkAsync(repository, null, foreign, therapist);

        fixture.Resolver.Table = Policies();
        try
        {
            var (graphFromT1, loadedFromT1) = await ExportAsync(repository, T1, therapist);
            Assert.Contains(shared, graphFromT1);
            Assert.DoesNotContain(foreign, graphFromT1);
            Assert.Equal(new HashSet<OctoObjectId> { shared }, loadedFromT1);

            // By query: the by-id load of an id list that names a foreign case file returns only the caller's.
            using (var session = await repository.GetSessionAsync(T1))
            {
                session.StartTransaction();
                var byId = await repository.GetRtEntitiesByIdAsync(session, CaseFileType, [shared, foreign],
                    RtEntityQueryOptions.Create());
                await session.CommitTransactionAsync();
                Assert.Equal(new HashSet<OctoObjectId> { shared }, byId.Items.Select(e => e.RtId).ToHashSet());
            }

            var (graphFromT3, loadedFromT3) = await ExportAsync(repository, T3, therapist);
            Assert.DoesNotContain(shared, graphFromT3);
            Assert.DoesNotContain(foreign, graphFromT3);
            Assert.Empty(loadedFromT3);

            var (_, loadedFromDesk) = await ExportAsync(repository, FrontDesk, therapist);
            Assert.Equal(new HashSet<OctoObjectId> { shared, foreign }, loadedFromDesk);
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    // ---- Abuse cases 3, 4: direct writes of the owner list on the real write funnel ----

    [Fact]
    public async Task Writes_ACoOwnerUpdatesTheRecord_ButNoOwnerScopedWriterChangesTheList()
    {
        var repository = await ResetAsync();
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);

        fixture.Resolver.Table = Policies();
        try
        {
            await ApplyAsync(repository, T2, Update(shared, ("Name", "renamed by co-owner")));
            Assert.Equal("renamed by co-owner", (await StoredAsync(repository, shared)).GetAttributeValueOrDefault("Name"));

            var addT3 = await RefusalAsync(() =>
                ApplyAsync(repository, T1, Update(shared, ("OwnerUserIds", Owners(T1, T2, T3)))));
            Assert.Contains("10106", addT3);
            var dropT2 = await RefusalAsync(() =>
                ApplyAsync(repository, T1, Update(shared, ("OwnerUserIds", Owners(T1)))));
            Assert.Contains("10106", dropT2);
            // An owner cannot clear the set either, as an empty list or as null (no owner-scoped writer removes the
            // list; that would hide the record from every owner, or leave it to the full-access role only).
            var clearEmpty = await RefusalAsync(() =>
                ApplyAsync(repository, T1, Update(shared, ("OwnerUserIds", new List<string>()))));
            Assert.Contains("10106", clearEmpty);
            var clearNull = await RefusalAsync(() =>
                ApplyAsync(repository, T1, Update(shared, ("OwnerUserIds", null))));
            Assert.Contains("10106", clearNull);
            var plant = await RefusalAsync(() => ApplyAsync(repository, T1,
                EntityUpdateInfo<RtEntity>.CreateInsert(CaseFile("Planted", Owners(T1, T3)))));
            Assert.Contains("10106", plant);

            // Same list, other order: no change of the owner set, accepted.
            await ApplyAsync(repository, T1, Update(shared, ("OwnerUserIds", Owners(T2, T1))));
            var stored = await StoredAsync(repository, shared);
            Assert.Equal(Owners(T1, T2), StoredOwners(stored));
            Assert.Equal("renamed by co-owner", stored.GetAttributeValueOrDefault("Name"));

            Assert.Equal(new HashSet<OctoObjectId> { shared }, await VisibleAsync(repository, T2));
            Assert.Empty(await VisibleAsync(repository, T3));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Writes_ANonOwner_CannotUpdateDeleteOrClearTheOwnerSet_AndNothingChanges()
    {
        // T3 holds the same owner-scoped role but is not in [T1, T2]: every write on the shared record is refused as
        // not found (the owned-only read hides it, AB#7126, before any owner-value check), never with 10106, which would
        // tell T3 that the record exists. The stored record is intact.
        var repository = await ResetAsync();
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);

        fixture.Resolver.Table = Policies();
        try
        {
            await AssertNotFoundAsync(() => ApplyAsync(repository, T3, Update(shared, ("Name", "renamed by T3"))));
            await AssertNotFoundAsync(() => ApplyAsync(repository, T3,
                EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(CaseFileType, shared))));
            await AssertNotFoundAsync(() =>
                ApplyAsync(repository, T3, Update(shared, ("OwnerUserIds", new List<string>()))));
            await AssertNotFoundAsync(() => ApplyAsync(repository, T3, Update(shared, ("OwnerUserIds", null))));
            await AssertNotFoundAsync(() =>
                ApplyAsync(repository, T3, Update(shared, ("OwnerUserIds", Owners(T3)))));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }

        // Read back on a system session: the record exists with its name and both owners unchanged.
        var stored = await StoredAsync(repository, shared);
        Assert.Equal("Shared", stored.GetAttributeValueOrDefault("Name"));
        Assert.Equal(Owners(T1, T2), StoredOwners(stored));

        fixture.Resolver.Table = Policies();
        try
        {
            Assert.Equal(new HashSet<OctoObjectId> { shared }, await VisibleAsync(repository, T1));
            Assert.Equal(new HashSet<OctoObjectId> { shared }, await VisibleAsync(repository, T2));
            Assert.Empty(await VisibleAsync(repository, T3));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    // ---- Abuse cases 3, 4 through the links: the owner set is derived from TreatedBy, so a link is an owner change ----

    [Fact]
    public async Task Links_ANonOwnerCannotLinkItselfToTheSharedCaseFile_OnAnyPath_AndTheHandlerKeepsTheOwnerSet()
    {
        var repository = await ResetAsync();
        var therapist1 = await InsertTherapistAsync(repository, T1.SubjectId!);
        var therapist2 = await InsertTherapistAsync(repository, T2.SubjectId!);
        var therapist3 = await InsertTherapistAsync(repository, T3.SubjectId!);
        var shared = await InsertCaseFileAsync(repository, "Shared", T1.SubjectId!, T2.SubjectId!);
        await LinkAsync(repository, null, shared, therapist1);
        await LinkAsync(repository, null, shared, therapist2);

        fixture.Resolver.Table = Policies();
        try
        {
            // Generic association write, origin = the case file (the declared direction): an association change is a
            // write of its origin, and the owned-only read hides the case file from T3, so the link is refused as not
            // found, never with a code that reveals the record.
            await AssertNotFoundAsync(() => LinkAsync(repository, T3, shared, therapist3));

            // The same edge named from the therapist's side (origin = T3's own account, which no policy protects): the
            // role is declared outbound on CaseFile only, so the graph rule engine refuses the inverted edge before it is
            // stored (rule-engine messages 11 and 12).
            var inverted = await Record.ExceptionAsync(() => InvertedLinkAsync(repository, T3, therapist3, shared));
            var invertedRefusal = Assert.IsAssignableFrom<RuntimeRepositoryException>(inverted);
            Assert.Equal(["11", "12"], MessageNumbers(invertedRefusal));

            // Known limitation (engine, not this repository): the write guard checks visibility only at the origin of an
            // edge, and the rule engine loads the target unfiltered. So the same inverted edge to an id that does not
            // exist answers 11 and 9 (target not found) instead of 11 and 12: the answer tells T3 whether a hidden case
            // file with a guessed id exists. Nothing is linked either way. Pinned so a fix in the engine shows up here.
            var missing = await Record.ExceptionAsync(() =>
                InvertedLinkAsync(repository, T3, therapist3, OctoObjectId.GenerateNewId()));
            var missingRefusal = Assert.IsAssignableFrom<RuntimeRepositoryException>(missing);
            Assert.Equal(["11", "9"], MessageNumbers(missingRefusal));

            // Import path (ImportRt on the caller's roles, ImportDataPolicyEnforcer): the file lists the edge under its
            // origin, so an upsert of the case file carrying the link is a write of the stored case file of other
            // owners. The whole bulk is refused with 4973 before anything is written.
            var import = await Assert.ThrowsAsync<ExchangeException>(() => ImportAsCallerAsync(T3,
                CaseFileWithLinkYaml(shared, "Shared", therapist3)));
            Assert.Equal(4973, import.MessageNumber);
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }

        // Nothing was stored: the links, the name and the owner set are as before.
        Assert.Equal(new HashSet<OctoObjectId> { therapist1, therapist2 }, await TreatedByTargetsAsync(repository, shared));
        Assert.Empty(await TreatsOriginsAsync(repository, therapist3));
        Assert.Equal("Shared", (await StoredAsync(repository, shared)).GetAttributeValueOrDefault("Name"));

        // The maintenance handler derives the same owner set from the unchanged links: T3 never lands in it.
        await MaintainOwnerSetAsync(repository, shared);
        Assert.Equal(Owners(T1, T2), StoredOwners(await StoredAsync(repository, shared)));

        fixture.Resolver.Table = Policies();
        try
        {
            Assert.Empty(await VisibleAsync(repository, T3));
            Assert.Null(await ByIdAsync(repository, T3, shared));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Links_AnOwnerMayLinkAForeignTherapist_TheHandlerThenAddsIt_KnownLimitationAndTheAppsDuty()
    {
        // What the engine does today (documented in docs/ck-meta-model-persistence.md): the TreatedBy edge is a write of
        // its origin, the case file, which T1 owns, and the target account carries no policy. So an owner may link any
        // therapist account, and a handler that derives the owner set from every link then adds that therapist. The
        // engine does not judge the target of a link; an app that must not let co-owners add owners keeps the link
        // behind its own CK method (or a full-scope role), and its handler derives owners only from links the caller
        // was allowed to create.
        var repository = await ResetAsync();
        var therapist1 = await InsertTherapistAsync(repository, T1.SubjectId!);
        var therapist3 = await InsertTherapistAsync(repository, T3.SubjectId!);
        var caseFile = await InsertCaseFileAsync(repository, "Owned by T1", T1.SubjectId!);
        await LinkAsync(repository, null, caseFile, therapist1);

        fixture.Resolver.Table = Policies();
        try
        {
            // Accepted for the owner; the owner set itself is unchanged until the handler runs (stale, fail closed).
            await LinkAsync(repository, T1, caseFile, therapist3);
            Assert.Equal(new HashSet<OctoObjectId> { therapist1, therapist3 },
                await TreatedByTargetsAsync(repository, caseFile));
            Assert.Equal(Owners(T1), StoredOwners(await StoredAsync(repository, caseFile)));
            Assert.Empty(await VisibleAsync(repository, T3));

            // A handler that derives from every link adds T3.
            await MaintainOwnerSetAsync(repository, caseFile);
            Assert.Equal(Owners(T1, T3), StoredOwners(await StoredAsync(repository, caseFile)));
            Assert.Equal(new HashSet<OctoObjectId> { caseFile }, await VisibleAsync(repository, T3));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    // ---- Abuse case 8: stale owner set after an association change, and the method-side maintenance pattern ----

    [Fact]
    public async Task Relink_WithoutTheMaintenanceHandler_LeavesTheOwnerSet_TheHandlerRecomputesIt()
    {
        var repository = await ResetAsync();
        var therapist1 = await InsertTherapistAsync(repository, T1.SubjectId!);
        var therapist3 = await InsertTherapistAsync(repository, T3.SubjectId!);
        var caseFile = await InsertCaseFileAsync(repository, "Relinked", T1.SubjectId!);
        await LinkAsync(repository, null, caseFile, therapist1);

        fixture.Resolver.Table = Policies();
        try
        {
            // The front desk links therapist 3 through a generic association write: the list is not derived by the
            // engine, so therapist 3 does not see the case file yet (stale, fail closed).
            await LinkAsync(repository, FrontDesk, caseFile, therapist3);
            Assert.Empty(await VisibleAsync(repository, T3));

            // The maintenance handler (system session, server-side data) recomputes the list from the links.
            await MaintainOwnerSetAsync(repository, caseFile);
            Assert.Equal(new HashSet<OctoObjectId> { caseFile }, await VisibleAsync(repository, T3));
            Assert.Equal(new HashSet<OctoObjectId> { caseFile }, await VisibleAsync(repository, T1));
            Assert.Empty(await VisibleAsync(repository, T2));
        }
        finally
        {
            fixture.Resolver.Table = RtDataPolicyTable.Empty;
        }
    }

    /// <summary>
    ///     The method-side pattern a CK method handler follows: read the TreatedBy links and the linked accounts with
    ///     service rights, derive the owner set from them and write it on a system session. Never from caller input.
    /// </summary>
    private static async Task MaintainOwnerSetAsync(ITenantRepository repository, OctoObjectId caseFileId)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var links = await repository.GetRtAssociationsAsync(session,
            [new RtEntityId(CaseFileType, caseFileId)],
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, 0, 100));
        var therapistIds = links.Values.SelectMany(v => v.Items)
            .Where(a => a.AssociationRoleId == TreatedByRole).Select(a => a.TargetRtId).ToList();
        var therapists = await repository.GetRtEntitiesByIdAsync(session, TherapistType, therapistIds,
            RtEntityQueryOptions.Create(), take: therapistIds.Count);
        var owners = therapists.Items.Select(t => t.GetAttributeValueOrDefault("UserId") as string)
            .OfType<string>().Distinct().OrderBy(o => o, StringComparer.Ordinal).ToList();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, [Update(caseFileId, ("OwnerUserIds", owners))], [],
            operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors);
    }

    private async Task<ITenantRepository> ResetAsync()
    {
        fixture.Resolver.Table = RtDataPolicyTable.Empty;
        await fixture.ClearCollectionAsync();
        var operationResult = new OperationResult();
        await fixture.GetSystemContext().ImportCkModelAsync(new CkModelId("TestOwnerSet"), operationResult);
        Assert.False(operationResult.HasErrors);
        return fixture.GetSystemContext().GetTenantRepository();
    }

    private static List<string> Owners(params RtSecurityContext[] owners) => owners.Select(o => o.SubjectId!).ToList();

    private static RtEntity CaseFile(string name, List<string>? owners)
    {
        var entity = new RtEntity(CaseFileType, OctoObjectId.GenerateNewId());
        entity.SetAttributeRawValue("Name", name);
        if (owners != null)
        {
            entity.SetAttributeRawValue("OwnerUserIds", owners);
        }

        return entity;
    }

    private static async Task<OctoObjectId> InsertCaseFileAsync(ITenantRepository repository, string name,
        params string[] owners)
    {
        var entity = CaseFile(name, owners.Length == 0 ? null : owners.ToList());
        await ApplyAsync(repository, null, EntityUpdateInfo<RtEntity>.CreateInsert(entity));
        return entity.RtId;
    }

    private static async Task<OctoObjectId> InsertTherapistAsync(ITenantRepository repository, string userId)
    {
        var entity = new RtEntity(TherapistType, OctoObjectId.GenerateNewId());
        entity.SetAttributeRawValue("Name", userId);
        entity.SetAttributeRawValue("UserId", userId);
        await ApplyAsync(repository, null, EntityUpdateInfo<RtEntity>.CreateInsert(entity));
        return entity.RtId;
    }

    private static async Task LinkAsync(ITenantRepository repository, RtSecurityContext? caller,
        OctoObjectId caseFileId, OctoObjectId therapistId)
    {
        using var session = caller == null
            ? await repository.GetSessionAsync()
            : await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(),
        [
            AssociationUpdateInfo.CreateInsert(new RtEntityId(CaseFileType, caseFileId),
                new RtEntityId(TherapistType, therapistId), TreatedByRole)
        ], operationResult);
        await session.CommitTransactionAsync();
        Assert.False(operationResult.HasErrors);
    }

    /// <summary>A TreatedBy edge named from the therapist's side (origin = the account, target = the case file).</summary>
    private static async Task InvertedLinkAsync(ITenantRepository repository, RtSecurityContext caller,
        OctoObjectId therapistId, OctoObjectId caseFileId)
    {
        using var session = await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(),
        [
            AssociationUpdateInfo.CreateInsert(new RtEntityId(TherapistType, therapistId),
                new RtEntityId(CaseFileType, caseFileId), TreatedByRole)
        ], operationResult);
        await session.CommitTransactionAsync();
        // A refusal reported only in the result counts as refused too; the caller asserts an exception.
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            throw new InvalidOperationException("Inverted TreatedBy edge refused: " +
                                                string.Join(",", operationResult.Messages.Select(m => m.MessageNumber)));
        }
    }

    /// <summary>Targets of the stored outbound TreatedBy edges of a case file (system session).</summary>
    private static async Task<HashSet<OctoObjectId>> TreatedByTargetsAsync(ITenantRepository repository,
        OctoObjectId caseFileId) =>
        await AssociationEndsAsync(repository, new RtEntityId(CaseFileType, caseFileId), GraphDirections.Outbound);

    /// <summary>Origins of the stored inbound TreatedBy edges of a therapist account (system session).</summary>
    private static async Task<HashSet<OctoObjectId>> TreatsOriginsAsync(ITenantRepository repository,
        OctoObjectId therapistId) =>
        await AssociationEndsAsync(repository, new RtEntityId(TherapistType, therapistId), GraphDirections.Inbound);

    private static async Task<HashSet<OctoObjectId>> AssociationEndsAsync(ITenantRepository repository,
        RtEntityId entity, GraphDirections direction)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var links = await repository.GetRtAssociationsAsync(session, [entity],
            RtAssociationExtendedQueryOptions.Create(direction, 0, 100));
        await session.CommitTransactionAsync();
        return links.Values.SelectMany(v => v.Items).Where(a => a.AssociationRoleId == TreatedByRole)
            .Select(a => direction == GraphDirections.Outbound ? a.TargetRtId : a.OriginRtId).ToHashSet();
    }

    /// <summary>An RT import file (YAML, as ImportRt reads it) with one case file and a TreatedBy edge.</summary>
    private static string CaseFileWithLinkYaml(OctoObjectId caseFileId, string name, OctoObjectId therapistId) =>
        $"$schema: {RtModelRootTcDto.RtSchemaUri}\n" +
        "dependencies:\n  - TestOwnerSet-1.0.0\n" +
        $"entities:\n  - rtId: {caseFileId}\n    ckTypeId: TestOwnerSet/CaseFile\n" +
        $"    attributes:\n      - id: System/Name\n        value: {name}\n" +
        $"    associations:\n      - roleId: TestOwnerSet/TreatedBy\n        targetRtId: {therapistId}\n" +
        $"        targetCkTypeId: TestOwnerSet/TherapistAccount\n";

    /// <summary>A user-initiated import with the caller's subject and roles (the import's data-policy path).</summary>
    private async Task ImportAsCallerAsync(RtSecurityContext caller, string yaml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab9436-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(file, yaml, TestContext.Current.CancellationToken);
        try
        {
            await fixture.GetService<IImportRtModelCommand>().ImportAsCallerAsync(
                fixture.GetSystemContext().GetTenantRepository(), file, ExchangeMimeTypes.MimeTypeYaml,
                ImportStrategy.Upsert,
                RtImportCallerContext.UserInitiated(caller.SubjectId, RtPrincipalKind.Interactive, [OwnedRole]));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static EntityUpdateInfo<RtEntity> Update(OctoObjectId rtId, params (string Name, object? Value)[] values)
    {
        var payload = new RtEntity(CaseFileType, rtId);
        foreach (var (name, value) in values)
        {
            payload.SetAttributeRawValue(name, value);
        }

        return EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(CaseFileType, rtId), payload);
    }

    private static async Task ApplyAsync(ITenantRepository repository, RtSecurityContext? caller,
        IEntityUpdateInfo<RtEntity> change)
    {
        using var session = caller == null
            ? await repository.GetSessionAsync()
            : await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, [change], [], operationResult);
        await session.CommitTransactionAsync();
        // An accepted change must have been applied, not only passed with a message (refusals throw above).
        Assert.False(operationResult.HasErrors);
    }

    private static async Task<RtEntity> StoredAsync(ITenantRepository repository, OctoObjectId rtId)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = await repository.GetRtEntitiesByIdAsync(session, CaseFileType, [rtId],
            RtEntityQueryOptions.Create());
        await session.CommitTransactionAsync();
        return Assert.Single(result.Items);
    }

    private static List<string> StoredOwners(RtEntity entity) =>
        ((IEnumerable<object?>)entity.GetAttributeValueOrDefault("OwnerUserIds")!).OfType<string>()
        .OrderBy(o => o, StringComparer.Ordinal).ToList();

    private static async Task<string> RefusalAsync(Func<Task> write)
    {
        var exception = await Record.ExceptionAsync(write);
        Assert.NotNull(exception);
        return exception is RuntimeRepositoryException repositoryException
            ? string.Join(",", repositoryException.OperationResult.Messages.Select(m => m.MessageNumber))
            : exception.GetType().Name + ": " + exception.Message;
    }

    /// <summary>
    ///     The first IXSCAN stage of an explain's queryPlanner, wherever the server nests it (FETCH inputStage,
    ///     winningPlan.queryPlan on the slot-based engine).
    /// </summary>
    private static BsonDocument? FindIndexScan(BsonDocument node)
    {
        if (node.TryGetValue("stage", out var stage) && stage.IsString && stage.AsString == "IXSCAN")
        {
            return node;
        }

        foreach (var element in node.Elements)
        {
            IEnumerable<BsonDocument> children = element.Value.IsBsonDocument ? new[] { element.Value.AsBsonDocument }
                : element.Value.IsBsonArray ? element.Value.AsBsonArray.Where(v => v.IsBsonDocument)
                    .Select(v => v.AsBsonDocument)
                : Enumerable.Empty<BsonDocument>();
            foreach (var child in children)
            {
                if (FindIndexScan(child) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     A write refused as not found: hidden equals missing (AB#7126), so the refusal does not reveal that the record
    ///     exists (no 4973, no 10106).
    /// </summary>
    private static async Task AssertNotFoundAsync(Func<Task> write)
    {
        var exception = await Record.ExceptionAsync(write);
        Assert.NotNull(exception);
        Assert.IsAssignableFrom<EntityNotFoundException>(exception);
    }

    private static List<string> MessageNumbers(RuntimeRepositoryException exception) =>
        exception.OperationResult.Messages.Select(m => m.MessageNumber.ToString()).Distinct()
            .Order(StringComparer.Ordinal).ToList();

    private static async Task<HashSet<OctoObjectId>> VisibleAsync(ITenantRepository repository,
        RtSecurityContext caller)
    {
        using var session = await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var result = await repository.GetRtEntitiesByTypeAsync(session, CaseFileType, RtEntityQueryOptions.Create());
        await session.CommitTransactionAsync();
        var ids = result.Items.Select(e => e.RtId).ToHashSet();
        Assert.Equal(ids.Count, (int)result.TotalCount!);
        return ids;
    }

    private static async Task<RtEntity?> ByIdAsync(ITenantRepository repository, RtSecurityContext caller,
        OctoObjectId rtId)
    {
        using var session = await repository.GetSessionAsync(caller);
        session.StartTransaction();
        // The filtered by-id read GraphQL uses; GetRtEntityByRtIdAsync is the raw read (docs/runtime-semantics.md).
        var result = await repository.GetRtEntitiesByIdAsync(session, CaseFileType, [rtId],
            RtEntityQueryOptions.Create());
        await session.CommitTransactionAsync();
        return result.Items.SingleOrDefault();
    }

    private static async Task<(HashSet<OctoObjectId> Graph, HashSet<OctoObjectId> LoadedCaseFiles)> ExportAsync(
        ITenantRepository repository, RtSecurityContext caller, OctoObjectId therapistId)
    {
        using var session = await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var graph = await repository.GetRtDeepGraphAsync(session, [therapistId], TherapistType,
            RtEntityQueryOptions.Create(), [new RtDeepGraphFollowSpec(TreatedByRole, GraphDirections.Inbound)]);
        var caseFileIds = graph.Items.Where(i => i.Id.CkTypeId.Equals(CaseFileType)).Select(i => i.Id.RtId).ToList();
        var loaded = caseFileIds.Count == 0
            ? new HashSet<OctoObjectId>()
            : (await repository.GetRtEntitiesByIdAsync(session, CaseFileType, caseFileIds,
                RtEntityQueryOptions.Create())).Items.Select(e => e.RtId).ToHashSet();
        await session.CommitTransactionAsync();
        return (graph.Items.Select(i => i.Id.RtId).ToHashSet(), loaded);
    }

    private static async Task<HashSet<OctoObjectId>> TreatedCaseFilesAsync(ITenantRepository repository,
        RtSecurityContext caller, OctoObjectId therapistId)
    {
        // Inbound navigation therapist -> case files (Treats), as GraphQL navigation and the deep-graph export run it.
        var pair = new NavigationPair(
            [
                new PathTerm("Treats", PathType.Navigation),
                new PathTerm(CaseFileType.GetTypeName(), PathType.TargetCkTypeId)
            ],
            [],
            TreatedByRole,
            GraphDirections.Inbound,
            CaseFileType);

        using var session = await repository.GetSessionAsync(caller);
        session.StartTransaction();
        var result = await repository.GetRtEntitiesGraphByIdAsync(session, TherapistType, [therapistId],
            RtEntityQueryOptions.Create(), [pair]);
        await session.CommitTransactionAsync();
        return result.Items.SelectMany(item => item.Associations).SelectMany(end => end.Targets)
            .Select(target => target.RtId).ToHashSet();
    }
}
