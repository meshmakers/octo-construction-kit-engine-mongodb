using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests.RestoreSystemModel;

/// <summary>
///     The <c>minEngineVersion</c> of a compiled model is stamped by the compiler from the closure it resolved.
///     The restore check accepts a restamped value only when it is exactly the compiler's stamp for the restored closure
///     (read from the catalog) and the running engine satisfies it; every other change of the stamp is another content.
/// </summary>
public class RestoreSystemModelEngineStampTests
{
    private static readonly Version RunningEngine = new(3, 5, 100);

    /// <summary>System.UI-2.12.0 as the catalog publishes it (compiled against System-2.8.0) or as a service builds it.</summary>
    private static CkCompiledModelRoot Ui(string closure, string? minEngineVersion, bool rangeRetaining = true,
        bool writeAccess = true) => new()
    {
        ModelId = new CkModelId("System.UI-2.12.0"),
        Description = "ui",
        MinEngineVersion = minEngineVersion,
        Dependencies = [new CkModelId(closure)],
        DependencyRanges = rangeRetaining
            ?
            [
                new CkModelDependencyDto
                {
                    Range = new CkModelIdVersionRange("System", "[2.5,3.0)"), Floor = "2.5.0",
                    UsedSurface = ["System@2/Entity-1"]
                }
            ]
            : null,
        Types =
        [
            new CkCompiledTypeDto
            {
                TypeId = new CkTypeId("Dashboard-1"),
                WriteAccess = writeAccess ? new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] } : null
            }
        ]
    };

    /// <summary>A published System model with the given stamp.</summary>
    private static CkCompiledModelRoot SystemModel(string id, string? minEngineVersion, bool writeAccess = false) => new()
    {
        ModelId = new CkModelId(id),
        Description = "system",
        MinEngineVersion = minEngineVersion,
        Types =
        [
            new CkCompiledTypeDto
            {
                TypeId = new CkTypeId("Entity-1"),
                WriteAccess = writeAccess ? new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] } : null
            }
        ]
    };

    private static readonly CkCompiledModelRoot Published = Ui("System-2.8.0", "3.5.1");
    private static readonly CkCompiledModelRoot System211 = SystemModel("System-2.11.0", "3.5.71", true);

    private static bool IsGenuine(CkCompiledModelRoot restored, CkCompiledModelRoot? closureModel = null,
        Version? engine = null) =>
        RestoreSystemModelEngineStamp.IsGenuine(restored, Published, [closureModel ?? System211],
            engine ?? RunningEngine);

    [Fact]
    public void ServiceBuildAgainstANewerSystem_ClosureAndStampMoved_IsGenuine()
    {
        var restored = Ui("System-2.11.0", "3.5.71");

        var comparison = RestoreSystemModelGuard.CompareContent(restored, Ui("System-2.8.0", "3.5.1"));

        Assert.Equal(RestoreSystemModelContentMatch.CompilerStamped, comparison.Match);
        Assert.True(comparison.MinEngineVersionRestamped);
        Assert.Equal([new CkModelId("System-2.11.0")], comparison.MovedClosureEntries);
        Assert.Equal("3.5.71", RestoreSystemModelEngineStamp.Expected(Published, [System211]));
        Assert.True(IsGenuine(restored));
    }

    [Fact]
    public void ClosureEntryWithoutAStamp_CountsWithItsDerivedRequirement()
    {
        // A dependency published without minEngineVersion that restricts writers still needs 3.5.71.
        var unstamped = SystemModel("System-2.11.0", null, true);

        Assert.True(IsGenuine(Ui("System-2.11.0", "3.5.71"), unstamped));
    }

    [Theory]
    [InlineData("3.5.90")] // above the compiler's stamp: fabricated
    [InlineData("999.0.0")]
    [InlineData("3.5.34")] // below it: an older engine would load a model whose dependency needs 3.5.71
    [InlineData("3.5.1")]
    [InlineData("3.5.71.0")] // another text of the same version: not what the compiler writes
    [InlineData("3.5.x")] // unparsable
    [InlineData(null)] // removed
    public void StampOtherThanTheCompilersForTheRestoredClosure_IsAnotherContent(string? stamp)
    {
        Assert.False(IsGenuine(Ui("System-2.11.0", stamp)));
    }

    [Fact]
    public void UnparsablePublishedOrClosureStamp_FailsClosed()
    {
        var restored = Ui("System-2.11.0", "3.5.71");

        // The closure stamp cannot be parsed: Max would skip it and expect the published 3.5.1.
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(Ui("System-2.11.0", "3.5.1"), Published,
            [SystemModel("System-2.11.0", "garbage", true)], RunningEngine));
        // The published stamp cannot be parsed: Max would expect only the closure's 3.5.71.
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(restored, Ui("System-2.8.0", "x.y"), [System211],
            RunningEngine));
    }

    [Fact]
    public void StampTheRunningEngineDoesNotSatisfy_IsRefused()
    {
        var restored = Ui("System-2.11.0", "3.5.71");

        Assert.False(IsGenuine(restored, engine: new Version(3, 5, 70)));
        Assert.True(IsGenuine(restored, engine: new Version(3, 5, 71)));
    }

    [Fact]
    public void RestampWithoutAClosureThatRaisesIt_IsAnotherContent()
    {
        // Closure unchanged (System-2.8.0, published with 3.5.1): the compiler writes 3.5.1, so 3.5.71 is fabricated.
        var restored = Ui("System-2.8.0", "3.5.71");
        var comparison = RestoreSystemModelGuard.CompareContent(restored, Ui("System-2.8.0", "3.5.1"));

        Assert.Equal(RestoreSystemModelContentMatch.CompilerStamped, comparison.Match);
        Assert.Empty(comparison.MovedClosureEntries);
        Assert.False(IsGenuine(restored, SystemModel("System-2.8.0", "3.5.1")));
    }

    [Fact]
    public void ClosureModelMissingOrForeign_FailsClosed()
    {
        var restored = Ui("System-2.11.0", "3.5.71");

        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(restored, Published, [], RunningEngine));
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(restored, Published,
            [SystemModel("System-2.10.0", "3.5.71", true)], RunningEngine));
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(restored, Published,
            [System211, SystemModel("System.Bot-3.9.0", "3.5.1")], RunningEngine));
    }

    [Fact]
    public void RestampNextToAnyOtherChange_IsAnotherContent()
    {
        var published = Ui("System-2.8.0", "3.5.1");

        Assert.Equal(RestoreSystemModelContentMatch.Differs,
            RestoreSystemModelGuard.CompareContent(Ui("System-2.11.0", "3.5.71", writeAccess: false), published).Match);
        Assert.Equal(RestoreSystemModelContentMatch.Differs,
            RestoreSystemModelGuard.CompareContent(Ui("System-2.8.0", "3.5.71", writeAccess: false), published).Match);
        Assert.Equal(RestoreSystemModelContentMatch.Differs,
            RestoreSystemModelGuard.CompareContent(Ui("System-3.0.0", "3.5.71"), published).Match);
    }

    [Fact]
    public void ClassicModel_RestampNextToAMovedClosure_IsAnotherContent()
    {
        Assert.Equal(RestoreSystemModelContentMatch.Differs,
            RestoreSystemModelGuard.CompareContent(Ui("System-2.11.0", "3.5.71", false),
                Ui("System-2.8.0", "3.5.1", false)).Match);
    }

    [Fact]
    public void ClassicModel_StampOnlyChangeWithAnUnchangedClosure_FabricatedStampIsRefused()
    {
        // Classic model (exact pins), closure unchanged: the comparison routes the stamp into validation ...
        var restored = Ui("System-2.8.0", "3.5.71", false);
        var published = Ui("System-2.8.0", "3.5.1", false);
        var comparison = RestoreSystemModelGuard.CompareContent(restored, published);

        Assert.Equal(RestoreSystemModelContentMatch.CompilerStamped, comparison.Match);
        Assert.Empty(comparison.MovedClosureEntries);
        Assert.True(RestoreSystemModelEngineStamp.IsValidationRequired(comparison));
        // ... where System-2.8.0 brings in only 3.5.1, so 3.5.71 is not what the compiler writes.
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(restored, published,
            [SystemModel("System-2.8.0", "3.5.1")], RunningEngine));
        Assert.False(RestoreSystemModelGuard.IsSameContent(restored, published));
    }

    [Fact]
    public void PublishedWithoutAStamp_CountsWithItsOwnDerivedRequirement()
    {
        // Published without minEngineVersion, its own writeAccess needs 3.5.71; the closure moved to a System that
        // brings in only 3.5.1. The compiler writes 3.5.71, so a restored 3.5.1 is below the model's own requirement.
        var published = Ui("System-2.8.0", null);
        var closure = SystemModel("System-2.10.0", "3.5.1");

        Assert.Equal("3.5.71", RestoreSystemModelEngineStamp.Expected(published, [closure]));
        Assert.False(RestoreSystemModelEngineStamp.IsGenuine(Ui("System-2.10.0", "3.5.1"), published, [closure],
            RunningEngine));
        Assert.True(RestoreSystemModelEngineStamp.IsGenuine(Ui("System-2.10.0", "3.5.71"), published, [closure],
            RunningEngine));
    }

    [Fact]
    public void IsSameContent_DoesNotAcceptAnUnvalidatedStamp()
    {
        Assert.False(RestoreSystemModelGuard.IsSameContent(Ui("System-2.11.0", "3.5.71"), Ui("System-2.8.0", "3.5.1")));
        Assert.False(RestoreSystemModelGuard.IsSameContent(Ui("System-2.11.0", "3.5.1"), Ui("System-2.8.0", "3.5.1")));
        Assert.True(RestoreSystemModelGuard.IsSameContent(Ui("System-2.8.0", "3.5.1"), Ui("System-2.8.0", "3.5.1")));
    }

    [Fact]
    public void PublishedStampKeptNextToAClosureThatRaisesIt_IsValidated_AndRefused()
    {
        // Closure moved to System-2.11.0 (3.5.71), stamp left at the catalog's 3.5.1: below the compiler's stamp.
        var restored = Ui("System-2.11.0", "3.5.1");
        var comparison = RestoreSystemModelGuard.CompareContent(restored, Ui("System-2.8.0", "3.5.1"));

        Assert.False(comparison.MinEngineVersionRestamped);
        Assert.True(RestoreSystemModelEngineStamp.IsValidationRequired(comparison));
        Assert.False(IsGenuine(restored));
    }

    [Fact]
    public void ClosureMovedToAVersionThatDoesNotRaiseTheStamp_KeepsThePublishedStamp()
    {
        var restored = Ui("System-2.10.0", "3.5.1");
        var comparison = RestoreSystemModelGuard.CompareContent(restored, Ui("System-2.8.0", "3.5.1"));

        Assert.True(RestoreSystemModelEngineStamp.IsValidationRequired(comparison));
        Assert.True(IsGenuine(restored, SystemModel("System-2.10.0", "3.5.1")));
    }

    [Fact]
    public void IdenticalContent_NeedsNoStampValidation()
    {
        Assert.False(RestoreSystemModelEngineStamp.IsValidationRequired(
            RestoreSystemModelGuard.CompareContent(Ui("System-2.8.0", "3.5.1"), Ui("System-2.8.0", "3.5.1"))));
    }
}
