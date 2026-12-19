using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security.Sdk;

namespace Xrmd.Security;

// The test copies of the SDK twins of the security core (S.2i1, Decision 5): the SDK-typed members of earlier versions, with the same
// signatures, delegating to the model members after ToModel().

/// <summary>The test copies of the SDK twins of <see cref="AccessEvaluator"/> (S.2i1, Decision 5).</summary>
internal static class SdkAccessEvaluator
{
    /// <summary>The SDK twin of <see cref="AccessEvaluator.HasAccess(SecurityProfile, BusinessUnitTree, Xrmd.Model.Metadata.TableDefinition, DepthMask, RecordOwnership, Xrmd.Model.Security.AccessMask, Xrmd.Model.Security.AccessMask)"/>.</summary>
    public static bool HasAccess(SecurityProfile p, BusinessUnitTree tree, EntityMetadata entity, DepthMask depth,
        RecordOwnership owner, AccessRights right, AccessRights sharedMask)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return AccessEvaluator.HasAccess(p, tree, entity.ToModel(), depth, owner, right.ToModel(), sharedMask.ToModel());
    }

    /// <summary>The SDK twin of <c>HasHierarchyAccess</c> on the model.</summary>
    public static bool HasHierarchyAccess(SecurityProfile p, EntityMetadata entity, RecordOwnership owner, AccessRights right,
        AccessRights reportShares)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return AccessEvaluator.HasHierarchyAccess(p, entity.ToModel(), owner, right.ToModel(), reportShares.ToModel());
    }
}

/// <summary>The test copies of the SDK twins of <see cref="PrivilegeNames"/> (S.2i1, Decision 5).</summary>
internal static class SdkPrivilegeNames
{
    /// <summary>The SDK twin of <c>Stem</c> on the model.</summary>
    public static string Stem(EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return PrivilegeNames.Stem(entity.ToModel());
    }

    /// <summary>The SDK twin of <c>For</c> on the model.</summary>
    public static string For(AccessRights right, EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return PrivilegeNames.For(right.ToModel(), entity.ToModel());
    }
}

/// <summary>
/// The SDK twin of <see cref="HierarchyReach.Covers(Xrmd.Model.Metadata.TableDefinition)"/>, an extension so call sites stay unchanged.
/// The test copy of the product class of that name (S.2i1, Decision 5).
/// </summary>
internal static class SdkHierarchyReach
{
    public static bool Covers(this HierarchyReach reach, EntityMetadata entity)
    {
        ArgumentNullException.ThrowIfNull(reach);
        ArgumentNullException.ThrowIfNull(entity);
        return reach.Covers(entity.ToModel());
    }
}

/// <summary>The test copy of the SDK twin of <see cref="DepthMasks"/> (S.2i1, Decision 5).</summary>
internal static class SdkDepthMasks
{
    /// <summary>The mask of an SDK depth: Basic 0→1, Local 1→2, Deep 2→4, Global 3→8.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not one of the four SDK depths (the model member throws with ParamName "depth").</exception>
    public static DepthMask FromSdk(PrivilegeDepth depth) => DepthMasks.From((Xrmd.Model.Security.PrivilegeScope)(int)depth);
}

/// <summary>The test copy of the SDK twin of <see cref="UserPrivileges"/> (S.2i1, Decision 5).</summary>
internal static class SdkUserPrivileges
{
    /// <summary>The SDK twin of <c>CombineGrants</c>: the grants as <see cref="RolePrivilege"/>.</summary>
    public static IReadOnlyList<RolePrivilege> Combine(Guid businessUnitId, IEnumerable<UserPrivileges.Row> rows) =>
        [.. UserPrivileges.CombineGrants(businessUnitId, rows).Select(g => g.ToSdk())];
}
