using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c1, Decision 5: the model request each action of <c>RecordTeamActions</c>, <c>RolePrivilegeActions</c>, <c>EmailActions</c>,
/// <c>ExecuteWorkflowAction</c> and <c>QueueActions</c> sends through the organization service's model door is the model twin of the SDK request the
/// action built before (<see cref="SdkMessages.ToModel(OrganizationRequest)"/> of that typed request, built with the same
/// initializers): the same name, the same parameters in the same order, equal values. A body refused before is refused with the same
/// 400 text (or 404 for a bound operation on another entity set). The builders of the first four files are internal, so they are
/// called by reflection; the queue builders are the public <c>Parse*</c> members of <c>QueueActions</c>.
/// </summary>
public class ActionDoorRequestTests
{
    private const string Ns = "Microsoft.Dynamics.CRM";
    private static readonly Guid User = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10601");
    private static readonly Guid Account = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10602");
    private static readonly Guid Template = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10603");
    private static readonly Guid Role = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10604");
    private static readonly Guid Privilege = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10605");
    private static readonly Guid Privilege2 = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10606");
    private static readonly Guid Unit = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10607");
    private static readonly Guid Email = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10608");
    private static readonly Guid Workflow = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10609");
    private static readonly Guid Row = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10610");
    private static readonly Guid Queue = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10611");
    private static readonly Guid Source = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10612");
    private static readonly Guid Item = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10613");
    private static readonly Guid Worker = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10614");
    private static readonly Guid Team = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c10615");

