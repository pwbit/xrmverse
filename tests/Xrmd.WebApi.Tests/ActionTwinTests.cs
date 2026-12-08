using System.Globalization;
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
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// <c>ActionController</c> reads an action's parameters in one place (<c>ReadParameters</c>, with a
/// <c>model</c> flag), from which the SDK <see cref="ActionController.ToRequest"/> and the model <see cref="ActionController.ToDoorRequest"/>
/// are filled, and writes an operation's answer from the model response (<c>ResponseJson</c>), the SDK <c>Respond</c> reaching it through
/// <see cref="SdkMessages.ToModel(OrganizationResponse)"/> (S.2f6c5a, Decisions 6 and 7). Each is compared with a written-out copy of today's code
/// (<see cref="ToRequestAsBefore"/>, <see cref="RespondAsBefore"/>) over every operation of the file, the bodies of
/// <c>ActionRoutingTests</c> and <c>FileRoutingTests</c> and a value, a <c>null</c>, a value of the wrong type and an annotation of each
/// parameter, with <c>IEEE754Compatible</c> on and off; the answers over a value of each kind the writer takes. The private members are
/// called by reflection.
/// </summary>
public class ActionTwinTests
{
    private const string Root = "https://org.example.com/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";

    private static Guid Fixed(int n) => Guid.Parse($"d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}");

    private static readonly Guid Id = Fixed(7100), Other = Fixed(7101);

    /// <summary>
    /// The operations sent through the organization service's model door, in the enum's order: the fourteen of S.2f6c5a (Decision 6) and
    /// the publish and solution component actions (S.2f6c5b1, Decision 6), then the option value actions (S.2f6c5b2, Decision 8).
    /// </summary>
    private static readonly string[] DoorNames =
    [
        "InitializeFileBlocksUpload", "UploadBlock", "CommitFileBlocksUpload", "InitializeFileBlocksDownload", "DownloadBlock", "DeleteFile",
        "SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue", "RetrieveFormattedImportJobResults", "RetrieveExchangeRate",
        "GetTrackingTokenEmail", "CloneAsPatch", "CloneAsSolution",
        "PublishXml", "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent",
        "InsertOptionValue", "UpdateOptionValue",
    ];

    /// <summary>The parameter kinds the model reader has no value for yet (S.2f6c5a, Decision 6).</summary>
    private static readonly string[] SdkOnlyKinds = ["EntityCollection", "SolutionParameters", "LayerDesiredOrder", "ExportComponentsParams"];

    /// <summary>The tables of <c>ActionRoutingTests</c> and <c>FileRoutingTests</c>: <c>account</c> and <c>solutioncomponent</c>.</summary>
    private static readonly FakeStore Store = new(
        new EntityMetadata { LogicalName = "account", EntitySetName = "accounts" },
        new EntityMetadata { LogicalName = "solutioncomponent", EntitySetName = "solutioncomponents" });

    // ---- the controller's private members --------------------------------------------------------------------------------------

    private static readonly Type Controller = typeof(ActionController);

    private sealed record ParameterView(object Raw, string Name, string Kind, bool Nullable, string? Refusal, bool NullIsEmpty)
    {
        public bool WebApiOnly => Refusal is not null;
    }

    private sealed record OperationView(object Raw, string Name, bool IsFunction, ParameterView[] Parameters, string? Response, string[] Properties);

    private static T Get<T>(object instance, string property) =>
        (T)instance.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.GetValue(instance)!;

