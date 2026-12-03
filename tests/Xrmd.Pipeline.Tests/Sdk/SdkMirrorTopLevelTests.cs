using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Serialization;
using ChangedRecord = Xrmd.Model.Records.ChangedRecord;
using Record = Xrmd.Model.Records.Record;
using RecordChanges = Xrmd.Model.Records.RecordChanges;
using RecordReference = Xrmd.Model.Records.RecordReference;
using RemovedRecord = Xrmd.Model.Records.RemovedRecord;

namespace Xrmd.Pipeline.Tests.Sdk;

/// <summary>
/// S.2f5c, Task 2 (Decision 2): a top-level value (directly in a request's parameters, a response's results or a context bag crossed
/// whole) that is a <c>PagingInfo</c> crosses the mirror as its <see cref="QueryPaging"/> twin, by instance, and the converters copy it
/// to a <see cref="QueryPaging"/>; the same value anywhere else keeps the value rule (its own twin). Task 3 (Decision 3): a top-level
/// <c>BusinessEntityChanges</c> the model can carry whole crosses as its <see cref="RecordChanges"/> twin in the same way.
/// </summary>
public class SdkMirrorTopLevelTests
{
    private static PagingInfo AllFive(int count = 4) => new()
    {
        PageNumber = 3, Count = count, PagingCookie = "<cookie page=\"2\" />", ReturnTotalRecordCount = true, ReturnRecordCountLessThanMarv = true,
    };

    private static void AssertFive(QueryPaging paging, int count = 4)
    {
        Assert.Equal(3, paging.PageNumber);
        Assert.Equal(count, paging.Count);
        Assert.Equal("<cookie page=\"2\" />", paging.PagingCookie);
        Assert.True(paging.ReturnTotalRecordCount);
        Assert.True(paging.ReturnRecordCountLessThanMarv);
    }

    private static void AssertFive(PagingInfo paging, int count = 4)
    {
        Assert.Equal(3, paging.PageNumber);
        Assert.Equal(count, paging.Count);
        Assert.Equal("<cookie page=\"2\" />", paging.PagingCookie);
        Assert.True(paging.ReturnTotalRecordCount);
        Assert.True(paging.ReturnRecordCountLessThanMarv);
    }

    [Fact]
    public void Top_level_paging_is_a_twin()
    {
        var mirror = new SdkMirror();
        var p = AllFive();
        var request = new OrganizationRequest("RetrieveEntityChanges") { ["PageInfo"] = p };

        var model = mirror.In(request)!;
        var paging = Assert.IsType<QueryPaging>(model.Parameters["PageInfo"]);
        AssertFive(paging);

        paging.Count = 9;
        var back = mirror.Out(model)!;
        Assert.Same(request, back);
        Assert.Same(p, back["PageInfo"]);
        Assert.Equal(9, p.Count);

        // A context bag read in alone is a top-level bag too.
        var p2 = AllFive();
        var bag = new ParameterCollection { ["x"] = p2 };
        var modelBag = mirror.In(bag)!;
        var twin = Assert.IsType<QueryPaging>(modelBag["x"]);
        AssertFive(twin);
        twin.Count = 11;
        Assert.Same(bag, mirror.Out(modelBag));
        Assert.Same(p2, bag["x"]);
        Assert.Equal(11, p2.Count);

        // The results of a response are a top-level bag as well.
        var p3 = AllFive();
        var response = new OrganizationResponse { ResponseName = "Probe", Results = { ["PagingInfo"] = p3 } };
        var modelResponse = mirror.In(response)!;
        var twin3 = Assert.IsType<QueryPaging>(modelResponse.Results["PagingInfo"]);
        twin3.Count = 13;
        Assert.Same(response, mirror.Out(modelResponse));
        Assert.Same(p3, response.Results["PagingInfo"]);
        Assert.Equal(13, p3.Count);
    }

    [Fact]
    public void Paging_elsewhere_stays_its_own_twin()
    {
        var mirror = new SdkMirror();
        var inAttribute = AllFive();
        var inBag = AllFive();
        var filter = new FilterExpression();
        var query = new QueryExpression("account") { PageInfo = AllFive() };
        var request = new OrganizationRequest("Probe")
        {
            ["Target"] = new Entity("account") { ["p"] = inAttribute },
            ["Bag"] = new ParameterCollection { ["p"] = inBag },
            ["Filter"] = filter,
            ["Query"] = query,
        };

        var model = mirror.In(request)!;
        Assert.Same(inAttribute, ((Record)model.Parameters["Target"]!)["p"]);
        Assert.Same(inBag, ((ParameterBag)model.Parameters["Bag"]!)["p"]);
        Assert.Same(filter, model.Parameters["Filter"]);
        AssertFive(Assert.IsType<QueryPaging>(Assert.IsType<RecordQuery>(model.Parameters["Query"]).Paging));

        var back = mirror.Out(model)!;
        Assert.Same(inAttribute, ((Entity)back["Target"])["p"]);
        Assert.Same(inBag, ((ParameterCollection)back["Bag"])["p"]);
        Assert.Same(filter, back["Filter"]);
        Assert.Same(query, back["Query"]);
    }

