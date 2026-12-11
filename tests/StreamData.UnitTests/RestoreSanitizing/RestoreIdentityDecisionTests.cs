using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests.RestoreSanitizing;

/// <summary>
///     An archive is the tenant's own only when it records the restoring tenant of this installation as its source. Every
///     other archive, also one that records no source, is foreign: its identity data is dropped unless the caller opts in.
/// </summary>
public class RestoreIdentityDecisionTests
{
    private const string TargetTenantId = "acme";
    private const string ThisInstallation = "octosystem";

    [Fact]
    public void ArchiveOfTheSameTenantOfThisInstallation_IsOwn()
    {
        var ownSource = new ArchiveSourceTenant(TargetTenantId, ThisInstallation);

        var handling = RestoreIdentityDecision.Decide(ownSource, TargetTenantId, ThisInstallation, keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.KeptFromOwnArchive, handling);
    }

    [Fact]
    public void SourceIsComparedWithoutCaseAndSurroundingBlanks()
    {
        var ownSource = new ArchiveSourceTenant(" ACME ", "OctoSystem");

        var handling = RestoreIdentityDecision.Decide(ownSource, TargetTenantId, ThisInstallation, keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.KeptFromOwnArchive, handling);
    }

    [Fact]
    public void ArchiveOfAnotherTenant_IsForeign()
    {
        var otherTenant = new ArchiveSourceTenant("globex", ThisInstallation);

        var handling = RestoreIdentityDecision.Decide(otherTenant, TargetTenantId, ThisInstallation, keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, handling);
    }

    [Fact]
    public void ArchiveOfTheSameTenantIdOfAnotherInstallation_IsForeign()
    {
        var otherInstallation = new ArchiveSourceTenant(TargetTenantId, "othersystem");

        var handling = RestoreIdentityDecision.Decide(otherInstallation, TargetTenantId, ThisInstallation,
            keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, handling);
    }

    [Fact]
    public void ArchiveWithoutRecordedSource_IsForeign()
    {
        var handling = RestoreIdentityDecision.Decide(null, TargetTenantId, ThisInstallation, keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, handling);
    }

    [Fact]
    public void ArchiveWithBlankRecordedSource_IsForeign()
    {
        var blankSource = new ArchiveSourceTenant("", "");

        var handling = RestoreIdentityDecision.Decide(blankSource, "", "", keepIdentity: false);

        Assert.Equal(RestoredIdentityHandling.DroppedForeignArchive, handling);
    }

    [Fact]
    public void ForeignArchiveWithKeepIdentity_IsTakenOver()
    {
        var otherTenant = new ArchiveSourceTenant("globex", ThisInstallation);

        var handling = RestoreIdentityDecision.Decide(otherTenant, TargetTenantId, ThisInstallation, keepIdentity: true);

        Assert.Equal(RestoredIdentityHandling.TakenOverByKeepIdentity, handling);
    }

    [Fact]
    public void OwnArchiveWithKeepIdentity_StaysOwn()
    {
        var ownSource = new ArchiveSourceTenant(TargetTenantId, ThisInstallation);

        var handling = RestoreIdentityDecision.Decide(ownSource, TargetTenantId, ThisInstallation, keepIdentity: true);

        Assert.Equal(RestoredIdentityHandling.KeptFromOwnArchive, handling);
    }
}
