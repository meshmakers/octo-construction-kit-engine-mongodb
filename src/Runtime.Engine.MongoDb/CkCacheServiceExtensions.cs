using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb;

/// <summary>
///     Helpers for <see cref="ICkCacheService" />.
/// </summary>
public static class CkCacheServiceExtensions
{
    /// <summary>
    ///     Drops the CK cache of <paramref name="tenantId" /> when it is loaded; returns whether this call dropped it.
    /// </summary>
    /// <remarks>
    ///     AB#10878: <c>IsTenantLoaded</c> followed by <c>Unload</c> is not atomic. Two callers that invalidate the same
    ///     tenant at the same time - an import's own invalidation, the stale-cache self-heal, a restore, a test - both see
    ///     the cache loaded, and the second <c>Unload</c> throws "CkCache for tenant '...' not found" although the cache
    ///     it wanted gone is gone. A cache that is no longer loaded after the failed call is exactly the requested state.
    /// </remarks>
    public static bool TryUnloadTenant(this ICkCacheService cacheService, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(cacheService);
        if (!cacheService.IsTenantLoaded(tenantId))
        {
            return false;
        }

        try
        {
            cacheService.Unload(tenantId);
            return true;
        }
        catch (CkCacheException) when (!cacheService.IsTenantLoaded(tenantId))
        {
            return false;
        }
    }
}
