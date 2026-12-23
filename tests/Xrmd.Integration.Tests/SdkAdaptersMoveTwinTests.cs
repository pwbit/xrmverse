using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit.Abstractions;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin (S.2i3c3, Decision 10) of custom workflow activity runs in a published host on the Microsoft SDK, written on the code
/// before the custom activity runner, its organization service factory and its context proxy move into the SDK adapters, into
/// <c>tests/fixtures/sdk-adapters-move-twin/</c>. The host is the one of <see cref="CustomWorkflowActivityTests"/>
/// (<see cref="CustomActivityHosts.WithSdkAsync"/>: the workflow SDK installed, so the adapters load by path); everything is reached
/// through its Web API and its authoring endpoint, and read back through the Web API, but the job's end
/// (<see cref="CustomActivityHost.EndedJobAsync"/>). Every value is printed with its kind and its invariant text; ids are masked
/// <c>{id:n}</c> in order of first appearance, times <c>{time}</c>, database names <c>{database}</c>, and each run of stack frame
/// lines is one <c>{frames}</c> line. A missing file is written once and the test fails; an existing file is never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class SdkAdaptersMoveTwinTests(XrmdFixture fx, CustomActivityHosts hosts, ITestOutputHelper output)
    : IClassFixture<CustomActivityHosts>
{
    private const string TwinDirectory = "sdk-adapters-move-twin";

    /// <summary>The host output categories a case keeps: the custom activity runner's and the plug-in trace writer's.</summary>
    private static readonly string[] Categories = ["Xrmd.Workflows.Custom.", "Xrmd.Pipeline.Tracing."];

    /// <summary>The tables whose new rows a case reads back: entity set, primary key, columns.</summary>
    private static readonly (string Set, string Key, string Columns)[] Read =
    [
        ("tasks", "activityid", "subject,_regardingobjectid_value,_createdby_value"),
        ("annotations", "annotationid", "subject,notetext,_objectid_value,_createdby_value"),
        ("plugintracelogs", "plugintracelogid", "typename,operationtype,exceptiondetails"),
    ];

    private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex TimePattern = new("[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
    private static readonly Regex DatabasePattern = new("wfact_[0-9a-f]{10}");
    private static readonly Regex FramePattern = new("^(?<lead>.*?)(at \\S.*|--- End of .* ---)$");
    private static readonly Regex LogHeader = new("^(?<level>trce|dbug|info|warn|fail|crit): (?<category>[^\\[\\s]+)\\[(?<event>\\d+)\\]$");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };

    [Fact]
    public async Task Custom_activity_runs_are_todays()
    {
        var host = await hosts.WithSdkAsync(fx, output);
        var file = new StringBuilder();
        var (_, objectId) = await host.CreateUserAsync();

        async Task Case(string title, string label, int mode, string xaml, Guid? caller = null)
        {
            var process = new TestProcess("Move twin " + label, "custom-activity", Mode: mode, CreateStage: mode == 1 ? 40 : null);
            var solution = "xw_mt" + new string(label.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            await using (await host.ImportAsync(solution, (process, xaml)))
                await RunAsync(host, file, title, caller ?? fx.AdminObjectId, background: mode == 0);
        }

        await Case("CreateTaskActivity, real time, as a user (the output read by the next step)", "Task now", 1,
            ActivityXaml.CreateTaskThenNote(), objectId);
        await Case("DescribeContextActivity, real time, as a user", "Describe now", 1, ActivityXaml.DescribeThenNote(), objectId);
        await Case("DescribeContextActivity, background (run as the job owner), started by a user", "Describe later", 0,
            ActivityXaml.DescribeThenNote(), objectId);
        await Case("a missing required argument, real time", "No subject", 1, ActivityXaml.CreateTaskThenNote(withSubject: false));
        await Case("ThrowActivity abort, real time", "Abort now", 1, ActivityXaml.ThrowThenNote("abort", "Refused now"));
        await Case("ThrowActivity abort, background", "Abort later", 0, ActivityXaml.ThrowThenNote("abort", "Refused later"));
        await Case("ThrowActivity crash, real time", "Crash now", 1, ActivityXaml.ThrowThenNote("crash", "Broken now"));
        await Case("a failure of the activity's service, swallowed, real time", "Swallow now", 1, ActivityXaml.ThrowThenNote("swallow", ""));
        await Case("Stop succeeded, real time", "Stop ok", 1, ActivityXaml.ThrowThenNote("stop-succeeded", "Done now"));
        await Case("Stop canceled, real time", "Stop canceled", 1, ActivityXaml.ThrowThenNote("stop-canceled", "Halt now"));
        await Case("an unregistered activity type, real time", "Unregistered", 1,
            ActivityXaml.ThrowThenNote("abort", "x").Replace("xta:ThrowActivity", "xta:NotAnActivity", StringComparison.Ordinal));

        await AuthoringAsync(host, file);

        CoreDump.AssertGolden("custom-activity.txt", Normalized(file.ToString()), TwinDirectory);
    }

    /// <summary>
    /// One case: a create of an account (with an id given by the test) as <paramref name="caller"/>, its answer, the account read back,
    /// the new rows of <see cref="Read"/> (ordered by their masked text), the job's end for a background run, and the host output lines
    /// of <see cref="Categories"/> the case added.
    /// </summary>
    private async Task RunAsync(CustomActivityHost host, StringBuilder file, string title, Guid caller, bool background)
    {
        var before = await IdsAsync(host);
        var mark = host.Output.Length;
        var accountId = Guid.NewGuid();
        var answer = await SendAsync(host, caller, HttpMethod.Post, "accounts",
            new JsonObject { ["accountid"] = accountId.ToString(), ["name"] = "Move twin " + title });
        (int State, int Status, string Message)? job = background ? await host.WaitForAsync(() => host.EndedJobAsync(accountId)) : null;
        await QuietAsync(host);

        file.Append("=== ").Append(title).Append(" ===\n");
        file.Append("account ").Append(accountId.ToString("D")).Append('\n');
        file.Append("answer: ").Append(Answer(answer)).Append('\n');
        var account = await SendAsync(host, fx.AdminObjectId, HttpMethod.Get, $"accounts({accountId})?$select=name", null);
        file.Append("account read back: HTTP ").Append((int)account.Status).Append('\n');
        var after = await IdsAsync(host);
        foreach (var (set, key, columns) in Read)
        {
            var rows = new List<string>();
            foreach (var id in after[set].Where(id => !before[set].Contains(id))) rows.Add(await RowTextAsync(host, set, columns, id));
            foreach (var row in rows.OrderBy(r => TimePattern.Replace(GuidPattern.Replace(r, "?"), "?"), StringComparer.Ordinal)) file.Append(row);
        }
        if (job is { } ended)
            file.Append("job: state Int32 ").Append(ended.State).Append(", status Int32 ").Append(ended.Status).Append(", message ")
                .Append(Value(JsonValue.Create(ended.Message))).Append('\n');
        foreach (var line in LogLines(host.Output[mark..])) file.Append(line).Append('\n');
    }

    /// <summary>
    /// A dry run of <c>POST /authoring/workflows/apply</c> of a definition whose step calls <c>EchoTypesActivity</c> with a known
    /// input and an unknown one: the answer lists the arguments the authoring reads of the activity.
    /// </summary>
    private async Task AuthoringAsync(CustomActivityHost host, StringBuilder file)
    {
        const string yaml = """
            kind: workflow
            name: Move twin authoring
            entity: account
            mode: background
            trigger:
              create: true
            steps:
              - customActivity: { type: "Xrmd.TestWorkflowActivities.EchoTypesActivity", assembly: "Xrmd.TestWorkflowActivities", inputs: { Label: mt label, mtNoInput: mtx } }

            """;
        using var message = new HttpRequestMessage(HttpMethod.Post, host.Url + "authoring/workflows/apply?dryRun=true")
        {
            Content = new StringContent(yaml, Encoding.UTF8, "text/yaml"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await _http.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        file.Append("=== POST /authoring/workflows/apply?dryRun=true: EchoTypesActivity with the input Label and the unknown input mtNoInput ===\n");
        file.Append("HTTP ").Append((int)response.StatusCode).Append('\n');
        if (JsonNode.Parse(body) is JsonObject { } json && json["errors"] is JsonArray errors)
            foreach (var error in errors)
            {
                var at = error!["at"] is JsonObject span ? $"({span["line"]}, {span["column"]})" : "(none)";
                file.Append("error ").Append(at).Append(' ').Append(Value(error["message"])).Append('\n');
            }
        else
            file.Append("body: ").Append(Value(JsonValue.Create(body))).Append('\n');
    }

    /// <summary>A Web API request to the host as <paramref name="objectId"/>: the status, the body and the <c>OData-EntityId</c>.</summary>
    private async Task<(HttpStatusCode Status, string Body)> SendAsync(CustomActivityHost host, Guid objectId, HttpMethod method, string path,
        JsonObject? body)
    {
        using var message = new HttpRequestMessage(method, host.Url + "api/data/v9.2/" + path);
        if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId, fx.BaseUrl));
        message.Headers.Add("Prefer", "odata.include-annotations=\"*\"");
        using var response = await _http.SendAsync(message);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>An answer as <c>&lt;status&gt; | &lt;code&gt; | &lt;message&gt;</c> (<c>-</c> for a success's code and message).</summary>
    private static string Answer((HttpStatusCode Status, string Body) answer)
    {
        var status = ((int)answer.Status).ToString(CultureInfo.InvariantCulture);
        if ((int)answer.Status is >= 200 and < 300) return status + " | - | -";
        var error = JsonNode.Parse(answer.Body)?["error"];
        return status + " | " + (error?["code"]?.GetValue<string>() ?? "-") + " | " + Value(error?["message"] ?? JsonValue.Create(answer.Body));
    }

    /// <summary>The ids of the rows of each table of <see cref="Read"/>, every page read.</summary>
    private async Task<Dictionary<string, HashSet<Guid>>> IdsAsync(CustomActivityHost host)
    {
        var ids = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var (set, key, _) in Read)
        {
            var found = new HashSet<Guid>();
            var path = $"{set}?$select={key}";
            while (path is not null)
            {
                var (status, body) = await SendAsync(host, fx.AdminObjectId, HttpMethod.Get, path, null);
                status.Should().Be(HttpStatusCode.OK, body);
                var page = JsonNode.Parse(body)!;
                foreach (var row in page["value"]!.AsArray()) found.Add(Guid.Parse(row![key]!.GetValue<string>()));
                path = page["@odata.nextLink"]?.GetValue<string>() is { } next ? next[(next.IndexOf("/api/data/v9.2/", StringComparison.Ordinal) + "/api/data/v9.2/".Length)..] : null;
            }
            ids[set] = found;
        }
        return ids;
    }

    /// <summary>A row read back through the Web API: its columns in the order of <paramref name="columns"/>, each with its kind.</summary>
    private async Task<string> RowTextAsync(CustomActivityHost host, string set, string columns, Guid id)
    {
        var (status, body) = await SendAsync(host, fx.AdminObjectId, HttpMethod.Get, $"{set}({id})?$select={columns}", null);
        status.Should().Be(HttpStatusCode.OK, body);
        var json = JsonNode.Parse(body)!.AsObject();
        var text = new StringBuilder(set).Append(' ').Append(id.ToString("D")).Append(":\n");
        foreach (var column in columns.Split(','))
        {
            var node = json[column];
            if (column.StartsWith('_') && column.EndsWith("_value", StringComparison.Ordinal))
            {
                text.Append("  ").Append(column[1..^"_value".Length]).Append(": ")
                    .Append(node is null ? "null" : "EntityReference " + json[column + "@Microsoft.Dynamics.CRM.lookuplogicalname"]?.GetValue<string>() + " " + node.GetValue<string>())
                    .Append('\n');
                continue;
            }
            text.Append("  ").Append(column).Append(": ").Append(Value(node)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// A JSON value with its kind: <c>null</c>, <c>Int32 n</c>, <c>Boolean True</c>, <c>String "…"</c> on one line, or, for a text
    /// of several lines, <c>String (lines)</c> and each line after <c>    | </c>.
    /// </summary>
    private static string Value(JsonNode? node)
    {
        if (node is null) return "null";
        var value = node.AsValue();
        if (value.TryGetValue<int>(out var number)) return "Int32 " + number.ToString(CultureInfo.InvariantCulture);
        if (value.TryGetValue<bool>(out var flag)) return "Boolean " + (flag ? "True" : "False");
        var text = value.GetValue<string>().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.Contains('\n', StringComparison.Ordinal)) return $"String \"{text}\"";
        var lines = text.Split('\n');
        return "String (lines)" + string.Concat(lines.Select(l => "\n    | " + l));
    }

    /// <summary>
    /// The log entries of <paramref name="added"/> (the console format: a <c>level: category[event]</c> line, then the message lines
    /// indented by six spaces) whose category starts with one of <see cref="Categories"/>: the header line, then each message line.
    /// </summary>
    private static IEnumerable<string> LogLines(string added)
    {
        var keep = false;
        foreach (var raw in added.Split('\n', StringSplitOptions.None).SkipLast(added.EndsWith('\n') ? 1 : 0))
        {
            var line = raw.TrimEnd('\r');
            if (LogHeader.Match(line) is { Success: true } header)
            {
                var category = header.Groups["category"].Value;
                keep = Categories.Any(c => category.StartsWith(c, StringComparison.Ordinal));
                if (keep) yield return $"log: {header.Groups["level"].Value} {category}[{header.Groups["event"].Value}]";
                continue;
            }
            if (!line.StartsWith("      ", StringComparison.Ordinal) && line.Length > 0) keep = false;
            if (keep) yield return "  |" + line.TrimEnd();
        }
    }

    /// <summary>Waits until the host's output has not grown for one second (15 s at most), so that a case's log lines are all in.</summary>
    private static async Task QuietAsync(CustomActivityHost host)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var length = host.Output.Length;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            var now = host.Output.Length;
            if (now == length) return;
            length = now;
        }
    }

    /// <summary>The file with ids, times and database names masked and each run of stack frame lines written as one <c>{frames}</c> line.</summary>
    private static string Normalized(string file)
    {
        var ids = new Dictionary<Guid, string>();
        var text = GuidPattern.Replace(file, m =>
        {
            var id = Guid.Parse(m.Value);
            if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id:" + (ids.Count + 1).ToString(CultureInfo.InvariantCulture) + "}";
            return n;
        });
        text = DatabasePattern.Replace(TimePattern.Replace(text, "{time}"), "{database}");
        var lines = new List<string>();
        var inFrames = false;
        foreach (var line in text.Split('\n'))
        {
            if (FramePattern.Match(line) is { Success: true } frame && frame.Groups["lead"].Value.Trim().TrimEnd('|').Trim().Length == 0)
            {
                if (!inFrames) lines.Add(frame.Groups["lead"].Value + "{frames}");
                inFrames = true;
                continue;
            }
            inFrames = false;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    /// <summary>The XAML of the definitions, as <see cref="CustomWorkflowActivityTests"/> writes them, with fixed texts.</summary>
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

        private static string Text(string variable, string text) => $"""
                  <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateExpression, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="EvaluateExpression">
                    <mxswa:ActivityReference.Arguments>
                      <InArgument x:TypeArguments="x:String" x:Key="ExpressionOperator">CreateCrmType</InArgument>
                      <InArgument x:TypeArguments="s:Object[]" x:Key="Parameters">[New Object() {"{"} Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.String, "{text}", "String" {"}"}]</InArgument>
                      <InArgument x:TypeArguments="s:Type" x:Key="TargetType">
                        <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="x:String" />
                      </InArgument>
                      <OutArgument x:TypeArguments="x:Object" x:Key="Result">[{variable}]</OutArgument>
                    </mxswa:ActivityReference.Arguments>
                  </mxswa:ActivityReference>
            """;

        private static string TargetType(string element, string type) => $"""
                    <mxswa:{element}.TargetType>
                      <InArgument x:TypeArguments="s:Type">
                        <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="{type}" />
                      </InArgument>
                    </mxswa:{element}.TargetType>
            """;

        /// <summary><c>CreateTaskActivity</c> (Subject "Follow up", Account the primary record), then a note on its output <c>TaskId</c>.</summary>
        public static string CreateTaskThenNote(bool withSubject = true) => Header + $"""
                <Sequence DisplayName="CustomActivityStep1: create a task">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_1" />
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_2" />
                  </Sequence.Variables>
            {Text("CustomActivityStep1_1", "Follow up")}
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
            {Text("CreateStep2_1", "Note on the task")}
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
        public static string ThrowThenNote(string kind, string message) => Header + $"""
                <Sequence DisplayName="CustomActivityStep1: the activity">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_1" />
                    <Variable x:TypeArguments="x:Object" Name="CustomActivityStep1_2" />
                  </Sequence.Variables>
            {Text("CustomActivityStep1_1", kind)}
            {Text("CustomActivityStep1_2", message)}
                  <xta:ThrowActivity DisplayName="CustomActivityStep1" Kind="[CustomActivityStep1_1]" Message="[CustomActivityStep1_2]" />
                </Sequence>
                <Sequence DisplayName="CreateStep2: note after the activity">
                  <Sequence.Variables>
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_1" />
                    <Variable x:TypeArguments="x:Object" Name="CreateStep2_2" />
                  </Sequence.Variables>
                  <Assign x:TypeArguments="mxs:Entity" To="[CreatedEntities(&quot;CreateStep2_localParameter#Temp&quot;)]" Value="[New Entity(&quot;annotation&quot;)]" />
            {Text("CreateStep2_1", "After the activity")}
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