    private static EntityMetadata Entity(string logicalName, string setName, params AttributeMetadata[] more)
    {
        var e = new EntityMetadata { LogicalName = logicalName, EntitySetName = setName, OwnershipType = OwnershipTypes.UserOwned };
        e.SetAttributes(SdkSystemAttributes.Complete(e, [new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 }, .. more]));
        return e;
    }

    private static readonly FakeStore Store = new(Entity("account", "accounts"), Entity("pb_project", "pb_projects"));

    /// <summary>The tables of the queue operations; <c>queueitem</c> has a choice, a lookup and a date column.</summary>
    private static readonly FakeStore QueueStore = new(Entity("account", "accounts"), Entity("queue", "queues"),
        Entity("queueitem", "queueitems",
            new PicklistAttributeMetadata { LogicalName = "prioritycode", SchemaName = "PriorityCode" },
            new LookupAttributeMetadata { LogicalName = "workerid", SchemaName = "workerid", Targets = ["systemuser"] },
            new DateTimeAttributeMetadata { LogicalName = "enteredon", SchemaName = "EnteredOn" }),
        Entity("systemuser", "systemusers"), Entity("team", "teams"));

    private static MethodInfo Builder(string type, string name, params Type[] signature) =>
        (typeof(ODataJson).Assembly.GetType("Xrmd.WebApi." + type) ?? throw new InvalidOperationException($"Xrmd.WebApi.{type} not found"))
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
        ?? throw new InvalidOperationException($"{type}.{name} not found");

    private static readonly MethodInfo RecordTeam =
        Builder("RecordTeamActions", "ToRequest", typeof(string), typeof(Guid), typeof(JsonObject), typeof(IMetadataStore));
    private static readonly MethodInfo RolePrivilege =
        Builder("RolePrivilegeActions", "ToRequest", typeof(string), typeof(Guid), typeof(JsonObject));
    private static readonly MethodInfo SendEmail = Builder("EmailActions", "ToSendEmail", typeof(Guid), typeof(JsonObject));
    private static readonly MethodInfo ExecuteWorkflow = Builder("ExecuteWorkflowAction", "ToRequest", typeof(Guid), typeof(JsonObject));

    private static Request Invoke(MethodInfo method, params object[] arguments)
    {
        try
        {
            return (Request)method.Invoke(null, arguments)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>One body of one action: the builder call, and today's typed request or the text of its 400.</summary>
    private sealed record Case(string Label, Func<Request> Build, OrganizationRequest? Today, string? Refusal, int Status = 400);

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static Case TeamAccepted(string action, string label, string json, string table, Guid record) =>
        new($"{action}: {label}", () => Invoke(RecordTeam, action, User, Body(json), Store),
            action == "AddUserToRecordTeam"
                ? new AddUserToRecordTeamRequest { Record = new EntityReference(table, record), SystemUserId = User, TeamTemplateId = Template }
                : new RemoveUserFromRecordTeamRequest { Record = new EntityReference(table, record), SystemUserId = User, TeamTemplateId = Template },
            null);

    private static Case TeamRefused(string action, string label, string json, string text) =>
        new($"{action}: {label}", () => Invoke(RecordTeam, action, User, Body(json), Store), null, text);

    private static IEnumerable<Case> RecordTeamCases()
    {
        var template = $$$"""{"teamtemplateid":"{{{Template}}}"}""";
        foreach (var action in new[] { "AddUserToRecordTeam", "RemoveUserFromRecordTeam" })
        {
            yield return TeamAccepted(action, "a typed record", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""", "account", Account);
            yield return TeamAccepted(action, "a '#' type", $$$"""{"Record":{"@odata.type":"#{{{Ns}}}.pb_project","pb_projectid":"{{{Row}}}"},"TeamTemplate":{{{template}}}}""", "pb_project", Row);
            yield return TeamAccepted(action, "a bare type", $$$"""{"Record":{"@odata.type":"account","accountid":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""", "account", Account);
            yield return TeamAccepted(action, "other columns and annotations", $$$"""{"@odata.context":"x","Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}","name":"n"},"TeamTemplate":{"@odata.type":"#{{{Ns}}}.teamtemplate","teamtemplateid":"{{{Template}}}","teamtemplatename":"t"}}""", "account", Account);
            yield return TeamRefused(action, "an unknown parameter", $$$"""{"Bogus":1,"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""",
                $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{action}'.");
            yield return TeamRefused(action, "no Record", $$$"""{"TeamTemplate":{{{template}}}}""", $"The parameter 'Record' of operation '{action}' is required.");
            yield return TeamRefused(action, "a Record not an object", $$$"""{"Record":"x","TeamTemplate":{{{template}}}}""",
                $"The parameter 'Record' of operation '{action}' must be an entity ({Ns}.crmbaseentity) object.");
            yield return TeamRefused(action, "an untyped Record", $$$"""{"Record":{"accountid":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""",
                $"The parameter 'Record' of operation '{action}' must carry '@odata.type' naming its entity type.");
            yield return TeamRefused(action, "a Record of no table", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.nothing","nothingid":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""",
                $"The parameter 'Record' of operation '{action}' names the entity type 'nothing', which does not exist.");
            yield return TeamRefused(action, "a Record without its key", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","id":"{{{Account}}}"},"TeamTemplate":{{{template}}}}""",
                $"The parameter 'Record' of operation '{action}' must carry its key 'accountid' as an Edm.Guid.");
            yield return TeamRefused(action, "a Record with a malformed key", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"x"},"TeamTemplate":{{{template}}}}""",
                $"The parameter 'Record' of operation '{action}' must carry its key 'accountid' as an Edm.Guid.");
            yield return TeamRefused(action, "no TeamTemplate", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"}}""",
                $"The parameter 'TeamTemplate' of operation '{action}' must be a {Ns}.teamtemplate object.");
            yield return TeamRefused(action, "a TeamTemplate of another type", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"},"TeamTemplate":{"@odata.type":"{{{Ns}}}.account","teamtemplateid":"{{{Template}}}"}}""",
                $"The parameter 'TeamTemplate' of operation '{action}' must be a {Ns}.teamtemplate object.");
            yield return TeamRefused(action, "a TeamTemplate without its id", $$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"},"TeamTemplate":{}}""",
                $"The parameter 'TeamTemplate/teamtemplateid' of operation '{action}' must be an Edm.Guid.");
        }
    }

    private static Case AddPrivileges(string label, string items, params Microsoft.Crm.Sdk.Messages.RolePrivilege[] today) =>
        new($"AddPrivilegesRole: {label}", () => Invoke(RolePrivilege, "AddPrivilegesRole", Role, Body($$$"""{"Privileges":[{{{items}}}]}""")),
            new AddPrivilegesRoleRequest { RoleId = Role, Privileges = today }, null);

    private static Case PrivilegeRefused(string action, string label, string json, string text) =>
        new($"{action}: {label}", () => Invoke(RolePrivilege, action, Role, Body(json)), null, text);

    private static IEnumerable<Case> RolePrivilegeCases()
    {
        static Microsoft.Crm.Sdk.Messages.RolePrivilege Grant(Guid id, PrivilegeDepth depth, Guid unit) =>
            new() { PrivilegeId = id, Depth = depth, BusinessUnitId = unit };

        foreach (var depth in new[] { PrivilegeDepth.Basic, PrivilegeDepth.Local, PrivilegeDepth.Deep, PrivilegeDepth.Global })
        {
            var name = depth.ToString();
            foreach (var text in new[] { name, name.ToLowerInvariant(), name.ToUpperInvariant() })
            {
                yield return AddPrivileges($"Depth '{text}'", $$$"""{"PrivilegeId":"{{{Privilege}}}","Depth":"{{{text}}}"}""", Grant(Privilege, depth, Guid.Empty));
                yield return AddPrivileges($"Depth '{text}' in a business unit",
                    $$$"""{"PrivilegeId":"{{{Privilege}}}","Depth":"{{{text}}}","BusinessUnitId":"{{{Unit}}}"}""", Grant(Privilege, depth, Unit));
            }
            yield return AddPrivileges($"Depth {(int)depth}", $$$"""{"PrivilegeId":"{{{Privilege}}}","Depth":{{{(int)depth}}}}""", Grant(Privilege, depth, Guid.Empty));
            yield return AddPrivileges($"Depth {(int)depth} in a business unit",
                $$$"""{"PrivilegeId":"{{{Privilege}}}","Depth":{{{(int)depth}}},"BusinessUnitId":"{{{Unit}}}"}""", Grant(Privilege, depth, Unit));
        }
        yield return AddPrivileges("two privileges, a name and annotations",
            $$$"""{"@odata.type":"#{{{Ns}}}.RolePrivilege","PrivilegeId":"{{{Privilege}}}","Depth":"Global","PrivilegeName":"prvReadAccount"},{"PrivilegeId":"{{{Privilege2}}}","Depth":1,"BusinessUnitId":"{{{Unit}}}"}""",
            Grant(Privilege, PrivilegeDepth.Global, Guid.Empty), Grant(Privilege2, PrivilegeDepth.Local, Unit));
        yield return AddPrivileges("no privilege", "");

        const string Add = "AddPrivilegesRole", Remove = "RemovePrivilegeRole";
        const string Depth = "The property 'Depth' of parameter 'Privileges' must be Basic, Local, Deep or Global (or 0 to 3).";
        var collection = $"The parameter 'Privileges' of operation '{Add}' must be a Collection({Ns}.RolePrivilege).";
        yield return PrivilegeRefused(Add, "an unknown parameter", $$$"""{"Bogus":1,"Privileges":[]}""",
            $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Add}'.");
        yield return PrivilegeRefused(Add, "no Privileges", "{}", collection);
        yield return PrivilegeRefused(Add, "Privileges not an array", """{"Privileges":{}}""", collection);
        yield return PrivilegeRefused(Add, "a privilege not an object", """{"Privileges":[1]}""", collection);
        yield return PrivilegeRefused(Add, "an unknown property", $$$"""{"Privileges":[{"PrivilegeId":"{{{Privilege}}}","Depth":0,"Bogus":1}]}""",
            $"The property 'Bogus' of parameter 'Privileges' is not a property of {Ns}.RolePrivilege.");
        yield return PrivilegeRefused(Add, "no PrivilegeId", """{"Privileges":[{"Depth":0}]}""", "The parameter 'Privileges/PrivilegeId' is required.");
        yield return PrivilegeRefused(Add, "a malformed PrivilegeId", """{"Privileges":[{"PrivilegeId":"x","Depth":0}]}""",
            "The parameter 'Privileges/PrivilegeId' must be an Edm.Guid.");
        foreach (var bad in new[] { "", "\"Local,Deep\"", "5", "-1", "4", "\"Everything\"", "true", "1.5" })
            yield return PrivilegeRefused(Add, $"Depth {(bad.Length == 0 ? "missing" : bad)}",
                $$$"""{"Privileges":[{"PrivilegeId":"{{{Privilege}}}"{{{(bad.Length == 0 ? "" : ",\"Depth\":" + bad)}}}}]}""", Depth);
        yield return PrivilegeRefused(Add, "a malformed BusinessUnitId", $$$"""{"Privileges":[{"PrivilegeId":"{{{Privilege}}}","Depth":0,"BusinessUnitId":"x"}]}""",
            "The parameter 'Privileges/BusinessUnitId' must be an Edm.Guid.");

        yield return new Case("RemovePrivilegeRole: a typed privilege",
            () => Invoke(RolePrivilege, Remove, Role, Body($$$"""{"Privilege":{"@odata.type":"{{{Ns}}}.privilege","privilegeid":"{{{Privilege}}}"}}""")),
            new RemovePrivilegeRoleRequest { RoleId = Role, PrivilegeId = Privilege }, null);
        yield return new Case("RemovePrivilegeRole: a '#' type and an annotation",
            () => Invoke(RolePrivilege, Remove, Role, Body($$$"""{"@odata.context":"x","Privilege":{"@odata.type":"#{{{Ns}}}.privilege","privilegeid":"{{{Privilege}}}"}}""")),
            new RemovePrivilegeRoleRequest { RoleId = Role, PrivilegeId = Privilege }, null);
        yield return new Case("RemovePrivilegeRole: a privilege without @odata.type",
            () => Invoke(RolePrivilege, Remove, Role, Body($$$"""{"Privilege":{"privilegeid":"{{{Privilege}}}"}}""")),
            new RemovePrivilegeRoleRequest { RoleId = Role, PrivilegeId = Privilege }, null);
        var privilege = $"The parameter 'Privilege' of operation '{Remove}' must be a {Ns}.privilege object.";
        yield return PrivilegeRefused(Remove, "an unknown parameter", $$$"""{"Bogus":1,"Privilege":{"privilegeid":"{{{Privilege}}}"}}""",
            $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Remove}'.");
        yield return PrivilegeRefused(Remove, "no Privilege", "{}", privilege);
        yield return PrivilegeRefused(Remove, "a Privilege of another type", $$$"""{"Privilege":{"@odata.type":"{{{Ns}}}.role","privilegeid":"{{{Privilege}}}"}}""", privilege);
        yield return PrivilegeRefused(Remove, "another property", $$$"""{"Privilege":{"privilegeid":"{{{Privilege}}}","name":"x"}}""",
            "The property 'name' of parameter 'Privilege' is not supported: only 'privilegeid' identifies the privilege.");
        yield return PrivilegeRefused(Remove, "no privilegeid", $$$"""{"Privilege":{"@odata.type":"{{{Ns}}}.privilege"}}""", "The parameter 'Privilege/privilegeid' is required.");
        yield return PrivilegeRefused(Remove, "a malformed privilegeid", """{"Privilege":{"privilegeid":"x"}}""", "The parameter 'Privilege/privilegeid' must be an Edm.Guid.");
    }

    private static IEnumerable<Case> SendEmailCases()
    {
        Case Accepted(string label, string json, SendEmailRequest today) =>
            new($"SendEmail: {label}", () => Invoke(SendEmail, Email, Body(json)), today, null);
        Case Refused(string label, string json, string text) => new($"SendEmail: {label}", () => Invoke(SendEmail, Email, Body(json)), null, text);

        foreach (var issue in new[] { false, true })
        {
            var value = issue ? "true" : "false";
            yield return Accepted($"IssueSend {value}", $$$"""{"IssueSend":{{{value}}}}""", new SendEmailRequest { EmailId = Email, IssueSend = issue });
            yield return Accepted($"IssueSend {value}, a null TrackingToken", $$$"""{"IssueSend":{{{value}}},"TrackingToken":null}""",
                new SendEmailRequest { EmailId = Email, IssueSend = issue });
            yield return Accepted($"IssueSend {value}, a TrackingToken", $$$"""{"@odata.context":"x","TrackingToken":"CRM:0001","IssueSend":{{{value}}}}""",
                new SendEmailRequest { EmailId = Email, IssueSend = issue, TrackingToken = "CRM:0001" });
            yield return Accepted($"IssueSend {value}, an empty TrackingToken", $$$"""{"IssueSend":{{{value}}},"TrackingToken":""}""",
                new SendEmailRequest { EmailId = Email, IssueSend = issue, TrackingToken = "" });
        }
        yield return Refused("an unknown parameter", """{"IssueSend":false,"Bogus":1}""",
            "The parameter 'Bogus' in the request payload is not a valid parameter for the operation 'SendEmail'.");
        foreach (var bad in new[] { "{}", """{"IssueSend":"true"}""", """{"IssueSend":1}""", """{"IssueSend":null}""" })
            yield return Refused($"IssueSend of {bad}", bad, "The parameter 'IssueSend' of operation 'SendEmail' is required and must be an Edm.Boolean.");
        yield return Refused("a TrackingToken not a string", """{"IssueSend":false,"TrackingToken":5}""",
            "The parameter 'TrackingToken' of operation 'SendEmail' must be an Edm.String.");
        yield return Refused("no IssueSend and a TrackingToken not a string", """{"TrackingToken":5}""",
            "The parameter 'IssueSend' of operation 'SendEmail' is required and must be an Edm.Boolean.");
    }

    private static IEnumerable<Case> ExecuteWorkflowCases()
    {
        Case Refused(string label, string json, string text) => new($"ExecuteWorkflow: {label}", () => Invoke(ExecuteWorkflow, Workflow, Body(json)), null, text);

        yield return new Case("ExecuteWorkflow: an EntityId", () => Invoke(ExecuteWorkflow, Workflow, Body($$$"""{"EntityId":"{{{Account}}}"}""")),
            new ExecuteWorkflowRequest { WorkflowId = Workflow, EntityId = Account }, null);
        yield return new Case("ExecuteWorkflow: an EntityId and an annotation",
            () => Invoke(ExecuteWorkflow, Workflow, Body($$$"""{"@odata.context":"x","EntityId":"{{{Account}}}"}""")),
            new ExecuteWorkflowRequest { WorkflowId = Workflow, EntityId = Account }, null);
        yield return Refused("an unknown parameter", $$$"""{"EntityId":"{{{Account}}}","Bogus":1}""",
            "The parameter 'Bogus' in the request payload is not a valid parameter for the operation 'ExecuteWorkflow'.");
        foreach (var bad in new[] { "{}", """{"EntityId":"x"}""", """{"EntityId":5}""", """{"EntityId":null}""" })
            yield return Refused($"EntityId of {bad}", bad, "The parameter 'EntityId' of operation 'ExecuteWorkflow' is required and must be an Edm.Guid.");
    }

    private static IEnumerable<Case> QueueCases()
    {
        var store = QueueStore;
        var queues = $"queues({Queue})";
        var items = $"queueitems({Item})";
        var account = $$$"""{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"}""";
        var properties = $$$"""{"prioritycode":3,"workerid@odata.bind":"/systemusers({{{Worker}}})","enteredon":"2026-12-04T10:11:12Z"}""";
        Entity Properties() => ODataJson.ReadRecord(Body(properties), store.GetTable("queueitem")!, store).ToSdk();
        Case Accepted(string message, string label, Func<Request> build, OrganizationRequest today) => new($"{message}: {label}", build, today, null);
        Case Refused(string message, string label, Func<Request> build, string text, int status = 400) => new($"{message}: {label}", build, null, text, status);

        // AddToQueue: Target, then the bound queue, then SourceQueue and QueueItemProperties when given.
        const string Add = "AddToQueue";
        Request AddTo(string json, string? segment = null) => QueueActions.ParseAddToQueue(segment ?? queues, Body(json), store);
        yield return Accepted(Add, "a typed Target", () => AddTo($$$"""{"Target":{{{account}}}}"""),
            new AddToQueueRequest { DestinationQueueId = Queue, Target = new EntityReference("account", Account) });
        yield return Accepted(Add, "a '#' type, a bare type and an annotation",
            () => AddTo($$$"""{"@odata.context":"x","Target":{"@odata.type":"#account","accountid":"{{{Account}}}","name":"n"}}"""),
            new AddToQueueRequest { DestinationQueueId = Queue, Target = new EntityReference("account", Account) });
        yield return Accepted(Add, "a SourceQueue", () => AddTo($$$"""{"Target":{{{account}}},"SourceQueue":{"queueid":"{{{Source}}}"}}"""),
            new AddToQueueRequest { DestinationQueueId = Queue, Target = new EntityReference("account", Account), SourceQueueId = Source });
        yield return Accepted(Add, "QueueItemProperties with a choice, a lookup and a date",
            () => AddTo($$$"""{"Target":{{{account}}},"QueueItemProperties":{"@odata.type":"#{{{Ns}}}.queueitem",{{{properties[1..]}}}}"""),
            new AddToQueueRequest { DestinationQueueId = Queue, Target = new EntityReference("account", Account), QueueItemProperties = Properties() });
        yield return Accepted(Add, "a SourceQueue and QueueItemProperties",
            () => AddTo($$$"""{"QueueItemProperties":{{{properties}}},"SourceQueue":{"@odata.type":"{{{Ns}}}.queue","queueid":"{{{Source}}}"},"Target":{{{account}}}}"""),
            new AddToQueueRequest
            {
                DestinationQueueId = Queue, Target = new EntityReference("account", Account), SourceQueueId = Source, QueueItemProperties = Properties(),
            });
        yield return Accepted(Add, "empty QueueItemProperties", () => AddTo($$$"""{"Target":{{{account}}},"QueueItemProperties":{}}"""),
            new AddToQueueRequest
            {
                DestinationQueueId = Queue, Target = new EntityReference("account", Account),
                QueueItemProperties = ODataJson.ReadRecord(new JsonObject(), store.GetTable("queueitem")!, store).ToSdk(),
            });
        yield return Refused(Add, "another entity set", () => AddTo($$$"""{"Target":{{{account}}}}""", $"accounts({Account})"),
            $"Resource not found for the segment 'accounts({Account})/{Ns}.{Add}': the action is bound to queue.", 404);
        yield return Refused(Add, "an unknown entity set", () => AddTo("{}", $"nothings({Queue})"), "Resource not found for the segment 'nothings'.", 404);
        yield return Refused(Add, "no key", () => AddTo("{}", "queues"), $"The bound action {Add} requires a queue: 'queues(<id>)'.");
        yield return Refused(Add, "a malformed key", () => AddTo("{}", "queues(x)"), "Invalid key 'x' for entity set 'queues': a GUID is expected.");
        yield return Refused(Add, "an unknown parameter", () => AddTo($$$"""{"Target":{{{account}}},"Bogus":1}"""),
            $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Add}'.");
        yield return Refused(Add, "no Target", () => AddTo("{}"),
            $"The parameter 'Target' of operation '{Add}' is required and must be an entity ({Ns}.crmbaseentity) object.");
        yield return Refused(Add, "an untyped Target", () => AddTo($$$"""{"Target":{"accountid":"{{{Account}}}"}}"""),
            $"The parameter 'Target' of operation '{Add}' must carry '@odata.type' naming its entity type.");
        yield return Refused(Add, "a Target of no table", () => AddTo($$$"""{"Target":{"@odata.type":"{{{Ns}}}.nothing","nothingid":"{{{Account}}}"}}"""),
            $"The parameter 'Target' of operation '{Add}' names an entity type that does not exist.");
        yield return Refused(Add, "a Target without its key", () => AddTo($$$"""{"Target":{"@odata.type":"{{{Ns}}}.account","id":"{{{Account}}}"}}"""),
            $"The parameter 'Target' of operation '{Add}' must carry its key 'accountid' as an Edm.Guid.");
        yield return Refused(Add, "a malformed SourceQueue", () => AddTo($$$"""{"Target":{{{account}}},"SourceQueue":{"queueid":"x"}}"""),
            $"The parameter 'SourceQueue' of operation '{Add}' must carry its key 'queueid' as an Edm.Guid.");
        yield return Refused(Add, "QueueItemProperties not an object", () => AddTo($$$"""{"Target":{{{account}}},"QueueItemProperties":1}"""),
            $"The parameter 'QueueItemProperties' of operation '{Add}' must be a {Ns}.queueitem object.");
        yield return Refused(Add, "QueueItemProperties with an unknown column", () => AddTo($$$"""{"Target":{{{account}}},"QueueItemProperties":{"bogus":1}}"""),
            $"Could not find a property named 'bogus' on type '{Ns}.queueitem'.");

        // RemoveFromQueue and ReleaseToQueue: the bound queue item.
        foreach (var message in new[] { "RemoveFromQueue", "ReleaseToQueue" })
        {
            Request Bound(string json, string? segment = null) => message == "RemoveFromQueue"
                ? QueueActions.ParseRemoveFromQueue(segment ?? items, Body(json), store)
                : QueueActions.ParseReleaseToQueue(segment ?? items, Body(json), store);
            OrganizationRequest Today() => message == "RemoveFromQueue"
                ? new RemoveFromQueueRequest { QueueItemId = Item }
                : new ReleaseToQueueRequest { QueueItemId = Item };
            yield return Accepted(message, "no parameter", () => Bound("{}"), Today());
            yield return Accepted(message, "an annotation", () => Bound("""{"@odata.context":"x"}"""), Today());
            yield return Refused(message, "a parameter", () => Bound("""{"QueueItemId":1}"""),
                $"The parameter 'QueueItemId' in the request payload is not a valid parameter for the operation '{message}'.");
            yield return Refused(message, "another entity set", () => Bound("{}", queues),
                $"Resource not found for the segment '{queues}/{Ns}.{message}': the action is bound to queueitem.", 404);
            yield return Refused(message, "no key", () => Bound("{}", "queueitems"), $"The bound action {message} requires a queueitem: 'queueitems(<id>)'.");
        }

        // RouteTo: Target, then QueueItem.
        const string Route = "RouteTo";
        Request RouteTo(string json) => QueueActions.ParseRouteTo(Body(json), store);
        var item = $$$"""{"queueitemid":"{{{Item}}}"}""";
        foreach (var (table, id) in new[] { ("queue", Queue), ("systemuser", Worker), ("team", Team) })
            yield return Accepted(Route, $"a Target of {table}", () => RouteTo($$$"""{"QueueItem":{{{item}}},"Target":{"@odata.type":"{{{Ns}}}.{{{table}}}","{{{table}}}id":"{{{id}}}"}}"""),
                new RouteToRequest { Target = new EntityReference(table, id), QueueItemId = Item });
        yield return Refused(Route, "an unknown parameter", () => RouteTo($$$"""{"Bogus":1,"Target":{{{account}}},"QueueItem":{{{item}}}}"""),
            $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Route}'.");
        yield return Refused(Route, "no Target", () => RouteTo($$$"""{"QueueItem":{{{item}}}}"""),
            $"The parameter 'Target' of operation '{Route}' is required and must be an entity ({Ns}.crmbaseentity) object.");
        yield return Refused(Route, "no QueueItem", () => RouteTo($$$"""{"Target":{{{account}}}}"""), $"The parameter 'QueueItem' of operation '{Route}' is required.");
        yield return Refused(Route, "a malformed QueueItem", () => RouteTo($$$"""{"Target":{{{account}}},"QueueItem":{"queueitemid":"x"}}"""),
            $"The parameter 'QueueItem' of operation '{Route}' must carry its key 'queueitemid' as an Edm.Guid.");

        // AddPrincipalToQueue: the bound queue, then Principal (a record with its logical name and id and no attribute).
        const string Principal = "AddPrincipalToQueue";
        Request AddPrincipal(string json, string? segment = null) => QueueActions.ParseAddPrincipalToQueue(segment ?? queues, Body(json), store);
        yield return Accepted(Principal, "a team", () => AddPrincipal($$$"""{"Principal":{"@odata.type":"{{{Ns}}}.team","teamid":"{{{Team}}}"}}"""),
            new AddPrincipalToQueueRequest { QueueId = Queue, Principal = new Entity("team", Team) });
        yield return Accepted(Principal, "a user with other columns",
            () => AddPrincipal($$$"""{"Principal":{"@odata.type":"#{{{Ns}}}.systemuser","systemuserid":"{{{Worker}}}","name":"n"}}"""),
            new AddPrincipalToQueueRequest { QueueId = Queue, Principal = new Entity("systemuser", Worker) });
        yield return Refused(Principal, "no Principal", () => AddPrincipal("{}"),
            $"The parameter 'Principal' of operation '{Principal}' is required and must be an entity ({Ns}.crmbaseentity) object.");
        yield return Refused(Principal, "an untyped Principal", () => AddPrincipal($$$"""{"Principal":{"teamid":"{{{Team}}}"}}"""),
            $"The parameter 'Principal' of operation '{Principal}' must carry '@odata.type' naming its entity type.");
        yield return Refused(Principal, "another entity set", () => AddPrincipal("{}", items),
            $"Resource not found for the segment '{items}/{Ns}.{Principal}': the action is bound to queue.", 404);

        // PickFromQueue: the bound queue item, then SystemUser (WorkerId) and RemoveQueueItem.
        const string Pick = "PickFromQueue";
        Request PickFrom(string json, string? segment = null) => QueueActions.ParsePickFromQueue(segment ?? items, Body(json), store);
        foreach (var remove in new[] { false, true })
        {
            var flag = remove ? "true" : "false";
            yield return Accepted(Pick, $"a typed SystemUser, RemoveQueueItem {flag}",
                () => PickFrom($$$"""{"SystemUser":{"@odata.type":"{{{Ns}}}.systemuser","systemuserid":"{{{Worker}}}"},"RemoveQueueItem":{{{flag}}}}"""),
                new PickFromQueueRequest { QueueItemId = Item, WorkerId = Worker, RemoveQueueItem = remove });
            yield return Accepted(Pick, $"a SystemUser without @odata.type, RemoveQueueItem {flag}",
                () => PickFrom($$$"""{"RemoveQueueItem":{{{flag}}},"SystemUser":{"systemuserid":"{{{Worker}}}"}}"""),
                new PickFromQueueRequest { QueueItemId = Item, WorkerId = Worker, RemoveQueueItem = remove });
        }
        yield return Accepted(Pick, "a '#' bare type", () => PickFrom($$$"""{"SystemUser":{"@odata.type":"#systemuser","systemuserid":"{{{Worker}}}"},"RemoveQueueItem":false}"""),
            new PickFromQueueRequest { QueueItemId = Item, WorkerId = Worker, RemoveQueueItem = false });
        yield return Refused(Pick, "no SystemUser", () => PickFrom("""{"RemoveQueueItem":false}"""),
            $"The parameter 'SystemUser' of operation '{Pick}' is required and must be a {Ns}.systemuser object.");
        yield return Refused(Pick, "a SystemUser of another type", () => PickFrom($$$"""{"SystemUser":{"@odata.type":"{{{Ns}}}.team","teamid":"{{{Team}}}"},"RemoveQueueItem":false}"""),
            $"The parameter 'SystemUser' of operation '{Pick}' must be a {Ns}.systemuser, not '{Ns}.team'.");
        yield return Refused(Pick, "a SystemUser without its key", () => PickFrom("""{"SystemUser":{},"RemoveQueueItem":false}"""),
            $"The parameter 'SystemUser' of operation '{Pick}' must carry its key 'systemuserid' as an Edm.Guid.");
        foreach (var bad in new[] { "", ",\"RemoveQueueItem\":\"yes\"", ",\"RemoveQueueItem\":null", ",\"RemoveQueueItem\":1" })
            yield return Refused(Pick, $"RemoveQueueItem of '{bad}'", () => PickFrom($$$"""{"SystemUser":{"systemuserid":"{{{Worker}}}"}{{{bad}}}}"""),
                $"The parameter 'RemoveQueueItem' of operation '{Pick}' is required and must be an Edm.Boolean.");
        yield return Refused(Pick, "an unknown parameter", () => PickFrom($$$"""{"SystemUser":{"systemuserid":"{{{Worker}}}"},"RemoveQueueItem":false,"Bogus":1}"""),
            $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Pick}'.");
        yield return Refused(Pick, "another entity set", () => PickFrom("{}", queues),
            $"Resource not found for the segment '{queues}/{Ns}.{Pick}': the action is bound to queueitem.", 404);

        // RetrieveUserQueues: the bound user, then IncludePublic (inline or by alias).
        const string Function = "RetrieveUserQueues";
        var users = $"systemusers({Worker})";
        Request Queues(string parameters, string? segment = null) =>
            QueueActions.ParseRetrieveUserQueues(segment ?? users, parameters, alias => alias switch { "@t" => "true", "@f" => "false", "@x" => "1", _ => null }, store);
        foreach (var (parameters, value) in new[]
                 {
                     ("IncludePublic=true", true), ("IncludePublic=false", false), ("IncludePublic=@t", true), ("IncludePublic=@f", false),
                     (" IncludePublic = true ", true), ("IncludePublic=false,", false),
                 })
            yield return Accepted(Function, $"'{parameters}'", () => Queues(parameters), new RetrieveUserQueuesRequest { UserId = Worker, IncludePublic = value });
        yield return Refused(Function, "no IncludePublic", () => Queues(""), $"Required parameter 'IncludePublic' of function '{Function}' is missing.");
        foreach (var bad in new[] { "IncludePublic=1", "IncludePublic=TRUE", "IncludePublic=@x", "IncludePublic='true'" })
            yield return Refused(Function, $"'{bad}'", () => Queues(bad), $"The parameter 'IncludePublic' of function '{Function}' must be an Edm.Boolean (true or false).");
        yield return Refused(Function, "an alias without a value", () => Queues("IncludePublic=@q"), $"Parameter alias '@q' of function '{Function}' has no value.");
        yield return Refused(Function, "an unknown parameter", () => Queues("IncludePublic=true,Other=1"),
            $"The parameter 'Other' is not a valid parameter for the function '{Function}'.");
        yield return Refused(Function, "a repeated parameter", () => Queues("IncludePublic=true,IncludePublic=true"),
            $"The parameter 'IncludePublic' of function '{Function}' is given more than once.");
        yield return Refused(Function, "another entity set", () => Queues("IncludePublic=true", $"teams({Team})"),
            $"Resource not found for the segment 'teams({Team})/{Ns}.{Function}': the action is bound to systemuser.", 404);
    }

    /// <summary>
    /// For each of the seven <c>Parse*</c> members of <c>QueueActions</c> and every body (and bound segment or parameter list), the
    /// model request it answers has the name of the typed request the route built before, the keys of that request's model twin in the
    /// same order and equal values (<see cref="RecordReference"/> by logical name and id, <see cref="Record"/> by logical name, id and
    /// columns); a refused body is refused with the same status and text.
    /// </summary>
    [Fact]
    public void Queue_requests_are_the_model_twins_of_todays()
    {
        var cases = QueueCases().ToList();
        cases.Should().HaveCountGreaterThan(60);
        cases.Where(c => c.Today is not null).Select(c => c.Today!.RequestName).Distinct().Should().BeEquivalentTo(
            ["AddToQueue", "RemoveFromQueue", "RouteTo", "AddPrincipalToQueue", "PickFromQueue", "ReleaseToQueue", "RetrieveUserQueues"]);
        Check(cases);
    }

    /// <summary>
    /// For every accepted body, the builder's request has the name of today's typed request, the keys of its model twin in the same
    /// order and equal values (<see cref="RecordReference"/> by logical name and id, <see cref="PrivilegeGrant"/> by its four members);
    /// for every refused body the builder throws the 400 the action answered before, with its text.
    /// </summary>
    [Fact]
    public void Requests_are_the_model_twins_of_todays()
    {
        var cases = RecordTeamCases().Concat(RolePrivilegeCases()).Concat(SendEmailCases()).Concat(ExecuteWorkflowCases()).ToList();
        cases.Should().HaveCountGreaterThan(100);
        Check(cases);
    }

    /// <summary>Each case: a refused one throws its fault with its status and text; an accepted one is its typed request's model twin.</summary>
    private static void Check(IReadOnlyList<Case> cases)
    {
        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            if (c.Refusal is { } text)
            {
                var fault = FluentActions.Invoking(c.Build).Should().Throw<XrmdFaultException>(c.Label).Which;
                fault.HttpStatus.Should().Be(c.Status, c.Label);
                fault.ErrorCode.Should().Be(c.Status == 404 ? ErrorCodes.ResourceNotFound : ErrorCodes.InvalidArgument, c.Label);
                fault.Message.Should().Be(text, c.Label);
                continue;
            }

            var expected = c.Today!.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be(c.Today!.RequestName, c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    /// <summary>A value as compared: its type, then the members Decision 5 names.</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id}",
        Record r => $"Record {r.LogicalName} {r.Id} {{" + string.Join("; ", r.Attributes.Select(a => $"{a.Key}={Text(a.Value)}")) + "}",
        DateTime d => $"DateTime {d:O} {d.Kind}",
        PrivilegeGrant[] grants => "PrivilegeGrant[] " + string.Join("; ", grants.Select(g => $"{g.PrivilegeId} {g.PrivilegeName ?? "null"} {g.BusinessUnitId} {g.Depth}")),
        Guid g => $"Guid {g}",
        bool b => $"Boolean {b}",
        string s => $"String '{s}'",
        _ => $"{value.GetType().FullName} {value}",
    };

    /// <summary>The record team builder refuses a name that is not one of its two actions before it builds a request.</summary>
    [Fact]
    public void Record_team_builder_takes_only_its_actions()
    {
        var body = Body($$$"""{"Record":{"@odata.type":"{{{Ns}}}.account","accountid":"{{{Account}}}"},"TeamTemplate":{"teamtemplateid":"{{{Template}}}"}}""");
        FluentActions.Invoking(() => Invoke(RecordTeam, "addUserToRecordTeam", User, body, Store)).Should().Throw<ArgumentOutOfRangeException>();
    }
}
