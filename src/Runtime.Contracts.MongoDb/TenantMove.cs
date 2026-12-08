namespace Meshmakers.Octo.Runtime.Contracts.MongoDb;

/// <summary>
///     Stable, language-neutral codes of a refused or failed tenant move (AB#9631). Clients branch on them; the English
///     message is for humans.
/// </summary>
public static class TenantMoveErrorCodes
{
    /// <summary>The tenant to move is the system tenant.</summary>
    public const string SystemTenant = "TenantMoveSystemTenant";

    /// <summary>The new parent is the tenant itself.</summary>
    public const string TargetIsTenant = "TenantMoveTargetIsTenant";

    /// <summary>The new parent is a descendant of the tenant (the move would make a cycle).</summary>
    public const string Cycle = "TenantMoveCycle";

    /// <summary>The new parent already is the tenant's parent.</summary>
    public const string AlreadyChild = "TenantMoveAlreadyChild";

    /// <summary>The tenant to move is not registered in this instance (only answered to the system tenant).</summary>
    public const string TenantNotFound = "TenantMoveTenantNotFound";

    /// <summary>The new parent is not registered in this instance (only answered to the system tenant).</summary>
    public const string NewParentNotFound = "TenantMoveNewParentNotFound";

    /// <summary>
    ///     The calling tenant does not administer the current or the new parent (neither the tenant itself nor one of its
    ///     registered children), or one of them does not exist - one answer for both, so it reveals nothing (AB#4763).
    /// </summary>
    public const string TenantManagementRequired = "TenantManagementRequired";

    /// <summary>The tenant's database is owned by another OctoMesh instance (AB#8672).</summary>
    public const string OwnedByAnotherInstance = "TenantMoveOwnedByAnotherInstance";

    /// <summary>The tenant is a scratch tenant whose record names its current parent (it would be orphaned).</summary>
    public const string ScratchTenant = "TenantMoveScratchTenant";

    /// <summary>
    ///     A registry row the move read (the tenant's or the new parent's) was changed, replaced or removed concurrently;
    ///     nothing was written.
    /// </summary>
    public const string ConcurrentChange = "TenantMoveConcurrentChange";

    /// <summary>A step of the move failed; nothing was written. The step is named.</summary>
    public const string Failed = "TenantMoveFailed";

    /// <summary>The commit did not report its outcome and the registry could not be read back to decide it.</summary>
    public const string OutcomeUnknown = "TenantMoveOutcomeUnknown";
}

/// <summary>
///     The steps of a tenant move, named in a <see cref="TenantMoveException" /> so the caller knows where it stopped.
/// </summary>
public static class TenantMoveSteps
{
    /// <summary>Reading and checking the registry rows.</summary>
    public const string Check = "check";

    /// <summary>Writing the tenant's platform registry row.</summary>
    public const string PlatformRow = "platform-registry-row";

    /// <summary>Removing the child row from the old parent's registry.</summary>
    public const string OldParentRow = "old-parent-row";

    /// <summary>Writing the child row into the new parent's registry.</summary>
    public const string NewParentRow = "new-parent-row";

    /// <summary>Confirming the new parent's registry row (RtId and version) in the transaction.</summary>
    public const string NewParentConfirm = "new-parent-confirm";

    /// <summary>Committing the transaction.</summary>
    public const string Commit = "commit";
}

/// <summary>
///     A tenant move was refused or failed (AB#9631). Nothing was written unless <see cref="Code" /> is
///     <see cref="TenantMoveErrorCodes.OutcomeUnknown" />.
/// </summary>
public sealed class TenantMoveException : Exception
{
    /// <summary>Constructor.</summary>
    public TenantMoveException(string code, string step, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Step = step;
    }

    /// <summary>One of <see cref="TenantMoveErrorCodes" />.</summary>
    public string Code { get; }

    /// <summary>One of <see cref="TenantMoveSteps" />: where the move stopped.</summary>
    public string Step { get; }
}

/// <summary>One registry write of a tenant move: the registry it changes and what happens there.</summary>
/// <param name="RegistryTenantId">The tenant whose registry is written (the system tenant for the platform registry).</param>
/// <param name="Change"><c>update</c>, <c>insert</c> or <c>delete</c>.</param>
/// <param name="Description">One line for humans.</param>
public sealed record TenantMoveRegistryChange(string RegistryTenantId, string Change, string Description);

/// <summary>
///     The plan (dry run) or the result of a tenant move (AB#9631).
/// </summary>
/// <param name="TenantId">The moved tenant (normalized).</param>
/// <param name="DatabaseName">Its database; never dropped, renamed or written by the move.</param>
/// <param name="OldParentTenantId">The parent before the move (the system tenant id for a top-level tenant).</param>
/// <param name="NewParentTenantId">The parent after the move.</param>
/// <param name="RegistryChanges">The registry writes, in the order they run.</param>
/// <param name="FormerAncestors">
///     Tenants that are ancestors of the tenant before the move and are not after it, nearest first. Identity providers and
///     mirrored clients in <paramref name="MovedTenantIds" /> that name one of them lose their ancestor trust.
/// </param>
/// <param name="MovedTenantIds">The tenant and all its registered descendants: they all move with it.</param>
/// <param name="DryRun">True when nothing was written.</param>
/// <param name="Moved">True when the move is committed.</param>
public sealed record TenantMovePlan(
    string TenantId,
    string DatabaseName,
    string OldParentTenantId,
    string NewParentTenantId,
    IReadOnlyList<TenantMoveRegistryChange> RegistryChanges,
    IReadOnlyList<string> FormerAncestors,
    IReadOnlyList<string> MovedTenantIds,
    bool DryRun,
    bool Moved);
