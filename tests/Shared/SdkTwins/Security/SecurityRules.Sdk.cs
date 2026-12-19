using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Security.Sdk;

namespace Xrmd.Security;

// The test copies of the SDK twins of the Security rules (S.2i1, Decision 5). Each converts its arguments in with a mirror of the call
// and runs the model member.

/// <summary>The test copy of the SDK twin of <see cref="SystemTableRules"/> (S.2i1, Decision 5).</summary>
internal static class SdkSystemTableRules
{
    /// <summary>The write messages the model member knows, by lower-cased name (its own first check).</summary>
    private static readonly HashSet<string> Messages = new(StringComparer.Ordinal)
    {
        "create", "update", "delete", "assign", "associate", "disassociate", "addmembersteam", "removemembersteam", "grantaccess",
        "modifyaccess",
    };

    /// <summary>
    /// The SDK twin of <see cref="SystemTableRules.EnforceAsync(Xrmd.Model.Messages.Request, Caller, Guid, SecurityCache, IMetadataStore, DataSession, CancellationToken)"/>.
    /// The request is read in as a copy; the rules change nothing in it. A message these rules do not know is passed without being read in.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static Task EnforceAsync(OrganizationRequest request, Caller caller, Guid systemUserId, SecurityCache cache,
        IMetadataStore store, DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(session);
        if (!Messages.Contains(request.RequestName?.ToLowerInvariant() ?? "")) return Task.CompletedTask;
        return SystemTableRules.EnforceAsync(new SdkMirror().In(request)!, caller, systemUserId, cache, store, session, ct);
    }
}

/// <summary>The test copy of the SDK twin of <see cref="CurrencyRules"/> (S.2i1, Decision 5).</summary>
internal static class SdkCurrencyRules
{
    /// <summary>The SDK twin of <see cref="CurrencyRules.DemandRateInRange(Xrmd.Model.Records.Record)"/>.</summary>
    /// <exception cref="XrmdFaultException">InvalidExchangeRate (400).</exception>
    public static void DemandRateInRange(Entity target)
    {
        ArgumentNullException.ThrowIfNull(target);
        CurrencyRules.DemandRateInRange((Xrmd.Model.Records.Record)new SdkMirror().In(target)!);
    }
}

/// <summary>The test copy of the SDK constructor of <see cref="AccessTeamRules.RecordTeamTarget"/> (S.2i1, Decision 5).</summary>
internal static class SdkAccessTeamRules
{
    /// <summary>The record team target of an SDK table: the table's model, the mask as the model mask.</summary>
    public static AccessTeamRules.RecordTeamTarget RecordTeamTarget(EntityMetadata table, Guid recordId, Guid userId, Guid templateId,
        AccessRights mask, Guid? owningBusinessUnit) =>
        new(table.ToModel(), recordId, userId, templateId, mask.ToModel(), owningBusinessUnit);
}

/// <summary>The test copy of the SDK twin of <see cref="SecurityAdministration.FromGrants"/> (S.2i1, Decision 5).</summary>
internal static class SdkSecurityAdministration
{
    /// <summary>
    /// The privileges of SDK <see cref="RolePrivilege"/>s (<see cref="SecurityAdministration.FromGrants"/> of their model values; the
    /// depth is cast by value, so one that is not an SDK depth stays undefined and gives <see cref="DepthMask.None"/>).
    /// </summary>
    public static IReadOnlyList<(Guid PrivilegeId, DepthMask Depth)> FromSdk(IEnumerable<RolePrivilege?> privileges)
    {
        ArgumentNullException.ThrowIfNull(privileges);
        return SecurityAdministration.FromGrants(privileges.Select(p => p is null
            ? null
            : new PrivilegeGrant(p.PrivilegeId, p.PrivilegeName, p.BusinessUnitId, (PrivilegeScope)(int)p.Depth)));
    }
}

/// <summary>The test copies of the SDK twins of the instance members of <see cref="SecurityAdministration"/> (S.2i1, Decision 5).</summary>
internal static class SdkSecurityAdministrationTestExtensions
{
    /// <summary>The SDK twin of <see cref="SecurityAdministration.AddRoleAsync(DataSession, RecordReference, Guid, CancellationToken)"/>.</summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static Task AddRoleAsync(this SecurityAdministration admin, DataSession s, EntityReference principal, Guid roleId,
        CancellationToken ct) =>
        admin.AddRoleAsync(s, Principal(principal), roleId, ct);

    /// <summary>The SDK twin of <see cref="SecurityAdministration.RemoveRoleAsync(DataSession, RecordReference, Guid, CancellationToken)"/>.</summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static Task<bool> RemoveRoleAsync(this SecurityAdministration admin, DataSession s, EntityReference principal, Guid roleId,
        CancellationToken ct) =>
        admin.RemoveRoleAsync(s, Principal(principal), roleId, ct);

    /// <summary>
    /// The SDK twin of <see cref="SecurityAdministration.RoleGrantsAsync"/>: the grants as the SDK <see cref="RolePrivilege"/>s it
    /// answered before (depth, privilege id, the role's business unit).
    /// </summary>
    /// <exception cref="XrmdFaultException">404 when the role does not exist.</exception>
    public static async Task<IReadOnlyList<RolePrivilege>> RolePrivilegesAsync(this SecurityAdministration admin, DataSession s,
        Guid roleId, CancellationToken ct) =>
        [.. (await admin.RoleGrantsAsync(s, roleId, ct)).Select(g => new RolePrivilege((int)g.Depth, g.PrivilegeId, g.BusinessUnitId))];

    /// <summary>The model of an SDK principal, read in (null stays null, for the model member's own argument check).</summary>
    private static RecordReference Principal(EntityReference principal) => (RecordReference)new SdkMirror().In(principal)!;
}
