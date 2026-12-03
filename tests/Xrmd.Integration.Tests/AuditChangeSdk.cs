using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Audit;
using Xrmd.Model.Security;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The stored change data as SDK values, for the tests that decode an <c>audit.changedata</c> and assert on SDK types (S.2f1, Task 2):
/// <see cref="ChangeData.Deserialize"/> reads model values since then, and this twin converts them exactly as the audit reader's edge
/// does (values through <see cref="SdkRecords.ValueToSdk"/>, references through their SDK copy, masks by number, privileges through
/// the SDK privilege's constructor of depth, id and business unit).
/// </summary>
internal static class AuditChangeSdk
{
    /// <summary>The change stored as <paramref name="changeData"/>, in today's SDK shapes.</summary>
    public static SdkAuditChange Deserialize(string changeData) => ChangeData.Deserialize(changeData) switch
    {
        AttributeChange a => new SdkAttributeChange(Values(a.Old), Values(a.New)),
        RelationshipChange r => new SdkRelationshipChange(r.Relationship, [.. r.Targets.Select(t => t.ToSdk())]),
        ShareChange s => new SdkShareChange(s.Principal.ToSdk(), (AccessRights)(int)s.Old, (AccessRights)(int)s.New),
        RolePrivilegesChange p => new SdkRolePrivilegesChange([.. p.Old.Select(Privilege)], [.. p.New.Select(Privilege)]),
        var other => throw new NotSupportedException($"The audit change '{other.GetType().Name}' has no SDK twin."),
    };

    private static Dictionary<string, object?> Values(IReadOnlyDictionary<string, object?> values) =>
        values.ToDictionary(v => v.Key, v => SdkRecords.ValueToSdk(v.Value), StringComparer.Ordinal);

    private static RolePrivilege Privilege(PrivilegeGrant grant) => new((int)grant.Depth, grant.PrivilegeId, grant.BusinessUnitId);
}

/// <summary>The SDK twin of <see cref="AuditChange"/>.</summary>
internal abstract record SdkAuditChange;

/// <summary>The SDK twin of <see cref="AttributeChange"/>: the values as SDK values.</summary>
internal sealed record SdkAttributeChange(IReadOnlyDictionary<string, object?> Old, IReadOnlyDictionary<string, object?> New) : SdkAuditChange;

/// <summary>The SDK twin of <see cref="RelationshipChange"/>.</summary>
internal sealed record SdkRelationshipChange(string Relationship, IReadOnlyList<EntityReference> Targets) : SdkAuditChange;

/// <summary>The SDK twin of <see cref="ShareChange"/>.</summary>
internal sealed record SdkShareChange(EntityReference Principal, AccessRights Old, AccessRights New) : SdkAuditChange;

/// <summary>The SDK twin of <see cref="RolePrivilegesChange"/>.</summary>
internal sealed record SdkRolePrivilegesChange(IReadOnlyList<RolePrivilege> Old, IReadOnlyList<RolePrivilege> New) : SdkAuditChange;
