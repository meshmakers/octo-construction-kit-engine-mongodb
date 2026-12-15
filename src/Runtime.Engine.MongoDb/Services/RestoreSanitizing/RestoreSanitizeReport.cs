namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>What the stripping of a restored database removed that the restore result names.</summary>
internal sealed record RestoreSanitizeReport(IReadOnlyList<StrippedSyncOrigin> StrippedSyncOrigins,
    long RemovedAiCredentials)
{
    public static readonly RestoreSanitizeReport Nothing = new([], 0);

    /// <summary>The sentences for the restore output; <c>null</c> when nothing was removed.</summary>
    public string? Describe()
    {
        var sentences = new List<string>();
        if (RemovedAiCredentials > 0)
        {
            sentences.Add($"AI credentials: {RemovedAiCredentials} token leases, credential bindings and credential " +
                          "tickets were not taken over; register them again.");
        }

        if (StrippedSyncOrigins.Count > 0)
        {
            var namedOrigins = StrippedSyncOrigins.Select(origin =>
                $"{origin.RtId} ({origin.CkTypeId}, source '{origin.SourceTenantId ?? "none"}')");
            sentences.Add($"Sync origins: removed from {StrippedSyncOrigins.Count} entities, which the tenant now " +
                          "owns and the master-data sync refuses to write until they are removed: " +
                          string.Join(", ", namedOrigins) + ".");
        }

        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }
}
