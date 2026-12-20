using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using Xrmd.Workflows.Actions;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins of the <c>workflow</c> rows' store, their activation, the process triggers of the solution import and the public
/// writes of a process (S.2h1c, Decision 7), written on the code before these move from the Microsoft SDK types onto xrmverse's model
/// types, into <c>tests/fixtures/workflow-store-twin/</c>: <c>store.txt</c>, <c>activation.txt</c>, <c>import.txt</c> and
/// <c>writes.txt</c>. Each test runs on an organization database of its own with auditing on for the organization, <c>workflow</c>
/// and <c>processtrigger</c> (set back before the database is dropped), and writes, per scenario, the core calls a
/// <see cref="CoreCallRecorder"/> saw, the answer or the fault, the rows read back with the core's <c>RetrieveImageAsync</c> (each value
/// with its CLR type) and the audit rows on them. A missing file is written once and the test fails; an existing file is never
/// rewritten. These are twin pins of the store, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class WorkflowStoreTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "workflow-store-twin";
    private const string Api = "/api/data/v9.2/";
    private const string Account = "account", Order = "xrmv_calcorder", Customer = "new_customerid";
    private const string Primary = "InputEntities(&quot;primaryEntity&quot;)";
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>A fixed id: <c>5c2e1c00-0000-4000-8000-0000000{n:D5}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"5c2e1c00-0000-4000-8000-0000000{n:D5}"));

    // ==== Store_is_todays ===========================================================================================================

    /// <summary>
    /// <c>store.txt</c>: a <see cref="WorkflowStore"/> built over a <see cref="CoreCallRecorder"/> of the host's core: saves of new
    /// Draft definitions without an owner, owned by a user and by a team; an Update of one (its owner untouched); a business rule
    /// with two triggers (one with an id that carries a <c>processtriggerid</c> attribute, one without an id), then with the first
    /// changed and the second left out; a trigger of another table and a row without an id; an action whose category or table
    /// changes; reads of a row with a scope 2 trigger, of its activation and of a missing id; a state set to Activated and back;
    /// Assigns to a user and to a team; a Delete.
    /// </summary>
    [Fact]
    public async Task Store_is_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        var store = twin.RecordedStore();
        var user = await twin.UserAsync("{seconduser}");
        var team = await twin.TeamAsync("Store twin team", "{team}");

        var draft = Draft(Fixed(1), "Store twin draft");
        var userDraft = WithOwner(Draft(Fixed(2), "Store twin user draft"), "systemuser", user, null);
        var teamDraft = WithOwner(Draft(Fixed(3), "Store twin team draft"), "team", team, null);
        twin.Name(draft.Id, "{draft}");
        twin.Name(userDraft.Id, "{userdraft}");
        twin.Name(teamDraft.Id, "{teamdraft}");

        await twin.CaseAsync("save a new Draft without an owner", s => Saved(SaveAsync(store, s, draft, [])), draft.Id);
        await twin.CaseAsync("save a new Draft with a user owner", s => Saved(SaveAsync(store, s, userDraft, [])), userDraft.Id);
        await twin.CaseAsync("save a new Draft with a team owner", s => Saved(SaveAsync(store, s, teamDraft, [])), teamDraft.Id);
        var changed = WithOwner(draft with
        {
            Name = "Store twin draft changed", Description = null, Xaml = WaitXaml(Account, Primary, Account, "description"),
            TriggerOnUpdateAttributes = null, Rank = 3, OnDemand = true,
        }, "systemuser", user, null);
        await twin.CaseAsync("save it again changed (Update, the owner given is not written)", s => Saved(SaveAsync(store, s, changed, [])), draft.Id);

        // A business rule with two triggers, then one changed and the other left out.
        var rule = Rule(Fixed(4), "Store twin rule");
        twin.Name(rule.Id, "{rule}");
        var first = Fixed(5);
        twin.Name(first, "{trigger1}");
        twin.Name(Fixed(6), "{ignoredtriggerid}");
        Entity FirstTrigger(string @event, int scope) => new(S.TriggerTable, first)
        {
            [S.ProcessTriggerId] = Fixed(6), [S.Event] = @event, [S.PrimaryEntityTypeCode] = "contact", [S.ControlName] = "lastname",
            [S.ControlType] = new OptionSetValue(1), [S.TriggerScope] = new OptionSetValue(scope), [S.PipelineStage] = new OptionSetValue(20),
            [S.MethodId] = Fixed(7), [S.FormId] = null,
        };
        var second = new Entity(S.TriggerTable)
        {
            [S.Event] = "load", [S.PrimaryEntityTypeCode] = "contact", [S.TriggerScope] = new OptionSetValue(1),
        };
        await twin.CaseAsync("save a business rule with two triggers (one with an id and a processtriggerid attribute, one without an id)",
            s => Saved(SaveAsync(store, s, rule, [FirstTrigger("change", 2), second])), rule.Id);
        await twin.CaseAsync("save it again with the first trigger changed and the second left out (stale delete)",
            s => Saved(SaveAsync(store, s, rule, [FirstTrigger("save", 2)])), rule.Id);

        // The refusals before any write.
        await twin.CaseAsync("save a trigger of another table",
            s => Saved(SaveAsync(store, s, rule, [new Entity(Account, Fixed(8)) { ["name"] = "not a trigger" }])), rule.Id);
        await twin.CaseAsync("save a row without an id", s => Saved(SaveAsync(store, s, draft with { Id = Guid.Empty }, [])));

        // An action whose category or table changes.
        var action = Action(Fixed(9), "Store twin action", "new_StoreTwinAct", Account);
        twin.Name(action.Id, "{action}");
        await twin.CaseAsync("save a new action", s => Saved(SaveAsync(store, s, action, [])), action.Id);
        await twin.CaseAsync("save the action as a workflow (its category changes)", s => Saved(SaveAsync(store, s, action with { Category = 0 }, [])), action.Id);
        await twin.CaseAsync("save the action on another table", s => Saved(SaveAsync(store, s, action with { PrimaryEntity = "contact" }, [])), action.Id);

        // Reads: a row with a scope 2 trigger, its activation, a missing id.
        var activation = rule with
        {
            Id = Fixed(10), Type = (int)S.Type.Activation, ParentWorkflowId = rule.Id, StateCode = S.ActivatedState, Name = "Store twin rule activation",
        };
        twin.Name(activation.Id, "{ruleactivation}");
        await twin.CaseAsync("save an activation of the business rule", s => Saved(SaveAsync(store, s, activation, [])), activation.Id);
        await twin.CaseAsync("get the business rule (a scope 2 trigger)", async s => Row(await store.GetAsync(s, rule.Id, default)));
        await twin.CaseAsync("get its activation", async s => Row(await store.GetAsync(s, activation.Id, default)));
        await twin.CaseAsync("get the Draft of the user, locked", async s => Row(await store.GetAsync(s, userDraft.Id, lockRow: true, default)));
        await twin.CaseAsync("get the Draft of the team", async s => Row(await store.GetAsync(s, teamDraft.Id, default)));
        twin.Name(Fixed(11), "{missing}");
        await twin.CaseAsync("get a missing id", async s => Row(await store.GetAsync(s, Fixed(11), default)));
        await twin.CaseAsync("get a missing id, locked", async s => Row(await store.GetAsync(s, Fixed(11), lockRow: true, default)));
        var scoped = Draft(Fixed(12), "Store twin scoped draft") with { ProcessTriggerScope = S.EntityTriggerScope };
        twin.Name(scoped.Id, "{scopeddraft}");
        await twin.CaseAsync("save a Draft whose processtriggerscope is 2, without triggers", s => Saved(SaveAsync(store, s, scoped, [])), scoped.Id);
        await twin.CaseAsync("get it (its own scope, no scope 2 trigger)", async s => Row(await store.GetAsync(s, scoped.Id, default)));

        // State, owner, delete.
        await twin.CaseAsync("set the Draft's state to Activated with an activation id and unsupported steps",
            async s => { await store.SetStateAsync(s, draft.Id, S.ActivatedState, activation.Id, "Step 1: not run\nStep 2: not run", default); return "done"; },
            draft.Id);
        await twin.CaseAsync("set it back to Draft",
            async s => { await store.SetStateAsync(s, draft.Id, S.DraftState, null, null, default); return "done"; }, draft.Id);
        await twin.CaseAsync("assign the Draft to a user", s => Assigned(AssignAsync(store, s, draft.Id, "systemuser", user)), draft.Id);
        await twin.CaseAsync("assign the Draft to a team", s => Assigned(AssignAsync(store, s, draft.Id, "team", team)), draft.Id);
        await twin.CaseAsync("delete the business rule (its triggers and its activation go with it)",
            async s => { await store.DeleteAsync(s, rule.Id, default); return "done"; }, rule.Id, activation.Id);

        AssertTwin("store.txt", twin.Normalized());
    }

    // ==== Activation_is_todays ======================================================================================================

    /// <summary>
    /// <c>activation.txt</c>: a <see cref="WorkflowActivation"/> over the recorded store, the host's guard and metadata store and an
    /// <see cref="ActionMessages"/> on the recorded core, in an organization whose <c>account</c> has the rollup columns of the parity
    /// export (<c>xrmv_ordertotal</c>, a Currency <c>xrmv_treebudget</c>) and whose <c>xrmv_calcorder</c> has a lookup to it of one
    /// table and a customer lookup of two. Activations that succeed (a background workflow, a real-time one, a business rule and an
    /// action, as <see cref="Caller.Internal"/> and as the administrator, owned by the administrator or another user), each refusal,
    /// an already activated definition, deactivations with and without a pending system job, and the activation's owner after an
    /// Assign of its definition.
    /// </summary>
    [Fact]
    public async Task Activation_is_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        await RollupTablesAsync(twin);
        var activations = twin.Activation();
        var admin = twin.Kit.Caller;
        var user = await twin.UserAsync("{seconduser}");
        var team = await twin.TeamAsync("Activation twin team", "{team}");
        var n = 100;

        async Task<WorkflowRow> SavedAsync(WorkflowRow row, string label)
        {
            twin.Name(row.Id, "{" + label + "}");
            await twin.ArrangeAsync(s => SaveAsync(twin.HostStore(), s, row, []));
            return row;
        }
        WorkflowRow Background(string name, string xaml, string table = Account) =>
            WithOwner(Draft(Fixed(++n), name) with { PrimaryEntity = table, Xaml = xaml, TriggerOnUpdateAttributes = null }, "systemuser", admin.UserId, null);
        Task Activate(string title, WorkflowRow row, Caller caller) =>
            twin.CaseAsync(title, async s => "activated: " + (await activations.ActivateAsync(s, caller, row.Id, default)).ToString("D"), row.Id);

        // Activations that succeed.
        var background = await SavedAsync(Background("Activation twin background", WaitXaml(Account, Primary, Account, "name")), "background");
        await Activate("activate a background workflow as Caller.Internal", background, Caller.Internal);
        var backgroundByAdmin = await SavedAsync(Background("Activation twin background of the admin", WaitXaml(Account, Primary, Account, "name")), "backgroundbyadmin");
        await Activate("activate a background workflow as the administrator, its owner", backgroundByAdmin, admin);
        var realtime = await SavedAsync(WithOwner(WorkflowTestHelper.Realtime("Activation twin realtime", WorkflowFixtures.Xaml("realtime-create-update"), Account)
            with { Id = Fixed(++n), TriggerOnCreate = true, CreateStage = 40 }, "systemuser", user, null), "realtime");
        await Activate("activate a real-time workflow owned by another user as the administrator", realtime, admin);
        var rule = await SavedAsync(WithOwner(Rule(Fixed(++n), "Activation twin rule"), "systemuser", admin.UserId, null), "rule");
        await Activate("activate a business rule as the administrator, its owner", rule, admin);
        var action = await SavedAsync(WithOwner(Action(Fixed(++n), "Activation twin action", "new_ActTwinEcho", S.NoPrimaryEntity,
            WorkflowTestHelper.Without(WorkflowFixtures.Xaml("action-echo"), "ActionStep2")), "systemuser", admin.UserId, null), "action");
        await Activate("activate an action as Caller.Internal", action, Caller.Internal);
        var userAction = await SavedAsync(WithOwner(Action(Fixed(++n), "Activation twin user action", "new_ActTwinUser", S.NoPrimaryEntity,
            WorkflowTestHelper.Without(WorkflowFixtures.Xaml("action-echo"), "ActionStep2")), "systemuser", user, null), "useraction");
        await Activate("activate an action owned by another user as the administrator", userAction, admin);
        await Activate("activate the activated background workflow again", background, admin);

        // Refusals.
        var activationRow = await twin.ScalarAsync($"SELECT {S.ActiveWorkflowId} FROM data.{S.Table} WHERE {S.WorkflowId} = @id", background.Id);
        await twin.CaseAsync("activate an activation (not a definition)",
            async s => "activated: " + await activations.ActivateAsync(s, admin, (Guid)activationRow!, default), background.Id);
        twin.Name(Fixed(98), "{missing}");
        await twin.CaseAsync("activate a missing id", async s => "activated: " + await activations.ActivateAsync(s, admin, Fixed(98), default));
        await Activate("activate a process of a category not run", await SavedAsync(Background("Activation twin category 1", WaitXaml(Account, Primary, Account, "name"))
            with { Category = 1 }, "category1"), admin);
        await Activate("activate a definition without XAML", await SavedAsync(Background("Activation twin no xaml", "") with { Xaml = null }, "noxaml"), admin);
        await Activate("activate a definition of malformed XAML", await SavedAsync(Background("Activation twin malformed", "<Activity><not closed"), "malformed"), admin);
        await Activate("activate a real-time workflow with a wait (a validation error)",
            await SavedAsync(Background("Activation twin realtime wait", WaitXaml(Account, Primary, Account, "name")) with { Mode = 1 }, "realtimewait"), admin);
        foreach (var column in new[] { "xrmv_ordertotal", "xrmv_ordertotal_date", "xrmv_ordertotal_state", "xrmv_treebudget_base" })
            await Activate($"activate a workflow whose update trigger lists {column}",
                await SavedAsync(Background("Activation twin trigger " + column, WaitXaml(Account, Primary, Account, "name"))
                    with { TriggerOnUpdateAttributes = "name," + column }, "trigger " + column), admin);
        await Activate("activate a workflow whose update trigger lists a simple column",
            await SavedAsync(Background("Activation twin trigger name", WaitXaml(Account, Primary, Account, "name"))
                with { TriggerOnUpdateAttributes = "name,description" }, "triggername"), admin);
        await Activate("activate a wait on a rollup of the primary record",
            await SavedAsync(Background("Activation twin wait primary", WaitXaml(Account, Primary, Account, "xrmv_ordertotal")), "waitprimary"), admin);
        await Activate("activate a wait on a rollup companion of the primary record",
            await SavedAsync(Background("Activation twin wait companion", WaitXaml(Account, Primary, Account, "xrmv_ordertotal_state")), "waitcompanion"), admin);
        await Activate("activate a wait on a rollup of a record related through a lookup of one table",
            await SavedAsync(Background("Activation twin wait related", WaitXaml(Order, "InputEntities(&quot;related_xrmv_accountid#account&quot;)", Account,
                "xrmv_ordertotal"), Order), "waitrelated"), admin);
        await Activate("activate a wait on a rollup of a record related through a lookup of two tables",
            await SavedAsync(Background("Activation twin wait customer", WaitXaml(Order, $"InputEntities(&quot;related_{Customer}#account&quot;)", Account,
                "xrmv_ordertotal"), Order), "waitcustomer"), admin);
        twin.Kit.Store.GetTable(Order)!.Attributes!.OfType<Xrmd.Model.Metadata.LookupColumn>().Single(c => c.LogicalName == Customer).Targets
            .Should().Equal([Account, "contact"], "the rollup xrmv_contacttotal lies on the second target of this lookup");
        await Activate("activate a wait on a rollup of the second table of a lookup of two tables",
            await SavedAsync(Background("Activation twin wait second target", WaitXaml(Order, $"InputEntities(&quot;related_{Customer}#contact&quot;)", "contact",
                "xrmv_contacttotal"), Order), "waitsecondtarget"), admin);
        await Activate("activate a wait on a rollup through a lookup name the table does not have",
            await SavedAsync(Background("Activation twin wait no lookup", WaitXaml(Order, "InputEntities(&quot;related_xrmv_nolookup#account&quot;)", Account,
                "xrmv_ordertotal"), Order), "waitnolookup"), admin);
        await Activate("activate a wait on a rollup of a created record",
            await SavedAsync(Background("Activation twin wait created", WaitXaml(Order, "CreatedEntities(&quot;CreateStep1_localParameter&quot;)", Account,
                "xrmv_ordertotal", create: Account), Order), "waitcreated"), admin);
        await Activate("activate a wait on a table that does not exist",
            await SavedAsync(Background("Activation twin wait missing table", WaitXaml("xrmv_missingtable", Primary, "xrmv_missingtable", "xrmv_ordertotal"),
                "xrmv_missingtable"), "waitmissing"), admin);

        // Deactivation, without and with a pending system job.
        await twin.CaseAsync("deactivate the background workflow of the administrator",
            async s => { await activations.DeactivateAsync(s, admin, backgroundByAdmin.Id, default); return "done"; }, backgroundByAdmin.Id);
        var pendingActivation = (Guid)(await twin.ScalarAsync($"SELECT {S.ActiveWorkflowId} FROM data.{S.Table} WHERE {S.WorkflowId} = @id", realtime.Id))!;
        twin.Name(pendingActivation, "{realtimeactivation}");
        twin.Name(Fixed(99), "{pendingjob}");
        await TestSql.ExecAsync(twin.Kit.ConnectionString, $"""
            INSERT INTO data.asyncoperation (asyncoperationid, name, operationtype, {S.WorkflowActivationId}, statecode, statuscode, createdon, modifiedon)
            VALUES (@id, 'Waiting workflow job', 10, @activation, 1, 10, SYSUTCDATETIME(), SYSUTCDATETIME())
            """, ("@id", Fixed(99)), ("@activation", pendingActivation));
        await twin.CaseAsync("deactivate the real-time workflow while a system job of its activation is pending",
            async s => { await activations.DeactivateAsync(s, Caller.Internal, realtime.Id, default); return "done"; }, realtime.Id, pendingActivation);

        // The activation's owner after an Assign of its definition.
        var store = twin.RecordedStore();
        await twin.CaseAsync("after an Assign: the activation's owner is the definition's",
            async s => { await activations.OnAssignedAsync(s, background.Id, default); return "done"; }, background.Id);
        await twin.CaseAsync("assign the definition to another user, then after an Assign",
            async s =>
            {
                await AssignAsync(store, s, background.Id, "systemuser", user);
                await activations.OnAssignedAsync(s, background.Id, default);
                return "done";
            }, background.Id);
        await twin.CaseAsync("assign the definition to a team, then after an Assign",
            async s =>
            {
                await AssignAsync(store, s, background.Id, "team", team);
                await activations.OnAssignedAsync(s, background.Id, default);
                return "done";
            }, background.Id);
        await twin.CaseAsync("after an Assign of a definition without an activation",
            async s => { await activations.OnAssignedAsync(s, backgroundByAdmin.Id, default); return "done"; }, backgroundByAdmin.Id);

        AssertTwin("activation.txt", twin.Normalized());
    }

    // ==== Imported_triggers_are_todays ==============================================================================================

    /// <summary>
    /// <c>import.txt</c>: solutions written by <see cref="WorkflowSolutionBuilder"/> holding a business rule, imported through a
    /// <see cref="SolutionImporter"/> on a recorded core (as <c>SolutionImportProbeTests.Import_calls_are_todays</c> builds it). Its
    /// triggers, rewritten through the builder's <c>edit</c> callback, have child names in another case, nil and empty elements, an
    /// upper-case <c>primaryentitytypecode</c>, a <c>formid</c> the organization has and one it does not, a <c>methodid</c>, a
    /// <c>controltype</c> and a <c>pipelinestage</c>. It is imported as the administrator, again without one trigger, as
    /// <see cref="Caller.Internal"/> under a new name (a new process) and after an Assign of the first one; then two files are refused
    /// (a <c>scope</c> that is not a number, a <c>formid</c> that is not an id). Only the core calls on <c>workflow</c> and
    /// <c>processtrigger</c> are written.
    /// </summary>
    [Fact]
    public async Task Imported_triggers_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        // A contact form the organization has (the seed holds none for contact).
        var form = Fixed(22);
        await twin.ScalarAsync("""
            INSERT INTO data.systemform (systemformid, name, objecttypecode, type, createdon, modifiedon)
            VALUES (@id, N'Import twin form', N'contact', 2, SYSUTCDATETIME(), SYSUTCDATETIME())
            """, form);
        twin.Name(form, "{form}");
        twin.Name(Fixed(20), "{missingform}");
        twin.Name(Fixed(21), "{method}");
        var user = await twin.UserAsync("{seconduser}");
        const string Rule = "Import twin rule", Fresh = "Import twin fresh rule";
        twin.Name(WorkflowSolutionBuilder.IdOf(Rule), "{rule}");
        twin.Name(WorkflowSolutionBuilder.IdOf(Fresh), "{freshrule}");
        for (var i = 0; i < 3; i++)
        {
            twin.Name(WorkflowSolutionBuilder.TriggerIdOf(Rule, i), "{rule trigger" + i + "}");
            twin.Name(WorkflowSolutionBuilder.TriggerIdOf(Fresh, i), "{freshrule trigger" + i + "}");
        }

        XElement[] Triggers(string process, bool withoutLast = false, string scope = "2", string? formId = null)
        {
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            var triggers = new List<XElement>
            {
                new("ProcessTrigger", new XAttribute("processtriggerid", WorkflowSolutionBuilder.TriggerIdOf(process, 0).ToString("B")),
                    new XElement("ControlName", "lastname"), new XElement("Event", "change"), new XElement("PrimaryEntityTypeCode", "CONTACT"),
                    new XElement("ControlType", "1"), new XElement("Scope", scope), new XElement("PipelineStage", "20"),
                    new XElement("MethodId", Fixed(21).ToString("B")), new XElement("FormId", (formId ?? form.ToString("B"))),
                    new XElement("IsCustomizable", "1")),
                new("ProcessTrigger", new XAttribute(xsi + "type", "ProcessTrigger"), new XAttribute(XNamespace.Xmlns + "xsi", xsi.NamespaceName),
                    new XElement("processtriggerid", WorkflowSolutionBuilder.TriggerIdOf(process, 1).ToString("D")),
                    new XElement("controlname", new XAttribute(xsi + "nil", "true")), new XElement("event", "load"),
                    new XElement("primaryentitytypecode", "contact"), new XElement("controltype"), new XElement("scope", "1"),
                    new XElement("pipelinestage", "  "), new XElement("formid", Fixed(20).ToString("D"))),
                new("ProcessTrigger", new XAttribute("processtriggerid", WorkflowSolutionBuilder.TriggerIdOf(process, 2).ToString("B")),
                    new XElement("event", "save"), new XElement("primaryentitytypecode", "contact"), new XElement("scope", "2")),
            };
            if (withoutLast) triggers.RemoveAt(2);
            return [.. triggers];
        }
        byte[] File(string process, XElement[] triggers) => WorkflowSolutionBuilder.Build("importtwin", false, entries =>
        {
            XDocument customizations;
            using (var read = new MemoryStream(entries["customizations.xml"])) customizations = XDocument.Load(read);
            var workflow = customizations.Descendants("Workflow").Single();
            workflow.Element("ProcessTriggers")?.Remove();
            workflow.Add(new XElement("ProcessTriggers", triggers));
            using var written = new MemoryStream();
            customizations.Save(written);
            entries["customizations.xml"] = written.ToArray();
        }, new TestProcess(process, "business-rule-entity", Category: 2, Mode: 1, PrimaryEntity: "contact", StateCode: 0, TriggerOnCreate: false));

        await twin.ImportCaseAsync("import the business rule as the administrator", twin.Kit.Caller, File(Rule, Triggers(Rule)), WorkflowSolutionBuilder.IdOf(Rule));
        await twin.ImportCaseAsync("import it again without its last trigger", twin.Kit.Caller, File(Rule, Triggers(Rule, withoutLast: true)), WorkflowSolutionBuilder.IdOf(Rule));
        await twin.ImportCaseAsync("import a new business rule as Caller.Internal", Caller.Internal, File(Fresh, Triggers(Fresh)), WorkflowSolutionBuilder.IdOf(Fresh));
        await twin.CaseAsync("assign the first business rule to another user",
            s => Assigned(AssignAsync(twin.RecordedStore(), s, WorkflowSolutionBuilder.IdOf(Rule), "systemuser", user)), WorkflowSolutionBuilder.IdOf(Rule));
        await twin.ImportCaseAsync("import the first business rule again as Caller.Internal after the Assign", Caller.Internal,
            File(Rule, Triggers(Rule, withoutLast: true)), WorkflowSolutionBuilder.IdOf(Rule));
        await twin.ImportCaseAsync("import a trigger whose scope is not a number", twin.Kit.Caller, File(Rule, Triggers(Rule, scope: "entity")),
            WorkflowSolutionBuilder.IdOf(Rule));
        await twin.ImportCaseAsync("import a trigger whose formid is not an id", twin.Kit.Caller, File(Rule, Triggers(Rule, formId: "the main form")),
            WorkflowSolutionBuilder.IdOf(Rule));

        AssertTwin("import.txt", twin.Normalized());
    }

    // ==== Process_writes_are_todays =================================================================================================

    /// <summary>
    /// <c>writes.txt</c>: public Create and Update of a <c>workflow</c> Draft that reach the pipeline hook's validation: through the
    /// test's organization service with SDK values, then with a value of another type in the Target (<c>category</c> an
    /// <c>Int32</c>, <c>ondemand</c> a <c>String</c>, <c>rank</c> an <c>Int64</c> and a <c>Money</c>, <c>ownerid</c> a <c>Guid</c>,
    /// <c>parentworkflowid</c> a <c>String</c>, <c>mode</c> an <c>OptionSetValueCollection</c>); through the Web API, a <c>POST</c>
    /// and a <c>PATCH</c> of the same Draft, then values of another JSON type. Each with its answer or fault and the row read back.
    /// </summary>
    [Fact]
    public async Task Process_writes_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        var service = twin.Kit.Admin;
        var draft = Fixed(30);
        twin.Name(draft, "{draft}");
        Entity Created(Guid id, string name) => new(S.Table, id)
        {
            [S.Name] = name, [S.CategoryColumn] = new OptionSetValue(0), [S.ModeColumn] = new OptionSetValue(0), [S.TypeColumn] = new OptionSetValue(1),
            [S.ScopeColumn] = new OptionSetValue(4), [S.PrimaryEntity] = Account, [S.Xaml] = WaitXaml(Account, Primary, Account, "name"),
            [S.TriggerOnCreate] = true,
        };
        await twin.WriteCaseAsync("organization service: Create a Draft", async () => $"created: {await service.CreateAsync(Created(draft, "Writes twin draft")):D}", draft);
        await twin.WriteCaseAsync("organization service: Update its name, XAML and update list", async () =>
        {
            await service.UpdateAsync(new Entity(S.Table, draft)
            {
                [S.Name] = "Writes twin draft renamed", [S.Xaml] = WaitXaml(Account, Primary, Account, "description"),
                [S.TriggerOnUpdateAttributeList] = "name,description",
            });
            return "updated";
        }, draft);

        var n = 30;
        foreach (var (label, column, value) in new (string, string, object)[]
                 {
                     ("category as Int32 3", S.CategoryColumn, 3), ("ondemand as String \"true\"", S.OnDemand, "true"), ("rank as Int64 1", S.Rank, 1L),
                     ("rank as Money", S.Rank, new Money(5m)), ("ownerid as Guid", "ownerid", twin.Kit.Caller.UserId),
                     ("parentworkflowid as String", S.ParentWorkflowId, draft.ToString("D")),
                     ("mode as OptionSetValueCollection", S.ModeColumn, new OptionSetValueCollection { new(1) }),
                 })
        {
            var id = Fixed(++n);
            twin.Name(id, "{create " + label + "}");
            await twin.WriteCaseAsync($"organization service: Create a Draft with {label}", async () =>
            {
                var target = Created(id, "Writes twin " + label);
                target[column] = value;
                return $"created: {await service.CreateAsync(target):D}";
            }, id);
            await twin.WriteCaseAsync($"organization service: Update the Draft's name with {label}", async () =>
            {
                await service.UpdateAsync(new Entity(S.Table, draft) { [S.Name] = "Writes twin " + label, [column] = value });
                return "updated";
            }, draft);
        }

        // The Web API.
        var web = Fixed(40);
        twin.Name(web, "{webdraft}");
        var created = new JsonObject
        {
            ["workflowid"] = web.ToString("D"), ["name"] = "Writes twin web draft", ["category"] = 0, ["mode"] = 0, ["type"] = 1, ["scope"] = 4,
            ["primaryentity"] = Account, ["xaml"] = WaitXaml(Account, Primary, Account, "name"), ["triggeroncreate"] = true,
        };
        await twin.WriteCaseAsync("Web API: POST a Draft", () => twin.SendAsync(HttpMethod.Post, "workflows", created), web);
        await twin.WriteCaseAsync("Web API: PATCH its name, XAML and update list", () => twin.SendAsync(HttpMethod.Patch, $"workflows({web:D})", new JsonObject
        {
            ["name"] = "Writes twin web draft renamed", ["xaml"] = WaitXaml(Account, Primary, Account, "description"),
            ["triggeronupdateattributelist"] = "name,description",
        }), web);
        var webWrong = Fixed(41);
        twin.Name(webWrong, "{webwrong}");
        var wrong = (JsonObject)created.DeepClone();
        wrong["workflowid"] = webWrong.ToString("D");
        wrong["category"] = "3";
        await twin.WriteCaseAsync("Web API: POST a Draft with category as a string", () => twin.SendAsync(HttpMethod.Post, "workflows", wrong), webWrong);
        await twin.WriteCaseAsync("Web API: PATCH the Draft with ondemand as a string",
            () => twin.SendAsync(HttpMethod.Patch, $"workflows({web:D})", new JsonObject { ["name"] = "Writes twin web ondemand", ["ondemand"] = "true" }), web);
        await twin.WriteCaseAsync("Web API: PATCH the Draft with rank as a decimal",
            () => twin.SendAsync(HttpMethod.Patch, $"workflows({web:D})", new JsonObject { ["name"] = "Writes twin web rank", ["rank"] = 1.5m }), web);

        AssertTwin("writes.txt", twin.Normalized());
    }

    // ==== the rows of the scenarios =================================================================================================

    /// <summary>A background Draft workflow on <c>account</c> whose wait reads <c>name</c>, with an update trigger and a description.</summary>
    private static WorkflowRow Draft(Guid id, string name) => new()
    {
        Id = id, Name = name, Description = "A twin process", Category = 0, Mode = 0, Type = 1, Scope = 4, PrimaryEntity = Account,
        Xaml = WaitXaml(Account, Primary, Account, "name"), TriggerOnCreate = true, TriggerOnUpdateAttributes = "name", RunAs = 1,
        IntroducedVersion = "1.0.0.0", InputParameters = null, Rank = 0,
    };

    /// <summary>A Draft business rule on <c>contact</c> (the <c>business-rule-entity</c> fixture), without a <c>processtriggerscope</c>.</summary>
    private static WorkflowRow Rule(Guid id, string name) => new()
    {
        Id = id, Name = name, Category = 2, Mode = 1, Type = 1, Scope = 4, PrimaryEntity = "contact",
        Xaml = WorkflowFixtures.Xaml("business-rule-entity"),
    };

    /// <summary>A Draft action named <paramref name="uniqueName"/> (its message) on <paramref name="table"/>.</summary>
    private static WorkflowRow Action(Guid id, string name, string uniqueName, string table, string? xaml = null) => new()
    {
        Id = id, Name = name, Category = 3, Mode = 0, Type = 1, Scope = 4, RunAs = 1, PrimaryEntity = table, UniqueName = uniqueName,
        Xaml = xaml ?? WorkflowTestHelper.Without(WorkflowFixtures.Xaml("action-echo"), "ActionStep2"),
    };

    /// <summary>
    /// <paramref name="row"/> owned by <paramref name="table"/> <paramref name="id"/>, the owner built as the type
    /// <see cref="WorkflowRow.OwnerId"/> has (an <c>EntityReference</c> or a <c>RecordReference</c>) (S.2h1c, Decision 2).
    /// </summary>
    private static WorkflowRow WithOwner(WorkflowRow row, string table, Guid id, string? name)
    {
        var property = typeof(WorkflowRow).GetProperty(nameof(WorkflowRow.OwnerId))!;
        var copy = row with { };
        property.SetValue(copy, Reference(property.PropertyType, table, id, name));
        return copy;
    }

    /// <summary>A reference of <paramref name="type"/> (an <c>EntityReference</c> or a <c>RecordReference</c>).</summary>
    private static object Reference(Type type, string table, Guid id, string? name)
    {
        var reference = Activator.CreateInstance(Nullable.GetUnderlyingType(type) ?? type)!;
        reference.GetType().GetProperty("LogicalName")!.SetValue(reference, table);
        reference.GetType().GetProperty("Id")!.SetValue(reference, id);
        reference.GetType().GetProperty("Name")!.SetValue(reference, name);
        return reference;
    }

    private const string Crm = ", Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35";

    /// <summary>
    /// A background workflow's XAML on <paramref name="primary"/> whose one wait reads <paramref name="attribute"/> of the record
    /// <paramref name="record"/> (an <c>InputEntities</c> or <c>CreatedEntities</c> expression) of <paramref name="table"/>; with
    /// <paramref name="create"/>, a step that creates a record of that table comes first (<c>CreatedEntities("CreateStep1_localParameter")</c>).
    /// </summary>
    private static string WaitXaml(string primary, string record, string table, string attribute, string? create = null)
    {
        var createStep = create is null ? "" : $$"""
                <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.StepComposite{{Crm}}" DisplayName="CreateStep1: create a record">
                  <mxswa:ActivityReference.Properties>
                    <sco:Collection x:TypeArguments="Variable" x:Key="Variables" />
                    <sco:Collection x:TypeArguments="Activity" x:Key="Activities">
                      <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep1_localParameter#Temp&quot;)]" Value="[New Entity(&quot;{{create}}&quot;)]" />
                      <mxswa:CreateEntity EntityId="{x:Null}" DisplayName="CreateStep1" Entity="[CreatedEntities(&quot;CreateStep1_localParameter#Temp&quot;)]" EntityName="{{create}}" />
                      <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep1_localParameter&quot;)]" Value="[CreatedEntities(&quot;CreateStep1_localParameter#Temp&quot;)]" />
                      <Persist />
                    </sco:Collection>
                  </mxswa:ActivityReference.Properties>
                </mxswa:ActivityReference>

            """;
        return $$"""
            <Activity x:Class="XrmWorkflowStoreTwin" xmlns="http://schemas.microsoft.com/netfx/2009/xaml/activities" xmlns:mxs="clr-namespace:Microsoft.Xrm.Sdk;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mxsq="clr-namespace:Microsoft.Xrm.Sdk.Query;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mxswa="clr-namespace:Microsoft.Xrm.Sdk.Workflow.Activities;assembly=Microsoft.Xrm.Sdk.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:sco="clr-namespace:System.Collections.ObjectModel;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <mxswa:Workflow>
            {{createStep}}    <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.ConditionSequence{{Crm}}" DisplayName="WaitStep2: wait for the column">
                  <mxswa:ActivityReference.Arguments>
                    <InArgument x:TypeArguments="x:Boolean" x:Key="Wait">True</InArgument>
                  </mxswa:ActivityReference.Arguments>
                  <mxswa:ActivityReference.Properties>
                    <sco:Collection x:TypeArguments="Variable" x:Key="Variables" />
                    <sco:Collection x:TypeArguments="Activity" x:Key="Activities">
                      <mxswa:GetEntityProperty Attribute="{{attribute}}" Entity="[{{record}}]" EntityName="{{table}}" Value="[WaitStep2_1]" />
                      <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateCondition{{Crm}}" DisplayName="EvaluateCondition">
                        <mxswa:ActivityReference.Arguments>
                          <InArgument x:TypeArguments="mxsq:ConditionOperator" x:Key="ConditionOperator">NotNull</InArgument>
                          <InArgument x:TypeArguments="x:Object" x:Key="Operand">[WaitStep2_1]</InArgument>
                          <OutArgument x:TypeArguments="x:Boolean" x:Key="Result">[WaitStep2_condition]</OutArgument>
                        </mxswa:ActivityReference.Arguments>
                      </mxswa:ActivityReference>
                      <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.ConditionBranch{{Crm}}" DisplayName="WaitBranchStep3">
                        <mxswa:ActivityReference.Arguments>
                          <InArgument x:TypeArguments="x:Boolean" x:Key="Condition">[WaitStep2_condition]</InArgument>
                        </mxswa:ActivityReference.Arguments>
                        <mxswa:ActivityReference.Properties>
                          <mxswa:ActivityReference x:Key="Then" AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.Composite{{Crm}}" DisplayName="WaitBranchStep3">
                            <mxswa:ActivityReference.Properties>
                              <sco:Collection x:TypeArguments="Variable" x:Key="Variables" />
                              <sco:Collection x:TypeArguments="Activity" x:Key="Activities">
                                <mxswa:SetState DisplayName="SetStateStep4: deactivate" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityId="{x:Null}" EntityName="{{primary}}" State="1" Status="2" />
                              </sco:Collection>
                            </mxswa:ActivityReference.Properties>
                          </mxswa:ActivityReference>
                          <x:Null x:Key="Else" />
                        </mxswa:ActivityReference.Properties>
                      </mxswa:ActivityReference>
                    </sco:Collection>
                  </mxswa:ActivityReference.Properties>
                </mxswa:ActivityReference>
              </mxswa:Workflow>
            </Activity>
            """;
    }

    /// <summary>
    /// The tables of the activation: <c>account</c> with the parity export's rollups <c>xrmv_ordertotal</c> (Decimal) and
    /// <c>xrmv_treebudget</c> (Currency), <c>xrmv_calcorder</c> with the lookup <c>xrmv_accountid</c> to <c>account</c> (built as
    /// <c>RollupMessageTests</c> builds them) and the customer lookup <c>new_customerid</c> (<c>account</c>, <c>contact</c>).
    /// </summary>
    private static async Task RollupTablesAsync(Twin twin)
    {
        var store = (MetadataStore)twin.Kit.Store;
        static T Named<T>(T a, string name) where T : AttributeMetadata
        {
            a.LogicalName = name;
            a.SchemaName = name;
            a.DisplayName = SdkSystemAttributes.CreateLabel(name, 1033);
            return a;
        }
        static T Rollup<T>(T a, string name) where T : AttributeMetadata
        {
            Named(a, name);
            a.SourceType = RollupColumns.Rollup;
            ComputedColumnRulesSdk.SetFormula(a, System.IO.File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "rollup", "real", $"account-{name}.xaml")));
            return a;
        }
        static OptionSetMetadata Options(params int[] values) =>
            new(new OptionMetadataCollection(values.Select(v => new OptionMetadata(SdkSystemAttributes.CreateLabel("Option " + v, 1033), v)).ToList()))
            {
                IsGlobal = false, OptionSetType = OptionSetType.Picklist,
            };

        await store.AddAttributeAsync(Account, Named(new MoneyAttributeMetadata { PrecisionSource = 2 }, "xrmv_budget"));
        await store.CreateEntityAsync(new EntityMetadata
        {
            LogicalName = Order, SchemaName = Order, OwnershipType = OwnershipTypes.UserOwned, DisplayName = SdkSystemAttributes.CreateLabel(Order, 1033),
        }, new StringAttributeMetadata { LogicalName = "xrmv_name", SchemaName = "xrmv_name", MaxLength = 100 });
        await store.AddAttributeAsync(Order, Named(new DecimalAttributeMetadata { Precision = 2 }, "xrmv_amount"));
        await store.AddAttributeAsync(Order, Named(new DateTimeAttributeMetadata(DateTimeFormat.DateAndTime) { DateTimeBehavior = DateTimeBehavior.UserLocal }, "xrmv_startedon"));
        await store.AddAttributeAsync(Order, Named(new PicklistAttributeMetadata { OptionSet = Options(1, 2, 3) }, "xrmv_status"));
        await TestEntities.InSessionAsync(twin.Kit.ConnectionString, s => store.CreateOneToManyAsync(s, new OneToManyRelationshipMetadata
        {
            SchemaName = "xrmv_calcorder_AccountId_account", ReferencedEntity = Account, ReferencingEntity = Order, ReferencedAttribute = "accountid",
        }, Named(new LookupAttributeMetadata(), "xrmv_accountid"), CancellationToken.None));
        foreach (var rollup in new AttributeMetadata[]
                 {
                     Rollup(new DecimalAttributeMetadata { Precision = 2 }, "xrmv_ordertotal"), Rollup(new MoneyAttributeMetadata { PrecisionSource = 2 }, "xrmv_treebudget"),
                 })
            await store.AddAttributeAsync(Account, rollup);
        // A rollup on contact, the second target of the customer lookup: the account formula over a lookup to contact.
        await TestEntities.InSessionAsync(twin.Kit.ConnectionString, s => store.CreateOneToManyAsync(s, new OneToManyRelationshipMetadata
        {
            SchemaName = "xrmv_calcorder_ContactId_contact", ReferencedEntity = "contact", ReferencingEntity = Order, ReferencedAttribute = "contactid",
        }, Named(new LookupAttributeMetadata(), "xrmv_contactid"), CancellationToken.None));
        var contactTotal = Named(new DecimalAttributeMetadata { Precision = 2 }, "xrmv_contacttotal");
        contactTotal.SourceType = RollupColumns.Rollup;
        ComputedColumnRulesSdk.SetFormula(contactTotal, System.IO.File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "fixtures", "rollup", "real",
            "account-xrmv_ordertotal.xaml")).Replace("xrmv_calcorder_AccountId_account", "xrmv_calcorder_ContactId_contact").Replace("xrmv_accountid", "xrmv_contactid"));
        await store.AddAttributeAsync("contact", contactTotal);
        await store.RollupJobNotifications;
        static OneToManyRelationshipMetadata Relationship(string schemaName, string referenced) => new()
        {
            SchemaName = schemaName, ReferencingEntity = Order, ReferencedEntity = referenced,
            CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
        };
        await twin.Kit.Admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
        {
            Lookup = new LookupAttributeMetadata
            {
                LogicalName = Customer, SchemaName = Customer, DisplayName = SdkSystemAttributes.CreateLabel("Customer", 1033),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
            },
            OneToManyRelationships = [Relationship("new_xrmv_calcorder_account", Account), Relationship("new_xrmv_calcorder_contact", "contact")],
        });
    }

    // ==== the calls, through the members the store has (S.2h1c, Decision 7) ========================================================

    /// <summary>
    /// <see cref="WorkflowStore"/>'s <c>SaveAsync</c> with <paramref name="triggers"/> as the type its third parameter takes: the SDK
    /// entities, or their model records.
    /// </summary>
    private static Task SaveAsync(WorkflowStore store, DataSession s, WorkflowRow row, IEnumerable<Entity> triggers)
    {
        var method = typeof(WorkflowStore).GetMethod("SaveAsync", InstanceMembers)!;
        var element = method.GetParameters()[2].ParameterType.GetGenericArguments()[0];
        object list = element == typeof(Entity) ? triggers.ToList() : triggers.Select(t => t.ToModel()).ToList();
        return (Task)Invoke(method, store, s, row, list, CancellationToken.None)!;
    }

    /// <summary><see cref="WorkflowStore"/>'s <c>AssignAsync</c> with the owner built as the type of its third parameter.</summary>
    private static Task AssignAsync(WorkflowStore store, DataSession s, Guid id, string table, Guid owner)
    {
        var method = typeof(WorkflowStore).GetMethod("AssignAsync", InstanceMembers)!;
        return (Task)Invoke(method, store, s, id, Reference(method.GetParameters()[2].ParameterType, table, owner, null), CancellationToken.None)!;
    }

    private static object? Invoke(MethodInfo method, object target, params object?[] arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async Task<string> Saved(Task save)
    {
        await save;
        return "saved";
    }

    private static async Task<string> Assigned(Task assign)
    {
        await assign;
        return "assigned";
    }

    // ==== text ======================================================================================================================

    /// <summary>A row as <c>rows.txt</c> writes it: its members in declaration order, each with its CLR type; the owner as its reference.</summary>
    private static string Row(WorkflowRow? row)
    {
        if (row is null) return "row: null";
        var text = new StringBuilder("row:");
        foreach (var property in typeof(WorkflowRow).GetProperties(BindingFlags.Instance | BindingFlags.Public).OrderBy(p => p.MetadataToken))
        {
            var value = property.GetValue(row);
            text.Append("\n  ").Append(property.Name).Append(": ");
            if (property.Name == nameof(WorkflowRow.OwnerId))
            {
                if (value is null)
                {
                    text.Append("null");
                    continue;
                }
                string? Read(string name) => value.GetType().GetProperty(name)!.GetValue(value) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
                text.Append("reference ").Append(Read("LogicalName")).Append(' ').Append(Read("Id")).Append(" name ")
                    .Append(Read("Name") is { } ownerName ? CoreDump.Quote(ownerName) : "null");
            }
            else text.Append(value is string s && s.Length >= 200 ? "String " + Twin.Later(s) : CoreCallRecorder.Value(value));
        }
        return text.ToString();
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/workflow-store-twin/{name}</c>: a missing file is written once and the
    /// test fails; an existing file is never rewritten.
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!System.IO.File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {name} written, review and commit");
        }

        // Compare as text first: a difference is readable; then the bytes.
        var because = $"tests/fixtures/{TwinDirectory}/{name} is a twin pin and never changes";
        text.Should().Be(Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(path)), because);
        actual.Should().Equal(System.IO.File.ReadAllBytes(path), because);
    }

    // ==== one twin file =============================================================================================================

    /// <summary>
    /// The organization of one test (a database of its own, auditing on for the organization, <c>workflow</c> and
    /// <c>processtrigger</c>, set back on dispose), the recorded core calls and the text of its twin file.
    /// </summary>
    private sealed class Twin : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex VersionPattern = new("(versionnumber: Int64 |\"versionnumber\":|W/\\\\?\")[0-9]+");
        private static readonly Regex LongLine = new("^(\\s*[^:\"]+: String )\"(.{200,})\"$");
        private static readonly Regex LongJsonString = new("\"((?:[^\"\\\\]|\\\\.){200,})\"");
        private static readonly Regex Pending = new("\u0001([^\u0002]*)\u0002");

        private readonly StringBuilder _file = new();
        private readonly List<string> _calls = [];
        private readonly List<(Guid Id, string Name)> _known = [];
        private readonly HashSet<Guid> _audits = [];
        private readonly Dictionary<Guid, List<Guid>> _triggers = [];
        private readonly AsyncServiceScope _scope;
        private bool? _organizationAudit, _workflowAudit, _triggerAudit;

        private Twin(CoreScenarioKit kit)
        {
            Kit = kit;
            _scope = kit.Services.CreateAsyncScope();
        }

        public CoreScenarioKit Kit { get; }

        private IPipelineCore Core => _scope.ServiceProvider.GetRequiredService<IPipelineCore>();

        public static async Task<Twin> StartAsync(XrmdFixture fx)
        {
            var twin = new Twin(await CoreScenarioKit.StartAsync(fx, ownDatabase: true));
            var kit = twin.Kit;
            twin._known.Add((kit.Caller.UserId, "{user}"));
            twin._known.Add((kit.Caller.BusinessUnitId, "{businessunit}"));
            twin._known.Add(((Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!, "{organization}"));
            twin._known.Add((fx.AdminObjectId, "{useraad}"));
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
                twin._known.Add((await twin.Core.SystemUserIdAsync(new DataSession(conn, null), default), "{system}"));

            // Auditing on for this test (set back on dispose), so that the audit sections show what is written.
            twin._organizationAudit = Convert.ToBoolean(await kit.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);
            twin._workflowAudit = kit.Store.GetTable(S.Table)?.IsAuditEnabled?.Value ?? false;
            twin._triggerAudit = kit.Store.GetTable(S.TriggerTable)?.IsAuditEnabled?.Value ?? false;
            var outcome = await twin.SetAuditAsync(true, true, true);
            twin._file.Append("auditing: ").Append(outcome).Append('\n');
            return twin;
        }

        /// <summary>Sets the audit flags; returns what each answered and what each table reads back.</summary>
        private async Task<string> SetAuditAsync(bool organization, bool workflow, bool trigger)
        {
            async Task<string> TableAsync(string table, bool on)
            {
                try
                {
                    await Kit.Admin.ExecuteAsync(new UpdateEntityRequest
                    {
                        Entity = new EntityMetadata { LogicalName = table, IsAuditEnabled = new BooleanManagedProperty(on) },
                    });
                    return $"{table} {(Kit.Store.GetTable(table)?.IsAuditEnabled?.Value ?? false ? "on" : "off")}";
                }
                catch (Exception ex)
                {
                    return $"{table} refused ({Fault(ex)}), {(Kit.Store.GetTable(table)?.IsAuditEnabled?.Value ?? false ? "on" : "off")}";
                }
            }
            var id = (Guid)(await Kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
            await Kit.Admin.UpdateAsync(new Entity("organization", id) { ["isauditenabled"] = organization });
            return $"organization {(organization ? "on" : "off")}, {await TableAsync(S.Table, workflow)}, {await TableAsync(S.TriggerTable, trigger)}";
        }

        public async ValueTask DisposeAsync()
        {
            if (_organizationAudit is { } organization && _workflowAudit is { } workflow && _triggerAudit is { } trigger)
                await SetAuditAsync(organization, workflow, trigger);
            await _scope.DisposeAsync();
            await Kit.DisposeAsync();
        }

        /// <summary>Names <paramref name="id"/> <paramref name="name"/> in the file (an id named once keeps its first name).</summary>
        public void Name(Guid id, string name) => _known.Add((id, name));

        /// <summary>A <see cref="WorkflowStore"/> over a <see cref="CoreCallRecorder"/> of the host's core.</summary>
        public WorkflowStore RecordedStore() =>
            new(new CoreCallRecorder(Core, _calls), _scope.ServiceProvider.GetRequiredService<WorkflowRegistry>());

        /// <summary>The host's <see cref="WorkflowStore"/> (the arrangements, not recorded).</summary>
        public WorkflowStore HostStore() => _scope.ServiceProvider.GetRequiredService<WorkflowStore>();

        /// <summary>
        /// A <see cref="WorkflowActivation"/> over <see cref="RecordedStore"/>, the host's guard and metadata store and an
        /// <see cref="ActionMessages"/> on the recorded core.
        /// </summary>
        public WorkflowActivation Activation()
        {
            var core = new CoreCallRecorder(Core, _calls);
            var store = new WorkflowStore(core, _scope.ServiceProvider.GetRequiredService<WorkflowRegistry>());
            return new WorkflowActivation(store, _scope.ServiceProvider.GetRequiredService<SecurityGuard>(),
                new ActionMessages(core, Kit.Store), Kit.Store);
        }

        /// <summary>A user of the root business unit, named in the file.</summary>
        public async Task<Guid> UserAsync(string name)
        {
            var id = await Kit.UserAsync();
            Name(id, name);
            return id;
        }

        /// <summary>An owner team of the root business unit, made by the administrator, named in the file.</summary>
        public async Task<Guid> TeamAsync(string teamName, string name)
        {
            var id = await Kit.Admin.CreateAsync(new Entity("team")
            {
                ["name"] = teamName, ["businessunitid"] = new EntityReference("businessunit", Kit.Caller.BusinessUnitId),
            });
            Kit.Cache.Invalidate();
            Name(id, name);
            return id;
        }

        public async Task<object?> ScalarAsync(string sql, object parameter)
        {
            await using var conn = await TestProvider.OpenAsync(Kit.ConnectionString);
            await using var cmd = TestSql.Command(conn, sql);
            cmd.Parameters.AddWithValue("@id", parameter);
            cmd.Parameters.AddWithValue("@t", parameter);
            var value = await cmd.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }

        private async Task<T> InTransactionAsync<T>(Func<DataSession, Task<T>> call)
        {
            await using var conn = await _scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var s = new DataSession(conn, tx);
            try
            {
                var result = await call(s);
                await tx.CommitAsync();
                s.Committed();
                return result;
            }
            catch
            {
                await tx.RollbackAsync();
                s.RolledBack();
                throw;
            }
        }

        /// <summary>An arrangement in a transaction of its own: nothing is written to the file.</summary>
        public Task ArrangeAsync(Func<DataSession, Task> call) => InTransactionAsync(async s =>
        {
            await call(s);
            _calls.Clear();
            return 0;
        });

        /// <summary>
        /// One scenario in a transaction of its own (committed, or rolled back on a fault): its core calls, its answer or fault, then
        /// for each of <paramref name="processes"/> the <c>workflow</c> row and its <c>processtrigger</c> rows read back and the new
        /// audit rows on them.
        /// </summary>
        public async Task CaseAsync(string title, Func<DataSession, Task<string>> call, params Guid[] processes)
        {
            _calls.Clear();
            string answer;
            try
            {
                answer = await InTransactionAsync(call);
            }
            catch (Exception ex) when (ex is XrmdFaultException or ArgumentException or InvalidOperationException or InvalidCastException)
            {
                answer = "fault: " + Fault(ex);
            }
            await SectionAsync(title, answer, processes);
        }

        /// <summary>An import of <paramref name="file"/> as <paramref name="caller"/> through a <see cref="SolutionImporter"/> on a recorded core.</summary>
        public async Task ImportCaseAsync(string title, Caller caller, byte[] file, params Guid[] processes)
        {
            _calls.Clear();
            string answer;
            await using (var scope = Kit.Services.CreateAsyncScope())
            {
                var importer = ActivatorUtilities.CreateInstance<SolutionImporter>(scope.ServiceProvider,
                    new CoreCallRecorder(scope.ServiceProvider.GetRequiredService<IPipelineCore>(), _calls));
                try
                {
                    var result = await importer.ImportInOwnTransactionAsync(caller, file, new ImportOptions(null, false, false), default);
                    answer = $"imported: import job {result.ImportJobId:D}, solution {result.SolutionId:D}, warnings {result.Warnings.Count}";
                    foreach (var warning in result.Warnings) answer += "\n  warning: " + OneLine(warning);
                }
                catch (Exception ex)
                {
                    answer = "fault: " + Fault(ex);
                }
            }
            // Only the calls on the process rows: the import's other components are pinned by solution-transfer-golden.
            _calls.RemoveAll(call => !Regex.IsMatch(string.Join("\n", call.Split('\n').Take(2)), $"(Target|RecordReference) ({S.Table}|{S.TriggerTable}) "));
            await SectionAsync(title, answer, processes);
        }

        /// <summary>A public write (no core call recorded): its answer or fault, then the row read back and its new audit rows.</summary>
        public async Task WriteCaseAsync(string title, Func<Task<string>> call, params Guid[] processes)
        {
            _calls.Clear();
            string answer;
            try
            {
                answer = await call();
            }
            catch (Exception ex)
            {
                answer = "fault: " + Fault(ex);
            }
            await SectionAsync(title, answer, processes);
        }

        /// <summary>A Web API request as the administrator: the status, the <c>OData-EntityId</c> and the body of the answer.</summary>
        public async Task<string> SendAsync(HttpMethod method, string path, JsonObject body)
        {
            using var client = Kit.CreateClient();
            using var request = new HttpRequestMessage(method, Api + path)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(Kit.Fx.AdminObjectId, Kit.Fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = new StringBuilder("status ").Append((int)response.StatusCode);
            if (response.Headers.TryGetValues("OData-EntityId", out var ids)) text.Append(", OData-EntityId ").Append(string.Join(",", ids));
            var content = await response.Content.ReadAsStringAsync();
            if (content.Length > 0) text.Append("\n  body: ").Append(OneLine(content));
            return text.ToString();
        }

        private async Task SectionAsync(string title, string answer, Guid[] processes)
        {
            _file.Append("=== ").Append(title).Append(" ===\n");
            if (_calls.Count > 0)
            {
                _file.Append("calls:\n");
                foreach (var call in _calls)
                    foreach (var line in call.Split('\n'))
                    {
                        var m = LongLine.Match(line);
                        _file.Append("  ").Append(m.Success ? m.Groups[1].Value + Later(m.Groups[2].Value) : line).Append('\n');
                    }
            }
            _file.Append(answer).Append('\n');
            // A definition's current activation is read back after it.
            var queue = new List<Guid>(processes);
            for (var i = 0; i < queue.Count; i++)
            {
                var process = queue[i];
                if (await RowAsync(S.Table, process) is { } row && row.GetValue<RecordReference>(S.ActiveWorkflowId) is { } active
                    && !queue.Contains(active.Id))
                    queue.Add(active.Id);
                await using (var conn = await TestProvider.OpenAsync(Kit.ConnectionString))
                await using (var cmd = TestSql.Command(conn,
                                 $"SELECT [{S.ProcessTriggerId}] FROM data.[{S.TriggerTable}] WHERE [{S.ProcessId}] = @id ORDER BY [{S.Event}], [{S.ControlName}]"))
                {
                    cmd.Parameters.AddWithValue("@id", process);
                    await using var rd = await cmd.ExecuteReaderAsync();
                    var triggers = _triggers.TryGetValue(process, out var seen) ? seen : _triggers[process] = [];
                    var now = new List<Guid>();
                    while (await rd.ReadAsync()) now.Add(rd.GetGuid(0));
                    await rd.DisposeAsync();
                    foreach (var trigger in now)
                    {
                        if (!triggers.Contains(trigger)) triggers.Add(trigger);
                        await RowAsync(S.TriggerTable, trigger);
                    }
                }
                await AuditAsync(process);
                foreach (var trigger in _triggers[process]) await AuditAsync(trigger);
            }
        }

        /// <summary>The row read back with the core's <c>RetrieveImageAsync</c>, its columns by name, each value with its CLR type.</summary>
        private async Task<Record?> RowAsync(string table, Guid id)
        {
            await using var conn = await TestProvider.OpenAsync(Kit.ConnectionString);
            var record = await Core.RetrieveImageAsync(new RecordReference { LogicalName = table, Id = id }, null, new DataSession(conn, null), default);
            _file.Append(table).Append(' ').Append(id.ToString("D"));
            if (record is null)
            {
                _file.Append(": none\n");
                return null;
            }
            _file.Append(":\n");
            foreach (var (name, value) in record.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
                _file.Append("  ").Append(name).Append(": ")
                    .Append(value is string s && s.Length >= 200 ? "String " + Later(s) : CoreCallRecorder.Value(value)).Append('\n');
            return record;
        }

        /// <summary>
        /// The audit rows on <paramref name="id"/> not shown yet, by creation time, action and operation, then by their change data with
        /// its ids masked (two rows of one transaction can share a time): action, operation, table, users, time, the changed columns
        /// and the change data (its long strings hashed).
        /// </summary>
        private async Task AuditAsync(Guid id)
        {
            await using var conn = await TestProvider.OpenAsync(Kit.ConnectionString);
            await using var cmd = TestSql.Command(conn,
                "SELECT auditid, action, operation, objecttypecode, userid, callinguserid, createdon, attributemask, changedata FROM data.audit " +
                "WHERE objectid = @id");
            cmd.Parameters.AddWithValue("@id", id);
            await using var rd = await cmd.ExecuteReaderAsync();
            string Int(int i) => rd.IsDBNull(i) ? "null" : Convert.ToInt32(rd.GetValue(i), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            string Text(int i) => rd.IsDBNull(i) ? "null" : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!;
            var rows = new List<(DateTime CreatedOn, int Action, int Operation, string Key, string Text)>();
            int Number(int i) => rd.IsDBNull(i) ? -1 : Convert.ToInt32(rd.GetValue(i), CultureInfo.InvariantCulture);
            while (await rd.ReadAsync())
            {
                if (!_audits.Add(rd.GetGuid(0))) continue;
                var changeData = rd.IsDBNull(8) ? "null" : OneLine(rd.GetString(8));
                var text = new StringBuilder()
                    .Append("  action ").Append(Int(1)).Append(" operation ").Append(Int(2)).Append(" objecttypecode ").Append(Text(3))
                    .Append(" userid ").Append(Text(4)).Append(" callinguserid ").Append(Text(5)).Append(" createdon ")
                    .Append(rd.IsDBNull(6) ? "null" : "{date}").Append('\n')
                    .Append("    attributemask: ").Append(Text(7)).Append('\n')
                    .Append("    changedata: ").Append(rd.IsDBNull(8) ? "null" : LongJsonString.Replace(changeData, m => "\"" + Later(m.Groups[1].Value) + "\""))
                    .Append('\n').ToString();
                var createdOn = rd.IsDBNull(6) ? DateTime.MinValue : Convert.ToDateTime(rd.GetValue(6), CultureInfo.InvariantCulture);
                rows.Add((createdOn, Number(1), Number(2), GuidPattern.Replace(changeData, "{id}"), text));
            }
            if (rows.Count == 0) return;
            _file.Append("audit on ").Append(id.ToString("D")).Append(":\n");
            foreach (var row in rows.OrderBy(r => r.CreatedOn).ThenBy(r => r.Action)
                         .ThenBy(r => r.Operation).ThenBy(r => r.Key, StringComparer.Ordinal))
                _file.Append(row.Text);
        }

        /// <summary>A long text (a XAML), hashed by <see cref="Normalized"/> once its ids and dates are normalised.</summary>
        public static string Later(string text) => "\u0001" + text.Replace("\u0001", "").Replace("\u0002", "") + "\u0002";

        /// <summary>The file with the known ids named, the others numbered <c>{id1}</c>... in first-seen order, dates and versions masked.</summary>
        public string Normalized()
        {
            var ids = new Dictionary<Guid, string>();
            foreach (var (id, name) in _known) ids.TryAdd(id, name);
            var numbered = 0;
            var text = GuidPattern.Replace(_file.ToString(), m =>
            {
                var id = Guid.Parse(m.Value);
                if (id == Guid.Empty) return "{empty}";
                if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id" + ++numbered + "}";
                return n;
            });
            text = DatePattern.Replace(text, "{date}");
            text = VersionPattern.Replace(text, m => m.Groups[1].Value + "{version}");
            return Pending.Replace(text, m => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups[1].Value)))} ({m.Groups[1].Value.Length} chars)");
        }
    }

    private static string Fault(Exception ex) => ex switch
    {
        XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
        _ => ex.GetType().FullName + "|" + OneLine(ex.Message),
    };

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");
}
