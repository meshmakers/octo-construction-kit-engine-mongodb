namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>
///     The tenant and installation an archive was dumped from, as recorded by the ownership marker the tenant database
///     carries into every dump.
/// </summary>
internal sealed record ArchiveSourceTenant(string TenantId, string SystemDatabaseName);
