using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6b2a Task 4: <c>DeltaQuery.PageOf</c>, the page the delta reads from the answer of the organization service's model door. A
/// <see cref="RecordChanges"/> is read as it is; an SDK <see cref="BusinessEntityChanges"/> (a page a step left with no model twin) is
/// copied into a new <see cref="RecordChanges"/> item by item, with the members the delta writes; anything else fails as before.
/// <c>PageOf</c> is internal, so it is called by reflection, as <see cref="RecordJsonTests"/> calls <c>ValueJson</c>.
/// </summary>
public class DeltaPageTests
{
    private static readonly Guid Row1 = Guid.Parse("d0d0d0d0-0000-4000-8000-00000f6b2401");
    private static readonly Guid Row2 = Guid.Parse("d0d0d0d0-0000-4000-8000-00000f6b2402");

    private static readonly MethodInfo PageOfMethod =
        typeof(ODataJson).Assembly.GetType("Xrmd.WebApi.DeltaQuery")?.GetMethod("PageOf", BindingFlags.NonPublic | BindingFlags.Static, null,
            [typeof(object), typeof(IServiceProvider)], null)
        ?? throw new InvalidOperationException("DeltaQuery.PageOf(object, IServiceProvider) not found");

    /// <summary>The sender of the edge below; it lives as long as the test process.</summary>
    private static readonly WebhookSender Sender = new(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
        NullLogger<WebhookSender>.Instance);

    /// <summary>The services of a request: the chain's edge, as the host registers it.</summary>
    private static readonly IServiceProvider Services =
        new ServiceCollection().AddSingleton<IChainEdge>(new SdkChainEdge(Sender)).BuildServiceProvider();

    private static RecordChanges PageOf(object? value) => PageOf(value, Services);

    private static RecordChanges PageOf(object? value, IServiceProvider services)
    {
        try
        {
            return (RecordChanges)PageOfMethod.Invoke(null, [value, services])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }

    [Fact]
    public void Page_of_a_model_page_is_itself()
    {
        var page = new RecordChanges { DataToken = "t", MoreRecords = true, PagingCookie = "c", GlobalMetadataVersion = "g" };
        page.Changes.Add(new ChangedRecord { NewOrUpdatedEntity = new Record { LogicalName = "account", Id = Row1 } });

        PageOf(page).Should().BeSameAs(page);
    }

    [Fact]
    public void Page_of_an_sdk_page_copies_what_the_delta_reads()
    {
        var sdk = new BusinessEntityChanges
        {
            Changes =
            [
                new NewOrUpdatedItem(ChangeType.NewOrUpdated, new Entity("account", Row1) { ["name"] = "a", ["telephone1"] = "1" }),
                new NewOrUpdatedItem(ChangeType.NewOrUpdated, null),
                new RemovedOrDeletedItem(ChangeType.RemoveOrDeleted, new EntityReference("account", Row2)),
                new RemovedOrDeletedItem(ChangeType.RemoveOrDeleted, null),
            ],
            DataToken = "t",
            MoreRecords = true,
            PagingCookie = "c",
            GlobalMetadataVersion = "g",
            RecordCountLessThanMarv = 5,
        };

        var page = PageOf(sdk);

        page.DataToken.Should().Be("t");
        page.MoreRecords.Should().BeTrue();
        page.PagingCookie.Should().Be("c");
        page.GlobalMetadataVersion.Should().Be("g");
        page.Changes.Should().HaveCount(4);
        var changed = page.Changes[0].Should().BeOfType<ChangedRecord>().Subject.NewOrUpdatedEntity;
        changed.Should().NotBeNull();
        changed!.LogicalName.Should().Be("account");
        changed.Id.Should().Be(Row1);
        changed.Attributes.Should().Equal(new Dictionary<string, object?> { ["name"] = "a", ["telephone1"] = "1" });
        page.Changes[1].Should().BeOfType<ChangedRecord>().Which.NewOrUpdatedEntity.Should().BeNull();
        var removed = page.Changes[2].Should().BeOfType<RemovedRecord>().Subject.RemovedItem;
        removed.Should().NotBeNull();
        removed!.LogicalName.Should().Be("account");
        removed.Id.Should().Be(Row2);
        page.Changes[3].Should().BeOfType<RemovedRecord>().Which.RemovedItem.Should().BeNull();
    }

    /// <summary>
    /// An SDK page whose <c>Changes</c> is null (a step that puts a new <see cref="BusinessEntityChanges"/> with no item there) is not
    /// read as an empty page: the delta and its <c>$count</c> fail on it with a generic 500, as they did when they read the SDK page.
    /// </summary>
    [Fact]
    public void Page_with_no_changes_list_is_not_an_empty_page()
    {
        var call = () => PageOf(new BusinessEntityChanges { DataToken = "replaced" });

        call.Should().ThrowExactly<InvalidOperationException>().WithMessage("RetrieveEntityChanges returned a page with no Changes.");
    }

    /// <summary>
    /// A null item, or an item of a type that is neither <see cref="NewOrUpdatedItem"/> nor <see cref="RemovedOrDeletedItem"/>, is a
    /// null entry: the delta GET skips it and its <c>$count</c> counts it, as they did with the SDK item.
    /// </summary>
    [Fact]
    public void Page_keeps_an_item_of_no_known_kind_as_a_null_entry()
    {
        var sdk = new BusinessEntityChanges { Changes = [null!, new OtherItem(), new NewOrUpdatedItem(ChangeType.NewOrUpdated, new Entity("account", Row1))] };

        var page = PageOf(sdk);

        page.Changes.Should().HaveCount(3);
        page.Changes[0].Should().BeNull();
        page.Changes[1].Should().BeNull();
        page.Changes[2].Should().BeOfType<ChangedRecord>().Which.NewOrUpdatedEntity!.Id.Should().Be(Row1);
    }

    private sealed class OtherItem : IChangedItem
    {
        public ChangeType Type { get; set; } = ChangeType.NewOrUpdated;
    }

    [Fact]
    public void Page_of_anything_else_is_todays_failure()
    {
        foreach (var value in new object?[] { null, "x" })
        {
            var call = () => PageOf(value);
            call.Should().ThrowExactly<InvalidOperationException>(value?.ToString() ?? "null")
                .WithMessage("RetrieveEntityChanges returned no EntityChanges.");
        }
    }

    /// <summary>
    /// The edge is asked for only for a page that is not a model page (S.2i3b3b, Decision 5): with no edge among the services, a model
    /// page is itself and no page keeps its failure, while an SDK page asks the services for the edge.
    /// </summary>
    [Fact]
    public void PageOf_resolves_the_edge_only_for_a_page_that_is_not_a_model_page()
    {
        using var empty = new ServiceCollection().BuildServiceProvider();
        var page = new RecordChanges { DataToken = "t" };

        PageOf(page, empty).Should().BeSameAs(page);
        ((Action)(() => PageOf(null, empty))).Should().ThrowExactly<InvalidOperationException>()
            .WithMessage("RetrieveEntityChanges returned no EntityChanges.");
        ((Action)(() => PageOf(new BusinessEntityChanges { Changes = [] }, empty))).Should().ThrowExactly<InvalidOperationException>()
            .WithMessage("*IChainEdge*");
    }
}
