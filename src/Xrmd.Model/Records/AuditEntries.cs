using Xrmd.Model.Security;

namespace Xrmd.Model.Records;

// S.2f2 (Decision 2): the model twins of the audit answers. The class names are our own, the member names the SDK's public ones.
// Each twin carries exactly the members xrmverse's audit reader sets; the members it never sets (the invalid new values and
// privileges, the label language) are not carried, so an SDK object a twin is written into keeps its own values for them.

/// <summary>Our counterpart of the SDK's audit detail: one audit row and its change.</summary>
public abstract class AuditEntry
{
    // Only the four kinds below: each has an SDK counterpart that the converters and the mirror write.
    private protected AuditEntry() { }

    /// <summary>The audit row as an <c>audit</c> record.</summary>
    public Record? AuditRecord { get; set; }
}

/// <summary>Our counterpart of the SDK's attribute audit detail: the column values before and after a change.</summary>
public sealed class AttributeAuditEntry : AuditEntry
{
    public Record? OldValue { get; set; }

    public Record? NewValue { get; set; }

    /// <summary>The logical names of the stored columns the table no longer has, keyed by position (in insertion order).</summary>
    public IDictionary<int, string> DeletedAttributes { get; } = new Dictionary<int, string>();
}

/// <summary>Our counterpart of the SDK's relationship audit detail: an associate or disassociate.</summary>
public sealed class RelationshipAuditEntry : AuditEntry
{
    public string? RelationshipName { get; set; }

    public IList<RecordReference> TargetRecords { get; } = new List<RecordReference>();
}

/// <summary>Our counterpart of the SDK's share audit detail: a principal's access before and after a share.</summary>
public sealed class ShareAuditEntry : AuditEntry
{
    public RecordReference? Principal { get; set; }

    public AccessMask OldPrivileges { get; set; }

    public AccessMask NewPrivileges { get; set; }
}

/// <summary>Our counterpart of the SDK's role privilege audit detail: a role's privileges before and after a change.</summary>
public sealed class RolePrivilegeAuditEntry : AuditEntry
{
    public PrivilegeGrant[]? OldRolePrivileges { get; set; }

    public PrivilegeGrant[]? NewRolePrivileges { get; set; }
}

/// <summary>Our counterpart of the SDK's audit detail collection: one page of a change history.</summary>
public sealed class AuditEntryCollection
{
    public IList<AuditEntry> AuditDetails { get; } = new List<AuditEntry>();

    public bool MoreRecords { get; set; }

    public string? PagingCookie { get; set; }

    public int TotalRecordCount { get; set; }
}
