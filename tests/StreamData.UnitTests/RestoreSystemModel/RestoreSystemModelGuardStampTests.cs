using FakeItEasy;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests.RestoreSystemModel;

/// <summary>
///     The stamp validation through the guard (<c>RestoreSystemModelGuard.DecideModelAsync</c>) with a faked catalog: the
///     platform's raise target is validated like the dump's model, and the per-entry catalog reads of the validation fail
///     closed when an entry is not published or the catalog goes away at any read.
/// </summary>
public class RestoreSystemModelGuardStampTests
{
    private const string Tenant = "t-stamp";
    private static readonly CkModelId DumpId = new("System.UI-2.12.0");
    private static readonly CkModelId PlatformId = new("System.UI-2.13.0");
    private static readonly CkModelId System28 = new("System-2.8.0");
    private static readonly CkModelId System211 = new("System-2.11.0");

    /// <summary>A range-retaining System.UI version with the given closure and stamp.</summary>
    private static CkCompiledModelRoot Ui(CkModelId id, CkModelId closure, string? minEngineVersion) => new()
    {
        ModelId = id,
        Description = "ui",
        MinEngineVersion = minEngineVersion,
        Dependencies = [closure],
        DependencyRanges =
        [
            new CkModelDependencyDto
            {
                Range = new CkModelIdVersionRange("System", "[2.5,3.0)"), Floor = "2.5.0",
                UsedSurface = ["System@2/Entity-1"]
            }
        ],
        Types =
        [
            new CkCompiledTypeDto
            {
                TypeId = new CkTypeId("Dashboard-1"),
                WriteAccess = new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] }
            }
        ]
    };

    private static CkCompiledModelRoot SystemModel(CkModelId id, string minEngineVersion) => new()
    {
        ModelId = id,
        Description = "system",
        MinEngineVersion = minEngineVersion,
        Types = [new CkCompiledTypeDto { TypeId = new CkTypeId("Entity-1") }]
    };

    /// <summary>
    ///     The catalog as published: both System.UI versions compiled against System-2.8.0 (3.5.1), System-2.8.0 (3.5.1)
    ///     and System-2.11.0 (3.5.71).
    /// </summary>
    private static Dictionary<CkModelId, CkCompiledModelRoot> PublishedCatalog() => new()
    {
        [DumpId] = Ui(DumpId, System28, "3.5.1"),
        [PlatformId] = Ui(PlatformId, System28, "3.5.1"),
        [System28] = SystemModel(System28, "3.5.1"),
        [System211] = SystemModel(System211, "3.5.71")
    };

    /// <summary>
    ///     A faked catalog over <paramref name="models" />. Every read counts; the read number <paramref name="failAt" />
    ///     throws (<paramref name="missingInsteadOfThrow" />: the model is reported as not published / not readable).
    /// </summary>
    private sealed class FakeCatalog
    {
        public FakeCatalog(Dictionary<CkModelId, CkCompiledModelRoot> models, int? failAt = null,
            bool missingInsteadOfThrow = false, ISet<CkModelId>? unpublished = null)
        {
            Service = A.Fake<ICatalogService>();
            A.CallTo(() => Service.ListVersionsAsync(A<string>._, A<object?>._, A<CancellationToken?>._))
                .ReturnsLazily((string name, object? _, CancellationToken? _) =>
                {
                    Read(false);
                    return Task.FromResult<IReadOnlyList<CatalogResultItem>>(models.Keys
                        .Where(id => id.Name == name)
                        .Select(id => new CatalogResultItem { ModelId = id, CatalogName = "fake" })
                        .ToList());
                });
            A.CallTo(() => Service.IsExistingAsync(A<CkModelId>._, A<object?>._))
                .ReturnsLazily((CkModelId id, object? _) =>
                {
                    var missing = Read(true);
                    return Task.FromResult(!missing && models.ContainsKey(id) && unpublished?.Contains(id) != true);
                });
            A.CallTo(() => Service.GetAsync(A<CkModelId>._, A<OperationResult>._, A<object?>._,
                    A<CancellationToken?>._))
                .ReturnsLazily((CkModelId id, OperationResult _, object? _, CancellationToken? _) =>
                {
                    var missing = Read(true);
                    return Task.FromResult(missing ? null : models.GetValueOrDefault(id));
                });

            bool Read(bool canBeMissing)
            {
                Reads++;
                if (Reads != failAt)
                {
                    return false;
                }

                if (missingInsteadOfThrow && canBeMissing)
                {
                    return true;
                }

                throw new InvalidOperationException("catalog gone");
            }
        }

        public ICatalogService Service { get; }
        public int Reads { get; private set; }
    }

    private static Task<RestoreSystemModelDecision> DecideAsync(FakeCatalog catalog, CkCompiledModelRoot restored,
        CkCompiledModelRoot? platform)
    {
        var guard = new RestoreSystemModelGuard(NullLogger<RestoreSystemModelGuard>.Instance, catalog.Service);
        IReadOnlyList<(CkModel Row, CkCompiledModelRoot Compiled)> platformModels = platform == null
            ? []
            :
            [
                (new CkModel { Id = platform.ModelId, ModelId = "System.UI", ModelState = ModelState.Available },
                    platform)
            ];
        return guard.DecideModelAsync(Tenant, restored.ModelId, restored, platformModels);
    }

    [Fact]
    public async Task PlatformRaiseTarget_WithTheCompilersStamp_IsRaisedTo()
    {
        var decision = await DecideAsync(new FakeCatalog(PublishedCatalog()), Ui(DumpId, System28, "3.5.1"),
            Ui(PlatformId, System211, "3.5.71"));

        Assert.Equal(RestoreSystemModelAction.Raise, decision.Action);
        Assert.Equal(PlatformId, decision.Target);
    }

    [Theory]
    [InlineData("System-2.11.0", "3.5.90")] // moved closure, stamp above the compiler's (fabricated)
    [InlineData("System-2.11.0", "3.5.1")] // moved closure, catalog stamp kept: below the compiler's
    [InlineData("System-2.11.0", null)] // moved closure, stamp removed
    [InlineData("System-2.8.0", "3.5.71")] // closure unchanged, stamp raised without a closure that raises it
    public async Task PlatformRaiseTarget_WithAStampOtherThanTheCompilers_IsNotIdentical_AndNotRaisedTo(
        string closure, string? stamp)
    {
        var decision = await DecideAsync(new FakeCatalog(PublishedCatalog()), Ui(DumpId, System28, "3.5.1"),
            Ui(PlatformId, new CkModelId(closure), stamp));

        Assert.Equal(RestoreSystemModelAction.Refuse, decision.Action);
        Assert.Equal(RestoreSystemModelRefusalReason.TargetNotPublished, decision.Reason);
    }

    [Fact]
    public async Task RestampOnly_WithAClosureEntryTheCatalogDoesNotPublish_FailsClosed()
    {
        // A catalog whose System-2.8.0 carries 3.5.71 makes the restamp-only dump genuine (control) ...
        var catalog = PublishedCatalog();
        catalog[System28] = SystemModel(System28, "3.5.71");
        var restored = Ui(DumpId, System28, "3.5.71");

        Assert.Equal(RestoreSystemModelAction.Keep, (await DecideAsync(new FakeCatalog(catalog), restored, null)).Action);

        // ... and the same dump is another content once that closure entry is not published: the stamp cannot be
        // validated (the entry did not move, so it is not dependency_unpublished).
        var decision = await DecideAsync(new FakeCatalog(catalog, unpublished: new HashSet<CkModelId> { System28 }),
            restored, null);

        Assert.Equal(RestoreSystemModelAction.Refuse, decision.Action);
        Assert.Equal(RestoreSystemModelRefusalReason.ContentDiffers, decision.Reason);
    }

    [Theory]
    [InlineData(false)] // the catalog throws at the read
    [InlineData(true)] // the catalog answers "not published" / no readable model at the read
    public async Task CatalogGoingAwayAtAnyReadOfTheStampValidation_FailsClosed(bool missingInsteadOfThrow)
    {
        // Genuine dump with a moved closure and the compiler's stamp, raised to a genuine platform version with a moved
        // closure: every read of the dump's and the platform's stamp validation is on the path.
        var restored = Ui(DumpId, System211, "3.5.71");
        var platform = Ui(PlatformId, System211, "3.5.71");
        var genuine = new FakeCatalog(PublishedCatalog());
        Assert.Equal(RestoreSystemModelAction.Raise, (await DecideAsync(genuine, restored, platform)).Action);
        Assert.True(genuine.Reads >= 9, $"expected every validation read on the path, saw {genuine.Reads}");

        // The first read (ListVersionsAsync) only matters for an unpublished id; it is never "missing", only throws.
        for (var failAt = missingInsteadOfThrow ? 2 : 1; failAt <= genuine.Reads; failAt++)
        {
            var decision = await DecideAsync(new FakeCatalog(PublishedCatalog(), failAt, missingInsteadOfThrow),
                restored, platform);

            Assert.True(decision.Action == RestoreSystemModelAction.Refuse,
                $"read {failAt} of {genuine.Reads} failing gave {decision.Action} ({decision.Detail})");
        }
    }
}