    [Fact]
    public void Copies_follow_the_top_level_rule()
    {
        var inAttribute = AllFive();
        var request = new OrganizationRequest("Probe") { ["PageInfo"] = AllFive(), ["Target"] = new Entity("account") { ["p"] = inAttribute } };

        var model = request.ToModel();
        AssertFive(Assert.IsType<QueryPaging>(model.Parameters["PageInfo"]));
        Assert.Same(inAttribute, ((Record)model.Parameters["Target"]!)["p"]);
        var sdk = model.ToSdk();
        AssertFive(Assert.IsType<PagingInfo>(sdk["PageInfo"]));
        Assert.NotSame(request["PageInfo"], sdk["PageInfo"]);

        var response = new OrganizationResponse { ResponseName = "Probe", Results = { ["PagingInfo"] = AllFive() } };
        AssertFive(Assert.IsType<QueryPaging>(response.ToModel().Results["PagingInfo"]));
        AssertFive(Assert.IsType<PagingInfo>(response.ToModel().ToSdk().Results["PagingInfo"]));

        var contextAttribute = AllFive();
        var context = new RemoteExecutionContext
        {
            InputParameters = { ["p"] = AllFive(), ["Target"] = new Entity("account") { ["p"] = contextAttribute } },
            OutputParameters = { ["o"] = AllFive() },
            SharedVariables = { ["s"] = AllFive() },
        };
        var remote = context.ToModel();
        AssertFive(Assert.IsType<QueryPaging>(remote.InputParameters["p"]));
        AssertFive(Assert.IsType<QueryPaging>(remote.OutputParameters["o"]));
        AssertFive(Assert.IsType<QueryPaging>(remote.SharedVariables["s"]));
        Assert.Same(contextAttribute, ((Record)remote.InputParameters["Target"]!)["p"]);
        var sdkContext = remote.ToSdk();
        AssertFive(Assert.IsType<PagingInfo>(sdkContext.InputParameters["p"]));
        AssertFive(Assert.IsType<PagingInfo>(sdkContext.OutputParameters["o"]));
        AssertFive(Assert.IsType<PagingInfo>(sdkContext.SharedVariables["s"]));

        Assert.False(ModelSet.CanCarry(new RemoteContext { InputParameters = { ["p"] = new QueryPaging { Count = 1 } } }));

        Assert.IsType<QueryPaging>(SdkMessages.TopValueToModel(AllFive()));
        Assert.IsType<PagingInfo>(SdkMessages.TopValueToSdk(new QueryPaging()));
        Assert.Equal("x", SdkMessages.TopValueToModel("x"));
    }

    // ---- Task 3: the change page ------------------------------------------------------------------------------------------------

    private static readonly Guid Row1 = new("d0d0d0d0-0000-4000-8000-000000f5c701"), Row2 = new("d0d0d0d0-0000-4000-8000-000000f5c702");

    private static BusinessEntityChanges Page(params IChangedItem[] items) => new()
    {
        Changes = [.. items], DataToken = "7!2026-12-03 10:00:00", MoreRecords = true, PagingCookie = "8!u!7!1", GlobalMetadataVersion = "g1",
    };

    private static NewOrUpdatedItem Updated(Guid id, string name) =>
        new(ChangeType.NewOrUpdated, new Entity("account", id) { ["name"] = name });

    private static RemovedOrDeletedItem Removed(Guid id) => new(ChangeType.RemoveOrDeleted, new EntityReference("account", id));

    private static void AssertScalars(RecordChanges page)
    {
        Assert.Equal("7!2026-12-03 10:00:00", page.DataToken);
        Assert.True(page.MoreRecords);
        Assert.Equal("8!u!7!1", page.PagingCookie);
        Assert.Equal("g1", page.GlobalMetadataVersion);
    }

