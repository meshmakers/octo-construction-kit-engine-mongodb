using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests.RestoreSanitizing;

public class RestoreIdentityDecisionTests
{
    private const string TargetTenantId = "acme";
    private const string ThisInstallation = "octosystem";

    [Theory]
    [InlineData("SameTenantOfThisInstallationIsOwn", "acme", "octosystem", false,
        RestoredIdentityHandling.KeptFromOwnArchive)]
    [InlineData("SourceIsComparedWithoutCaseAndSurroundingBlanks", " ACME ", "OctoSystem", false,
        RestoredIdentityHandling.KeptFromOwnArchive)]
    [InlineData("AnotherTenantIsForeign", "globex", "octosystem", false,
        RestoredIdentityHandling.DroppedForeignArchive)]
    [InlineData("SameTenantIdOfAnotherInstallationIsForeign", "acme", "othersystem", false,
        RestoredIdentityHandling.DroppedForeignArchive)]
    [InlineData("NoRecordedSourceIsForeign", null, null, false, RestoredIdentityHandling.DroppedForeignArchive)]
    [InlineData("ForeignWithKeepIdentityIsTakenOver", "globex", "octosystem", true,
        RestoredIdentityHandling.TakenOverByKeepIdentity)]
    [InlineData("OwnWithKeepIdentityStaysOwn", "acme", "octosystem", true,
        RestoredIdentityHandling.KeptFromOwnArchive)]
    public void Decide_FollowsTheOwnArchiveRule(string rule, string? sourceTenantId, string? sourceInstallation,
        bool keepIdentity, RestoredIdentityHandling expectedHandling)
    {
        var archiveSource = sourceTenantId == null
            ? null
            : new ArchiveSourceTenant(sourceTenantId, sourceInstallation!);

        var handling = RestoreIdentityDecision.Decide(archiveSource, TargetTenantId, ThisInstallation, keepIdentity);

        Assert.True(expectedHandling == handling, $"{rule}: expected {expectedHandling}, got {handling}");
    }

    [Fact]
    public void ArchiveWithBlankRecordedSource_IsForeign()
    {
        var blankSource = new ArchiveSourceTenant("", "");

        var handling = RestoreIdentityDecision.Decide(blankSource, "", "", keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, handling);
    }
}
