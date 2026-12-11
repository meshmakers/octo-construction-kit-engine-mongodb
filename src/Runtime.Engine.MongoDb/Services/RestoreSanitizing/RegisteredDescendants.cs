using Meshmakers.Octo.Runtime.Contracts.MongoDb;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

/// <summary>
///     The children of a tenant and their children, as the platform registry records them. A registry row without a
///     parent is a child of the registry owner.
/// </summary>
internal static class RegisteredDescendants
{
    public static IReadOnlySet<string> Of(IEnumerable<OctoTenant> registry, string ancestorTenantId,
        string registryOwnerTenantId)
    {
        var childrenByParent = registry.ToLookup(
            tenant => string.IsNullOrWhiteSpace(tenant.ParentTenantId)
                ? registryOwnerTenantId.Trim()
                : tenant.ParentTenantId.Trim(),
            tenant => tenant.TenantId.Trim(), StringComparer.OrdinalIgnoreCase);

        var ancestor = ancestorTenantId.Trim();
        var descendants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parentsToVisit = new Queue<string>([ancestor]);
        while (parentsToVisit.TryDequeue(out var parentTenantId))
        {
            foreach (var childTenantId in childrenByParent[parentTenantId])
            {
                if (descendants.Add(childTenantId))
                {
                    parentsToVisit.Enqueue(childTenantId);
                }
            }
        }

        descendants.Remove(ancestor);
        return descendants;
    }
}