    [Fact]
    public void Change_page_is_a_twin()
    {
        var mirror = new SdkMirror();
        var updated = Updated(Row1, "a");
        var removed = Removed(Row2);
        var page = Page(updated, removed);
        var items = page.Changes;
        var entity = updated.NewOrUpdatedEntity;
        var reference = removed.RemovedItem;
        var response = new OrganizationResponse { ResponseName = "RetrieveEntityChanges", Results = { ["EntityChanges"] = page } };

        var model = mirror.In(response)!;
        var changes = Assert.IsType<RecordChanges>(model.Results["EntityChanges"]);
        AssertScalars(changes);
        Assert.Equal(2, changes.Changes.Count);
        var changed = Assert.IsType<ChangedRecord>(changes.Changes[0]);
        Assert.Equal(Row1, changed.NewOrUpdatedEntity!.Id);
        Assert.Equal("a", changed.NewOrUpdatedEntity["name"]);
        var gone = Assert.IsType<RemovedRecord>(changes.Changes[1]);
        Assert.Equal("account", gone.RemovedItem!.LogicalName);
        Assert.Equal(Row2, gone.RemovedItem.Id);

        changes.DataToken = "changed";
        changed.NewOrUpdatedEntity["name"] = "b";
        Assert.Same(response, mirror.Out(model));
        Assert.Same(page, response.Results["EntityChanges"]);
        Assert.Equal("changed", page.DataToken);
        Assert.Same(items, page.Changes);
        Assert.Same(updated, page.Changes[0]);
        Assert.Same(removed, page.Changes[1]);
        Assert.Same(entity, updated.NewOrUpdatedEntity);
        Assert.Same(reference, removed.RemovedItem);
        Assert.Equal("b", entity["name"]);
        Assert.Equal(ChangeType.NewOrUpdated, updated.Type);
        Assert.Equal(ChangeType.RemoveOrDeleted, removed.Type);

        changes.Changes.RemoveAt(0);
        Assert.Same(response, mirror.Out(model));
        Assert.Same(items, page.Changes);
        Assert.Same(removed, Assert.Single(page.Changes));

        // A model page with no SDK twin is written out into a plain page and plain items.
        var fresh = new RecordChanges { DataToken = "t" };
        fresh.Changes.Add(new ChangedRecord { NewOrUpdatedEntity = new Record { LogicalName = "account", Id = Row1 } });
        fresh.Changes.Add(new RemovedRecord { RemovedItem = new RecordReference { LogicalName = "account", Id = Row2 } });
        var sdk = Assert.IsType<BusinessEntityChanges>(mirror.Out(new Response { Name = "RetrieveEntityChanges", Results = { ["EntityChanges"] = fresh } })!.Results["EntityChanges"]);
        Assert.Equal("t", sdk.DataToken);
        Assert.Equal(ChangeType.NewOrUpdated, Assert.IsType<NewOrUpdatedItem>(sdk.Changes[0]).Type);
        Assert.Equal(ChangeType.RemoveOrDeleted, Assert.IsType<RemovedOrDeletedItem>(sdk.Changes[1]).Type);
        Assert.True(mirror.IsPlainTwin(fresh));
    }

