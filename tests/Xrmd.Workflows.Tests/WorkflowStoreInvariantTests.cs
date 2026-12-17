using FluentAssertions;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The references of the <c>workflow</c> row carry no keys (S.2h1d, Decision 12): <see cref="WorkflowStore.SaveAsync"/> puts
/// <see cref="WorkflowRow.OwnerId"/> and the references of <see cref="WorkflowStore.ToRecord"/> into the core's Targets without copying
/// them, and the core changes a reference in place only to fill its id from its <c>KeyAttributes</c>. Over a corpus of records and rows
/// like the one of <c>WorkflowStoreTwinTests.Rows_are_todays</c> (owner a user and a team, references with a name), every reference
/// <see cref="WorkflowStore.FromRecord"/> and <see cref="WorkflowStore.ToRecord"/> give has empty <c>KeyAttributes</c>.
/// </summary>
public sealed class WorkflowStoreInvariantTests
{
    private static readonly Guid RowId = new("5c2e1c00-0000-4000-8000-000000000001");
    private static readonly Guid UserId = new("5c2e1c00-0000-4000-8000-000000000002");
    private static readonly Guid TeamId = new("5c2e1c00-0000-4000-8000-000000000003");
    private static readonly Guid UnitId = new("5c2e1c00-0000-4000-8000-000000000004");
    private static readonly Guid ParentId = new("5c2e1c00-0000-4000-8000-000000000005");
    private static readonly Guid ActiveId = new("5c2e1c00-0000-4000-8000-000000000006");
    private static readonly Guid MessageId = new("5c2e1c00-0000-4000-8000-000000000007");

    private const string Xaml = "<Activity x:Class=\"XrmWorkflow\" xmlns=\"http://schemas.microsoft.com/netfx/2009/xaml/activities\">\n  <mxswa:Workflow />\n</Activity>";

    [Fact]
    public void Rows_read_from_records_hold_references_without_keys()
    {
        foreach (var (name, record) in Records())
        {
            var row = WorkflowStore.FromRecord(record);
            if (row.OwnerId is { } owner)
            {
                owner.KeyAttributes.Should().BeEmpty($"the owner of the row read from {name} has no keys");
                owner.Should().BeSameAs(record["ownerid"], $"the owner of the row read from {name} is the record's, not a copy");
            }
            KeyedReferences(WorkflowStore.ToRecord(row)).Should().BeEmpty($"the record written back from {name} has no keyed reference");
        }
    }

    [Fact]
    public void Records_written_from_rows_hold_references_without_keys()
    {
        foreach (var (name, row) in Rows())
        {
            row.OwnerId?.KeyAttributes.Should().BeEmpty($"the owner of {name} has no keys");
            KeyedReferences(WorkflowStore.ToRecord(row)).Should().BeEmpty($"the record written from {name} has no keyed reference");
        }
    }

    [Fact]
    public void The_helper_detects_a_keyed_reference()
    {
        var keyed = Reference("systemuser", UserId, "A user");
        keyed.KeyAttributes["domainname"] = "a@example.test";
        var record = new Record(S.Table, RowId) { ["ownerid"] = keyed };

        KeyedReferences(record).Should().Equal("ownerid");
    }

    /// <summary>The columns of <paramref name="record"/> holding a reference with keys.</summary>
    private static List<string> KeyedReferences(Record record) =>
        [.. record.Attributes.Where(a => a.Value is RecordReference { KeyAttributes.Count: > 0 }).Select(a => a.Key)];

    private static RecordReference Reference(string table, Guid id, string? name) => new() { LogicalName = table, Id = id, Name = name };

    private static IEnumerable<(string Name, Record Record)> Records()
    {
        Record Full(RecordReference owner) => new(S.Table, RowId)
        {
            [S.Name] = "Full draft",
            [S.UniqueName] = "new_FullDraft",
            [S.CategoryColumn] = new ChoiceValue(0),
            [S.ModeColumn] = new ChoiceValue(1),
            [S.PrimaryEntity] = "account",
            [S.Xaml] = Xaml,
            [S.TriggerOnCreate] = true,
            [S.TriggerOnUpdateAttributeList] = "name,creditlimit",
            ["statecode"] = new ChoiceValue(0),
            ["statuscode"] = new ChoiceValue(1),
            ["ownerid"] = owner,
            ["owningbusinessunit"] = Reference("businessunit", UnitId, "Root unit"),
            [S.ParentWorkflowId] = Reference(S.Table, ParentId, "Parent"),
            [S.ActiveWorkflowId] = Reference(S.Table, ActiveId, "Active"),
            [S.SdkMessageId] = Reference("sdkmessage", MessageId, "new_FullDraft"),
        };
        yield return ("a full record owned by a team", Full(Reference("team", TeamId, "Owning team")));
        yield return ("a full record owned by a user", Full(Reference("systemuser", UserId, "A user")));
        yield return ("an owner without a name", Full(Reference("systemuser", UserId, null)));
        yield return ("an empty record", new Record(S.Table, RowId));
        yield return ("every reference null", new Record(S.Table, RowId)
        {
            ["ownerid"] = null, ["owningbusinessunit"] = null, [S.ParentWorkflowId] = null, [S.ActiveWorkflowId] = null, [S.SdkMessageId] = null,
        });
    }

    private static IEnumerable<(string Name, WorkflowRow Row)> Rows()
    {
        yield return ("a default row", new WorkflowRow());
        yield return ("a full row owned by a team", new WorkflowRow
        {
            Id = RowId, Name = "Full row", Description = "Every member set", Mode = 1, Category = 0, Scope = 4, Type = 1,
            UniqueName = "new_FullRow", PrimaryEntity = "account", Xaml = Xaml, TriggerOnCreate = true, TriggerOnDelete = true,
            TriggerOnUpdateAttributes = "name,creditlimit", CreateStage = 40, UpdateStage = 20, DeleteStage = 20, RunAs = 0, Rank = 7,
            OnDemand = true, Subprocess = true, AsyncAutoDelete = true, SyncWorkflowLogOnFailure = true, IsTransacted = false,
            InputParameters = "<Parameters />", IntroducedVersion = "1.0.0.0", IsCustomizable = false, StateCode = 0,
            OwningBusinessUnitId = UnitId, UnsupportedSteps = "Step 1: not run", ProcessTriggerScope = 2, EntityScopeRule = true,
            OwnerId = Reference("team", TeamId, "Owning team"),
        });
        yield return ("an activation owned by a user", new WorkflowRow
        {
            Id = ActiveId, Name = "Activation", Category = 0, Mode = 0, Type = (int)S.Type.Activation, PrimaryEntity = "account", Xaml = Xaml,
            StateCode = S.ActivatedState, ParentWorkflowId = ParentId, TriggerOnCreate = true,
            OwnerId = Reference("systemuser", UserId, "A user"),
        });
        yield return ("an activated definition", new WorkflowRow
        {
            Id = ParentId, Name = "Activated", Category = 0, Mode = 0, PrimaryEntity = "account", Xaml = Xaml, StateCode = S.ActivatedState,
            ActiveWorkflowId = ActiveId,
        });
        yield return ("an action with its message", new WorkflowRow
        {
            Id = RowId, Name = "Action", Category = 3, Mode = 1, UniqueName = "new_Act", PrimaryEntity = "none", Xaml = Xaml,
            SdkMessageId = MessageId,
        });
    }
}