    private static readonly OperationView[] Operations =
    [
        .. ((Array)Controller.GetField("Operations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Cast<object>()
            .Select(o => new OperationView(o, Get<string>(o, "Name"), Get<bool>(o, "IsFunction"),
                [.. Get<Array>(o, "Parameters").Cast<object>().Select(p => new ParameterView(p, Get<string>(p, "Name"), Get<object>(p, "Kind").ToString()!,
                    Get<bool>(p, "Nullable"), (string?)p.GetType().GetProperty("Refusal")!.GetValue(p), Get<bool>(p, "NullIsEmpty")))],
                (string?)o.GetType().GetProperty("Response")!.GetValue(o),
                [.. Get<Array>(o, "Properties").Cast<object>().Select(p => Get<string>(p, "Name"))])),
    ];

    /// <summary>The patch actions' names: the field holds <c>DoorMessage</c> members (S.2f6c5a, Decision 6).</summary>
    private static readonly string[] PatchActions =
        [.. ((Array)Controller.GetField("PatchActions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Cast<object>().Select(m => m.ToString()!)];

    private static MethodInfo Private(string name, int arity) =>
        Controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static).Single(m => m.Name == name && m.GetParameters().Length == arity
            && m.GetParameters()[0].ParameterType.Name == "Operation");

    private static object? Call(MethodInfo method, params object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static List<KeyValuePair<string, object?>> ReadParameters(OperationView operation, JsonObject body, bool ieee754Compatible, bool model) =>
        (List<KeyValuePair<string, object?>>)Call(Private("ReadParameters", 5), operation.Raw, body, Store, ieee754Compatible, model)!;

    private static JsonObject? ResponseJson(string serviceRoot, string operationName, Response response) =>
        (JsonObject?)Call(Controller.GetMethod("ResponseJson", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string), typeof(string), typeof(Response)])
                          ?? throw new InvalidOperationException("ActionController.ResponseJson not found"), serviceRoot, operationName, response);

    // ---- the reader: today's loop, written out ---------------------------------------------------------------------------------

    /// <summary>
    /// Today's <c>ToRequest(Operation, JsonObject, IMetadataStore, bool)</c>, its loop written out: the value of a parameter is read by
    /// the controller's own readers (<c>SolutionComponentId</c>, <c>ReadEntityReference</c>, <c>ReadBoolean</c> and the SDK side of
    /// <c>ReadValue</c>).
    /// </summary>
    private static OrganizationRequest ToRequestAsBefore(OperationView operation, JsonObject body, IMetadataStore store, bool ieee754Compatible)
    {
        ArgumentNullException.ThrowIfNull(store);
        var request = new OrganizationRequest(operation.Name);
        foreach (var (name, node) in body)
        {
            if (name.StartsWith('@')) continue; // instance annotations
            var parameter = operation.Parameters.FirstOrDefault(p => p.Name == name)
                            ?? throw XrmdFaultException.InvalidArgument(
                                $"The parameter '{name}' in the request payload is not a valid parameter for the operation '{operation.Name}'.");
            if (node is null)
            {
                if (!parameter.Nullable) throw Invalid(operation, parameter, "must not be null");
                if (parameter.NullIsEmpty) request[name] = "";
                continue;
            }
            if (parameter.WebApiOnly)
            {
                if ((bool)Call(Private("ReadBoolean", 3), operation.Raw, parameter.Raw, node)!) throw XrmdFaultException.InvalidArgument(parameter.Refusal!);
                continue;
            }
            if (parameter.Kind == "SolutionComponent")
                request["ComponentId"] = Call(Private("SolutionComponentId", 3), operation.Raw, parameter.Raw, node);
            else if (parameter.Kind == "EntityReference")
                request[name] = Call(Private("ReadEntityReference", 4), operation.Raw, parameter.Raw, node, store);
            else
                request[name] = Call(Private("ReadValue", 6), operation.Raw, parameter.Raw, node, store, ieee754Compatible, false);
        }
        return request;
    }

    private static XrmdFaultException Invalid(OperationView operation, ParameterView parameter, string problem) =>
        XrmdFaultException.InvalidArgument($"The parameter '{parameter.Name}' of operation '{operation.Name}' {problem}.");

    /// <summary>A value of each kind: (a value, a value of the wrong JSON type), as JSON text.</summary>
    private static (string[] Good, string[] Bad) Values(string kind) => kind switch
    {
        "Boolean" => (["true", "false"], ["\"yes\"", "1"]),
        "Int32" => (["7", "-1", "0"], ["\"1\"", "1.5", "5000000000"]),
        "Int64" => (["5000000000", "2500", "0", "-1", "\"3000\"", "\"-5000000000\""], ["\"x\"", "1.5", "true"]),
        "Guid" => ([$"\"{Id}\"", $"\"{Other}\""], ["\"x\"", "5", $"\"{Id:N}\""]),
        "String" => (["\"s\"", "\"\"", "\"résumé-東京.pdf\""], ["5", "true", "{}"]),
        "Binary" => (["\"AQID\"", "\"\""], ["\"not base64!\"", "5"]),
        "StringCollection" => (["[\"QQ==\", \"Qg==\"]", "[]"], ["[1]", "\"QQ==\"", "[null]"]),
        "Int32Collection" => (["[1, 2]", "[]"], ["[\"a\"]", "5"]),
        "EntityCollection" => ([$"[{{ \"{"@odata.type"}\": \"{Ns}.connectionreference\" }}]", "[{}]", "[]"], ["\"x\"", "[5]"]),
        "SolutionParameters" => ([$"{{ \"StageSolutionUploadId\": \"{Id}\" }}", "{}", "{ \"SolutionComponentOptions\": [{}] }"],
            ["{ \"Bogus\": true }", "5", "{ \"DeployMissingPackagesBeforeSolutionImport\": true }", "{ \"PackageHistoryReference\": {} }"]),
        "LayerDesiredOrder" or "ExportComponentsParams" => (["{}"], ["5"]),
        "Label" => (["{ \"LocalizedLabels\": [{ \"Label\": \"L\", \"LanguageCode\": 1033 }] }", "{ \"LocalizedLabels\": [] }"],
            ["\"L\"", "{ \"LocalizedLabels\": 5 }", "{ \"LocalizedLabels\": [{ \"Label\": \"L\" }] }"]),
        "SolutionComponent" => ([$"{{ \"@odata.type\": \"{Ns}.solutioncomponent\", \"solutioncomponentid\": \"{Id}\" }}", $"{{ \"solutioncomponentid\": \"{Id}\" }}"],
            ["\"x\"", $"{{ \"solutioncomponentid\": \"{Id}\", \"objectid\": \"{Id}\" }}", "{}", $"{{ \"@odata.type\": \"{Ns}.account\", \"solutioncomponentid\": \"{Id}\" }}"]),
        "EntityReference" => (
            [$"{{ \"@odata.type\": \"{Ns}.account\", \"accountid\": \"{Id}\" }}", $"{{ \"accountid\": \"{Id}\", \"@odata.type\": \"#{Ns}.account\" }}",
             $"{{ \"@odata.type\": \"account\", \"accountid\": \"{Other}\" }}"],
            [$"{{ \"accountid\": \"{Id}\" }}", $"{{ \"@odata.type\": \"{Ns}.nosuch\", \"nosuchid\": \"{Id}\" }}", $"{{ \"@odata.type\": \"{Ns}.account\" }}",
             $"{{ \"@odata.type\": \"{Ns}.account\", \"accountid\": \"{Id}\", \"name\": \"x\" }}", "\"x\"", $"{{ \"@odata.type\": \"{Ns}.account\", \"accountid\": \"x\" }}"]),
        _ => throw new InvalidOperationException($"No values for the kind {kind}."),
    };

    /// <summary>The bodies of <c>ActionRoutingTests</c> and <c>FileRoutingTests</c>, by action.</summary>
    private static IEnumerable<(string Action, string Json)> RoutingTestBodies() =>
    [
        ("ImportSolution", $$"""
            { "CustomizationFile": "AQID", "ImportJobId": "{{Id}}", "OverwriteUnmanagedCustomizations": true,
              "PublishWorkflows": false, "HoldingSolution": null }
            """),
        ("ImportSolutionAsync", """{ "CustomizationFile": "AQID" }"""),
        ("ExportSolution", """{ "SolutionName": "xrmverse", "Managed": false, "ExportCalendarSettings": true }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "Bogus": 1 }"""),
        ("PublishAllXml", """{ "ParameterXml": "<x/>" }"""),
        ("ExportSolution", """{ "solutionname": "x" }"""),
        ("ImportSolution", """{ "CustomizationFile": "not base64!" }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "OverwriteUnmanagedCustomizations": "yes" }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "ImportJobId": "x" }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "PublishWorkflows": null }"""),
        ("AddSolutionComponent", """{ "ComponentType": "1" }"""),
        ("AddSolutionComponent", """{ "IncludedComponentSettingsValues": [1] }"""),
        ("RemoveSolutionComponent", """{ "SolutionComponent": "x" }"""),
        ("AddSolutionComponent", $$"""
            { "ComponentId": "{{Id}}", "ComponentType": 1, "SolutionUniqueName": "x", "AddRequiredComponents": false,
              "DoNotIncludeSubcomponents": true, "IncludedComponentSettingsValues": [] }
            """),
        ("RemoveSolutionComponent", $$"""
            { "SolutionComponent": { "@odata.type": "Microsoft.Dynamics.CRM.solutioncomponent", "solutioncomponentid": "{{Id}}" },
              "ComponentType": 1, "SolutionUniqueName": "x" }
            """),
        ("RemoveSolutionComponent", $$"""{ "SolutionComponent": { "solutioncomponentid": "{{Id}}", "objectid": "{{Id}}" } }"""),
        ("ImportSolution", """
            { "CustomizationFile": "AQID", "ComponentParameters": [ { "@odata.type": "Microsoft.Dynamics.CRM.connectionreference" } ] }
            """),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "ComponentParameters": [], "SolutionParameters": {} }"""),
        ("ImportSolution", $$"""{ "CustomizationFile": "AQID", "SolutionParameters": { "StageSolutionUploadId": "{{Id}}" } }"""),
        ("ExportSolution", """{ "SolutionName": "x", "ExportComponentsParams": {} }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "LayerDesiredOrder": {} }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "SolutionParameters": { "Bogus": true } }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "StageAndUpgrade": true }"""),
        ("ImportSolutionAsync", """{ "CustomizationFile": "AQID", "SchemaUpdatesOnly": true }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "SolutionParameters": { "DeployMissingPackagesBeforeSolutionImport": true } }"""),
        ("ImportSolution", """{ "CustomizationFile": "AQID", "StageAndUpgrade": false, "SchemaUpdatesOnly": null }"""),
        ("PublishXml", """{ "ParameterXml": "<importexportxml/>" }"""),
        ("PublishAllXml", "{}"),
        ("UpdateOptionValue", """
            { "OptionSetName": "x", "Value": 1, "Color": "#FFFFFF", "MergeLabels": true,
              "Label": { "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }] } }
            """),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true, "Color": null }"""),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true }"""),
        ("InsertOptionValue", """
            { "EntityLogicalName": "account", "AttributeLogicalName": "new_size", "Color": "#0078D4", "ParentValues": [],
              "Label": { "@odata.type": "Microsoft.Dynamics.CRM.Label",
                         "LocalizedLabels": [{ "@odata.type": "Microsoft.Dynamics.CRM.LocalizedLabel", "Label": "M", "LanguageCode": 1033 }] },
              "Description": { "LocalizedLabels": [{ "Label": "Medium", "LanguageCode": 1033 }] } }
            """),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true, "Label": "L" }"""),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true, "Label": { "LocalizedLabels": 5 } }"""),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true, "Color": 5 }"""),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": 1, "MergeLabels": true, "ParentValues": ["a"] }"""),
        ("UpdateOptionValue", """{ "OptionSetName": "x", "Value": "1", "MergeLabels": true }"""),
        ("DownloadBlock", """{ "Offset": "5000000000", "BlockLength": "-1", "FileContinuationToken": "t" }"""),
        ("DownloadBlock", """{ "Offset": "x", "BlockLength": 1, "FileContinuationToken": "t" }"""),
        ("InitializeFileBlocksUpload", $$"""
            { "Target": { "accountid": "{{Id}}", "@odata.type": "Microsoft.Dynamics.CRM.account" }, "FileName": "a.pdf", "FileAttributeName": "new_doc" }
            """),
        ("UploadBlock", """{ "BlockId": "QQ==", "BlockData": "AQID", "FileContinuationToken": "t" }"""),
        ("CommitFileBlocksUpload", """{ "BlockList": ["QQ=="], "FileName": "a", "MimeType": "b", "FileContinuationToken": "t" }"""),
        ("DownloadBlock", """{ "Offset": 5000000000, "BlockLength": 10, "FileContinuationToken": "t" }"""),
        ("DeleteFile", $$"""{ "FileId": "{{Id}}" }"""),
        .. ((string[])
            [
                $$"""{ "accountid": "{{Id}}" }""",
                $$"""{ "@odata.type": "Microsoft.Dynamics.CRM.nosuch", "nosuchid": "{{Id}}" }""",
                """{ "@odata.type": "Microsoft.Dynamics.CRM.account" }""",
                $$"""{ "@odata.type": "Microsoft.Dynamics.CRM.account", "accountid": "{{Id}}", "name": "x" }""",
                "\"x\"",
            ]).Select(target => ("InitializeFileBlocksDownload", $$"""{ "Target": {{target}}, "FileAttributeName": "new_doc" }""")),
    ];

    /// <summary>
    /// The bodies of each action of the file: none, an annotation, an unknown parameter, every parameter in its order and in the reverse
    /// order, and for each parameter alone each value of its kind, each value of the wrong type, a <c>null</c>, an annotation of it and
    /// its name in another casing.
    /// </summary>
    private static IEnumerable<(string Action, string Json)> OperationBodies()
    {
        foreach (var operation in Operations.Where(o => !o.IsFunction))
        {
            yield return (operation.Name, "{}");
            yield return (operation.Name, """{ "@odata.context": "x", "@Microsoft.Dynamics.CRM.note": 5 }""");
            yield return (operation.Name, """{ "Bogus": 1 }""");
            var all = operation.Parameters.Where(p => !p.WebApiOnly).Select(p => $"\"{p.Name}\": {Values(p.Kind).Good[0]}").ToList();
            yield return (operation.Name, "{ " + string.Join(", ", all) + " }");
            all.Reverse();
            yield return (operation.Name, "{ \"@odata.type\": \"#x\", " + string.Join(", ", all) + " }");
            foreach (var parameter in operation.Parameters)
            {
                var (good, bad) = Values(parameter.Kind);
                foreach (var value in good.Concat(bad).Append("null"))
                    yield return (operation.Name, $"{{ \"{parameter.Name}\": {value} }}");
                yield return (operation.Name, $"{{ \"{parameter.Name}\": {good[0]}, \"{parameter.Name}@odata.type\": \"#Edm.String\" }}");
                yield return (operation.Name, $"{{ \"@{parameter.Name}.note\": 5, \"{parameter.Name}\": {good[0]} }}");
                yield return (operation.Name, $"{{ \"{parameter.Name.ToLowerInvariant()}\": {good[0]} }}");
            }
        }
        yield return ("GetTrackingTokenEmail", """{ "Subject": null }""");
        yield return ("SetAutoNumberSeed", """{ "EntityName": "new_f6c5aseed", "AttributeName": "new_number", "Value": 2500 }""");
        yield return ("SetAutoNumberSeed", """{ "Value": "3000", "AttributeName": "new_number", "EntityName": "new_f6c5aseed" }""");
        yield return ("CommitFileBlocksUpload", """{ "FileName": "a", "BlockList": ["QQ==", "Qg=="], "FileContinuationToken": "t", "MimeType": null }""");
    }

    private static IEnumerable<(string Action, string Json)> AllBodies() => RoutingTestBodies().Concat(OperationBodies());

    private static Exception? Thrown(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    /// <summary>
    /// For every body of every action, with <c>IEEE754Compatible</c> on and off: <see cref="ActionController.ToRequest"/> answers the
    /// request today's loop answers (name, keys in order, values by <see cref="ValueText"/>), or the same fault; for a door operation,
    /// <see cref="ActionController.ToDoorRequest"/> answers <see cref="SdkMessages.ToModel(OrganizationRequest)"/> of it (name, keys in
    /// order, equal values of the same CLR types), an SDK <see cref="Label"/> expected as its model <see cref="SdkTwin.Model(Label)"/>
    /// (the conversion of the SDK member's shim, S.2f6c5b2, Decision 8), or throws the same exception type with the same text.
    /// </summary>
    [Fact]
    public void Request_reader_twins_agree()
    {
        var accepted = 0;
        var refused = 0;
        var door = 0;
        using (new AssertionScope())
        {
            foreach (var (action, json) in AllBodies())
                foreach (var ieee in new[] { false, true })
                {
                    var label = $"{action} {json.ReplaceLineEndings(" ")} ieee={ieee}";
                    var operation = Operations.Single(o => o.Name == action && !o.IsFunction);
                    OrganizationRequest? today = null, before = null;
                    var todayFault = Thrown(() => today = ActionController.ToRequest(action, Body(json), Store, ieee));
                    var beforeFault = Thrown(() => before = ToRequestAsBefore(operation, Body(json), Store, ieee));
                    Describe(todayFault).Should().Be(Describe(beforeFault), label);
                    if (today is not null && before is not null)
                    {
                        today.RequestName.Should().Be(before.RequestName, label);
                        today.Parameters.Select(p => p.Key).Should().Equal(before.Parameters.Select(p => p.Key), label);
                        today.Parameters.Select(p => ValueText(p.Value)).Should().Equal(before.Parameters.Select(p => ValueText(p.Value)), label);
                    }
                    if (todayFault is null) accepted++;
                    else refused++;

                    if (!DoorNames.Contains(action)) continue;
                    door++;
                    Request? model = null;
                    var modelFault = Thrown(() => model = ActionController.ToDoorRequest(action, Body(json), Store, ieee));
                    Describe(modelFault).Should().Be(Describe(todayFault), label);
                    if (model is null || today is null) continue;
                    var expected = today.ToModel();
                    model.Name.Should().Be(expected.Name, label);
                    model.Parameters.Keys.Should().Equal(expected.Parameters.Keys, label);
                    foreach (var (key, sdkValue) in expected.Parameters)
                    {
                        var value = sdkValue is Label sdkLabel ? SdkTwin.Model(sdkLabel) : sdkValue;
                        (model.Parameters[key]?.GetType()).Should().Be(value?.GetType(), $"{label}: {key}");
                        model.Parameters[key].Should().BeEquivalentTo(value, o => o.WithStrictOrdering().RespectingRuntimeTypes(), $"{label}: {key}");
                    }
                }
        }
        (accepted, refused, door).Should().Match<(int, int, int)>(c => c.Item1 > 100 && c.Item2 > 100 && c.Item3 > 100);
    }

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static string? Describe(Exception? e) => e switch
    {
        null => null,
        XrmdFaultException fault => $"{fault.GetType().Name} {fault.ErrorCode} {fault.HttpStatus} {fault.Message}",
        _ => $"{e.GetType().Name} {e.Message}",
    };

    /// <summary>An SDK parameter value as text with its CLR type: arrays by their items, the SDK's complex values by their content.</summary>
    private static string ValueText(object? value) => value switch
    {
        null => "null",
        string s => $"String:{s}",
        byte[] bytes => $"Byte[]:{Convert.ToBase64String(bytes)}",
        string[] texts => $"String[]:[{string.Join("|", texts)}]",
        int[] numbers => $"Int32[]:[{string.Join("|", numbers)}]",
        EntityReference r => $"EntityReference:{r.LogicalName}:{r.Id}:{r.Name}:{r.KeyAttributes.Count}:{r.RowVersion}",
        EntityCollection c => $"EntityCollection:[{string.Join("|", c.Entities.Select(e => $"{e.LogicalName}:{e.Id}:{e.Attributes.Count}"))}]",
        SolutionParameters p => $"SolutionParameters:{p.StageSolutionUploadId}:{p.SolutionComponentOptions?.Count}",
        Label l => $"Label:[{string.Join("|", l.LocalizedLabels.Select(x => $"{x.Label}:{x.LanguageCode}"))}]",
        IFormattable f => $"{value.GetType().Name}:{f.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().Name}:{value}",
    };

    // ---- the door operations ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The door operations are the twenty names of <see cref="DoorNames"/> (S.2f6c5a, Decision 6; S.2f6c5b1, Decision 6; S.2f6c5b2,
    /// Decision 8), the
    /// <c>SolutionComponent</c> of RemoveSolutionComponent read as <c>ComponentId</c>; each parameter of each is of a kind the model
    /// reader answers; the model reader refuses the kinds without a model value yet with an
    /// <see cref="InvalidOperationException"/>; <see cref="ActionController.ToDoorRequest"/> takes the door's actions only,
    /// refusing every other operation of the file as <see cref="ActionController.ToRequest"/> refuses a name that is not an action.
    /// </summary>
    [Fact]
    public void Door_operations_have_model_kinds()
    {
        var doorMessage = Controller.GetNestedType("DoorMessage", BindingFlags.NonPublic)
                          ?? throw new InvalidOperationException("ActionController.DoorMessage not found");
        Enum.GetNames(doorMessage).Should().Equal(DoorNames);
        DoorNames.Should().BeSubsetOf(Operations.Select(o => o.Name).Concat(PatchActions));

        var doorOperations = Operations.Where(o => DoorNames.Contains(o.Name)).ToList();
        doorOperations.Should().HaveCount(18, "CloneAsPatch and CloneAsSolution have no parameter and are not operations of the table");
        foreach (var operation in doorOperations)
            foreach (var parameter in operation.Parameters)
                SdkOnlyKinds.Should().NotContain(parameter.Kind, $"{operation.Name}.{parameter.Name}");

        foreach (var operation in Operations.Where(o => !o.IsFunction))
        {
            var body = "{ " + string.Join(", ", operation.Parameters.Where(p => !p.WebApiOnly).Select(p => $"\"{p.Name}\": {Values(p.Kind).Good[0]}")) + " }";
            if (DoorNames.Contains(operation.Name))
            {
                var request = ActionController.ToDoorRequest(operation.Name, Body(body), Store);
                request.Name.Should().Be(operation.Name);
                request.Parameters.Keys.Should().Equal(operation.Parameters.Select(p => p.Kind == "SolutionComponent" ? "ComponentId" : p.Name));
                ReadParameters(operation, Body(body), false, model: true).Select(p => p.Key).Should().Equal(request.Parameters.Keys);
            }
            else
            {
                var act = () => ActionController.ToDoorRequest(operation.Name, Body(body), Store);
                act.Should().Throw<ArgumentException>().WithMessage(
                    $"'{operation.Name}' is not an action of this controller sent through the organization service's model door. (Parameter 'action')");
            }
        }
        foreach (var name in Operations.Where(o => o.IsFunction).Select(o => o.Name).Concat(PatchActions).Append("deleteFile").Append("Bogus"))
        {
            var act = () => ActionController.ToDoorRequest(name, Body("{}"), Store);
            act.Should().Throw<ArgumentException>().WithMessage(
                $"'{name}' is not an action of this controller sent through the organization service's model door. (Parameter 'action')");
        }

        // The kinds without a model value yet: refused by the model reader, read as today by the SDK one.
        var sdkOnly = Operations.Where(o => !o.IsFunction).SelectMany(o => o.Parameters.Select(p => (Operation: o, Parameter: p)))
            .Where(c => SdkOnlyKinds.Contains(c.Parameter.Kind)).ToList();
        sdkOnly.Select(c => c.Parameter.Kind).Distinct().Should().BeEquivalentTo(SdkOnlyKinds);
        foreach (var (operation, parameter) in sdkOnly)
            foreach (var value in Values(parameter.Kind).Good)
            {
                var body = $"{{ \"{parameter.Name}\": {value} }}";
                var act = () => ReadParameters(operation, Body(body), false, model: true);
                act.Should().Throw<InvalidOperationException>()
                    .WithMessage($"The parameter kind {parameter.Kind} has no model value yet (S.2f6c5a, Decision 6).");
                ReadParameters(operation, Body(body), false, model: false).Should().ContainSingle();
            }
    }

    // ---- the writer: today's Respond, written out ------------------------------------------------------------------------------

    /// <summary>Today's <c>Respond(HttpContext, Operation, OrganizationResponse)</c> body for an operation with a response type, written out.</summary>
    private static JsonObject RespondAsBefore(string serviceRoot, OperationView operation, OrganizationResponse response)
    {
        var json = new JsonObject
        {
            ["@odata.context"] = $"{serviceRoot}$metadata#{Ns}.{operation.Response}",
        };
        foreach (var property in operation.Properties)
        {
            var value = response.Results.TryGetValue(property, out var v) ? v : null;
            json[property] = value switch
            {
                null => null,
                byte[] bytes => Convert.ToBase64String(bytes),
                Guid guid => guid,
                int number => number,
                long number => number,
                decimal number => number,
                bool flag => flag,
                string text => text,
                _ => throw new InvalidOperationException(
                    $"Response property '{property}' of '{operation.Name}' has an unexpected type {value.GetType().Name}."),
            };
        }
        return json;
    }

    /// <summary>The typed SDK response the SDK edge answers for <paramref name="operation"/>, or the plain one when the SDK has no type of that name.</summary>
    private static OrganizationResponse Typed(OperationView operation)
    {
        var type = new[] { typeof(OrganizationResponse).Assembly, typeof(WhoAmIResponse).Assembly }
            .SelectMany(a => a.GetExportedTypes())
            .FirstOrDefault(t => t.Name == operation.Response && typeof(OrganizationResponse).IsAssignableFrom(t));
        return type is null ? new OrganizationResponse { ResponseName = operation.Name } : (OrganizationResponse)Activator.CreateInstance(type)!;
    }

    /// <summary>A value of each kind the writer takes, with an empty text and empty bytes, a decimal with its scale and a long beyond <c>int</c>.</summary>
    private static readonly object[] Kinds =
        [Id, "text", "", 5_000_000_000L, -1L, 7, int.MinValue, 1.250000000000m, 0m, true, false, new byte[] { 1, 2, 3 }, Array.Empty<byte>()];

    private static OrganizationResponse SdkResponse(OperationView operation, params (string Name, object? Value)[] results)
    {
        var response = Typed(operation);
        foreach (var (name, value) in results) response.Results[name] = value;
        return response;
    }

    /// <summary>
    /// For every operation with a response type, a typed SDK response with each property alone set to a value of each kind, all set,
    /// all <c>null</c> and none set: <c>ResponseJson</c> of its model twin is written node for node and in property order as today's
    /// <c>Respond</c> writes the SDK response; an unexpected value type gives the same <see cref="InvalidOperationException"/> text from
    /// both; an operation without a response type answers <c>null</c>; a name that is not an operation is an <see cref="ArgumentException"/>.
    /// </summary>
    [Fact]
    public void Response_writer_twins_agree()
    {
        var compared = 0;
        using (new AssertionScope())
        {
            foreach (var operation in Operations.Where(o => o.Response is not null))
            {
                operation.Properties.Should().NotBeEmpty(operation.Name);
                var responses = new List<(string Label, OrganizationResponse Response)>
                {
                    ("none", SdkResponse(operation)),
                    ("all null", SdkResponse(operation, [.. operation.Properties.Select(p => (p, (object?)null))])),
                    ("all set", SdkResponse(operation, [.. operation.Properties.Select((p, i) => (p, (object?)Kinds[i % Kinds.Length]))])),
                    ("all set, reverse order", SdkResponse(operation, [.. Enumerable.Reverse(operation.Properties).Select((p, i) => (p, (object?)Kinds[(i + 3) % Kinds.Length]))])),
                    ("another result", SdkResponse(operation, ("Bogus", 5), (operation.Properties[0], "x"))),
                };
                foreach (var property in operation.Properties)
                    foreach (var value in Kinds)
                        responses.Add(($"{property}={ValueText(value)}", SdkResponse(operation, (property, value))));
                foreach (var (label, response) in responses)
                {
                    var model = ResponseJson(Root, operation.Name, response.ToModel());
                    var before = RespondAsBefore(Root, operation, response);
                    model.Should().NotBeNull($"{operation.Name} {label}");
                    JsonNode.DeepEquals(model, before).Should().BeTrue($"{operation.Name} {label}: {model?.ToJsonString()} vs {before.ToJsonString()}");
                    model?.ToJsonString().Should().Be(before.ToJsonString(), $"{operation.Name} {label}");
                    compared++;
                }

                foreach (var unexpected in new object[] { 1.5d, new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), 1.5f, (short)1 })
                {
                    var response = SdkResponse(operation, (operation.Properties[^1], unexpected));
                    var model = Thrown(() => ResponseJson(Root, operation.Name, response.ToModel()));
                    var before = Thrown(() => RespondAsBefore(Root, operation, response));
                    model.Should().BeOfType<InvalidOperationException>($"{operation.Name} {unexpected.GetType().Name}");
                    Describe(model).Should().Be(Describe(before), $"{operation.Name} {unexpected.GetType().Name}");
                }
            }

            foreach (var operation in Operations.Where(o => o.Response is null))
                ResponseJson(Root, operation.Name, SdkResponse(operation, ("Bogus", 5)).ToModel()).Should().BeNull(operation.Name);
        }
        compared.Should().BeGreaterThan(200);

        foreach (var name in PatchActions.Append("Bogus").Append("downloadBlock"))
        {
            var act = () => ResponseJson(Root, name, new Response());
            act.Should().Throw<ArgumentException>().WithMessage($"'{name}' is not an operation of this controller. (Parameter 'operationName')");
        }
    }
}