    [Fact]
    public void Pages_the_model_cannot_carry_stay_their_own_twin()
    {
        var mirror = new SdkMirror();
        var noChanges = new BusinessEntityChanges { DataToken = "replaced" };
        var nullEntity = Page(Updated(Row1, "a"), new NewOrUpdatedItem(ChangeType.NewOrUpdated, null));
        var mismatched = Page(new NewOrUpdatedItem(ChangeType.RemoveOrDeleted, new Entity("account", Row1)));
        var nullItem = Page(Updated(Row1, "a"));
        nullItem.Changes.Add(null);
        var nullReference = Page(new RemovedOrDeletedItem(ChangeType.RemoveOrDeleted, null));
        var inAttribute = Page(Updated(Row1, "a"));
        var inBag = Page(Updated(Row1, "a"));
        var request = new OrganizationRequest("Probe")
        {
            ["NoChanges"] = noChanges, ["NullEntity"] = nullEntity, ["Mismatched"] = mismatched, ["NullItem"] = nullItem,
            ["NullReference"] = nullReference,
            ["Target"] = new Entity("account") { ["p"] = inAttribute },
            ["Bag"] = new ParameterCollection { ["p"] = inBag },
        };

        var model = mirror.In(request)!;
        Assert.Same(noChanges, model.Parameters["NoChanges"]);
        Assert.Same(nullEntity, model.Parameters["NullEntity"]);
        Assert.Same(mismatched, model.Parameters["Mismatched"]);
        Assert.Same(nullItem, model.Parameters["NullItem"]);
        Assert.Same(nullReference, model.Parameters["NullReference"]);
        Assert.Same(inAttribute, ((Record)model.Parameters["Target"]!)["p"]);
        Assert.Same(inBag, ((ParameterBag)model.Parameters["Bag"]!)["p"]);

        var back = mirror.Out(model)!;
        Assert.Same(request, back);
        Assert.Same(noChanges, back["NoChanges"]);
        Assert.Same(nullEntity, back["NullEntity"]);
        Assert.Same(inAttribute, ((Entity)back["Target"])["p"]);
        Assert.Same(inBag, ((ParameterCollection)back["Bag"])["p"]);

        // A twinned page that a step makes uncarriable (an item with a null entity appended) is its own twin from then on.
        var page = Page(Updated(Row1, "a"));
        var response = new OrganizationResponse { ResponseName = "RetrieveEntityChanges", Results = { ["EntityChanges"] = page } };
        var modelResponse = mirror.In(response)!;
        Assert.IsType<RecordChanges>(modelResponse.Results["EntityChanges"]);
        page.Changes.Add(new NewOrUpdatedItem(ChangeType.NewOrUpdated, null));
        modelResponse = mirror.In(response)!;
        Assert.Same(page, modelResponse.Results["EntityChanges"]);
        Assert.Same(response, mirror.Out(modelResponse));
        Assert.Same(page, response.Results["EntityChanges"]);
        Assert.Equal(2, page.Changes.Count);

        // A page holding what the model does not (RecordCountLessThanMarv, extension data) is its own twin too.
        var counted = Page(Updated(Row1, "a"));
        counted.RecordCountLessThanMarv = 5;
        var extended = Page(Updated(Row1, "a"));
        extended.ExtensionData = (System.Runtime.Serialization.ExtensionDataObject)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(System.Runtime.Serialization.ExtensionDataObject));
        var extendedItem = Page(Updated(Row1, "a"));
        ((NewOrUpdatedItem)extendedItem.Changes[0]).ExtensionData = extended.ExtensionData;
        var other = new OrganizationRequest("Probe") { ["Counted"] = counted, ["Extended"] = extended, ["ExtendedItem"] = extendedItem };
        var otherModel = mirror.In(other)!;
        Assert.Same(counted, otherModel.Parameters["Counted"]);
        Assert.Same(extended, otherModel.Parameters["Extended"]);
        Assert.Same(extendedItem, otherModel.Parameters["ExtendedItem"]);
        Assert.Same(counted, mirror.Out(otherModel)!["Counted"]);

