namespace Xrmd.Model.Records;

// S.2f5c (Decision 3): the model twins of the change tracking answer of RetrieveEntityChanges. The class names are our own, the
// member names the SDK's public ones. The page carries the members xrmverse's change tracker sets; an SDK page holding anything
// else (a non-default RecordCountLessThanMarv, extension data) has no twin and crosses as itself. A
// ChangedRecord with no record, or a RemovedRecord with no reference, writes out to an SDK page that has no twin on the next read-in, so
// the model side then holds that page as itself; nothing is lost.

/// <summary>Our counterpart of the SDK's <c>BusinessEntityChanges</c>: one page of the changes of a tracked table.</summary>
public sealed class RecordChanges
{
    /// <summary>The changes of the page: the new or updated records, then the removed ones.</summary>
    public IList<RecordChange> Changes { get; } = new List<RecordChange>();

    /// <summary>The token of this read, to send as the <c>DataVersion</c> of the next sync.</summary>
    public string? DataToken { get; set; }

    /// <summary>Whether more changes follow this page.</summary>
    public bool MoreRecords { get; set; }

    /// <summary>The cookie of this page, to send back to read the next one.</summary>
    public string? PagingCookie { get; set; }

    /// <summary>The version of the metadata the page was read at.</summary>
    public string? GlobalMetadataVersion { get; set; }
}

/// <summary>Our counterpart of the SDK's changed item: one change of a page.</summary>
public abstract class RecordChange
{
    // Only the two kinds below: each has an SDK counterpart that the converters and the mirror write.
    private protected RecordChange() { }
}

/// <summary>Our counterpart of the SDK's <c>NewOrUpdatedItem</c> (its <c>Type</c> <c>NewOrUpdated</c>): a new or updated record.</summary>
public sealed class ChangedRecord : RecordChange
{
    /// <summary>The new or updated record.</summary>
    public Record? NewOrUpdatedEntity { get; set; }
}

/// <summary>Our counterpart of the SDK's <c>RemovedOrDeletedItem</c> (its <c>Type</c> <c>RemoveOrDeleted</c>): a removed record.</summary>
public sealed class RemovedRecord : RecordChange
{
    /// <summary>The reference of the removed record.</summary>
    public RecordReference? RemovedItem { get; set; }
}
