using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSanitizing;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.UnitTests.RestoreSanitizing;

/// <summary>
///     The tenants a restored tenant's client mirror rows may name: its children and their children as the platform
///     registry records them, and no other tenant.
/// </summary>
public class RegisteredDescendantsTests
{
    private const string RegistryOwner = "octosystem";

    private static OctoTenant Tenant(string tenantId, string? parentTenantId) =>
        new(tenantId, tenantId, parentTenantId);

    [Fact]
    public void ChildrenAndGrandchildren_AreDescendants()
    {
        var registry = new[]
        {
            Tenant("acme", RegistryOwner), Tenant("acme-child", "acme"), Tenant("acme-grandchild", "acme-child")
        };

        var descendants = RegisteredDescendants.Of(registry, "acme", RegistryOwner);

        Assert.Equal(new[] { "acme-child", "acme-grandchild" }, descendants.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SiblingsParentAndTheTenantItself_AreNotDescendants()
    {
        var registry = new[]
        {
            Tenant("acme", RegistryOwner), Tenant("other", RegistryOwner), Tenant("other-child", "other")
        };

        var descendants = RegisteredDescendants.Of(registry, "acme", RegistryOwner);

        Assert.Empty(descendants);
    }

    [Fact]
    public void RowWithoutParent_IsAChildOfTheRegistryOwnerOnly()
    {
        var registry = new[] { Tenant("acme", null), Tenant("legacy", null) };

        Assert.Empty(RegisteredDescendants.Of(registry, "acme", RegistryOwner));
        Assert.Equal(new[] { "acme", "legacy" },
            RegisteredDescendants.Of(registry, RegistryOwner, RegistryOwner).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TenantIdsAreComparedWithoutCaseAndSurroundingBlanks()
    {
        var registry = new[] { Tenant("acme", RegistryOwner), Tenant("acme-child", " ACME ") };

        var descendants = RegisteredDescendants.Of(registry, "Acme", RegistryOwner);

        Assert.Contains("ACME-CHILD", descendants);
    }

    [Fact]
    public void ParentCycle_EndsWithoutListingTheTenantItself()
    {
        var registry = new[] { Tenant("acme", "loop"), Tenant("loop", "acme") };

        var descendants = RegisteredDescendants.Of(registry, "acme", RegistryOwner);

        Assert.Equal(new[] { "loop" }, descendants);
    }
}