        // The converters copy only a page they can carry.
        Assert.Same(noChanges, SdkMessages.TopValueToModel(noChanges));
        Assert.Same(nullEntity, SdkMessages.TopValueToModel(nullEntity));
        Assert.Same(inAttribute, ((Record)request.ToModel().Parameters["Target"]!)["p"]);
    }

    [Fact]
    public void Copies_convert_change_pages()
    {
        // The model page ChangeTracker.ToResponse answers for a page of one update and one deletion.
        var record = new Record { LogicalName = "account", Id = Row1, RowVersion = "42" };
        record["accountid"] = Row1;
        record["name"] = "a";
        var model = new RecordChanges { DataToken = "7!2026-12-03 10:00:00", MoreRecords = true, PagingCookie = "8!u!7!1", GlobalMetadataVersion = "g1" };
        model.Changes.Add(new ChangedRecord { NewOrUpdatedEntity = record });
        model.Changes.Add(new RemovedRecord { RemovedItem = new RecordReference { LogicalName = "account", Id = Row2 } });

        // What the change page bridge built for the same page (before S.2f5c Task 3), written out by hand: the items in order, the row as
        // a plain copy, the reference with its LogicalName and Id only.
        var expected = new BusinessEntityChanges
        {
            Changes =
            [
                new NewOrUpdatedItem(ChangeType.NewOrUpdated, new Entity("account", Row1) { RowVersion = "42", ["accountid"] = Row1, ["name"] = "a" }),
                new RemovedOrDeletedItem(ChangeType.RemoveOrDeleted, new EntityReference("account", Row2)),
            ],
            DataToken = "7!2026-12-03 10:00:00", MoreRecords = true, PagingCookie = "8!u!7!1", GlobalMetadataVersion = "g1",
        };

        var sdk = Assert.IsType<BusinessEntityChanges>(SdkMessages.TopValueToSdk(model));
        AssertSamePage(expected, sdk);
        Assert.NotSame(record, ((NewOrUpdatedItem)sdk.Changes[0]).NewOrUpdatedEntity);

        var back = Assert.IsType<RecordChanges>(SdkMessages.TopValueToModel(sdk));
        AssertScalars(back);
        Assert.Equal("a", Assert.IsType<ChangedRecord>(back.Changes[0]).NewOrUpdatedEntity!["name"]);
        Assert.Equal(Row2, Assert.IsType<RemovedRecord>(back.Changes[1]).RemovedItem!.Id);

        // The message and context converters follow the top-level rule.
        var response = new Response { Name = "RetrieveEntityChanges", Results = { ["EntityChanges"] = model } };
        AssertSamePage(expected, Assert.IsType<BusinessEntityChanges>(response.ToSdk().Results["EntityChanges"]));
        Assert.IsType<RecordChanges>(response.ToSdk().ToModel().Results["EntityChanges"]);
        var context = new RemoteExecutionContext { OutputParameters = { ["EntityChanges"] = expected } };
        var remote = context.ToModel();
        Assert.IsType<RecordChanges>(remote.OutputParameters["EntityChanges"]);
        AssertSamePage(expected, Assert.IsType<BusinessEntityChanges>(remote.ToSdk().OutputParameters["EntityChanges"]));
        Assert.False(ModelSet.CanCarry(remote));
    }

    [Fact]
    public void A_page_with_a_record_count_stays_an_sdk_page_through_the_copies()
    {
        var page = Page(Updated(Row1, "a"), Removed(Row2));
        page.RecordCountLessThanMarv = 5;

        Assert.Same(page, SdkMessages.TopValueToModel(page));
        var response = new OrganizationResponse { ResponseName = "RetrieveEntityChanges", Results = { ["EntityChanges"] = page } };
        var model = response.ToModel();
        Assert.Same(page, model.Results["EntityChanges"]);
        var back = Assert.IsType<BusinessEntityChanges>(model.ToSdk().Results["EntityChanges"]);
        Assert.Same(page, back);
        Assert.Equal(5, back.RecordCountLessThanMarv);

        var context = new RemoteExecutionContext { OutputParameters = { ["EntityChanges"] = page } };
        var remote = context.ToModel();
        Assert.Same(page, remote.OutputParameters["EntityChanges"]);
        Assert.Equal(5, Assert.IsType<BusinessEntityChanges>(remote.ToSdk().OutputParameters["EntityChanges"]).RecordCountLessThanMarv);
    }

    private static void AssertSamePage(BusinessEntityChanges expected, BusinessEntityChanges actual)
    {
        Assert.Equal(expected.DataToken, actual.DataToken);
        Assert.Equal(expected.MoreRecords, actual.MoreRecords);
        Assert.Equal(expected.PagingCookie, actual.PagingCookie);
        Assert.Equal(expected.GlobalMetadataVersion, actual.GlobalMetadataVersion);
        Assert.Equal(expected.RecordCountLessThanMarv, actual.RecordCountLessThanMarv);
        Assert.Null(actual.ExtensionData);
        Assert.IsType<BusinessEntityChangesCollection>(actual.Changes);
        Assert.Equal(expected.Changes.Count, actual.Changes.Count);
        for (var k = 0; k < expected.Changes.Count; k++)
        {
            Assert.Equal(expected.Changes[k].GetType(), actual.Changes[k].GetType());
            Assert.Equal(expected.Changes[k].Type, actual.Changes[k].Type);
            switch (expected.Changes[k])
            {
                case NewOrUpdatedItem e:
                    var row = ((NewOrUpdatedItem)actual.Changes[k]).NewOrUpdatedEntity;
                    Assert.Equal(typeof(Entity), row.GetType());
                    Assert.Equal(e.NewOrUpdatedEntity.LogicalName, row.LogicalName);
                    Assert.Equal(e.NewOrUpdatedEntity.Id, row.Id);
                    Assert.Equal(e.NewOrUpdatedEntity.RowVersion, row.RowVersion);
                    Assert.Equal(e.NewOrUpdatedEntity.Attributes.Select(a => (a.Key, a.Value)), row.Attributes.Select(a => (a.Key, a.Value)));
                    Assert.Empty(row.FormattedValues);
                    Assert.Empty(row.KeyAttributes);
                    Assert.Empty(row.RelatedEntities);
                    Assert.Null(row.EntityState);
                    break;
                case RemovedOrDeletedItem e:
                    var reference = ((RemovedOrDeletedItem)actual.Changes[k]).RemovedItem;
                    Assert.Equal(typeof(EntityReference), reference.GetType());
                    Assert.Equal(e.RemovedItem.LogicalName, reference.LogicalName);
                    Assert.Equal(e.RemovedItem.Id, reference.Id);
                    Assert.Null(reference.Name);
                    Assert.Null(reference.RowVersion);
                    Assert.Empty(reference.KeyAttributes);
                    break;
            }
        }
    }
}
