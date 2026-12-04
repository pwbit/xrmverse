using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Records;

namespace Xrmd.WebApi;

// S.2f6b2a (Decision 5): the SDK half of the delta queries. The door answers the page a post-operation step left in EntityChanges as
// it is; a page with no model twin (S.2f5c: an item with a null record or reference, a non-default RecordCountLessThanMarv, extension
// data, a subclass) stays an SDK BusinessEntityChanges. This shim reads it into the model page the delta writes. It goes with S.2i,
// when a step can no longer leave an SDK page.

internal static partial class DeltaQuery
{
    /// <summary>
    /// The page of a RetrieveEntityChanges answer: a <see cref="RecordChanges"/> as it is; an SDK <see cref="BusinessEntityChanges"/>
    /// copied into a new <see cref="RecordChanges"/> item by item (a null record or reference kept null; a null item, or one of another
    /// type, as a null entry) with the members the delta writes (<c>DataToken</c>, <c>MoreRecords</c>, <c>PagingCookie</c>,
    /// <c>GlobalMetadataVersion</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">No page; or an SDK page whose <c>Changes</c> is null, which is not read as an empty
    /// page (the delta and its <c>$count</c> fail on it as they did on the SDK page).</exception>
    internal static RecordChanges PageOf(object? value)
    {
        switch (value)
        {
            case RecordChanges page:
                return page;
            case BusinessEntityChanges sdk:
                var items = sdk.Changes ?? throw new InvalidOperationException("RetrieveEntityChanges returned a page with no Changes.");
                var copy = new RecordChanges
                {
                    DataToken = sdk.DataToken,
                    MoreRecords = sdk.MoreRecords,
                    PagingCookie = sdk.PagingCookie,
                    GlobalMetadataVersion = sdk.GlobalMetadataVersion,
                };
                foreach (var item in items)
                    copy.Changes.Add(item switch
                    {
                        NewOrUpdatedItem changed => new ChangedRecord { NewOrUpdatedEntity = changed.NewOrUpdatedEntity?.ToModel() },
                        RemovedOrDeletedItem removed => new RemovedRecord { RemovedItem = removed.RemovedItem?.ToModel() },
                        // A null item, or an item of another type: a null entry, which the delta GET skips and its $count counts,
                        // as they did with the SDK item.
                        _ => null!,
                    });
                return copy;
            default:
                throw new InvalidOperationException("RetrieveEntityChanges returned no EntityChanges.");
        }
    }
}
