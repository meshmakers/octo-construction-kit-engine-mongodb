using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>
///     Decides what a restore does with the identity data of an archive and says so in the restore result. An archive is
///     the tenant's own only when its recorded source is the restoring tenant of this installation; an archive without a
///     recorded source is foreign. The recorded source is part of the archive and can be edited: being "own" therefore
///     grants nothing the tenant's administrator could not set anyway, and what no archive may set is stripped regardless.
/// </summary>
internal static class RestoreIdentityDecision
{
    public static RestoredIdentityHandling Decide(ArchiveSourceTenant? archiveSource, string targetTenantId,
        string systemDatabaseName, bool keepIdentity)
    {
        if (IsOwnArchive(archiveSource, targetTenantId, systemDatabaseName))
        {
            return RestoredIdentityHandling.KeptFromOwnArchive;
        }

        return keepIdentity
            ? RestoredIdentityHandling.TakenOverByKeepIdentity
            : RestoredIdentityHandling.DroppedForeignArchive;
    }

    public static string Describe(RestoredIdentityHandling handling, ArchiveSourceTenant? archiveSource,
        bool keptTargetIdentity)
    {
        const string neverTakenOver = "Shadow users and clients (xt_), client mirror copies, persisted tokens, " +
                                      "authorizations, grants, sessions, data protection keys, verified external " +
                                      "identifiers, secret defaults and sealed execution callers were not taken over; " +
                                      "users enroll their channel identifiers again.";
        var recordedSource = archiveSource == null || string.IsNullOrWhiteSpace(archiveSource.TenantId)
            ? "no source tenant recorded"
            : $"source tenant '{archiveSource.TenantId}' of installation '{archiveSource.SystemDatabaseName}'";
        return handling switch
        {
            RestoredIdentityHandling.KeptFromOwnArchive =>
                $"Identity data: kept from the tenant's own archive. {neverTakenOver}",
            RestoredIdentityHandling.TakenOverByKeepIdentity =>
                $"Identity data: taken over from a foreign archive ({recordedSource}) because keepIdentity was set. " +
                neverTakenOver,
            _ => $"Identity data: not taken over, the archive is not this tenant's own ({recordedSource}); " +
                 (keptTargetIdentity
                     ? "the tenant's existing identity data was kept. "
                     : "the tenant has no identity data from the archive. ") + neverTakenOver
        };
    }

    private static bool IsOwnArchive(ArchiveSourceTenant? archiveSource, string targetTenantId,
        string systemDatabaseName)
    {
        if (archiveSource == null || string.IsNullOrWhiteSpace(archiveSource.TenantId) ||
            string.IsNullOrWhiteSpace(archiveSource.SystemDatabaseName))
        {
            return false;
        }

        var sameTenant = string.Equals(archiveSource.TenantId.Trim(), targetTenantId.Trim(),
            StringComparison.OrdinalIgnoreCase);
        var sameInstallation = string.Equals(archiveSource.SystemDatabaseName.Trim(), systemDatabaseName.Trim(),
            StringComparison.OrdinalIgnoreCase);
        return sameTenant && sameInstallation;
    }
}
