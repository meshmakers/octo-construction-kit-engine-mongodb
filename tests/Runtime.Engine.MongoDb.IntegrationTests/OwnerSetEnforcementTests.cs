using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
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
        var ownerField = (await indexCursor.ToListAsync(TestContext.Current.CancellationToken))
            .SelectMany(index => index["key"].AsBsonDocument.Names)
            .SingleOrDefault(field => field.EndsWith("OwnerUserIds", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ownerField);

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
