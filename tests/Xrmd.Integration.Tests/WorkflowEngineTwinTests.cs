using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Async;
using Xrmd.Security;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using Xrmd.Workflows.Authoring;
using Xrmd.Workflows.Engine;
using Xrmd.Workflows.Xaml;
using Xunit.Abstractions;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins of the workflow engine's runs, its pipeline hooks, its background jobs and its custom activity host (S.2h1d,
/// Decision 14), written on the code before these move from the Microsoft SDK types onto xrmverse's model types, into
/// <c>tests/fixtures/workflow-engine-twin/</c>: <c>steps.txt</c>, <c>hooks.txt</c>, <c>jobs.txt</c> and <c>activities.txt</c>. The
/// first three run on a host of their own (a database of its own) whose <see cref="IPipelineCore"/> is wrapped by a
/// <see cref="CoreCallRecorder"/>, with auditing on for the tables the scenarios write (set back before the database is dropped) and
/// <c>ContextDumpPlugin</c> steps on the requests of the steps; per scenario they write the core calls, the dumps, the answer or the
/// fault, the run's variables when the test runs the engine itself, and the rows read back with the core's <c>RetrieveImageAsync</c>
/// (each value with its CLR type) with the audit rows on them. The fourth runs on the published hosts of
/// <see cref="CustomWorkflowActivityTests"/>. A missing file is written once and the test fails; an existing file is never rewritten.
/// These are twin pins of the engine, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class WorkflowEngineTwinTests(XrmdFixture fx, CustomActivityHosts hosts, ITestOutputHelper output)
    : IClassFixture<CustomActivityHosts>
{
    private const string TwinDirectory = "workflow-engine-twin";
    private const string Api = "/api/data/v9.2/";
    private const string Item = "xrmv_wftwin";
    private const string DumpLog = TestEntities.PipeLog2;

    /// <summary>The configuration of the dump steps: <see cref="DumpLog"/> with the order of every keyed collection (S.2h1d, Decision 14).</summary>
    private const string DumpConfig = DumpLog + "#order";

    /// <summary>The fixed dates the scenarios write (kept in the files: only dates from 2020 to 2099 are masked).</summary>
    private const string FixedDate = "2001-02-03T04:05:06Z";

    // ==== Steps_are_todays ==========================================================================================================

    /// <summary>
    /// <c>steps.txt</c>: each step kind in three runs: a run of the engine in the caller's transaction with no parent context (stage 40:
    /// the run's outcome and variables are written), an activated real-time workflow at stage 40 of a public Update, and a background run
    /// through the worker (the job's row is written): a create of a record with every kind of value (an activity table and a table that
    /// is not one); updates of the primary, a related and a created record with a null clearing a column; assigns to a user, a team and
    /// refused assignees (an account, a text, money, an option, no one); a set state; a send email with a created email variable; action
    /// calls (bound and global, an input left null) whose outputs a later step reads; a condition with each branch; a stop that succeeds,
    /// one that cancels and one whose message is an option; a child workflow; a step on an empty related record, on the record of an
    /// option column and on a record created in a branch not taken.
    /// </summary>
    [Fact]
    public async Task Steps_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        var account = await twin.AccountAsync("Steps twin account", "{account}");
        var user = twin.SecondUser;
        var team = twin.Team;
        await twin.DumpsAsync(("Create", "task"), ("Create", Item), ("Create", "account"), ("Update", Item), ("Update", "account"),
            ("Update", "task"), ("Assign", Item), ("Assign", "account"), ("SetState", Item), ("Create", "email"), ("SendEmail", "email"));

        // The actions the steps call: bound to the item and global.
        var bound = await twin.ActivateAsync(BoundAction(), "{boundaction}");
        var global = await twin.ActivateAsync(GlobalAction(), "{globalaction}");
        var child = await twin.ActivateAsync(ChildWorkflow("Steps twin child"), "{child}");
        await twin.DumpsAsync(("new_TwinBound", null), ("new_TwinGlobal", null));

        // Each step kind three times: the engine run by the test in the caller's transaction without a parent context (its outcome
        // and variables are written), an activated real-time workflow on a public Update (the hook, with the Update as its parent),
        // and a background workflow run through the worker.
        async Task Both(string title, Func<string, string> yaml, Func<Task<Guid>> primary, Func<string, string>? patch = null)
        {
            var draft = await twin.DraftAsync(yaml("realtime").Replace("{name}", title + " (engine)"), patch);
            await twin.EngineCaseAsync(title + ", engine run without a parent (stage 40)", draft, await primary());
            var realtime = await twin.ActivateAsync(yaml("realtime").Replace("{name}", title + " (real-time)"), null, patch);
            var updated = await primary();
            await twin.CallCaseAsync(title + ", real-time workflow on a public Update", [(Item, updated)], async () =>
            {
                await twin.Service(fx.AdminObjectId).UpdateAsync(new Entity(Item, updated) { ["xrmv_go"] = 1 });
                return "updated";
            });
            await twin.DeactivateAsync(realtime);
            var background = await twin.ActivateAsync(yaml("background").Replace("{name}", title + " (background)"), null, patch);
            var record = await primary();
            await twin.ArrangeAsync(() => twin.Admin.UpdateAsync(new Entity(Item, record) { ["xrmv_go"] = 1 }));
            await twin.WorkerCaseAsync(title + ", background run", record);
            await twin.DeactivateAsync(background);
        }

        Task<Guid> Full() => twin.ItemAsync("Item full", account, kind: 2);

        await Both("create a record of each kind of value", mode => Workflow(mode, """
              - create:
                  id: task1
                  entity: task
                  set:
                    subject: { concat: ["Task of ", { field: xrmv_name }, " for ", { field: name, related: xrmv_accountid }, " by ", { field: ownerid }] }
                    description: { field: xrmv_memo }
                    regardingobjectid: { record: primary }
                    prioritycode: 2
                    scheduledend: { field: xrmv_due }
                    actualdurationminutes: { add: [{ field: xrmv_count }, 5] }
              - create:
                  id: item1
                  entity: xrmv_wftwin
                  set:
                    xrmv_name: { concat: ["Copy of ", { field: xrmv_name }] }
                    xrmv_memo: memo text
                    xrmv_count: 7
                    xrmv_amount: { multiply: [{ field: xrmv_amount }, 2] }
                    xrmv_ratio: 0.25
                    xrmv_price: { add: [{ field: xrmv_price }, 1.5] }
                    xrmv_flag: true
                    xrmv_due: 2010-06-07T08:09:10Z
                    xrmv_kind: 3
                    xrmv_accountid: { field: xrmv_accountid }
                    xrmv_userid: { lookup: systemuser, id: USER }
              - create:
                  id: account1
                  entity: account
                  set:
                    name: { concat: [{ field: xrmv_name }, " account"] }
                    address1_city: { field: xrmv_memo, created: item1 }
            """.Replace("USER", user.ToString("D"))), Full);

        await Both("update the primary, a related and a created record, a null clearing a column", mode => Workflow(mode, """
              - create: { id: task1, entity: task, set: { subject: to update, description: to clear, regardingobjectid: { record: primary } } }
              - update: { record: primary, set: { xrmv_memo: changed by the workflow, xrmv_ratio: ~, xrmv_count: { increment: [{ field: xrmv_count }, 2] }, xrmv_name: { field: subject, created: task1 } } }
              - update: { record: { related: xrmv_accountid }, set: { address1_city: set by the workflow, telephone1: ~ } }
              - update: { record: { created: task1 }, set: { description: ~, subject: { concat: [{ field: subject, created: task1 }, " updated"] } } }
            """), Full);

        await Both("assign the primary record to a user and the related one to a team", mode => Workflow(mode, $$"""
              - assign: { record: primary, owner: { lookup: systemuser, id: {{user:D}} } }
              - assign: { record: { related: xrmv_accountid }, owner: { lookup: team, id: {{team:D}} } }
            """), Full);
        await Both("assign to an account (refused)", mode => Workflow(mode, $$"""
              - assign: { record: primary, owner: { lookup: systemuser, id: {{user:D}} } }
            """), Full, xaml => WorkflowTestHelper.Replace(WorkflowTestHelper.Replace(xaml, $"\"{user:D}\"", $"\"{account:D}\""),
            "\"systemuser\", \"twin second user\"", "\"account\", \"Steps twin account\""));
        await Both("assign to a text (refused)", mode => Workflow(mode, $$"""
              - assign: { record: primary, owner: { lookup: systemuser, id: {{user:D}} } }
            """), Full, xaml => Patched(xaml,
            "Microsoft\\.Xrm\\.Sdk\\.Workflow\\.WorkflowPropertyType\\.EntityReference, \"systemuser\", \"twin second user\", AssignStep1_2, \"Lookup\" }\\]</InArgument>(\\s*)<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">(\\s*)<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"mxs:EntityReference\" />",
            "Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.String, \"an owner\", \"String\" }]</InArgument>$1<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">$2<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"x:String\" />"));
        await Both("assign to no one (refused)", mode => Workflow(mode, """
              - assign: { record: primary, owner: { field: xrmv_userid } }
            """), Full);

        await Both("set the state of the primary record", mode => Workflow(mode, """
              - setState: { record: primary, state: 1, status: 2 }
            """), Full);

        await Both("send an email kept as a variable, read by a later step", mode => Workflow(mode, """
              - sendEmail:
                  id: mail1
                  set:
                    subject: { concat: ["Mail about ", { field: xrmv_name }] }
                    to: { field: xrmv_accountid }
                    regardingobjectid: { record: primary }
                    description: body of the mail
              - update: { record: primary, set: { xrmv_memo: { field: subject, created: mail1 } } }
            """), Full);

        await Both("call a bound and a global action (an input left null), outputs read later", mode => Workflow(mode, """
              - performAction: { id: act1, message: new_TwinBound, target: primary, inputs: { Increment: 2.5, Note: { field: xrmv_note } } }
              - performAction: { id: act2, message: new_TwinGlobal, inputs: { Text: { field: xrmv_name } } }
              - update:
                  record: primary
                  set:
                    xrmv_memo: { concat: [{ output: Echo, of: act1 }, " ", { output: Reply, of: act2 }] }
                    xrmv_amount: { output: Total, of: act1 }
                    xrmv_count: { output: Count, of: act1 }
                    xrmv_ratio: { output: Ratio, of: act1 }
                    xrmv_price: { output: Price, of: act1 }
                    xrmv_flag: { output: Flag, of: act1 }
                    xrmv_due: { output: Moment, of: act1 }
                    xrmv_kind: { output: Kind, of: act1 }
                    xrmv_userid: { output: Owner, of: act1 }
            """), Full);

        foreach (var (kind, branch) in new[] { (1, "if"), (2, "else if"), (3, "else") })
            await Both($"a condition, the {branch} branch", mode => Workflow(mode, """
                  - if:
                      when: { all: [{ field: xrmv_kind, op: eq, value: 1 }, { field: xrmv_accountid, op: notNull }] }
                      then:
                        - update: { record: primary, set: { xrmv_memo: if branch } }
                      elseIf:
                        - when: { any: [{ field: xrmv_kind, op: eq, value: 2 }, { field: xrmv_name, op: beginsWith, value: never }] }
                          then:
                            - update: { record: primary, set: { xrmv_memo: else if branch } }
                      else:
                        - update: { record: primary, set: { xrmv_memo: else branch } }
                """), () => twin.ItemAsync($"Item kind {kind}", account, kind));

        await Both("a stop that succeeds", mode => Workflow(mode, """
              - update: { record: primary, set: { xrmv_memo: before the stop } }
              - stop: { status: succeeded, message: { concat: ["Done with ", { field: xrmv_name }] } }
              - update: { record: primary, set: { xrmv_memo: after the stop } }
            """), Full);
        await Both("a stop that cancels", mode => Workflow(mode, """
              - update: { record: primary, set: { xrmv_memo: before the stop } }
              - stop: { status: canceled, message: { concat: ["Halted ", { field: xrmv_name }] } }
              - update: { record: primary, set: { xrmv_memo: after the stop } }
            """), Full);

        await Both("start a child workflow", mode => Workflow(mode, """
              - startChild: { workflow: Steps twin child }
            """), Full);

        await Both("a step on an empty related record (the fault)", mode => Workflow(mode, """
              - update: { record: { related: xrmv_accountid }, set: { address1_city: never } }
            """), () => twin.ItemAsync("Item without account", null, kind: 1));

        // The refusals of the engine that write a type or that the steps read from a record (each with its value of another kind).
        await Both("a stop whose message is an option (the fault)", mode => Workflow(mode, """
              - stop: { status: canceled, message: { field: xrmv_name } }
            """), Full, xaml => Patched(xaml,
            "Attribute=\"xrmv_name\" (Entity=\"[^\"]*\" EntityName=\"xrmv_wftwin\" Value=\"\\[StopWorkflowStep1_2\\]\">\\s*<mxswa:GetEntityProperty.TargetType>\\s*<InArgument x:TypeArguments=\"s:Type\">\\s*<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=)\"x:String\"",
            "Attribute=\"xrmv_kind\" $1\"mxs:OptionSetValue\"") is var read ? Patched(read,
            "(SelectFirstNonNull</InArgument>\\s*<InArgument x:TypeArguments=\"s:Object\\[\\]\" x:Key=\"Parameters\">\\[New Object\\(\\) \\{ StopWorkflowStep1_2 \\}\\]</InArgument>\\s*<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">\\s*<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=)\"x:String\"",
            "$1\"mxs:OptionSetValue\"").Replace("Reason=\"[DirectCast(StopWorkflowStep1_1, System.String)]\"", "Reason=\"[StopWorkflowStep1_1]\"", StringComparison.Ordinal) : "");
        await Both("a step on the record of an option column (the fault)", mode => Workflow(mode, """
              - update: { record: { related: xrmv_accountid }, set: { address1_city: never } }
            """), Full, xaml => xaml.Replace("xrmv_accountid", "xrmv_kind", StringComparison.Ordinal));
        await Both("a step on a record created in a branch not taken (the fault)", mode => Workflow(mode, """
              - if:
                  when: { field: xrmv_kind, op: eq, value: 3 }
                  then:
                    - create: { id: task1, entity: task, set: { subject: never } }
              - update: { record: { created: task1 }, set: { description: never } }
            """), Full);
        foreach (var (kind, literal) in new[]
                 {
                     ("money", "Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.Money, \"5.5\", \"Money\" }]</InArgument>$1<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">$2<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"mxs:Money\" />"),
                     ("an option", "Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.OptionSetValue, \"2\", \"Picklist\" }]</InArgument>$1<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">$2<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"mxs:OptionSetValue\" />"),
                 })
            await Both($"assign to {kind} (refused)", mode => Workflow(mode, $$"""
                  - assign: { record: primary, owner: { lookup: systemuser, id: {{user:D}} } }
                """), Full, xaml => Patched(xaml,
                "Microsoft\\.Xrm\\.Sdk\\.Workflow\\.WorkflowPropertyType\\.EntityReference, \"systemuser\", \"twin second user\", AssignStep1_2, \"Lookup\" }\\]</InArgument>(\\s*)<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\">(\\s*)<mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"mxs:EntityReference\" />",
                literal));

        await twin.DeactivateAsync(child);
        await twin.DeactivateAsync(global);
        await twin.DeactivateAsync(bound);
        AssertTwin("steps.txt", twin.Normalized());
    }

    // ==== Hooks_are_todays ==========================================================================================================

    /// <summary>
    /// <c>hooks.txt</c>: the hooks of the pipeline, through public calls: stage 20 plug-ins at ranks 1 and 3 around a real-time workflow
    /// at rank 2 setting a new, a changed and a cleared column on Create and on Update; a business rule that sets, defaults (on Create,
    /// on Update, on a column already set) and clears values, and one that shows an error; a stage 40 workflow whose steps' plug-ins read
    /// their <c>ParentContext</c>; a real-time workflow that runs as its owner (a user, a team); XAML actions bound and global through the
    /// organization service, the Web API and a workflow step, an input a stage 20 plug-in changes, outputs of the wrong type, an action
    /// with an input and an output of each type; a plug-in step on <c>ExecuteWorkflow</c>; a stage 20 Create whose step reads the
    /// primary record (its id given, given as its key column, not given); <c>ExecuteWorkflow</c> of a
    /// background and of a real-time on-demand workflow and each of its refusals; public Creates and Updates of <c>workflow</c> with a
    /// pre-operation plug-in that widens the Target or puts a value of another type in it, a null element in a collection, and the
    /// refused Updates; a stage 20 business rule and a stage 20 real-time workflow on a Create and on an Update with no other synchronous
    /// step, and the caller's <see cref="Entity"/> after the call (S.2h1d, Decision 5).
    /// </summary>
    [Fact]
    public async Task Hooks_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        var account = await twin.AccountAsync("Hooks twin account", "{account}");
        var admin = twin.Admin;

        // ---- a real-time workflow at rank 2 between plug-ins at ranks 1 and 3 (stage 20) ----
        var rank1 = await twin.DumpAsync("Create", Item, 20, 1);
        var rank3 = await twin.DumpAsync("Create", Item, 20, 3);
        var rank1u = await twin.DumpAsync("Update", Item, 20, 1);
        var rank3u = await twin.DumpAsync("Update", Item, 20, 3);
        var between = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin between
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: pre }
              update: { columns: [xrmv_count], stage: pre }
            steps:
              - update: { record: primary, set: { xrmv_note: { concat: ["set by the workflow for ", { field: xrmv_name }] }, xrmv_memo: changed by the workflow, xrmv_ratio: ~ } }

            """, "{between}", prepare: id => admin.UpdateAsync(new Entity(S.Table, id) { ["rank"] = 2 }));
        var created = Guid.Empty;
        await twin.CallCaseAsync("a Create between plug-ins of ranks 1 and 3 and a real-time workflow of rank 2 (stage 20)", [], async () =>
        {
            created = await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item)
            {
                ["xrmv_name"] = "Between", ["xrmv_memo"] = "memo of the caller", ["xrmv_ratio"] = 0.5, ["xrmv_count"] = 1,
            });
            return "created " + created.ToString("D");
        });
        await twin.CallCaseAsync("an Update between them", [(Item, created)], async () =>
        {
            await twin.Service(fx.AdminObjectId).UpdateAsync(new Entity(Item, created) { ["xrmv_count"] = 2, ["xrmv_ratio"] = 0.25 });
            return "updated";
        });
        await twin.DeactivateAsync(between);

        // ---- business rules ----
        var rule = await twin.ActivateAsync($$"""
            kind: businessRule
            name: Hooks twin rule
            entity: {{Item}}
            steps:
              - if:
                  when: { field: xrmv_kind, op: eq, value: 1 }
                  then:
                    - setValue: { field: xrmv_note, value: { concat: ["rule for ", { field: xrmv_name }] } }
                    - setDefault: { field: xrmv_memo, value: default memo }
                    - clearValue: { field: xrmv_ratio }
              - if:
                  when: { field: xrmv_count, op: gt, value: 100 }
                  then:
                    - showError: { field: xrmv_count, message: Too many items }

            """, "{rule}");
        Guid ruled = Guid.Empty;
        await twin.CallCaseAsync("a business rule on a Create, the column to default empty", [], async () =>
        {
            ruled = await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item)
            {
                ["xrmv_name"] = "Ruled", ["xrmv_kind"] = new OptionSetValue(1), ["xrmv_ratio"] = 0.5,
            });
            return "created " + ruled.ToString("D");
        });
        await twin.CallCaseAsync("a business rule on a Create, the column to default already set", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item)
            {
                ["xrmv_name"] = "Ruled with memo", ["xrmv_kind"] = new OptionSetValue(1), ["xrmv_memo"] = "memo of the caller", ["xrmv_ratio"] = 0.5,
            })).ToString("D"));
        var plain = await twin.ItemAsync("Ruled later", null, kind: 2);
        await twin.CallCaseAsync("a business rule on an Update (no default on Update)", [(Item, plain)], async () =>
        {
            await twin.Service(fx.AdminObjectId).UpdateAsync(new Entity(Item, plain) { ["xrmv_kind"] = new OptionSetValue(1), ["xrmv_memo"] = null });
            return "updated";
        });
        await twin.CallCaseAsync("a business rule that shows an error", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Too many", ["xrmv_count"] = 101 })).ToString("D"));
        await twin.DeactivateAsync(rule);
        foreach (var step in new[] { rank1, rank3, rank1u, rank3u }) await twin.UnregisterAsync(step);

        // ---- a stage 40 workflow whose steps' plug-ins read their ParentContext ----
        await twin.DumpsAsync(("Create", "task"), ("Update", Item));
        var after = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin after
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: post }
            steps:
              - create: { entity: task, set: { subject: { concat: ["Task of ", { field: xrmv_name }] }, regardingobjectid: { record: primary } } }

            """, "{after}");
        await twin.CallCaseAsync("a stage 40 workflow, its step's plug-ins read their ParentContext", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "After" })).ToString("D"));
        await twin.DeactivateAsync(after);

        // ---- a real-time workflow that runs as its owner ----
        string AsOwner(string name) => $$"""
            kind: workflow
            name: {{name}}
            entity: {{Item}}
            mode: realtime
            scope: organization
            runAs: owner
            trigger:
              create: { stage: post }
            steps:
              - create: { entity: task, set: { subject: { concat: ["Task of ", { field: xrmv_name }] }, regardingobjectid: { record: primary } } }

            """;
        var ownedByUser = await twin.ActivateAsync(AsOwner("Hooks twin owned by a user"), "{ownedbyuser}",
            prepare: id => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(S.Table, id), Assignee = new EntityReference("systemuser", twin.SecondUser) }));
        await twin.CallCaseAsync("a real-time workflow that runs as its owner, a user", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Run as the owner" })).ToString("D"));
        await twin.DeactivateAsync(ownedByUser);
        var ownedByTeam = await twin.ActivateAsync(AsOwner("Hooks twin owned by a team"), "{ownedbyteam}",
            prepare: id => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(S.Table, id), Assignee = new EntityReference("team", twin.Team) }));
        await twin.CallCaseAsync("a real-time workflow that runs as its owner, a team (the fault)", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Run as the team" })).ToString("D"));
        await twin.DeactivateAsync(ownedByTeam);

        // ---- XAML actions ----
        var bound = await twin.ActivateAsync(BoundAction(), "{boundaction}");
        var global = await twin.ActivateAsync(GlobalAction(), "{globalaction}");
        await twin.DumpsAsync(("new_TwinBound", null), ("new_TwinGlobal", null));
        await twin.CallCaseAsync("a plug-in step on ExecuteWorkflow (the message has no sdkmessage row)", [], async () =>
            "registered " + (await twin.DumpAsync("ExecuteWorkflow", null, 20, 1)).ToString("D"));
        var target = await twin.ItemAsync("Action target", account, kind: 3);
        var set = twin.Store.GetEntity(Item)!.EntitySetName!;
        await twin.CallCaseAsync("a bound action through the organization service", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinBound")
            {
                ["Target"] = new EntityReference(Item, target), ["Increment"] = 2.5m, ["Note"] = "a note",
            })));
        await twin.CallCaseAsync("a bound action through the organization service, its optional input left out", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinBound")
            {
                ["Target"] = new EntityReference(Item, target), ["Increment"] = 1m,
            })));
        await twin.CallCaseAsync("a bound action through the Web API", [(Item, target)], () =>
            twin.SendAsync(HttpMethod.Post, $"{set}({target:D})/Microsoft.Dynamics.CRM.new_TwinBound", new JsonObject { ["Increment"] = 0.5, ["Note"] = "from the Web API" }));
        await twin.CallCaseAsync("a global action through the organization service", [], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinGlobal") { ["Text"] = "hello" })));
        await twin.CallCaseAsync("a global action through the Web API", [], () =>
            twin.SendAsync(HttpMethod.Post, "new_TwinGlobal", new JsonObject { ["Text"] = "hello from the Web API" }));
        var caller = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin action caller
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: post }
            steps:
              - performAction: { id: act1, message: new_TwinBound, target: primary, inputs: { Increment: 4 } }
              - performAction: { id: act2, message: new_TwinGlobal, inputs: { Text: { output: Echo, of: act1 } } }
              - create: { entity: task, set: { subject: { output: Reply, of: act2 }, regardingobjectid: { record: primary } } }

            """, "{actioncaller}");
        await twin.CallCaseAsync("the actions called from a workflow step", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Calls actions", ["xrmv_amount"] = 1m })).ToString("D"));

        // A stage 20 plug-in of the bound action that changes its input Note: does the run read the change (its output Echo)?
        var setNote = await twin.PluginStepAsync("Xrmd.TestPlugins.SetInputPlugin", "new_TwinBound", null, 20, "Note=changed by a stage 20 plug-in", rank: 2);
        await twin.CallCaseAsync("a bound action whose input a stage 20 plug-in changes, through the organization service", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinBound")
            {
                ["Target"] = new EntityReference(Item, target), ["Increment"] = 1m, ["Note"] = "sent by the caller",
            })));
        await twin.CallCaseAsync("a bound action whose input a stage 20 plug-in changes, through the Web API", [(Item, target)], () =>
            twin.SendAsync(HttpMethod.Post, $"{set}({target:D})/Microsoft.Dynamics.CRM.new_TwinBound", new JsonObject { ["Increment"] = 1, ["Note"] = "sent by the caller" }));
        await twin.CallCaseAsync("a bound action whose input a stage 20 plug-in changes, from a workflow step", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Calls actions changed", ["xrmv_amount"] = 1m })).ToString("D"));
        await twin.UnregisterAsync(setNote);
        await twin.DeactivateAsync(caller);
        var wrong = await twin.ActivateAsync($$"""
            kind: action
            name: Twin wrong action
            entity: {{Item}}
            message: new_TwinWrong
            arguments:
              - { name: Count, direction: output, type: integer }
            steps:
              - performAction: { id: act1, message: new_TwinGlobal, inputs: { Text: five } }
              - setOutput: { argument: Count, value: { output: Reply, of: act1 } }

            """, "{wrongaction}", patch: xaml => WorkflowTestHelper.Replace(xaml, "DirectCast(act1(&quot;Reply&quot;),System.Int32)", "act1(&quot;Reply&quot;)"));
        await twin.DumpsAsync(("new_TwinWrong", null));
        await twin.CallCaseAsync("an action whose output has the wrong type", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinWrong") { ["Target"] = new EntityReference(Item, target) })));
        await twin.CallCaseAsync("an action whose output has the wrong type, through the Web API", [(Item, target)], () =>
            twin.SendAsync(HttpMethod.Post, $"{set}({target:D})/Microsoft.Dynamics.CRM.new_TwinWrong", new JsonObject()));
        await twin.DeactivateAsync(wrong);

        // An output set from an output of the bound action of another kind (the conversion the designer writes taken out).
        foreach (var (message, argument, type, source, title) in new[]
                 {
                     ("new_TwinWrongMoney", "Count", "integer", "Price", "a whole number output set from money"),
                     ("new_TwinWrongOption", "Count", "integer", "Kind", "a whole number output set from an option"),
                     ("new_TwinWrongReference", "Count", "integer", "Owner", "a whole number output set from a reference"),
                     ("new_TwinWrongPrice", "Price", "money", "Total", "a money output set from a decimal"),
                     ("new_TwinWrongOwner", "Owner", "entityReference, entity: systemuser", "Echo", "a reference output set from a text"),
                 })
        {
            var wrongKind = await twin.ActivateAsync($$"""
                kind: action
                name: Twin wrong {{message}}
                entity: {{Item}}
                message: {{message}}
                arguments:
                  - { name: {{argument}}, direction: output, type: {{type}} }
                steps:
                  - performAction: { id: act1, message: new_TwinBound, target: primary, inputs: { Increment: 1 } }
                  - setOutput: { argument: {{argument}}, value: { output: {{source}}, of: act1 } }

                """, null, xaml => Patched(xaml, "DirectCast\\((act1\\(&quot;\\w+&quot;\\)),\\s*[\\w.]+\\)", "$1"));
            await twin.DumpsAsync((message, null));
            await twin.CallCaseAsync($"an action whose output has the wrong type: {title}", [(Item, target)], async () =>
                ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest(message) { ["Target"] = new EntityReference(Item, target) })));
            await twin.DeactivateAsync(wrongKind);
        }

        // An action with an input of each type, each echoed to an output of the same type.
        var typedAction = await twin.ActivateAsync(TypedAction(), "{typedaction}");
        await twin.DumpsAsync(("new_TwinTyped", null));
        await twin.CallCaseAsync("an action with an input of each type, through the organization service", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinTyped")
            {
                ["Target"] = new EntityReference(Item, target), ["B"] = true,
                ["D"] = DateTime.Parse(FixedDate, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                ["M"] = 2.5m, ["F"] = 0.25, ["I"] = 7, ["P"] = new Money(3.5m), ["K"] = new OptionSetValue(2), ["S"] = "text",
                ["R"] = new EntityReference("account", account),
            })));
        await twin.CallCaseAsync("an action with an input of each type, through the organization service, optional inputs null", [(Item, target)], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("new_TwinTyped")
            {
                ["Target"] = new EntityReference(Item, target), ["I"] = 7, ["S"] = null, ["R"] = null,
            })));
        await twin.CallCaseAsync("an action with an input of each type, through the Web API", [(Item, target)], () =>
            twin.SendAsync(HttpMethod.Post, $"{set}({target:D})/Microsoft.Dynamics.CRM.new_TwinTyped", new JsonObject
            {
                ["B"] = true, ["D"] = FixedDate, ["M"] = 2.5, ["F"] = 0.25, ["I"] = 7, ["P"] = 3.5, ["K"] = 2, ["S"] = "text",
                ["R"] = new JsonObject { ["@odata.type"] = "Microsoft.Dynamics.CRM.account", ["accountid"] = account.ToString("D") },
            }));
        await twin.CallCaseAsync("an action with an input of each type, through the Web API, optional inputs null", [(Item, target)], () =>
            twin.SendAsync(HttpMethod.Post, $"{set}({target:D})/Microsoft.Dynamics.CRM.new_TwinTyped", new JsonObject { ["I"] = 7, ["S"] = null }));
        var typedCaller = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin typed caller
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: post }
            steps:
              - performAction:
                  id: act1
                  message: new_TwinTyped
                  target: primary
                  inputs:
                    B: { field: xrmv_flag }
                    D: { field: xrmv_due }
                    M: { field: xrmv_amount }
                    F: { field: xrmv_ratio }
                    I: { field: xrmv_count }
                    P: { field: xrmv_price }
                    K: { field: xrmv_kind }
                    S: { field: xrmv_name }
                    R: { field: xrmv_accountid }
              - update:
                  record: primary
                  set:
                    xrmv_memo: { output: OutS, of: act1 }
                    xrmv_flag: { output: OutB, of: act1 }
                    xrmv_due: { output: OutD, of: act1 }
                    xrmv_amount: { output: OutM, of: act1 }
                    xrmv_ratio: { output: OutF, of: act1 }
                    xrmv_count: { output: OutI, of: act1 }
                    xrmv_price: { output: OutP, of: act1 }
                    xrmv_kind: { output: OutK, of: act1 }
                    xrmv_accountid: { output: OutR, of: act1 }

            """, "{typedcaller}");
        await twin.CallCaseAsync("an action with an input of each type, from a workflow step", [], async () =>
        {
            var item = new Entity(Item)
            {
                ["xrmv_name"] = "Typed", ["xrmv_flag"] = true, ["xrmv_amount"] = 2.5m, ["xrmv_ratio"] = 0.25, ["xrmv_count"] = 7,
                ["xrmv_price"] = new Money(3.5m), ["xrmv_kind"] = new OptionSetValue(2), ["xrmv_accountid"] = new EntityReference("account", account),
                ["xrmv_due"] = DateTime.Parse(FixedDate, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
            };
            return "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(item)).ToString("D");
        });
        await twin.DeactivateAsync(typedCaller);
        await twin.DeactivateAsync(typedAction);

        // ---- the primary record of a stage 20 Create, resolved by a step ----
        var resolver = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin resolves the primary record
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: pre }
            steps:
              - create: { entity: task, set: { subject: { concat: ["Task of ", { field: xrmv_name }] }, regardingobjectid: { record: primary } } }

            """, "{resolver}");
        var givenId = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        var columnId = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4e");
        twin.Name(givenId, "{givenid}");
        twin.Name(columnId, "{columnid}");
        await twin.CallCaseAsync("a stage 20 Create whose step reads the primary record, its id given as the entity's id", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item, givenId) { ["xrmv_name"] = "Id given" })).ToString("D"));
        await twin.CallCaseAsync("a stage 20 Create whose step reads the primary record, its id given as its key column", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Key given", ["xrmv_wftwinid"] = columnId })).ToString("D"));
        await twin.CallCaseAsync("a stage 20 Create whose step reads the primary record, no id given", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "No id given" })).ToString("D"));
        await twin.DeactivateAsync(resolver);

        // ---- ExecuteWorkflow ----
        string OnDemand(string name, string mode, string steps) => $$"""
            kind: workflow
            name: {{name}}
            entity: {{Item}}
            mode: {{mode}}
            scope: organization
            onDemand: true
            steps:
            {{steps.TrimEnd()}}

            """;
        var background = await twin.ActivateAsync(OnDemand("Hooks twin on demand later", "background", """
              - update: { record: primary, set: { xrmv_memo: run on demand later } }
            """), "{ondemandlater}");
        var realtime = await twin.ActivateAsync(OnDemand("Hooks twin on demand now", "realtime", """
              - update: { record: primary, set: { xrmv_memo: run on demand now } }
              - create: { entity: task, set: { subject: on demand, regardingobjectid: { record: primary } } }
            """), "{ondemandnow}");
        var canceling = await twin.ActivateAsync(OnDemand("Hooks twin on demand canceled", "realtime", """
              - stop: { status: canceled, message: Canceled on demand }
            """), "{ondemandcanceled}");
        var draft = await twin.DraftAsync(OnDemand("Hooks twin on demand draft", "realtime", """
              - update: { record: primary, set: { xrmv_memo: never } }
            """), label: "{ondemanddraft}");
        var notOnDemand = await twin.ActivateAsync(Workflow("realtime", """
              - update: { record: primary, set: { xrmv_memo: never } }
            """).Replace("{name}", "Hooks twin not on demand"), "{notondemand}");
        var demanded = await twin.ItemAsync("On demand", account, kind: 1);
        var activation = (Guid)(await twin.ScalarAsync("SELECT activeworkflowid FROM data.workflow WHERE workflowid = @id", realtime))!;
        twin.Name(activation, "{ondemandnowactivation}");
        Task Execute(string title, Guid workflow, Guid record, InputArgumentCollection? inputs = null) =>
            twin.CallCaseAsync(title, [(Item, demanded)], async () =>
            {
                var request = new ExecuteWorkflowRequest { WorkflowId = workflow, EntityId = record };
                if (inputs is not null) request.InputArguments = inputs;
                return ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(request));
            });
        await Execute("ExecuteWorkflow of a background workflow (its definition), InputArguments empty", background, demanded, new InputArgumentCollection());
        await Execute("ExecuteWorkflow of a real-time workflow (its activation)", activation, demanded);
        await Execute("ExecuteWorkflow of a real-time workflow (its definition), InputArguments empty", realtime, demanded, new InputArgumentCollection());
        await Execute("ExecuteWorkflow of a real-time workflow that cancels", canceling, demanded);
        await Execute("ExecuteWorkflow with InputArguments", realtime, demanded, new InputArgumentCollection { ["Text"] = "x" });
        await Execute("ExecuteWorkflow of a missing record", realtime, CoreScenarioKit.UnknownId);
        await Execute("ExecuteWorkflow of a missing process", CoreScenarioKit.UnknownId, demanded);
        await Execute("ExecuteWorkflow of a Draft process", draft, demanded);
        await Execute("ExecuteWorkflow of a workflow not on demand", notOnDemand, demanded);
        await Execute("ExecuteWorkflow of an action", bound, demanded);
        await twin.CallCaseAsync("ExecuteWorkflow without an EntityId", [], async () =>
            ResponseText(await twin.Service(fx.AdminObjectId).ExecuteAsync(new OrganizationRequest("ExecuteWorkflow") { ["WorkflowId"] = realtime })));
        foreach (var id in new[] { background, realtime, canceling, global, bound }) await twin.DeactivateAsync(id);

        // ---- the write checks of a process ----
        string RawXaml(Guid id) => twin.Admin.RetrieveAsync(S.Table, id, new ColumnSet("xaml")).GetAwaiter().GetResult().GetAttributeValue<string>("xaml");
        var xaml = RawXaml(draft);
        Entity NewProcess(string name) => new(S.Table)
        {
            ["name"] = name, ["category"] = new OptionSetValue(0), ["mode"] = new OptionSetValue(1), ["type"] = new OptionSetValue(1),
            ["scope"] = new OptionSetValue(4), ["primaryentity"] = Item, ["xaml"] = xaml, ["ondemand"] = true,
        };
        async Task<string> CreateProcess(Entity process)
        {
            var id = await twin.Service(fx.AdminObjectId).CreateAsync(process);
            return "created " + id.ToString("D");
        }
        await twin.CallCaseAsync("a public Create of a process", [], () => CreateProcess(NewProcess("Hooks twin raw")));
        var widen = await twin.PluginStepAsync("Xrmd.TestPlugins.SetAttributePlugin", "Create", S.Table, 20, "description=widened by a plug-in");
        await twin.CallCaseAsync("a public Create of a process, a pre-operation plug-in widens the Target", [], () => CreateProcess(NewProcess("Hooks twin widened")));
        await twin.UnregisterAsync(widen);
        var typed = await twin.PluginStepAsync("Xrmd.TestPlugins.SetTypedAttributePlugin", "Create", S.Table, 20, "mode=int:1");
        await twin.CallCaseAsync("a public Create of a process, a pre-operation plug-in puts a value of another type in an option column", [],
            () => CreateProcess(NewProcess("Hooks twin typed")));
        await twin.UnregisterAsync(typed);
        var typedText = await twin.PluginStepAsync("Xrmd.TestPlugins.SetTypedAttributePlugin", "Create", S.Table, 20, "description=decimal:2.5");
        await twin.CallCaseAsync("a public Create of a process, a pre-operation plug-in puts a value of another type in a text column", [],
            () => CreateProcess(NewProcess("Hooks twin typed text")));
        await twin.UnregisterAsync(typedText);
        JsonObject NewProcessJson(string name) => new()
        {
            ["name"] = name, ["category"] = 0, ["mode"] = 1, ["type"] = 1, ["scope"] = 4, ["primaryentity"] = Item, ["xaml"] = xaml, ["ondemand"] = true,
        };
        await twin.CallCaseAsync("a Web API POST of a process", [], () => twin.SendAsync(HttpMethod.Post, "workflows", NewProcessJson("Hooks twin web")));
        var webWiden = await twin.PluginStepAsync("Xrmd.TestPlugins.SetAttributePlugin", "Create", S.Table, 20, "description=widened by a plug-in");
        await twin.CallCaseAsync("a Web API POST of a process, a pre-operation plug-in widens the Target", [],
            () => twin.SendAsync(HttpMethod.Post, "workflows", NewProcessJson("Hooks twin web widened")));
        await twin.UnregisterAsync(webWiden);
        var webTyped = await twin.PluginStepAsync("Xrmd.TestPlugins.SetTypedAttributePlugin", "Create", S.Table, 20, "mode=int:1");
        await twin.CallCaseAsync("a Web API POST of a process, a pre-operation plug-in puts a value of another type in an option column", [],
            () => twin.SendAsync(HttpMethod.Post, "workflows", NewProcessJson("Hooks twin web typed")));
        await twin.UnregisterAsync(webTyped);
        var webNull = await twin.PluginStepAsync("Xrmd.TestPlugins.NullElementPlugin", "Create", S.Table, 20, "mode");
        await twin.CallCaseAsync("a Web API POST of a process, a pre-operation plug-in leaves a null element in a collection in an option column", [],
            () => twin.SendAsync(HttpMethod.Post, "workflows", NewProcessJson("Hooks twin web null option")));
        await twin.UnregisterAsync(webNull);
        async Task NullElementAsync(string title, string message, string config, Func<Task<string>> call, params (string Table, Guid Id)[] rows)
        {
            var step = await twin.PluginStepAsync("Xrmd.TestPlugins.NullElementPlugin", message, S.Table, 20, config);
            await twin.CallCaseAsync(title, rows, call);
            await twin.UnregisterAsync(step);
        }
        await NullElementAsync("a public Create of a process, a pre-operation plug-in leaves a null element in a collection in an option column",
            "Create", "mode", () => CreateProcess(NewProcess("Hooks twin null option")));
        await NullElementAsync("a public Create of a process, a pre-operation plug-in leaves a null element in a collection in a text column",
            "Create", "description", () => CreateProcess(NewProcess("Hooks twin null text")));
        await NullElementAsync("a public Create of a process, a pre-operation plug-in leaves a null element in a column and a relationship the row does not read",
            "Create", "xrmv_tags|xrmv_workflow_tags", () => CreateProcess(NewProcess("Hooks twin null unread")));
        var edited = await twin.DraftAsync(OnDemand("Hooks twin edited", "realtime", """
              - update: { record: primary, set: { xrmv_memo: edited } }
            """), label: "{edited}");
        async Task<string> UpdateProcess(Entity process)
        {
            await twin.Service(fx.AdminObjectId).UpdateAsync(process);
            return "updated";
        }
        var widenUpdate = await twin.PluginStepAsync("Xrmd.TestPlugins.SetAttributePlugin", "Update", S.Table, 20, "description=widened by a plug-in");
        await twin.CallCaseAsync("a public Update of a Draft process, a pre-operation plug-in widens the Target", [(S.Table, edited)],
            () => UpdateProcess(new Entity(S.Table, edited) { ["name"] = "Hooks twin edited again" }));
        await twin.UnregisterAsync(widenUpdate);
        var typedUpdate = await twin.PluginStepAsync("Xrmd.TestPlugins.SetTypedAttributePlugin", "Update", S.Table, 20, "mode=int:1");
        await twin.CallCaseAsync("a public Update of a Draft process, a pre-operation plug-in puts a value of another type in an option column", [(S.Table, edited)],
            () => UpdateProcess(new Entity(S.Table, edited) { ["xaml"] = xaml }));
        await twin.UnregisterAsync(typedUpdate);
        var webTypedUpdate = await twin.PluginStepAsync("Xrmd.TestPlugins.SetTypedAttributePlugin", "Update", S.Table, 20, "mode=int:1");
        await twin.CallCaseAsync("a Web API PATCH of a Draft process, a pre-operation plug-in puts a value of another type in an option column", [(S.Table, edited)],
            () => twin.SendAsync(HttpMethod.Patch, $"workflows({edited:D})", new JsonObject { ["name"] = "Hooks twin patched" }));
        await twin.UnregisterAsync(webTypedUpdate);
        await twin.CallCaseAsync("a Web API PATCH of a Draft process with a value of another type", [(S.Table, edited)],
            () => twin.SendAsync(HttpMethod.Patch, $"workflows({edited:D})", new JsonObject { ["mode"] = "one" }));
        await NullElementAsync("a public Update of a Draft process, a pre-operation plug-in leaves a null element in a collection in a text column",
            "Update", "description", () => UpdateProcess(new Entity(S.Table, edited) { ["name"] = "Hooks twin null text" }), (S.Table, edited));
        await NullElementAsync("a public Update of a Draft process, a pre-operation plug-in leaves a null element in a column the row does not read",
            "Update", "xrmv_tags|xrmv_workflow_tags", () => UpdateProcess(new Entity(S.Table, edited) { ["name"] = "Hooks twin null unread" }), (S.Table, edited));
        await twin.CallCaseAsync("a public Update of a Draft process with a null element in a collection sent by the caller", [(S.Table, edited)],
            () => UpdateProcess(new Entity(S.Table, edited) { ["description"] = new OptionSetValueCollection { null! } }));
        await twin.CallCaseAsync("a public Update of a process that changes its state with other columns", [(S.Table, edited)],
            () => UpdateProcess(new Entity(S.Table, edited) { ["name"] = "Hooks twin state", ["statecode"] = new OptionSetValue(1) }));
        await twin.CallCaseAsync("a public Update of a process that changes its category", [(S.Table, edited)],
            () => UpdateProcess(new Entity(S.Table, edited) { ["category"] = new OptionSetValue(3) }));
        var notOnDemandActivation = (Guid)(await twin.ScalarAsync("SELECT activeworkflowid FROM data.workflow WHERE workflowid = @id", notOnDemand))!;
        twin.Name(notOnDemandActivation, "{notondemandactivation}");
        await twin.CallCaseAsync("a public Update of an Activated process", [(S.Table, notOnDemand)],
            () => UpdateProcess(new Entity(S.Table, notOnDemand) { ["description"] = "not while activated" }));
        await twin.CallCaseAsync("a public Update of an activation", [(S.Table, notOnDemandActivation)],
            () => UpdateProcess(new Entity(S.Table, notOnDemandActivation) { ["description"] = "not an activation" }));
        await twin.DeactivateAsync(notOnDemand);

        // ---- a stage 20 business rule and real-time workflow with no other synchronous step: the caller's Entity after the call ----
        foreach (var message in new[] { "Create", "Update" })
        {
            var registered = await admin.RetrieveMultipleAsync(new QueryExpression("sdkmessageprocessingstep")
            {
                ColumnSet = new ColumnSet(false),
                Criteria = { Conditions = { new ConditionExpression("name", ConditionOperator.BeginsWith, $"{message}:{Item}:") } },
            });
            foreach (var step in registered.Entities) await twin.UnregisterAsync(step.Id);
        }
        var alone = await twin.ActivateAsync($$"""
            kind: businessRule
            name: Hooks twin rule alone
            entity: {{Item}}
            steps:
              - if:
                  when: { field: xrmv_kind, op: eq, value: 1 }
                  then:
                    - setValue: { field: xrmv_note, value: { concat: ["rule for ", { field: xrmv_name }] } }
                    - setDefault: { field: xrmv_memo, value: default memo }
                    - clearValue: { field: xrmv_ratio }

            """, "{rulealone}");
        var ruleCreate = new Entity(Item) { ["xrmv_name"] = "Ruled alone", ["xrmv_kind"] = new OptionSetValue(1), ["xrmv_ratio"] = 0.5 };
        await twin.CallCaseAsync("a business rule on a Create with no other synchronous step, the caller's Entity after the call", [], async () =>
            "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(ruleCreate)).ToString("D") + "; " + CallerEntity(ruleCreate));
        var ruledAlone = await twin.ItemAsync("Ruled alone later", null, kind: 2);
        var ruleUpdate = new Entity(Item, ruledAlone) { ["xrmv_kind"] = new OptionSetValue(1), ["xrmv_memo"] = null };
        await twin.CallCaseAsync("a business rule on an Update with no other synchronous step, the caller's Entity after the call", [(Item, ruledAlone)],
            async () =>
            {
                await twin.Service(fx.AdminObjectId).UpdateAsync(ruleUpdate);
                return "updated; " + CallerEntity(ruleUpdate);
            });
        await twin.DeactivateAsync(alone);
        var lone = await twin.ActivateAsync($$"""
            kind: workflow
            name: Hooks twin alone
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: pre }
              update: { columns: [xrmv_count], stage: pre }
            steps:
              - update: { record: primary, set: { xrmv_note: { concat: ["set by the workflow for ", { field: xrmv_name }] }, xrmv_memo: changed by the workflow, xrmv_ratio: ~ } }

            """, "{alone}");
        var loneCreate = new Entity(Item) { ["xrmv_name"] = "Alone", ["xrmv_memo"] = "memo of the caller", ["xrmv_ratio"] = 0.5, ["xrmv_count"] = 1 };
        var loneId = Guid.Empty;
        await twin.CallCaseAsync("a real-time workflow at stage 20 on a Create with no other synchronous step, the caller's Entity after the call", [],
            async () =>
            {
                loneId = await twin.Service(fx.AdminObjectId).CreateAsync(loneCreate);
                return "created " + loneId.ToString("D") + "; " + CallerEntity(loneCreate);
            });
        var loneUpdate = new Entity(Item, loneId) { ["xrmv_count"] = 2, ["xrmv_ratio"] = 0.25 };
        await twin.CallCaseAsync("a real-time workflow at stage 20 on an Update with no other synchronous step, the caller's Entity after the call",
            [(Item, loneId)], async () =>
            {
                await twin.Service(fx.AdminObjectId).UpdateAsync(loneUpdate);
                return "updated; " + CallerEntity(loneUpdate);
            });
        await twin.DeactivateAsync(lone);

        AssertTwin("hooks.txt", twin.Normalized());
    }

    /// <summary>The caller's own <see cref="Entity"/> after its call: its attributes in order, each with its SDK type and value.</summary>
    private static string CallerEntity(Entity entity) => "the caller's Entity " + entity.LogicalName + " {" + string.Join(", ",
        entity.Attributes.Select(a => a.Key + ": " + a.Value switch
        {
            null => "null",
            OptionSetValue o => "OptionSetValue " + o.Value.ToString(CultureInfo.InvariantCulture),
            Money m => "Money " + m.Value.ToString(CultureInfo.InvariantCulture),
            EntityReference r => "EntityReference " + r.LogicalName + " " + r.Id.ToString("D"),
            string text => "String \"" + text + "\"",
            IFormattable f => a.Value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
            var other => other.GetType().Name + " " + other,
        })) + "}";

    /// <summary><paramref name="entity"/> with <paramref name="column"/> set to <paramref name="value"/>.</summary>
    private static Entity With(Entity entity, string column, object? value)
    {
        entity[column] = value;
        return entity;
    }

    /// <summary>A response of the organization service: its name and its results by name, each by its kind.</summary>
    private static string ResponseText(OrganizationResponse response) =>
        (response.ResponseName ?? response.GetType().Name) + " {" + string.Join(", ", response.Results.OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => r.Key + ": " + Value(r.Value))) + "}";

    // ==== Jobs_are_todays ===========================================================================================================

    /// <summary>
    /// <c>jobs.txt</c>: background jobs: queued by a Create (a workflow owned by a user, and by a team), by <c>ExecuteWorkflow</c> (run as
    /// its caller); child workflows queued from a real-time and from a background run, and each child refusal (not activated, not a
    /// child process, another table, too deep); waits on the primary record, on a related record (and on an empty lookup), on a created
    /// record, with a timeout due and not due, postpones (not due, due, without a date), a wait reading several records, a timeout of
    /// money and of an option, a wait reading no record without a timeout, a wait out of a
    /// background run; a wait woken by a write and resumed; failed by the delete of its record; canceled by the delete of its workflow; a
    /// suspended run whose variables hold a value that cannot be kept; a completed job with <c>asyncautodelete</c>. Per scenario the core
    /// calls, the answer, the changed rows (the <c>asyncoperation</c> rows with their <c>data</c>) and the <c>meta.workflow_wait</c> rows.
    /// </summary>
    [Fact]
    public async Task Jobs_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx);
        twin.ShowWaits = true;
        var account = await twin.AccountAsync("Jobs twin account", "{account}");
        var admin = twin.Admin;
        async Task<string> Create(Entity item) => "created " + (await twin.Service(fx.AdminObjectId).CreateAsync(item)).ToString("D");
        async Task<string> Update(Entity item)
        {
            await twin.Service(fx.AdminObjectId).UpdateAsync(item);
            return "updated";
        }
        async Task<Guid> Go(string name, Guid? withAccount = null, int kind = 2, Action<Entity>? set = null)
        {
            var item = await twin.ItemAsync(name, withAccount, kind);
            if (set is not null)
            {
                var update = new Entity(Item, item);
                set(update);
                await twin.ArrangeAsync(() => twin.Admin.UpdateAsync(update));
            }
            return item;
        }
        Task Trigger(string title, Guid item) =>
            twin.CallCaseAsync(title, [(Item, item)], () => Update(new Entity(Item, item) { ["xrmv_go"] = 1 }));
        Task Work(string title, params Guid[] items) => twin.WorkerCaseAsync(title, items);
        string Background(string name, string steps, bool autoDelete = false, bool child = false) => $$"""
            kind: workflow
            name: {{name}}
            entity: {{Item}}
            mode: background
            scope: organization
            autoDelete: {{(autoDelete ? "true" : "false")}}
            childProcess: {{(child ? "true" : "false")}}
            trigger:
              update: { columns: [xrmv_go] }
            steps:
            {{steps.TrimEnd()}}

            """;

        // ---- queueing ----
        var onCreate = await twin.ActivateAsync($$"""
            kind: workflow
            name: Jobs twin on create
            entity: {{Item}}
            mode: background
            scope: organization
            trigger:
              create: true
            steps:
              - update: { record: primary, set: { xrmv_memo: set by the job } }

            """, "{oncreate}");
        Guid queued = Guid.Empty;
        await twin.CallCaseAsync("a job queued by a Create (the workflow owned by a user)", [], async () =>
        {
            queued = await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Queued" });
            return "created " + queued.ToString("D");
        });
        await Work("the job run", queued);
        await twin.DeactivateAsync(onCreate);
        var teamOwned = await twin.ActivateAsync($$"""
            kind: workflow
            name: Jobs twin owned by a team
            entity: {{Item}}
            mode: background
            scope: organization
            trigger:
              create: true
            steps:
              - update: { record: primary, set: { xrmv_memo: set by the job } }

            """, "{teamowned}", prepare: id => admin.ExecuteAsync(new AssignRequest { Target = new EntityReference(S.Table, id), Assignee = new EntityReference("team", twin.Team) }));
        await twin.CallCaseAsync("a job queued by a Create, the workflow owned by a team (the fault)", [],
            () => Create(new Entity(Item) { ["xrmv_name"] = "Queued for a team" }));
        await twin.DeactivateAsync(teamOwned);
        var onDemand = await twin.ActivateAsync($$"""
            kind: workflow
            name: Jobs twin on demand
            entity: {{Item}}
            mode: background
            scope: organization
            onDemand: true
            steps:
              - create: { entity: task, set: { subject: started on demand, regardingobjectid: { record: primary } } }

            """, "{ondemand}");
        var demanded = await Go("On demand");
        await twin.CallCaseAsync("a job queued by ExecuteWorkflow of another user (run as that user)", [(Item, demanded)], async () =>
            ResponseText(await twin.Service(twin.SecondUserObjectId).ExecuteAsync(new ExecuteWorkflowRequest { WorkflowId = onDemand, EntityId = demanded })));
        await Work("the job run", demanded);
        await twin.DeactivateAsync(onDemand);

        // ---- children ----
        var child = await twin.ActivateAsync(Background("Jobs twin child", """
              - update: { record: primary, set: { xrmv_memo: set by the child } }
            """, child: true).Replace("trigger:\n  update: { columns: [xrmv_go] }\n", ""), "{child}");
        var realtimeParent = await twin.ActivateAsync($$"""
            kind: workflow
            name: Jobs twin real-time parent
            entity: {{Item}}
            mode: realtime
            scope: organization
            trigger:
              create: { stage: post }
            steps:
              - startChild: { workflow: Jobs twin child }

            """, "{realtimeparent}");
        Guid childOfRealtime = Guid.Empty;
        await twin.CallCaseAsync("a child job queued by a real-time run", [], async () =>
        {
            childOfRealtime = await twin.Service(fx.AdminObjectId).CreateAsync(new Entity(Item) { ["xrmv_name"] = "Child of a real-time run" });
            return "created " + childOfRealtime.ToString("D");
        });
        await Work("the child job run", childOfRealtime);
        await twin.DeactivateAsync(realtimeParent);
        var backgroundParent = await twin.ActivateAsync(Background("Jobs twin background parent", """
              - startChild: { workflow: Jobs twin child }
            """), "{backgroundparent}");
        var childOfBackground = await Go("Child of a background run");
        await Trigger("a background parent queued", childOfBackground);
        await Work("the parent and the child job run", childOfBackground);
        await twin.DeactivateAsync(backgroundParent);

        // The child refusals: not activated, not a child process, another table, too deep.
        var inactive = await twin.ActivateAsync(Background("Jobs twin inactive child", """
              - update: { record: primary, set: { xrmv_memo: never } }
            """, child: true).Replace("trigger:\n  update: { columns: [xrmv_go] }\n", ""), "{inactivechild}");
        var notChild = await twin.ActivateAsync(Background("Jobs twin no longer a child", """
              - update: { record: primary, set: { xrmv_memo: never } }
            """, child: true).Replace("trigger:\n  update: { columns: [xrmv_go] }\n", ""), "{notchild}");
        var accountChild = await twin.ActivateAsync("""
            kind: workflow
            name: Jobs twin account child
            entity: account
            mode: background
            scope: organization
            childProcess: true
            steps:
              - update: { record: primary, set: { telephone1: never } }

            """, "{accountchild}");
        var refusing = await twin.ActivateAsync(Background("Jobs twin refused children", """
              - if:
                  when: { field: xrmv_kind, op: eq, value: 1 }
                  then:
                    - startChild: { workflow: Jobs twin inactive child }
                  elseIf:
                    - when: { field: xrmv_kind, op: eq, value: 2 }
                      then:
                        - startChild: { workflow: Jobs twin no longer a child }
                  else:
                    - startChild: { workflow: Jobs twin child }
            """), "{refusingparent}", patch: xaml => WorkflowTestHelper.Replace(xaml, $"WorkflowId=\"{child:D}\"", $"WorkflowId=\"{accountChild:D}\""));
        await twin.DeactivateAsync(inactive);
        await twin.DeactivateAsync(notChild);
        await twin.ArrangeAsync(() => admin.UpdateAsync(new Entity(S.Table, notChild) { ["subprocess"] = false }));
        await twin.ArrangeAsync(() => WorkflowTestHelper.SetStateAsync(admin, notChild, S.ActivatedState, S.ActivatedStatus));
        foreach (var (kind, why) in new[] { (1, "not activated"), (2, "not a child process"), (3, "on another table") })
        {
            var parented = await Go("Refused child " + kind.ToString(CultureInfo.InvariantCulture), account, kind);
            await Trigger($"a child that is {why}, its parent queued", parented);
            await Work($"a child that is {why} (the refusal)", parented);
        }
        await twin.DeactivateAsync(refusing);
        await twin.DeactivateAsync(notChild);
        await twin.DeactivateAsync(accountChild);
        var deep = await twin.DraftAsync(Background("Jobs twin deep", """
              - update: { record: primary, set: { xrmv_count: { add: [{ field: xrmv_count }, 1] } } }
            """, child: true), label: "{deep}");
        await twin.DraftAsync(Background("Jobs twin deep", """
              - update: { record: primary, set: { xrmv_count: { add: [{ field: xrmv_count }, 1] } } }
              - startChild: { workflow: Jobs twin deep }
            """, child: true));
        await twin.ArrangeAsync(() => WorkflowTestHelper.SetStateAsync(admin, deep, S.ActivatedState, S.ActivatedStatus));
        var deepItem = await Go("Deep");
        await Trigger("a workflow that starts itself as a child, queued", deepItem);
        await Work("a workflow that starts itself as a child until it is too deep", deepItem);
        await twin.DeactivateAsync(deep);

        // ---- waits ----
        var global = await twin.ActivateAsync(GlobalAction(), "{globalaction}");
        var onPrimary = await twin.ActivateAsync(Background("Jobs twin wait on the primary record", """
              - create: { id: task1, entity: task, set: { subject: before the wait, regardingobjectid: { record: primary } } }
              - create: { id: account1, entity: account, set: { name: { concat: ["Account of ", { field: xrmv_name }] } } }
              - wait:
                  until: { field: xrmv_amount, op: gt, value: 100 }
                  then:
                    - update: { record: { created: task1 }, set: { subject: { concat: ["after the wait of ", { field: name, created: account1 }] } } }
            """), "{waitonprimary}");
        var waiting = await Go("Waits on itself");
        await Trigger("a wait on the primary record, queued", waiting);
        await Work("a wait on the primary record (suspended)", waiting);
        await twin.CallCaseAsync("the wait woken by a write of a column of its condition, still false", [(Item, waiting)],
            () => Update(new Entity(Item, waiting) { ["xrmv_amount"] = 50m }));
        await Work("the wait run again (suspended again)", waiting);
        await twin.CallCaseAsync("the wait woken by a write that makes its condition true", [(Item, waiting)],
            () => Update(new Entity(Item, waiting) { ["xrmv_amount"] = 150m }));
        await Work("the wait resumed with its variables", waiting);
        var doomed = await Go("Waits then deleted");
        await Trigger("a wait on the primary record queued", doomed);
        await Work("a wait on the primary record suspended", doomed);
        await twin.CallCaseAsync("the record of the wait deleted (the job fails)", [], async () =>
        {
            await twin.Service(fx.AdminObjectId).DeleteAsync(Item, doomed);
            return "deleted";
        });
        var orphan = await Go("Waits then its workflow deleted");
        await Trigger("a wait whose workflow will be deleted, queued", orphan);
        await Work("a wait whose workflow will be deleted, suspended", orphan);
        await twin.DeactivateAsync(onPrimary);
        await twin.CallCaseAsync("the workflow of the wait deleted (the job is canceled)", [(Item, orphan)], async () =>
        {
            await twin.Service(fx.AdminObjectId).DeleteAsync(S.Table, onPrimary);
            return "deleted";
        });

        var onRelated = await twin.ActivateAsync(Background("Jobs twin wait on the related record", """
              - wait:
                  until: { field: telephone1, related: xrmv_accountid, op: eq, value: 555-0199 }
                  then:
                    - update: { record: primary, set: { xrmv_memo: the account called } }
            """), "{waitonrelated}");
        var withAccount = await Go("Waits on its account", account);
        await Trigger("a wait on a related record, queued", withAccount);
        await Work("a wait on a related record (suspended)", withAccount);
        await twin.CallCaseAsync("the related record written", [(Item, withAccount)],
            () => Update(new Entity("account", account) { ["telephone1"] = "555-0199" }));
        await Work("the wait on the related record resumed", withAccount);
        var withoutAccount = await Go("Waits on an empty lookup");
        await Trigger("a wait on an empty lookup, queued", withoutAccount);
        await Work("a wait on an empty lookup (suspended on the primary record)", withoutAccount);
        await twin.CallCaseAsync("the primary record of the wait on an empty lookup written", [(Item, withoutAccount)],
            () => Update(new Entity(Item, withoutAccount) { ["xrmv_accountid"] = new EntityReference("account", account) }));
        await Work("the wait on an empty lookup run again", withoutAccount);
        await twin.DeactivateAsync(onRelated);

        var onCreated = await twin.ActivateAsync(Background("Jobs twin wait on a created record", """
              - create: { id: task1, entity: task, set: { subject: open, regardingobjectid: { record: primary } } }
              - wait:
                  until: { field: subject, created: task1, op: eq, value: done }
                  then:
                    - update: { record: primary, set: { xrmv_memo: the task is done } }
            """), "{waitoncreated}");
        var withTask = await Go("Waits on its task");
        await Trigger("a wait on a created record, queued", withTask);
        await Work("a wait on a created record (suspended)", withTask);
        var task = (Guid)(await twin.ScalarAsync("SELECT activityid FROM data.task WHERE regardingobjectid = @id", withTask))!;
        await twin.CallCaseAsync("the created record written", [(Item, withTask)], () => Update(new Entity("task", task) { ["subject"] = "done" }));
        await Work("the wait on a created record resumed", withTask);
        await twin.DeactivateAsync(onCreated);

        var timeouts = await twin.ActivateAsync(Background("Jobs twin timeouts", """
              - if:
                  when: { field: xrmv_kind, op: eq, value: 1 }
                  then:
                    - wait:
                        until: { field: xrmv_amount, op: gt, value: 100 }
                        timeout: { field: xrmv_due }
                        then:
                          - update: { record: primary, set: { xrmv_memo: the amount grew } }
                        onTimeout:
                          - update: { record: primary, set: { xrmv_memo: timed out } }
                  elseIf:
                    - when: { field: xrmv_kind, op: eq, value: 2 }
                      then:
                        - wait:
                            until: { field: xrmv_amount, op: gt, value: 100 }
                            timeout: { field: xrmv_due }
                            then:
                              - update: { record: primary, set: { xrmv_memo: the amount grew } }
                        - update: { record: primary, set: { xrmv_memo: after a wait without timeout steps } }
                  else:
                    - wait:
                        timeout: { field: xrmv_due }
                        then:
                          - update: { record: primary, set: { xrmv_memo: postponed } }
            """), "{timeouts}");
        var far = DateTime.Parse("2100-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        foreach (var (kind, due, title) in new (int, DateTime?, string)[]
                 {
                     (1, null, "a wait with a timeout due (its timeout steps run)"),
                     (2, null, "a wait with a timeout due and no timeout steps (the rest of its sequence is skipped)"),
                     (1, far, "a wait with a timeout not due (suspended until it)"),
                     (3, far, "a postpone not due (suspended until its date)"),
                     (3, null, "a postpone due (run on at once)"),
                 })
        {
            var timed = await Go("Timed " + title[..20], null, kind, due is { } d ? (Action<Entity>)(e => e["xrmv_due"] = d) : null);
            await Trigger(title + ", queued", timed);
            await Work(title, timed);
        }
        var undated = await Go("Postponed without a date", null, 3, e => e["xrmv_due"] = null);
        await Trigger("a postpone without a date, queued", undated);
        await Work("a postpone without a date (the fault)", undated);
        await twin.DeactivateAsync(timeouts);

        // The refusals of a wait: a timeout of another kind than a date, a condition that reads no record and no timeout.
        // The compiler refuses such a timeout, so the definition is written with a date column and patched.
        foreach (var (column, type, label) in new[] { ("xrmv_price", "mxs:Money", "money"), ("xrmv_kind", "mxs:OptionSetValue", "an option") })
        {
            var notDate = await twin.ActivateAsync(Background($"Jobs twin timeout of {label}", """
                  - wait:
                      until: { field: xrmv_amount, op: gt, value: 100 }
                      timeout: { field: xrmv_due }
                      then:
                        - update: { record: primary, set: { xrmv_memo: never } }
                """), null, xaml => xaml
                    .Replace("Attribute=\"xrmv_due\"", $"Attribute=\"{column}\"", StringComparison.Ordinal)
                    .Replace("Value=\"s:DateTime\"", $"Value=\"{type}\"", StringComparison.Ordinal));
            var notDateItem = await Go($"Timeout of {label}");
            await Trigger($"a wait whose timeout is {label}, queued", notDateItem);
            await Work($"a wait whose timeout is {label}, not a date (the fault)", notDateItem);
            await twin.DeactivateAsync(notDate);
        }
        var noRecord = await twin.ActivateAsync(Background("Jobs twin wait on no record", """
              - performAction: { id: act1, message: new_TwinGlobal, inputs: { Text: { field: xrmv_name } } }
              - wait:
                  until: { output: Reply, of: act1, op: null }
                  then:
                    - update: { record: primary, set: { xrmv_memo: never } }
            """), "{norecord}");
        var noRecordItem = await Go("Waits on no record");
        await Trigger("a wait whose condition reads no record, without a timeout, queued", noRecordItem);
        await Work("a wait whose condition reads no record, without a timeout (the fault)", noRecordItem);
        await twin.DeactivateAsync(noRecord);

        var several = await twin.ActivateAsync(Background("Jobs twin wait on several records", """
              - wait:
                  until: { all: [{ field: xrmv_amount, op: gt, value: 100 }, { field: telephone1, related: xrmv_accountid, op: eq, value: 555-0100 }] }
                  then:
                    - update: { record: primary, set: { xrmv_memo: never } }
            """), "{several}");
        var severalItem = await Go("Waits on two records", account);
        await Trigger("a wait whose condition reads several records, queued", severalItem);
        await Work("a wait whose condition reads several records (the fault)", severalItem);
        await twin.DeactivateAsync(several);

        var unkept = await twin.ActivateAsync(Background("Jobs twin wait with an action output", """
              - performAction: { id: act1, message: new_TwinGlobal, inputs: { Text: { field: xrmv_name } } }
              - wait:
                  until: { field: xrmv_amount, op: gt, value: 100 }
                  then:
                    - update: { record: primary, set: { xrmv_memo: { output: Reply, of: act1 } } }
            """), "{unkept}");
        var unkeptItem = await Go("Waits with an action output");
        await Trigger("a wait after an action call, queued", unkeptItem);
        await Work("a run suspended with a variable that cannot be kept", unkeptItem);
        await twin.DeactivateAsync(unkept);
        await twin.DeactivateAsync(global);

        var realtimeWait = await twin.DraftAsync(Background("Jobs twin wait run in real time", """
              - wait:
                  until: { field: xrmv_amount, op: gt, value: 100 }
                  then:
                    - update: { record: primary, set: { xrmv_memo: never } }
            """), label: "{realtimewait}");
        await twin.EngineCaseAsync("a wait in a run of the engine in the caller's transaction (stage 40)", realtimeWait, await Go("Waits in real time"));

        var autoDelete = await twin.ActivateAsync(Background("Jobs twin auto delete", """
              - update: { record: primary, set: { xrmv_memo: done and gone } }
            """, autoDelete: true), "{autodelete}");
        var gone = await Go("Auto delete");
        await Trigger("a job of a workflow with asyncautodelete, queued", gone);
        await Work("the job completed and deleted", gone);
        await twin.DeactivateAsync(autoDelete);

        AssertTwin("jobs.txt", twin.Normalized());
    }

    // ==== Activities_are_todays =====================================================================================================

    /// <summary>
    /// <c>activities.txt</c>: the custom activities of <c>Xrmd.TestWorkflowActivities</c> on the published host of
    /// <see cref="CustomWorkflowActivityTests"/> (registered as it registers them), in real-time runs (stage 40 of the create of an
    /// account) and in background runs: the string, reference and whole number inputs, a reference to the wrong table, a missing required
    /// input, a whole number input given a text, the outputs read by a later step, the stops (succeeded, canceled, failed), an abort, a
    /// crash with its trace row, a swallowed failure of the activity's service, an unregistered type, the context values the activity
    /// reads, an input and an output of each kind (<c>EchoTypesActivity</c>, its outputs read by a second one) with inputs of the wrong
    /// kind, empty and left out, an activity that outlives the plug-in timeout; and the <c>ContextDumpPlugin</c> steps on the create of a task, which the activity's organization service makes, so that
    /// each dump shows the context lent to the activity as the plug-in's <c>ParentContext</c>. Per scenario: the dumps, the answer or
    /// the fault, and the new rows (accounts, tasks, notes, jobs, trace rows) read back through the Web API. Then, in an organization
    /// on the xrmverse SDK, the import and the activation of a definition with a custom activity step.
    /// </summary>
    [Fact]
    public async Task Activities_are_todays()
    {
        var host = await hosts.WithSdkAsync(fx, output);
        var run = Guid.NewGuid().ToString("N")[..8];
        var twin = new ActivityTwin(host, fx, run);
        await twin.StartAsync();

        async Task Scenario(string title, string label, int mode, Func<TestProcess, string> xaml, bool background = false)
        {
            var process = new TestProcess($"{label} {run}", "custom-activity", Mode: mode, CreateStage: mode == 1 ? 40 : null);
            twin.Name(process.Id, "{workflow " + label + "}");
            await using (await host.ImportAsync($"xw_act{new string(label.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant()}_{run}", (process, xaml(process))))
                await twin.CaseAsync(title, () => twin.CreateAccountAsync(label + " " + run), background);
        }

        await Scenario("create a task (string and reference inputs, the output read by the next step), real time", "Task now", 1,
            p => ActivityXaml.CreateTaskThenNote(run));
        await Scenario("create a task, background", "Task later", 0, p => ActivityXaml.CreateTaskThenNote(run), background: true);
        await Scenario("a reference to the wrong table (the owner, a systemuser), real time", "Wrong table", 1,
            p => Patched(ActivityXaml.CreateTaskThenNote(run), "Attribute=\"accountid\" Entity=\"\\[InputEntities", "Attribute=\"ownerid\" Entity=\"[InputEntities"));
        await Scenario("a missing required input, real time", "No subject now", 1, p => ActivityXaml.CreateTaskThenNote(run, withSubject: false));
        await Scenario("a missing required input, background", "No subject later", 0, p => ActivityXaml.CreateTaskThenNote(run, withSubject: false),
            background: true);
        await Scenario("a whole number input, real time", "Sleep now", 1, p => ActivityXaml.SleepThenNote(run, "0"));
        await Scenario("a whole number input given a text, real time", "Sleep text", 1,
            p => Patched(ActivityXaml.SleepThenNote(run, "0"), "WorkflowPropertyType.Integer, \"0\", \"Integer\"", "WorkflowPropertyType.String, \"zero\", \"String\""));
        await Scenario("the context values, real time", "Describe now", 1, p => ActivityXaml.DescribeThenNote());
        await Scenario("the context values, background", "Describe later", 0, p => ActivityXaml.DescribeThenNote(), background: true);
        await Scenario("a stop that succeeds, real time", "Stop ok now", 1, p => ActivityXaml.ThrowThenNote(run, "stop-succeeded", "Done " + run));
        await Scenario("a stop that succeeds, background", "Stop ok later", 0, p => ActivityXaml.ThrowThenNote(run, "stop-succeeded", "Done " + run),
            background: true);
        await Scenario("a stop that cancels, real time", "Stop cancel now", 1, p => ActivityXaml.ThrowThenNote(run, "stop-canceled", "Halt " + run));
        await Scenario("a stop that cancels, background", "Stop cancel later", 0, p => ActivityXaml.ThrowThenNote(run, "stop-canceled", "Halt " + run),
            background: true);
        await Scenario("a stop that fails, real time", "Stop failed now", 1, p => ActivityXaml.ThrowThenNote(run, "stop-failed", "Failed " + run));
        await Scenario("a stop that fails, background", "Stop failed later", 0, p => ActivityXaml.ThrowThenNote(run, "stop-failed", "Failed " + run),
            background: true);
        await Scenario("an abort, real time", "Abort now", 1, p => ActivityXaml.ThrowThenNote(run, "abort", "Refused " + run));
        await Scenario("an abort, background", "Abort later", 0, p => ActivityXaml.ThrowThenNote(run, "abort", "Refused " + run), background: true);
        await Scenario("a crash (its trace row), real time", "Crash now", 1, p => ActivityXaml.ThrowThenNote(run, "crash", "Broken " + run));
        await Scenario("a crash, background", "Crash later", 0, p => ActivityXaml.ThrowThenNote(run, "crash", "Broken " + run), background: true);
        await Scenario("a failure of the activity's service, swallowed, real time", "Swallow now", 1, p => ActivityXaml.ThrowThenNote(run, "swallow", ""));
        await Scenario("an unknown kind (an argument exception), real time", "Unknown now", 1, p => ActivityXaml.ThrowThenNote(run, "unknown", ""));
        await Scenario("an unregistered type, real time", "Unregistered now", 1,
            p => ActivityXaml.ThrowThenNote(run, "abort", "x").Replace("xta:ThrowActivity", "xta:NotAnActivity", StringComparison.Ordinal));

        await Scenario("an input and an output of each kind, read by a later activity, real time", "Echo now", 1, p => ActivityXaml.EchoTypesTwice());
        await Scenario("an input and an output of each kind, read by a later activity, background", "Echo later", 0, p => ActivityXaml.EchoTypesTwice(),
            background: true);
        await Scenario("a decimal input given money, real time", "Echo money as decimal", 1,
            p => Patched(ActivityXaml.EchoTypesTwice(), "InDecimal=\"\\[CustomActivityStep1_Decimal]\"", "InDecimal=\"[CustomActivityStep1_Money]\""));
        await Scenario("an option input given a whole number, real time", "Echo count as option", 1,
            p => Patched(ActivityXaml.EchoTypesTwice(), "InOption=\"\\[CustomActivityStep1_Option]\"", "InOption=\"[CustomActivityStep1_Count]\""));
        await Scenario("an empty value for a date input, real time", "Echo no date", 1,
            p => Patched(ActivityXaml.EchoTypesTwice(), "InDate=\"\\[CustomActivityStep1_Date]\"", "InDate=\"[Nothing]\""));
        await Scenario("an empty value for a money input, real time", "Echo no money", 1,
            p => Patched(ActivityXaml.EchoTypesTwice(), "InMoney=\"\\[CustomActivityStep1_Money]\"", "InMoney=\"[Nothing]\""));
        await Scenario("an optional date input left out, real time", "Echo date left out", 1,
            p => Patched(ActivityXaml.EchoTypesTwice(), " InDate=\"\\[CustomActivityStep1_Date]\"", ""));
        await Scenario($"an activity that runs longer than the plug-in timeout ({CustomActivityHost.PluginTimeout.TotalSeconds:0} s), real time",
            "Sleep long", 1, p => ActivityXaml.SleepThenNote(run, "60"));

        await twin.SdkFreeAsync(ActivityXaml.CreateTaskThenNote(run));

        AssertTwin("activities.txt", twin.Normalized());
    }

    // ==== definitions ===============================================================================================================

    /// <summary>A workflow on the item: <paramref name="mode"/> <c>realtime</c> or <c>background</c> (started by an Update of <c>xrmv_go</c>).</summary>
    private static string Workflow(string mode, string steps) => $$"""
        kind: workflow
        name: {name}
        entity: {{Item}}
        mode: {{mode}}
        scope: organization
        trigger:
          update: { columns: [xrmv_go] }
        steps:
        {{steps.TrimEnd()}}

        """;

    /// <summary>A background child workflow on the item.</summary>
    private static string ChildWorkflow(string name) => $$"""
        kind: workflow
        name: {{name}}
        entity: {{Item}}
        mode: background
        scope: organization
        childProcess: true
        steps:
          - update: { record: primary, set: { xrmv_memo: set by the child } }

        """;

    /// <summary>An action bound to the item: a required decimal and an optional text in, an output of each type.</summary>
    private static string BoundAction() => $$"""
        kind: action
        name: Twin bound action
        entity: {{Item}}
        message: new_TwinBound
        arguments:
          - { name: Increment, direction: input, type: decimal, required: true }
          - { name: Note, direction: input, type: string, required: false }
          - { name: Total, direction: output, type: decimal }
          - { name: Echo, direction: output, type: string }
          - { name: Count, direction: output, type: integer }
          - { name: Ratio, direction: output, type: double }
          - { name: Price, direction: output, type: money }
          - { name: Flag, direction: output, type: boolean }
          - { name: Moment, direction: output, type: dateTime }
          - { name: Kind, direction: output, type: picklist }
          - { name: Owner, direction: output, type: entityReference, entity: systemuser }
        steps:
          - update: { record: primary, set: { xrmv_amount: { add: [{ field: xrmv_amount }, { arg: Increment }] } } }
          - setOutput: { argument: Total, value: { field: xrmv_amount } }
          - setOutput: { argument: Echo, value: { firstOf: [{ arg: Note }, no note] } }
          - setOutput: { argument: Count, value: { add: [{ field: xrmv_count }, 1] } }
          - setOutput: { argument: Ratio, value: 0.5 }
          - setOutput: { argument: Price, value: { field: xrmv_price } }
          - setOutput: { argument: Flag, value: { field: xrmv_flag } }
          - setOutput: { argument: Moment, value: 2001-02-03T04:05:06Z }
          - setOutput: { argument: Kind, value: { field: xrmv_kind } }
          - setOutput: { argument: Owner, value: { field: ownerid } }

        """;

    /// <summary>An action bound to the item with an optional input of each type, each echoed to an output of the same type.</summary>
    private static string TypedAction() => $$"""
        kind: action
        name: Twin typed action
        entity: {{Item}}
        message: new_TwinTyped
        arguments:
          - { name: B, direction: input, type: boolean, required: false }
          - { name: D, direction: input, type: dateTime, required: false }
          - { name: M, direction: input, type: decimal, required: false }
          - { name: F, direction: input, type: double, required: false }
          - { name: I, direction: input, type: integer, required: true }
          - { name: P, direction: input, type: money, required: false }
          - { name: K, direction: input, type: picklist, required: false }
          - { name: S, direction: input, type: string, required: false }
          - { name: R, direction: input, type: entityReference, entity: account, required: false }
          - { name: OutB, direction: output, type: boolean }
          - { name: OutD, direction: output, type: dateTime }
          - { name: OutM, direction: output, type: decimal }
          - { name: OutF, direction: output, type: double }
          - { name: OutI, direction: output, type: integer }
          - { name: OutP, direction: output, type: money }
          - { name: OutK, direction: output, type: picklist }
          - { name: OutS, direction: output, type: string }
          - { name: OutR, direction: output, type: entityReference, entity: account }
        steps:
          - setOutput: { argument: OutB, value: { arg: B } }
          - setOutput: { argument: OutD, value: { arg: D } }
          - setOutput: { argument: OutM, value: { arg: M } }
          - setOutput: { argument: OutF, value: { arg: F } }
          - setOutput: { argument: OutI, value: { arg: I } }
          - setOutput: { argument: OutP, value: { arg: P } }
          - setOutput: { argument: OutK, value: { arg: K } }
          - setOutput: { argument: OutS, value: { arg: S } }
          - setOutput: { argument: OutR, value: { arg: R } }

        """;

    /// <summary>A global action: a text in, a text out.</summary>
    private static string GlobalAction() => """
        kind: action
        name: Twin global action
        entity: none
        message: new_TwinGlobal
        arguments:
          - { name: Text, direction: input, type: string, required: false }
          - { name: Reply, direction: output, type: string }
        steps:
          - setOutput: { argument: Reply, value: { concat: ["Reply to ", { arg: Text }] } }

        """;

    /// <summary><paramref name="xaml"/> with each match of <paramref name="pattern"/> replaced (the pattern must match).</summary>
    private static string Patched(string xaml, string pattern, string replacement) =>
        Regex.IsMatch(xaml, pattern) ? Regex.Replace(xaml, pattern, replacement) : throw new ArgumentException($"No match for '{pattern}'.", nameof(pattern));

    // ==== the twin files ============================================================================================================

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/workflow-engine-twin/{name}</c>: a missing file is written once and the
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

    // ==== values ====================================================================================================================

    /// <summary>
    /// A value of a run by its kind, the same text for an SDK value and its model twin (as <c>values.txt</c> writes it): <c>option 3</c>,
    /// <c>money 2.5</c>, <c>reference account {id} name {name}</c>, <c>record ...</c>, <c>collection ...</c>, <c>outputs {...}</c>, and
    /// a primitive with its CLR type.
    /// </summary>
    public static string Value(object? value) => value switch
    {
        null => "null",
        OptionSetValue o => "option " + o.Value.ToString(CultureInfo.InvariantCulture),
        ChoiceValue o => "option " + o.Value.ToString(CultureInfo.InvariantCulture),
        Money m => "money " + m.Value.ToString(CultureInfo.InvariantCulture),
        MoneyValue m => "money " + m.Value.ToString(CultureInfo.InvariantCulture),
        EntityReference r => ReferenceText(r.LogicalName, r.Id, r.Name, r.KeyAttributes.Count, r.RowVersion),
        RecordReference r => ReferenceText(r.LogicalName, r.Id, r.Name, r.KeyAttributes.Count, r.RowVersion),
        Entity e => RecordText(e.LogicalName, e.Id, e.Attributes.Select(a => (a.Key, (object?)a.Value)), e.KeyAttributes.Count, e.RelatedEntities.Count),
        Record e => RecordText(e.LogicalName, e.Id, e.Attributes.Select(a => (a.Key, a.Value)), e.KeyAttributes.Count, e.RelatedRecords.Count),
        EntityCollection c => CollectionText(c.EntityName, c.MoreRecords, c.PagingCookie, c.TotalRecordCount, c.TotalRecordCountLimitExceeded,
            c.Entities.Cast<object?>()),
        RecordCollection c => CollectionText(c.EntityName, c.MoreRecords, c.PagingCookie, c.TotalRecordCount, c.TotalRecordCountLimitExceeded,
            c.Records.Cast<object?>()),
        string s => "String \"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"",
        DateTime d => "DateTime " + d.Kind + " " + (d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d).ToString("yyyy-MM-ddTHH:mm:ss.fffffff",
            CultureInfo.InvariantCulture) + (d.Kind == DateTimeKind.Local ? " (as UTC)" : ""),
        double x => "Double " + x.ToString("R", CultureInfo.InvariantCulture),
        IDictionary<string, object?> outputs => "outputs {" + string.Join(", ", outputs.OrderBy(o => o.Key, StringComparer.Ordinal)
            .Select(o => o.Key + ": " + Value(o.Value))) + "}",
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        bool b => "Boolean " + (b ? "true" : "false"),
        IEnumerable e => value.GetType().Name + " [" + string.Join(", ", e.Cast<object?>().Select(Value)) + "]",
        _ => value.GetType().Name + " " + value,
    };

    private static string ReferenceText(string logicalName, Guid id, string? name, int keys, string? rowVersion) =>
        "reference " + logicalName + " " + id.ToString("D") + " name " + (name is null ? "null" : Value(name))
        + (keys == 0 ? "" : " keys " + keys.ToString(CultureInfo.InvariantCulture)) + (rowVersion is null ? "" : " row version " + rowVersion);

    private static string RecordText(string logicalName, Guid id, IEnumerable<(string Key, object? Value)> attributes, int keys, int related) =>
        "record " + logicalName + " " + id.ToString("D") + " {" + string.Join(", ", attributes.Select(a => a.Key + ": " + Value(a.Value))) + "}"
        + (keys == 0 ? "" : " keys " + keys.ToString(CultureInfo.InvariantCulture))
        + (related == 0 ? "" : " related " + related.ToString(CultureInfo.InvariantCulture));

    private static string CollectionText(string? entityName, bool more, string? cookie, int total, bool exceeded, IEnumerable<object?> records) =>
        "collection " + (entityName ?? "(no entity name)") + " more " + (more ? "true" : "false") + " cookie " + (cookie ?? "null") + " total "
        + total.ToString(CultureInfo.InvariantCulture) + " exceeded " + (exceeded ? "true" : "false") + " [" + string.Join(", ", records.Select(Value)) + "]";

    /// <summary>
    /// An outcome of <see cref="WorkflowEngine.RunAsync"/> by its kind and its members (read by reflection, each written by
    /// <see cref="Value"/>), so that a reference member of the SDK and of the model gives the same text.
    /// </summary>
    public static string OutcomeText(object outcome) =>
        outcome.GetType().Name + " {" + string.Join(", ", outcome.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.Name != "EqualityContract").OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + ": " + Value(p.GetValue(outcome)))) + "}";

    /// <summary>An exception: its type, and for a fault its code and status, then its message.</summary>
    public static string Fault(Exception ex)
    {
        if (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
        return ex switch
        {
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => ex.GetType().FullName + "|" + OneLine(ex.Message),
        };
    }

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    /// <summary>
    /// An <see cref="IPipelineCore"/> in front of a <see cref="CoreCallRecorder"/>: in the block the recorder adds for a call, a parameter the
    /// recorder writes by its type name alone (a column selection, a query) is written with its public members.
    /// </summary>
    private sealed class ParametersShown(IPipelineCore recorder, List<string> calls) : IPipelineCore
    {
        public Task<Xrmd.Model.Messages.Response> ExecuteCoreAsync(Xrmd.Model.Messages.Request request, CoreCall call, CancellationToken ct)
        {
            int index;
            lock (calls) index = calls.Count;
            // The recorder adds its block before it awaits anything: it is the block at index.
            var task = recorder.ExecuteCoreAsync(request, call, ct);
            Show(index, request);
            return task;
        }

        public Task<Xrmd.Model.Messages.Response> ExecuteNonPipelineAsync(Xrmd.Model.Messages.Request request, Caller caller, DataSession session, CancellationToken ct)
        {
            int index;
            lock (calls) index = calls.Count;
            var task = recorder.ExecuteNonPipelineAsync(request, caller, session, ct);
            Show(index, request);
            return task;
        }

        private void Show(int index, Xrmd.Model.Messages.Request request)
        {
            lock (calls)
            {
                if (index >= calls.Count) return;
                foreach (var (name, value) in request.Parameters)
                    if (value is not null && CoreCallRecorder.Value(value) == value.GetType().Name + " " + value.GetType().FullName)
                        calls[index] = calls[index].Replace("\n  " + name + ": " + value.GetType().Name + " " + value.GetType().FullName,
                            "\n  " + name + ": " + Members(value, 0), StringComparison.Ordinal);
            }
        }

        /// <summary>A value with its public members (by name), nested values the same way, lists by element.</summary>
        private static string Members(object? value, int depth)
        {
            if (value is null) return "null";
            var type = value.GetType();
            if (depth > 4 || value is string || type.IsPrimitive || type.IsEnum || value is Guid or decimal or DateTime) return CoreCallRecorder.Value(value);
            if (value is IEnumerable list) return "[" + string.Join(", ", list.Cast<object?>().Select(v => Members(v, depth + 1))) + "]";
            if (CoreCallRecorder.Value(value) != type.Name + " " + type.FullName) return CoreCallRecorder.Value(value);
            return type.Name + " {" + string.Join(", ", type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => p.Name + ": " + Members(p.GetValue(value), depth + 1))) + "}";
        }

        public bool IsCoreMessage(string messageName) => recorder.IsCoreMessage(messageName);

        public IReadOnlyCollection<string> WrittenEntities(Xrmd.Model.Messages.Request request) => recorder.WrittenEntities(request);

        public bool IsNonPipelineMessage(string messageName) => recorder.IsNonPipelineMessage(messageName);

        public Task<bool> LockExistsAsync(RecordReference target, DataSession session, CancellationToken ct) => recorder.LockExistsAsync(target, session, ct);

        public Task<Record?> RetrieveImageAsync(RecordReference target, string[]? attributes, DataSession session, CancellationToken ct) =>
            recorder.RetrieveImageAsync(target, attributes, session, ct);

        public Task<Caller> ResolveUserAsync(Guid systemUserId, DataSession session, CancellationToken ct) => recorder.ResolveUserAsync(systemUserId, session, ct);

        public Task<Guid> SystemUserIdAsync(DataSession session, CancellationToken ct) => recorder.SystemUserIdAsync(session, ct);

        public Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct) => recorder.OrganizationAsync(session, ct);

        public Task<int> PluginTraceLogSettingAsync(DataSession session, CancellationToken ct) => recorder.PluginTraceLogSettingAsync(session, ct);
    }

    // ==== one twin file =============================================================================================================

    /// <summary>
    /// The organization of one test: a host of its own (its own database) whose <see cref="IPipelineCore"/> is a
    /// <see cref="CoreCallRecorder"/> of the host's core, auditing on for the organization and the tables the scenarios write (set back
    /// on dispose), the <c>ContextDumpPlugin</c> steps, the recorded calls and the text of the twin file.
    /// </summary>
    private sealed class Twin : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("([0-9]{4})-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex VersionPattern = new("(versionnumber: Int64 |\"versionnumber\":|W/\\\\?\")[0-9]+");
        private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
        private static readonly Regex LongLine = new("^(\\s*[^:\"]+: String )\"(.{200,})\"$");
        private static readonly Regex Pending = new("\u0001([^\u0002]*)\u0002");
        private static readonly Regex WorkflowRead = new("^RetrieveImageAsync RecordReference workflow ([0-9a-f-]{36}), columns all\n");

        /// <summary>The tables whose new rows a scenario writes, and which are audited.</summary>
        private static readonly string[] Watched = [Item, "account", "task", "email", "asyncoperation", S.Table];

        private readonly StringBuilder _file = new();
        private readonly List<string> _calls;
        private readonly List<(Guid Id, string Name)> _known = [];
        private readonly HashSet<Guid> _audits = [];
        private readonly List<AsyncServiceScope> _scopes = [];
        private readonly Dictionary<string, Guid> _types = [];
        private readonly List<(string Table, bool On)> _auditBefore = [];
        private bool? _organizationAudit;
        private Guid _assembly;

        private Twin(WebApplicationFactory<Program> app, List<string> calls, XrmdFixture fx)
        {
            App = app;
            _calls = calls;
            Fx = fx;
        }

        public WebApplicationFactory<Program> App { get; }

        public XrmdFixture Fx { get; }

        public IServiceProvider Services => App.Services;

        public string ConnectionString => Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;

        public IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        public Caller Caller { get; private set; } = null!;

        public Guid SecondUser { get; private set; }

        public Guid SecondUserObjectId { get; private set; }

        public Guid Team { get; private set; }

        /// <summary>Whether each scenario writes the <c>meta.workflow_wait</c> rows.</summary>
        public bool ShowWaits { get; set; }

        /// <summary>The administrator's organization service on a scope of the host (its executor runs on the recorded core).</summary>
        public OrganizationService Admin => Service(Fx.AdminObjectId);

        public static async Task<Twin> StartAsync(XrmdFixture fx)
        {
            var calls = new List<string>();
            var app = fx.WithOwnDatabase(b => b.ConfigureTestServices(s =>
                s.AddScoped<IPipelineCore>(sp => new ParametersShown(new CoreCallRecorder(sp.GetRequiredService<CoreOperations>(), calls), calls))));
            _ = app.Server;
            var twin = new Twin(app, calls, fx);
            var sp = app.Services;
            await sp.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
            await TestEntities.EnsurePipeAsync(twin.Store);
            await EnsureItemAsync(twin.Store);
            twin.Caller = await TestServices.CallerAsync(sp, fx.AdminObjectId);
            twin.Name(twin.Caller.UserId, "{user}");
            twin.Name(twin.Caller.BusinessUnitId, "{businessunit}");
            twin.Name((Guid)(await twin.ScalarAsync("SELECT organizationid FROM data.organization"))!, "{organization}");
            twin.Name(fx.AdminObjectId, "{useraad}");
            await using (var conn = await TestProvider.OpenAsync(twin.ConnectionString))
            await using (var scope = sp.CreateAsyncScope())
                twin.Name(await scope.ServiceProvider.GetRequiredService<CoreOperations>().SystemUserIdAsync(new DataSession(conn, null), default), "{system}");

            // A second user with the administrator's roles, and an owner team with them.
            var cache = sp.GetRequiredService<SecurityCache>();
            twin.SecondUserObjectId = Guid.NewGuid();
            twin.SecondUser = await SecurityTestHelper.CreateUserAsync(twin.ConnectionString, cache, twin.Caller.BusinessUnitId, twin.SecondUserObjectId,
                userName: "twin second user");
            twin.Name(twin.SecondUser, "{seconduser}");
            twin.Name(twin.SecondUserObjectId, "{seconduseraad}");
            var roles = new List<Guid>();
            await using (var conn = await TestProvider.OpenAsync(twin.ConnectionString))
            await using (var cmd = TestSql.Command(conn, "SELECT roleid FROM data.systemuserroles WHERE systemuserid = @id"))
            {
                cmd.Parameters.AddWithValue("@id", twin.Caller.UserId);
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync()) roles.Add(rd.GetGuid(0));
            }
            foreach (var role in roles) await SecurityTestHelper.AssignRoleAsync(twin.ConnectionString, cache, twin.SecondUser, role);
            twin.Team = await twin.Admin.CreateAsync(new Entity("team")
            {
                ["name"] = "Twin team", ["businessunitid"] = new EntityReference("businessunit", twin.Caller.BusinessUnitId),
            });
            foreach (var role in roles) await SecurityTestHelper.AssignRoleAsync(twin.ConnectionString, cache, twin.Team, role, team: true);
            twin.Name(twin.Team, "{team}");
            cache.Invalidate();

            twin._assembly = await PluginTestHelper.EnsureAssemblyAsync(twin.Admin, PluginTestHelper.TestPluginBytes);

            // Auditing on for this test (set back on dispose), so that the audit sections show what is written.
            twin._organizationAudit = Convert.ToBoolean(await twin.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);
            foreach (var table in Watched) twin._auditBefore.Add((table, twin.Store.GetTable(table)?.IsAuditEnabled?.Value ?? false));
            twin._file.Append("auditing: ").Append(await twin.SetAuditAsync(true, Watched.Select(t => (t, true)))).Append('\n');
            return twin;
        }

        /// <summary>
        /// The table the scenarios run on: <c>xrmv_wftwin</c>, user-owned, with activities, a column of each kind the designer writes
        /// (text, memo, whole number, decimal, float, currency, two options, date and time, choice, lookups to <c>account</c> and to
        /// <c>systemuser</c>) and <c>xrmv_go</c>, the whole number whose update starts the background workflows.
        /// </summary>
        private static async Task EnsureItemAsync(IMetadataStore store)
        {
            if (store.GetEntity(Item) is not null) return;
            var entity = new EntityMetadata { LogicalName = Item, SchemaName = "xrmv_WfTwin", OwnershipType = OwnershipTypes.UserOwned, HasActivities = true };
            entity.SetAttributes(
            [
                new MemoAttributeMetadata { LogicalName = "xrmv_memo", SchemaName = "xrmv_Memo", MaxLength = 4000 },
                new IntegerAttributeMetadata { LogicalName = "xrmv_count", SchemaName = "xrmv_Count" },
                new IntegerAttributeMetadata { LogicalName = "xrmv_go", SchemaName = "xrmv_Go" },
                new DecimalAttributeMetadata { LogicalName = "xrmv_amount", SchemaName = "xrmv_Amount", Precision = 2 },
                new DoubleAttributeMetadata { LogicalName = "xrmv_ratio", SchemaName = "xrmv_Ratio", Precision = 2 },
                new MoneyAttributeMetadata { LogicalName = "xrmv_price", SchemaName = "xrmv_Price", PrecisionSource = 2 },
                new BooleanAttributeMetadata { LogicalName = "xrmv_flag", SchemaName = "xrmv_Flag" },
                new DateTimeAttributeMetadata { LogicalName = "xrmv_due", SchemaName = "xrmv_Due" },
                new PicklistAttributeMetadata
                {
                    LogicalName = "xrmv_kind",
                    SchemaName = "xrmv_Kind",
                    OptionSet = new OptionSetMetadata(new OptionMetadataCollection
                    {
                        new OptionMetadata(SdkSystemAttributes.CreateLabel("One", 1033), 1),
                        new OptionMetadata(SdkSystemAttributes.CreateLabel("Two", 1033), 2),
                        new OptionMetadata(SdkSystemAttributes.CreateLabel("Three", 1033), 3),
                    }) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
                },
                new LookupAttributeMetadata { LogicalName = "xrmv_accountid", SchemaName = "xrmv_AccountId", Targets = ["account"] },
                new LookupAttributeMetadata { LogicalName = "xrmv_userid", SchemaName = "xrmv_UserId", Targets = ["systemuser"] },
                new StringAttributeMetadata { LogicalName = "xrmv_note", SchemaName = "xrmv_Note", MaxLength = 100 },
            ]);
            await store.CreateEntityAsync(entity, new StringAttributeMetadata { LogicalName = "xrmv_name", SchemaName = "xrmv_Name", MaxLength = 200 });
        }

        /// <summary>Sets the audit flags; returns what each answered and what each table reads back.</summary>
        private async Task<string> SetAuditAsync(bool organization, IEnumerable<(string Table, bool On)> tables)
        {
            var id = (Guid)(await ScalarAsync("SELECT organizationid FROM data.organization"))!;
            await Admin.UpdateAsync(new Entity("organization", id) { ["isauditenabled"] = organization });
            var text = new StringBuilder("organization ").Append(organization ? "on" : "off");
            foreach (var (table, on) in tables)
            {
                text.Append(", ").Append(table);
                try
                {
                    await Admin.ExecuteAsync(new UpdateEntityRequest
                    {
                        Entity = new EntityMetadata { LogicalName = table, IsAuditEnabled = new BooleanManagedProperty(on) },
                    });
                }
                catch (Exception ex)
                {
                    text.Append(" refused (").Append(Fault(ex)).Append(')');
                }
                text.Append(' ').Append(Store.GetTable(table)?.IsAuditEnabled?.Value ?? false ? "on" : "off");
            }
            return text.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            if (_organizationAudit is { } organization) await SetAuditAsync(organization, _auditBefore);
            foreach (var scope in _scopes) await scope.DisposeAsync();
            await App.DisposeAsync();
        }

        /// <summary>Names <paramref name="id"/> <paramref name="name"/> in the file (an id named once keeps its first name).</summary>
        public void Name(Guid id, string name) => _known.Add((id, name));

        /// <summary>
        /// An organization service of <paramref name="objectId"/> on a new scope of the host, so that its executor and the workflow hooks
        /// run on the recorded core (the scope lives until the twin is disposed).
        /// </summary>
        public OrganizationService Service(Guid objectId)
        {
            GitCallerScope.BeginRequest();
            var scope = Services.CreateAsyncScope();
            _scopes.Add(scope);
            var sp = scope.ServiceProvider;
            var callers = new CallerResolver(sp.GetRequiredService<IDbConnectionFactory>(), new TestServices.StubUser(objectId),
                sp.GetRequiredService<SecurityCache>());
            return ActivatorUtilities.CreateInstance<OrganizationService>(sp, callers);
        }

        public async Task<object?> ScalarAsync(string sql, Guid? parameter = null)
        {
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn, sql);
            if (parameter is { } id) cmd.Parameters.AddWithValue("@id", id);
            var value = await cmd.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }

        // ---- arrangements --------------------------------------------------------------------------------------------------------

        /// <summary>An account named <paramref name="name"/>, named <paramref name="label"/> in the file.</summary>
        public async Task<Guid> AccountAsync(string name, string label)
        {
            var id = await Admin.CreateAsync(new Entity("account") { ["name"] = name, ["telephone1"] = "555-0100", ["address1_city"] = "Account city" });
            Name(id, label);
            return id;
        }

        /// <summary>An item of <paramref name="kind"/> with a value in each column (no account when <paramref name="account"/> is null).</summary>
        public async Task<Guid> ItemAsync(string name, Guid? account, int kind)
        {
            var item = new Entity(Item)
            {
                ["xrmv_name"] = name, ["xrmv_memo"] = "memo of " + name, ["xrmv_count"] = 3, ["xrmv_amount"] = 12.5m, ["xrmv_ratio"] = 0.75,
                ["xrmv_price"] = new Money(20.25m), ["xrmv_flag"] = false, ["xrmv_due"] = DateTime.Parse(FixedDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                ["xrmv_kind"] = new OptionSetValue(kind),
            };
            if (account is { } a) item["xrmv_accountid"] = new EntityReference("account", a);
            var id = Guid.Empty;
            await ArrangeAsync(async () => id = await Admin.CreateAsync(item));
            return id;
        }

        /// <summary>Runs an arrangement: its calls and dumps are not written.</summary>
        public async Task ArrangeAsync(Func<Task> arrange)
        {
            await arrange();
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        /// <summary>
        /// <c>ContextDumpPlugin</c> steps at stages 20 and 40 of each message on each table (registered by the administrator), dumping
        /// into <c>pb_pipe2log</c>.
        /// </summary>
        public async Task DumpsAsync(params (string Message, string? Table)[] steps)
        {
            if (!_types.TryGetValue("dump", out var type))
                _types["dump"] = type = await PluginTestHelper.RegisterTypeAsync(Admin, _assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
            foreach (var (message, table) in steps)
                foreach (var stage in new[] { 20, 40 })
                    await PluginTestHelper.RegisterStepAsync(Admin, type, message, table, stage, mode: 0, rank: 1, config: DumpConfig);
            lock (_calls) _calls.Clear();
        }

        /// <summary>
        /// Applies <paramref name="yaml"/> as the administrator (a Draft), then, when given, replaces its XAML with
        /// <paramref name="patch"/> of it (a public Update of the Draft); returns its id, named <paramref name="label"/> when given.
        /// </summary>
        public async Task<Guid> DraftAsync(string yaml, Func<string, string>? patch = null, string? label = null)
        {
            ApplyResult result;
            await using (var scope = Services.CreateAsyncScope())
                result = await scope.ServiceProvider.GetRequiredService<WorkflowAuthoring>().ApplyAsync(Caller, yaml, new ApplyOptions(null, false, false), default);
            result.Errors.Should().BeEmpty("the definition compiles: " + string.Join("; ", result.Errors.Select(e => e.Message)));
            if (patch is not null)
            {
                var xaml = (await Admin.RetrieveAsync(S.Table, result.Id, new ColumnSet("xaml"))).GetAttributeValue<string>("xaml");
                await Admin.UpdateAsync(new Entity(S.Table, result.Id) { ["xaml"] = patch(xaml) });
            }
            if (label is not null) Name(result.Id, label);
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
            return result.Id;
        }

        /// <summary>
        /// <see cref="DraftAsync"/>, then <paramref name="prepare"/> of the Draft (a rank, an owner), then activated with a public SetState.
        /// </summary>
        public async Task<Guid> ActivateAsync(string yaml, string? label = null, Func<string, string>? patch = null, Func<Guid, Task>? prepare = null)
        {
            var id = await DraftAsync(yaml, patch, label);
            if (prepare is not null) await ArrangeAsync(() => prepare(id));
            await ArrangeAsync(() => WorkflowTestHelper.SetStateAsync(Admin, id, S.ActivatedState, S.ActivatedStatus));
            return id;
        }

        /// <summary>A <c>ContextDumpPlugin</c> step of <paramref name="rank"/> at <paramref name="stage"/> of the message on the table.</summary>
        public Task<Guid> DumpAsync(string message, string? table, int stage, int rank) =>
            PluginStepAsync("Xrmd.TestPlugins.ContextDumpPlugin", message, table, stage, DumpConfig, rank);

        /// <summary>A step of the test plug-in <paramref name="type"/> (registered by the administrator).</summary>
        public async Task<Guid> PluginStepAsync(string type, string message, string? table, int stage, string config, int rank = 1)
        {
            if (!_types.TryGetValue(type, out var typeId))
                _types[type] = typeId = await PluginTestHelper.RegisterTypeAsync(Admin, _assembly, type);
            var id = await PluginTestHelper.RegisterStepAsync(Admin, typeId, message, table, stage, mode: 0, rank: rank, config: config);
            lock (_calls) _calls.Clear();
            return id;
        }

        /// <summary>Deletes a plug-in step.</summary>
        public Task UnregisterAsync(Guid step) => ArrangeAsync(() => Admin.DeleteAsync("sdkmessageprocessingstep", step));

        /// <summary>A Web API request as the administrator: the status, the <c>OData-EntityId</c> and the body of the answer.</summary>
        public async Task<string> SendAsync(HttpMethod method, string path, JsonObject body)
        {
            using var client = App.CreateClient();
            using var request = new HttpRequestMessage(method, Api + path)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(Fx.AdminObjectId, Fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var text = new StringBuilder("status ").Append((int)response.StatusCode);
            if (response.Headers.TryGetValues("OData-EntityId", out var ids)) text.Append(", OData-EntityId ").Append(string.Join(",", ids));
            var content = await response.Content.ReadAsStringAsync();
            if (content.Length > 0) text.Append("\n  body: ").Append(OneLine(content));
            return text.ToString();
        }

        /// <summary>Deactivates the definition with a public SetState.</summary>
        public Task DeactivateAsync(Guid id) => ArrangeAsync(() => WorkflowTestHelper.SetStateAsync(Admin, id, S.DraftState, S.DraftStatus));

        // ---- scenarios -----------------------------------------------------------------------------------------------------------

        /// <summary>The rows of each watched table with their version, before and after a scenario.</summary>
        private async Task<Dictionary<string, Dictionary<Guid, string>>> SnapshotAsync()
        {
            var ids = new Dictionary<string, Dictionary<Guid, string>>();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            foreach (var table in Watched)
            {
                var key = Store.GetEntity(table)!.PrimaryIdAttribute;
                await using var cmd = TestSql.Command(conn, $"SELECT {key}, versionnumber FROM data.{table}");
                await using var rd = await cmd.ExecuteReaderAsync();
                var set = ids[table] = [];
                while (await rd.ReadAsync()) set[rd.GetGuid(0)] = rd.GetValue(1) is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(rd.GetValue(1), CultureInfo.InvariantCulture)!;
            }
            return ids;
        }

        /// <summary>
        /// A run of the engine itself on <paramref name="primary"/>, in a transaction of the caller (committed, or rolled back on a
        /// fault), as a real-time run at stage 40 of an Update: the definition is the stored Draft <paramref name="workflow"/>. Writes the
        /// outcome or the fault and the run's variables.
        /// </summary>
        public async Task EngineCaseAsync(string title, Guid workflow, Guid primary)
        {
            WorkflowRow row;
            await using (var conn = await TestProvider.OpenAsync(ConnectionString))
            await using (var scope = Services.CreateAsyncScope())
                row = (await scope.ServiceProvider.GetRequiredService<WorkflowStore>().GetAsync(new DataSession(conn, null), workflow, default))!;
            var definition = XamlWorkflowParser.Parse(row.Xaml!, row.Category);
            await CaseAsync(title, [(Item, primary)], async () =>
            {
                await using var scope = Services.CreateAsyncScope();
                var sp = scope.ServiceProvider;
                var engine = ActivatorUtilities.CreateInstance<WorkflowEngine>(sp);
                await using var conn = await sp.GetRequiredService<IDbConnectionFactory>().OpenAsync();
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                var run = NewRun(row, Item, primary, Caller, new InvocationContext(Caller, Caller.UserId, 1, null, session, Guid.NewGuid()), 40, "Update");
                var text = new StringBuilder();
                try
                {
                    var outcome = await engine.RunAsync(definition, run, default);
                    await tx.CommitAsync();
                    session.Committed();
                    text.Append("outcome: ").Append(OutcomeText(outcome));
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    await tx.RollbackAsync();
                    session.RolledBack();
                    text.Append("fault: ").Append(Fault(ex));
                }
                text.Append("\nvariables:");
                foreach (var (name, value) in run.Variables.OrderBy(v => v.Key, StringComparer.Ordinal))
                    text.Append("\n  ").Append(name).Append(": ").Append(Value(value));
                return text.ToString();
            });
        }

        /// <summary>
        /// A <see cref="WorkflowRun"/> built by reflection: its <see cref="WorkflowRun.Primary"/> as the property's type (an SDK or a model
        /// reference).
        /// </summary>
        public static WorkflowRun NewRun(WorkflowRow row, string table, Guid primary, Caller caller, InvocationContext invocation, int stage,
            string? message)
        {
            var run = (WorkflowRun)Activator.CreateInstance(typeof(WorkflowRun))!;
            void Set(string name, object? value) => typeof(WorkflowRun).GetProperty(name)!.SetValue(run, value);
            Set(nameof(WorkflowRun.Workflow), row);
            Set(nameof(WorkflowRun.Primary), Reference(typeof(WorkflowRun).GetProperty(nameof(WorkflowRun.Primary))!.PropertyType, table, primary));
            Set(nameof(WorkflowRun.Caller), caller);
            Set(nameof(WorkflowRun.Invocation), invocation);
            Set(nameof(WorkflowRun.Stage), stage);
            Set(nameof(WorkflowRun.MessageName), message);
            return run;
        }

        /// <summary>A reference of <paramref name="type"/> (<see cref="EntityReference"/> or <see cref="RecordReference"/>).</summary>
        public static object Reference(Type type, string table, Guid id) =>
            type == typeof(EntityReference) ? new EntityReference(table, id) : new RecordReference { LogicalName = table, Id = id };

        /// <summary>
        /// The worker run until no job is ready (at most 50): the jobs it ran, then the rows of <paramref name="primary"/> and of the new
        /// rows, with the jobs' rows among them.
        /// </summary>
        public Task WorkerCaseAsync(string title, params Guid[] primaries) => CaseAsync(title, [.. primaries.Select(p => (Item, p))], async () =>
        {
            var worker = new AsyncOperationWorker(Services, Services.GetRequiredService<AsyncOperationQueue>(),
                Options.Create(new PipelineOptions
                {
                    AsyncPollInterval = TimeSpan.FromMilliseconds(100), AsyncRetryDelay = TimeSpan.FromMilliseconds(100), AsyncMaxRetries = 1,
                }));
            var ran = 0;
            while (ran < 50 && await worker.RunOnceAsync(default)) ran++;
            return "worker ran " + ran.ToString(CultureInfo.InvariantCulture) + " job(s)";
        });

        /// <summary>A public call: its answer or its fault.</summary>
        public Task CallCaseAsync(string title, (string Table, Guid Id)[] rows, Func<Task<string>> call) => CaseAsync(title, rows, async () =>
        {
            try
            {
                return "answer: " + await call();
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
            {
                return "fault: " + Fault(ex);
            }
        });

        /// <summary>
        /// One scenario: its core calls (but the dumps' own writes), the dumps of its plug-in steps in the order they ran, its text, then
        /// the rows of <paramref name="rows"/> and the new rows of the watched tables read back, each with its new audit rows.
        /// </summary>
        public async Task CaseAsync(string title, (string Table, Guid Id)[] rows, Func<Task<string>> call)
        {
            var before = await SnapshotAsync();
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
            var answer = await call();
            List<string> calls;
            lock (_calls)
            {
                calls = [.. _calls.Where(c => !string.Join("\n", c.Split('\n').Take(2)).Contains(DumpLog, StringComparison.Ordinal))];
                _calls.Clear();
            }
            var dumps = await TakeDumpsAsync();
            calls = await OrderedAsync(calls);

            _file.Append("=== ").Append(title).Append(" ===\n");
            if (calls.Count > 0)
            {
                _file.Append("calls:\n");
                foreach (var c in calls)
                    foreach (var line in c.Split('\n'))
                    {
                        var m = LongLine.Match(line);
                        _file.Append("  ").Append(m.Success ? m.Groups[1].Value + Later(m.Groups[2].Value) : line).Append('\n');
                    }
            }
            foreach (var (name, data) in dumps) _file.Append("--- dump ").Append(name).Append(" ---\n").Append(data).Append('\n');
            _file.Append(answer).Append('\n');

            var after = await SnapshotAsync();
            foreach (var (table, id) in rows) await RowAsync(table, id);
            foreach (var table in Watched)
            {
                var changed = new List<(string Text, Guid Id)>();
                foreach (var (id, version) in after[table])
                    if ((!before[table].TryGetValue(id, out var was) || was != version) && !rows.Any(r => r.Id == id))
                        changed.Add((Mask(await RowTextAsync(table, id)), id));
                foreach (var id in Untied(changed, "changed rows of " + table)) await RowAsync(table, id);
                foreach (var id in Untied(before[table].Keys.Where(id => !after[table].ContainsKey(id)).Select(id => (KnownName(id), id)),
                             "deleted rows of " + table))
                    _file.Append(table).Append(' ').Append(id.ToString("D")).Append(": deleted\n");
            }
            if (ShowWaits) await WaitsAsync();
        }

        /// <summary>
        /// <paramref name="calls"/> with each series of reads of whole <c>workflow</c> rows (the definitions loaded for the run, in an
        /// order the database chooses) ordered by the row's name and type.
        /// </summary>
        private async Task<List<string>> OrderedAsync(List<string> calls)
        {
            var ordered = new List<string>();
            for (var i = 0; i < calls.Count;)
            {
                if (!WorkflowRead.IsMatch(calls[i]))
                {
                    ordered.Add(calls[i++]);
                    continue;
                }
                var series = new List<(string Key, string Call)>();
                for (; i < calls.Count && WorkflowRead.Match(calls[i]) is { Success: true } m; i++)
                {
                    var id = Guid.Parse(m.Groups[1].Value);
                    await using var conn = await TestProvider.OpenAsync(ConnectionString);
                    await using var cmd = TestSql.Command(conn, $"SELECT name, type FROM data.{S.Table} WHERE workflowid = @id");
                    cmd.Parameters.AddWithValue("@id", id);
                    await using var rd = await cmd.ExecuteReaderAsync();
                    series.Add((await rd.ReadAsync()
                        ? rd.GetString(0) + "|" + Convert.ToInt32(rd.GetValue(1), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
                        : "~" + KnownName(id), calls[i]));
                }
                ordered.AddRange(Untied(series, "reads of workflow rows"));
            }
            return ordered;
        }

        /// <summary>The name a deleted row is ordered by: its known name, else its id masked.</summary>
        private string KnownName(Guid id) => _known.FirstOrDefault(k => k.Id == id).Name ?? "?";

        /// <summary>The <c>meta.workflow_wait</c> rows, ordered by their text with ids and dates masked.</summary>
        private async Task WaitsAsync()
        {
            var rows = new List<string>();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn, "SELECT asyncoperationid, entity, objectid, wake_at, seen_version FROM meta.workflow_wait");
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                rows.Add("  job " + rd.GetGuid(0).ToString("D") + " on " + rd.GetString(1) + " " + rd.GetGuid(2).ToString("D") + " wake at "
                         + CoreCallRecorder.Value(DateTime.SpecifyKind(rd.GetDateTime(3), DateTimeKind.Utc)) + " seen version "
                         + (rd.IsDBNull(4) ? "null" : "{version}") + "\n");
            _file.Append("workflow_wait rows: ").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var row in rows.OrderBy(Mask, StringComparer.Ordinal)) _file.Append(row);
        }

        /// <summary>The dumps written since the last call, in the order they were written (their <c>Seq</c>), removed.</summary>
        private async Task<List<(string Name, string Data)>> TakeDumpsAsync()
        {
            var rows = new List<(string Name, string Data, int Seq)>();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                {
                    var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n");
                    var eol = data.IndexOf('\n');
                    rows.Add((rd.GetString(0), data[(eol + 1)..], int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture)));
                }
            await using (var cmd = TestSql.Command(conn, $"DELETE FROM data.{DumpLog}")) await cmd.ExecuteNonQueryAsync();
            return [.. rows.OrderBy(r => r.Seq).Select(r => (r.Name, r.Data))];
        }

        /// <summary>The row read back with the core's <c>RetrieveImageAsync</c> (not recorded), its columns by name.</summary>
        private async Task<string> RowTextAsync(string table, Guid id)
        {
            await using var scope = Services.CreateAsyncScope();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            var record = await scope.ServiceProvider.GetRequiredService<CoreOperations>()
                .RetrieveImageAsync(new RecordReference { LogicalName = table, Id = id }, null, new DataSession(conn, null), default);
            var text = new StringBuilder(table).Append(' ').Append(id.ToString("D"));
            if (record is null) return text.Append(": none\n").ToString();
            text.Append(":\n");
            foreach (var (name, value) in record.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
                text.Append("  ").Append(name).Append(": ")
                    .Append(value is string s && s.Length >= 200 && name != "data" ? "String " + Later(s) : CoreCallRecorder.Value(value)).Append('\n');
            return text.ToString();
        }

        private async Task RowAsync(string table, Guid id)
        {
            _file.Append(await RowTextAsync(table, id));
            await AuditAsync(id);
        }

        /// <summary><paramref name="text"/> with every id masked and every date masked: a key that orders rows the same way on every run.</summary>
        private static string Mask(string text) => DatePattern.Replace(GuidPattern.Replace(text, "?"), "{date}");

        /// <summary>
        /// The audit rows on <paramref name="id"/> not shown yet, ordered in C# by action, operation and their change data with ids and
        /// dates masked (not by their time, which two rows of one transaction can share): action, operation, table, users, the changed
        /// columns and the change data (its long strings hashed).
        /// </summary>
        private async Task AuditAsync(Guid id)
        {
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn,
                "SELECT auditid, action, operation, objecttypecode, userid, callinguserid, createdon, attributemask, changedata FROM data.audit " +
                "WHERE objectid = @id");
            cmd.Parameters.AddWithValue("@id", id);
            await using var rd = await cmd.ExecuteReaderAsync();
            string Int(int i) => rd.IsDBNull(i) ? "null" : Convert.ToInt32(rd.GetValue(i), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            string Text(int i) => rd.IsDBNull(i) ? "null" : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!;
            var rows = new List<(string Key, string Text)>();
            while (await rd.ReadAsync())
            {
                if (!_audits.Add(rd.GetGuid(0))) continue;
                var changeData = rd.IsDBNull(8) ? "null" : OneLine(rd.GetString(8));
                var text = new StringBuilder()
                    .Append("  action ").Append(Int(1)).Append(" operation ").Append(Int(2)).Append(" objecttypecode ").Append(Text(3))
                    .Append(" userid ").Append(Text(4)).Append(" callinguserid ").Append(Text(5)).Append(" createdon ")
                    .Append(rd.IsDBNull(6) ? "null" : "{date}").Append('\n')
                    .Append("    attributemask: ").Append(Text(7)).Append('\n')
                    .Append("    changedata: ").Append(changeData).Append('\n').ToString();
                rows.Add((Int(1).PadLeft(4) + Int(2).PadLeft(4) + Mask(Text(7)) + Mask(text), text));
            }
            if (rows.Count == 0) return;
            _file.Append("audit on ").Append(id.ToString("D")).Append(":\n");
            foreach (var row in Untied(rows, "audit rows")) _file.Append(row);
        }

        /// <summary>
        /// The items ordered by their key; fails when two different items share a key, whose order would be the database's (a future tie
        /// is reported here instead of renumbering the ids of a twin file).
        /// </summary>
        private static IEnumerable<T> Untied<T>(IEnumerable<(string Key, T Item)> items, string what)
        {
            var list = items.ToList();
            if (list.GroupBy(i => i.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Select(i => i.Item).Distinct().Count() > 1) is { } tie)
                throw new Xunit.Sdk.XunitException($"Two {what} share the order key '{tie.Key}', so their order would be the database's.");
            return list.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => i.Item);
        }

        /// <summary>A long text, hashed by <see cref="Normalized"/> once its ids and dates are normalised.</summary>
        public static string Later(string text) => "\u0001" + text.Replace("\u0001", "").Replace("\u0002", "") + "\u0002";

        /// <summary>
        /// The file with the known ids named, the others numbered <c>{id1}</c>... and identity tokens numbered <c>@1</c>... in first-seen
        /// order, dates from 2020 to 2099 masked (the fixed dates the scenarios write, before 2020 or from 2100, are kept), versions masked, long texts hashed.
        /// </summary>
        public string Normalized() => NormalizedText(_file.ToString(), _known);

        /// <summary><see cref="Normalized"/> of <paramref name="file"/> with the ids of <paramref name="known"/> named.</summary>
        public static string NormalizedText(string file, IEnumerable<(Guid Id, string Name)> known)
        {
            var ids = new Dictionary<Guid, string>();
            foreach (var (id, name) in known) ids.TryAdd(id, name);
            var numbered = 0;
            var tokens = new Dictionary<string, string>();
            var text = TokenPattern.Replace(file, m =>
            {
                if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
                return n;
            });
            text = GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                if (id == Guid.Empty) return "{empty}";
                if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id" + (++numbered).ToString(CultureInfo.InvariantCulture) + "}";
                return n;
            });
            text = DatePattern.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 2020 and < 2100 ? "{date}" : m.Value);
            text = VersionPattern.Replace(text, m => m.Groups[1].Value + "{version}");
            return Pending.Replace(text, m => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups[1].Value)))} ({m.Groups[1].Value.Length} chars)");
        }
    }

    // ==== the activity host's twin file =============================================================================================

    /// <summary>
    /// The organization of <see cref="Activities_are_todays"/>: the published host with the workflow SDK (its own process and database),
    /// with <c>pb_pipe2log</c>, the <c>ContextDumpPlugin</c> steps at stages 20 and 40 of the create of a task and the plug-in trace
    /// setting All, and the text of the twin file. Everything is read back through the host's Web API, but the dumps (read from their
    /// table and deleted).
    /// </summary>
    private sealed class ActivityTwin(CustomActivityHost host, XrmdFixture fx, string run)
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");

        /// <summary>The tables read back after each scenario: entity set, primary key, columns.</summary>
        private static readonly (string Set, string Key, string Columns)[] Read =
        [
            ("accounts", "accountid", "name"),
            ("tasks", "activityid", "subject,description,_regardingobjectid_value,_ownerid_value,_createdby_value,statecode,statuscode"),
            ("annotations", "annotationid", "subject,notetext,_objectid_value,objecttypecode,_createdby_value"),
            ("asyncoperations", "asyncoperationid",
                "name,operationtype,statecode,statuscode,message,friendlymessage,errorcode,data,depth,messagename,primaryentitytype,retrycount,regardingobjectid,_ownerid_value,_workflowactivationid_value"),
            ("plugintracelogs", "plugintracelogid", "typename,operationtype,messagename,primaryentity,depth,mode,exceptiondetails,messageblock"),
        ];

        private readonly StringBuilder _file = new();
        private readonly List<(Guid Id, string Name)> _known = [];
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };

        public void Name(Guid id, string name) => _known.Add((id, name));

        public async Task StartAsync()
        {
            var me = JsonNode.Parse((await SendAsync(HttpMethod.Get, "WhoAmI", null)).Body)!;
            Name(Guid.Parse(me["UserId"]!.GetValue<string>()), "{user}");
            Name(Guid.Parse(me["BusinessUnitId"]!.GetValue<string>()), "{businessunit}");
            var organization = Guid.Parse(me["OrganizationId"]!.GetValue<string>());
            Name(organization, "{organization}");
            Name(fx.AdminObjectId, "{useraad}");

            await CheckedAsync(HttpMethod.Post, "EntityDefinitions", JsonNode.Parse($$"""
                {
                  "@odata.type": "Microsoft.Dynamics.CRM.EntityMetadata", "LogicalName": "{{DumpLog}}", "SchemaName": "pb_Pipe2Log",
                  "DisplayName": {{Label("Dumps")}}, "DisplayCollectionName": {{Label("Dumps")}}, "OwnershipType": "UserOwned",
                  "Attributes": [
                    { "@odata.type": "Microsoft.Dynamics.CRM.StringAttributeMetadata", "LogicalName": "pb_name", "SchemaName": "pb_Name",
                      "DisplayName": {{Label("Name")}}, "MaxLength": 200, "IsPrimaryName": true },
                    { "@odata.type": "Microsoft.Dynamics.CRM.MemoAttributeMetadata", "LogicalName": "pb_data", "SchemaName": "pb_Data",
                      "DisplayName": {{Label("Data")}}, "MaxLength": 100000 }
                  ]
                }
                """)!.AsObject());
            await CheckedAsync(HttpMethod.Patch, $"organizations({organization})", new JsonObject { ["plugintracelogsetting"] = 2 });

            var assembly = await CreateAsync("pluginassemblies", new JsonObject
            {
                ["name"] = "Xrmd.TestPlugins", ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes), ["sourcetype"] = 0, ["isolationmode"] = 2,
            });
            var type = await CreateAsync("plugintypes", new JsonObject
            {
                ["typename"] = "Xrmd.TestPlugins.ContextDumpPlugin", ["name"] = "Xrmd.TestPlugins.ContextDumpPlugin",
                ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assembly})",
            });
            foreach (var stage in new[] { 20, 40 })
                await CreateAsync("sdkmessageprocessingsteps", new JsonObject
                {
                    ["name"] = "Create:task:" + stage.ToString(CultureInfo.InvariantCulture), ["stage"] = stage, ["mode"] = 0, ["rank"] = 1,
                    ["configuration"] = DumpConfig,
                    ["sdkmessageid@odata.bind"] = $"/sdkmessages({SdkMessageCatalog.MessageId("Create")})",
                    ["sdkmessagefilterid@odata.bind"] = $"/sdkmessagefilters({SdkMessageCatalog.FilterId("Create", "task")})",
                    ["plugintypeid@odata.bind"] = $"/plugintypes({type})",
                    ["eventhandler_plugintype@odata.bind"] = $"/plugintypes({type})",
                });
        }

        private static string Label(string text) => $$"""{ "LocalizedLabels": [ { "Label": "{{text}}", "LanguageCode": 1033 } ] }""";

        /// <summary>A Web API request to the host as the administrator: the status, the body and the <c>OData-EntityId</c>.</summary>
        public async Task<(HttpStatusCode Status, string Body, string? Location)> SendAsync(HttpMethod method, string path, JsonObject? body)
        {
            using var message = new HttpRequestMessage(method, host.Url + "api/data/v9.2/" + path);
            if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            message.Headers.Add("Prefer", "odata.include-annotations=\"*\"");
            using var response = await _http.SendAsync(message);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(),
                response.Headers.TryGetValues("OData-EntityId", out var location) ? location.Single() : null);
        }

        private async Task<string?> CheckedAsync(HttpMethod method, string path, JsonObject? body)
        {
            var (status, text, location) = await SendAsync(method, path, body);
            ((int)status).Should().BeInRange(200, 299, $"{method} {path} answers {text}");
            return location;
        }

        private async Task<Guid> CreateAsync(string set, JsonObject body)
        {
            var location = await CheckedAsync(HttpMethod.Post, set, body);
            return Guid.Parse(location![(location!.LastIndexOf('(') + 1)..^1]);
        }

        /// <summary>The answer of a request: its status and the id it created, or its status, error code and message.</summary>
        public static string Answer((HttpStatusCode Status, string Body, string? Location) answer)
        {
            var status = ((int)answer.Status).ToString(CultureInfo.InvariantCulture);
            if ((int)answer.Status is >= 200 and < 300)
                return "answer: " + status + (answer.Location is { } l ? " " + l[(l.LastIndexOf('(') + 1)..^1] : "");
            var error = JsonNode.Parse(answer.Body)?["error"];
            return "fault: " + status + " " + error?["code"]?.GetValue<string>() + " " + OneLine(error?["message"]?.GetValue<string>() ?? answer.Body);
        }

        /// <summary>Creates an account named <paramref name="name"/> through the Web API: the answer.</summary>
        public async Task<string> CreateAccountAsync(string name) =>
            Answer(await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["name"] = name }));

        /// <summary>
        /// One scenario: the dumps of its plug-in steps in the order they ran, its answer, then (once every new job has ended, for a
        /// background run) the new rows of the tables read back, ordered by their text with ids and dates masked.
        /// </summary>
        public async Task CaseAsync(string title, Func<Task<string>> call, bool background)
        {
            var before = await IdsAsync();
            await TakeDumpsAsync();
            var answer = await call();
            if (background) await EndedAsync(before);
            var dumps = await TakeDumpsAsync();

            _file.Append("=== ").Append(title).Append(" ===\n");
            foreach (var (name, data) in dumps) _file.Append("--- dump ").Append(name).Append(" ---\n").Append(data).Append('\n');
            _file.Append(answer).Append('\n');
            var after = await IdsAsync();
            foreach (var (set, key, columns) in Read)
            {
                var rows = new List<string>();
                foreach (var id in after[set].Where(id => !before[set].Contains(id))) rows.Add(await RowTextAsync(set, key, columns, id));
                foreach (var row in rows.OrderBy(r => DatePattern.Replace(GuidPattern.Replace(r, "?"), "{date}"), StringComparer.Ordinal)) _file.Append(row);
            }
        }

        /// <summary>The ids of the rows of each read table.</summary>
        private async Task<Dictionary<string, HashSet<Guid>>> IdsAsync()
        {
            var ids = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
            foreach (var (set, key, _) in Read)
            {
                var (status, body, _) = await SendAsync(HttpMethod.Get, $"{set}?$select={key}", null);
                status.Should().Be(HttpStatusCode.OK, body);
                ids[set] = [.. JsonNode.Parse(body)!["value"]!.AsArray().Select(r => Guid.Parse(r![key]!.GetValue<string>()))];
            }
            return ids;
        }

        /// <summary>Waits (60 s at most) until every job created since <paramref name="before"/> has ended (state 3).</summary>
        private async Task EndedAsync(Dictionary<string, HashSet<Guid>> before)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (true)
            {
                var (status, body, _) = await SendAsync(HttpMethod.Get, "asyncoperations?$select=asyncoperationid,statecode", null);
                status.Should().Be(HttpStatusCode.OK, body);
                var jobs = JsonNode.Parse(body)!["value"]!.AsArray()
                    .Where(r => !before["asyncoperations"].Contains(Guid.Parse(r!["asyncoperationid"]!.GetValue<string>()))).ToList();
                if (jobs.Count > 0 && jobs.All(j => j!["statecode"]!.GetValue<int>() == 3)) return;
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("The jobs did not end:\n" + body + "\n" + host.Output);
                await Task.Delay(500);
            }
        }

        /// <summary>A row read back through the Web API: its columns in the order of <paramref name="columns"/>.</summary>
        private async Task<string> RowTextAsync(string set, string key, string columns, Guid id)
        {
            var (status, body, _) = await SendAsync(HttpMethod.Get, $"{set}({id})?$select={columns}", null);
            status.Should().Be(HttpStatusCode.OK, body);
            var json = JsonNode.Parse(body)!.AsObject();
            var text = new StringBuilder(set).Append(' ').Append(id.ToString("D")).Append(":\n");
            foreach (var column in columns.Split(','))
            {
                var node = json[column];
                if (column.StartsWith('_') && column.EndsWith("_value", StringComparison.Ordinal))
                {
                    text.Append("  ").Append(column[1..^"_value".Length]).Append(": ")
                        .Append(node is null ? "null" : json[column + "@Microsoft.Dynamics.CRM.lookuplogicalname"]?.GetValue<string>() + " " + node.GetValue<string>())
                        .Append('\n');
                    continue;
                }
                var value = node is null ? "null" : node.ToJsonString();
                if (column == "exceptiondetails" && node is not null)
                {
                    var details = node.GetValue<string>().Replace("\r\n", "\n");
                    value = "(first line) " + JsonValue.Create(details.Split('\n')[0])!.ToJsonString();
                }
                text.Append("  ").Append(column).Append(": ").Append(value).Append('\n');
            }
            return text.ToString();
        }

        /// <summary>The dumps written since the last call, in the order they were written (their <c>Seq</c>), removed.</summary>
        private async Task<List<(string Name, string Data)>> TakeDumpsAsync()
        {
            var rows = new List<(string Name, string Data, int Seq)>();
            await using var conn = await TestProvider.OpenAsync(host.ConnectionString);
            await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                {
                    var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n");
                    var eol = data.IndexOf('\n');
                    rows.Add((rd.GetString(0), data[(eol + 1)..], int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture)));
                }
            await using (var cmd = TestSql.Command(conn, $"DELETE FROM data.{DumpLog}")) await cmd.ExecuteNonQueryAsync();
            return [.. rows.OrderBy(r => r.Seq).Select(r => (r.Name, r.Data))];
        }

        /// <summary>
        /// In an organization on the xrmverse SDK (its own database): the import of a solution with an activated real-time definition
        /// holding a custom activity step (on the create of an account), the definition read back, a create of an account, the
        /// definition's deactivation and activation (each read back), and a create of an account again.
        /// </summary>
        public async Task SdkFreeAsync(string xaml)
        {
            await using var app = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none"));
            using var client = app.CreateClient();
            var token = DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString());
            async Task<(HttpStatusCode Status, string Body, string? Location)> Send(HttpMethod method, string path, JsonObject? body)
            {
                using var message = new HttpRequestMessage(method, "api/data/v9.2/" + path);
                if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(message);
                return (response.StatusCode, await response.Content.ReadAsStringAsync(),
                    response.Headers.TryGetValues("OData-EntityId", out var location) ? location.Single() : null);
            }
            async Task Definition(Guid id)
            {
                var (status, body, _) = await Send(HttpMethod.Get, $"workflows({id})?$select=name,statecode,statuscode,mode,category,{S.UnsupportedStepsColumn}", null);
                if (status != HttpStatusCode.OK) { _file.Append("workflow: ").Append(Answer((status, body, null))).Append('\n'); return; }
                var json = JsonNode.Parse(body)!.AsObject();
                _file.Append("workflow ").Append(id.ToString("D")).Append(":\n");
                foreach (var column in new[] { "name", "statecode", "statuscode", "mode", "category", S.UnsupportedStepsColumn })
                    _file.Append("  ").Append(column).Append(": ").Append(json[column]?.ToJsonString() ?? "null").Append('\n');
            }

            var process = new TestProcess("Sdk free " + run, "custom-activity", Mode: 1, CreateStage: 40);
            Name(process.Id, "{workflow Sdk free}");
            var zip = WorkflowSolutionBuilder.Build("xw_actsdkfree_" + run, false,
                entries => entries[process.FilePath] = Encoding.UTF8.GetBytes(xaml), process);
            _file.Append("=== an organization on the xrmverse SDK: the import of a definition with a custom activity step ===\n");
            _file.Append(Answer(await Send(HttpMethod.Post, "ImportSolution", new JsonObject
            {
                ["CustomizationFile"] = Convert.ToBase64String(zip), ["ImportJobId"] = Guid.NewGuid().ToString(),
                ["OverwriteUnmanagedCustomizations"] = false, ["PublishWorkflows"] = false,
            }))).Append('\n');
            await Definition(process.Id);
            _file.Append("=== an organization on the xrmverse SDK: a create of an account, which the definition runs on ===\n");
            _file.Append(Answer(await Send(HttpMethod.Post, "accounts", new JsonObject { ["name"] = "Sdk free " + run }))).Append('\n');
            _file.Append("=== an organization on the xrmverse SDK: its deactivation ===\n");
            _file.Append(Answer(await Send(HttpMethod.Patch, $"workflows({process.Id})", new JsonObject { ["statecode"] = 0, ["statuscode"] = 1 }))).Append('\n');
            await Definition(process.Id);
            _file.Append("=== an organization on the xrmverse SDK: its activation ===\n");
            _file.Append(Answer(await Send(HttpMethod.Patch, $"workflows({process.Id})", new JsonObject { ["statecode"] = 1, ["statuscode"] = 2 }))).Append('\n');
            await Definition(process.Id);
            _file.Append("=== an organization on the xrmverse SDK: a create of an account after the activation ===\n");
            _file.Append(Answer(await Send(HttpMethod.Post, "accounts", new JsonObject { ["name"] = "Sdk free again " + run }))).Append('\n');
        }

        /// <summary>The file with the run's suffix named and normalised as the other files are.</summary>
        public string Normalized() => Twin.NormalizedText(_file.ToString().Replace(run, "{run}", StringComparison.Ordinal), _known);
    }

    /// <summary>The XAML of the definitions of <see cref="Activities_are_todays"/>, as <see cref="CustomWorkflowActivityTests"/> writes them.</summary>
    private static class ActivityXaml
    {
        private const string Header = """
            <Activity x:Class="XrmWorkflowTest" xmlns="http://schemas.microsoft.com/netfx/2009/xaml/activities" xmlns:mxs="clr-namespace:Microsoft.Xrm.Sdk;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mxswa="clr-namespace:Microsoft.Xrm.Sdk.Workflow.Activities;assembly=Microsoft.Xrm.Sdk.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:s="clr-namespace:System;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:xta="clr-namespace:Xrmd.TestWorkflowActivities;assembly=Xrmd.TestWorkflowActivities, Version=1.0.0.0, Culture=neutral, PublicKeyToken=a15f04ad73430aaf" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <mxswa:Workflow>
            """;

        private const string Footer = """
              </mxswa:Workflow>
            </Activity>
            """;

        private static string Literal(string variable, string type, string text, string targetType) => $"""
                  <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateExpression, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="EvaluateExpression">
                    <mxswa:ActivityReference.Arguments>
                      <InArgument x:TypeArguments="x:String" x:Key="ExpressionOperator">CreateCrmType</InArgument>
                      <InArgument x:TypeArguments="s:Object[]" x:Key="Parameters">[New Object() {"{"} Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.{type}, "{text}", "{type}" {"}"}]</InArgument>
                      <InArgument x:TypeArguments="s:Type" x:Key="TargetType">
                        <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="{targetType}" />
                      </InArgument>
                      <OutArgument x:TypeArguments="x:Object" x:Key="Result">[{variable}]</OutArgument>
                    </mxswa:ActivityReference.Arguments>
                  </mxswa:ActivityReference>
            """;

        private static string Text(string variable, string text) => Literal(variable, "String", text, "x:String");

        private static string TargetType(string element, string type) => $"""
                    <mxswa:{element}.TargetType>
                      <InArgument x:TypeArguments="s:Type">
                        <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="{type}" />
                      </InArgument>
                    </mxswa:{element}.TargetType>
            """;

        /// <summary><c>CreateTaskActivity</c> (Subject "Follow up {run}", Account the primary record), then a note on its output <c>TaskId</c>.</summary>
        public static string CreateTaskThenNote(string run, bool withSubject = true) => Header + $"""
                <Sequence DisplayName="CustomActivityStep1: create a task">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_1" />
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_2" />
                  </Sequence.Variables>
            {Text("CustomActivityStep1_1", "Follow up " + run)}
                  <mxswa:GetEntityProperty Attribute="accountid" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityName="account" Value="[CustomActivityStep1_2]">
            {TargetType("GetEntityProperty", "mxs:EntityReference")}
                  </mxswa:GetEntityProperty>
                  <xta:CreateTaskActivity DisplayName="CustomActivityStep1" {(withSubject ? "Subject=\"[CustomActivityStep1_1]\" " : "")}Account="[CustomActivityStep1_2]">
                    <xta:CreateTaskActivity.TaskId>
                      <OutArgument x:TypeArguments="mxs:EntityReference">[CustomActivityStep1_TaskId]</OutArgument>
                    </xta:CreateTaskActivity.TaskId>
                  </xta:CreateTaskActivity>
                </Sequence>
                <Sequence DisplayName="CreateStep2: note on the task">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_1" />
                  </Sequence.Variables>
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" Value="[New Entity(&quot;annotation&quot;)]" />
            {Text("CreateStep2_1", "Note " + run)}
                  <mxswa:SetEntityProperty Attribute="subject" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CreateStep2_1]">
            {TargetType("SetEntityProperty", "x:String")}
                  </mxswa:SetEntityProperty>
                  <mxswa:SetEntityProperty Attribute="objectid" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CustomActivityStep1_TaskId]">
            {TargetType("SetEntityProperty", "mxs:EntityReference")}
                  </mxswa:SetEntityProperty>
                  <mxswa:CreateEntity EntityId="{"{x:Null}"}" DisplayName="CreateStep2" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" />
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter&quot;)]" Value="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" />
                </Sequence>
            """ + Footer;

        /// <summary><c>ThrowActivity</c> with <paramref name="kind"/> and <paramref name="message"/>, then a note on the primary record.</summary>
        public static string ThrowThenNote(string run, string kind, string message) => ActivityThenNote(run, """
                  <xta:ThrowActivity DisplayName="CustomActivityStep1" Kind="[CustomActivityStep1_1]" Message="[CustomActivityStep1_2]" />
            """, Text("CustomActivityStep1_1", kind) + Text("CustomActivityStep1_2", message));

        /// <summary><c>SleepActivity</c> for <paramref name="seconds"/> (a whole number literal), then a note on the primary record.</summary>
        public static string SleepThenNote(string run, string seconds) => ActivityThenNote(run, """
                  <xta:SleepActivity DisplayName="CustomActivityStep1" Seconds="[CustomActivityStep1_1]" />
            """, Literal("CustomActivityStep1_1", "Integer", seconds, "x:Int32"));

        /// <summary><paramref name="activity"/> after <paramref name="values"/>, then a note "After {run}" on the primary record.</summary>
        private static string ActivityThenNote(string run, string activity, string values) => Header + $"""
                <Sequence DisplayName="CustomActivityStep1: the activity">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_1" />
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_2" />
                  </Sequence.Variables>
            {values}
            {activity}
                </Sequence>
                <Sequence DisplayName="CreateStep2: note after the activity">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_1" />
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_2" />
                  </Sequence.Variables>
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" Value="[New Entity(&quot;annotation&quot;)]" />
            {Text("CreateStep2_1", "After " + run)}
                  <mxswa:SetEntityProperty Attribute="notetext" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CreateStep2_1]">
            {TargetType("SetEntityProperty", "x:String")}
                  </mxswa:SetEntityProperty>
                  <mxswa:GetEntityProperty Attribute="accountid" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityName="account" Value="[CreateStep2_2]">
            {TargetType("GetEntityProperty", "mxs:EntityReference")}
                  </mxswa:GetEntityProperty>
                  <mxswa:SetEntityProperty Attribute="objectid" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CreateStep2_2]">
            {TargetType("SetEntityProperty", "mxs:EntityReference")}
                  </mxswa:SetEntityProperty>
                  <mxswa:CreateEntity EntityId="{"{x:Null}"}" DisplayName="CreateStep2" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" />
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter&quot;)]" Value="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" />
                </Sequence>
            """ + Footer;

        /// <summary>The kinds of <c>EchoTypesActivity</c>: its argument suffix, the literal's property type, text and target type.</summary>
        private static readonly (string Name, string Type, string Text, string Target)[] EchoKinds =
        [
            ("Money", "Money", "3.5", "mxs:Money"), ("Option", "OptionSetValue", "2", "mxs:OptionSetValue"),
            ("Decimal", "Decimal", "2.5", "x:Decimal"), ("Double", "Double", "0.25", "x:Double"), ("Flag", "Boolean", "True", "x:Boolean"),
            ("Date", "DateTime", "2001-02-03T04:05:06Z", "s:DateTime"), ("Account", "", "", "mxs:EntityReference"),
            ("Count", "Integer", "7", "x:Int32"), ("Text", "String", "Hello", "x:String"),
        ];

        /// <summary>
        /// <c>EchoTypesActivity</c> "First" with a literal of each kind (the account: the primary record), then
        /// <c>EchoTypesActivity</c> "Second" whose inputs are the outputs of the first (S.2h1d, Decision 14).
        /// </summary>
        public static string EchoTypesTwice()
        {
            var variables = string.Join("\n", EchoKinds.Select(k =>
                $"          <Variable x:TypeArguments=\"x:Object\" Name=\"CustomActivityStep1_{k.Name}\" />"));
            var values = string.Join("\n", EchoKinds.Select(k => k.Name == "Account"
                ? $"""
                      <mxswa:GetEntityProperty Attribute="accountid" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityName="account" Value="[CustomActivityStep1_Account]">
                {TargetType("GetEntityProperty", "mxs:EntityReference")}
                      </mxswa:GetEntityProperty>
                """
                : Literal("CustomActivityStep1_" + k.Name, k.Type, k.Text, k.Target)));
            var inputs = string.Join(" ", EchoKinds.Select(k => $"In{k.Name}=\"[CustomActivityStep1_{k.Name}]\""));
            var outputs = string.Join("\n", EchoKinds.Select(k => $"""
                        <xta:EchoTypesActivity.Out{k.Name}>
                          <OutArgument x:TypeArguments="{k.Target}">[CustomActivityStep1_Out{k.Name}]</OutArgument>
                        </xta:EchoTypesActivity.Out{k.Name}>
                """));
            var echoed = string.Join(" ", EchoKinds.Select(k => $"In{k.Name}=\"[CustomActivityStep1_Out{k.Name}]\""));
            return Header + $"""
                    <Sequence DisplayName="CustomActivityStep1: echo a value of each kind">
                      <Sequence.Variables>
                        <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_Label" />
                {variables}
                      </Sequence.Variables>
                {Text("CustomActivityStep1_Label", "First")}
                {values}
                      <xta:EchoTypesActivity DisplayName="CustomActivityStep1" Label="[CustomActivityStep1_Label]" {inputs}>
                {outputs}
                      </xta:EchoTypesActivity>
                    </Sequence>
                    <Sequence DisplayName="CustomActivityStep2: echo the outputs of the first">
                      <Sequence.Variables>
                        <Variable x:TypeArguments="x:Object" Name="CustomActivityStep2_Label" />
                      </Sequence.Variables>
                {Text("CustomActivityStep2_Label", "Second")}
                      <xta:EchoTypesActivity DisplayName="CustomActivityStep2" Label="[CustomActivityStep2_Label]" {echoed} />
                    </Sequence>
                """ + Footer;
        }

        /// <summary><c>DescribeContextActivity</c>, then a note on the primary record holding its output.</summary>
        public static string DescribeThenNote() => Header + $"""
                <Sequence DisplayName="CustomActivityStep1: describe the context">
                  <xta:DescribeContextActivity DisplayName="CustomActivityStep1">
                    <xta:DescribeContextActivity.Description>
                      <OutArgument x:TypeArguments="x:String">[CustomActivityStep1_Description]</OutArgument>
                    </xta:DescribeContextActivity.Description>
                  </xta:DescribeContextActivity>
                </Sequence>
                <Sequence DisplayName="CreateStep2: note the description">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_1" />
                  </Sequence.Variables>
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" Value="[New Entity(&quot;annotation&quot;)]" />
                  <mxswa:SetEntityProperty Attribute="notetext" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CustomActivityStep1_Description]">
            {TargetType("SetEntityProperty", "x:String")}
                  </mxswa:SetEntityProperty>
                  <mxswa:GetEntityProperty Attribute="accountid" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityName="account" Value="[CreateStep2_1]">
            {TargetType("GetEntityProperty", "mxs:EntityReference")}
                  </mxswa:GetEntityProperty>
                  <mxswa:SetEntityProperty Attribute="objectid" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" Value="[CreateStep2_1]">
            {TargetType("SetEntityProperty", "mxs:EntityReference")}
                  </mxswa:SetEntityProperty>
                  <mxswa:CreateEntity EntityId="{"{x:Null}"}" DisplayName="CreateStep2" Entity="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" EntityName="annotation" />
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter&quot;)]" Value="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" />
                </Sequence>
            """ + Footer;
    }
}
