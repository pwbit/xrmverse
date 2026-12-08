using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// The fourteen operations of <c>ActionController</c> sent through the organization service's model door send the model twin of the
/// request today's routes sent (S.2f6c5a, Decision 6): for each input, the request a route builds (reached through the parsers the
/// route calls: <see cref="ActionController.ToDoorRequest"/> for an action, <see cref="ActionController.ParseImportJobId"/>,
/// <see cref="ActionController.ParseGuidParameter"/> and <c>ToStringFunctionParameters</c> for a function, each answered by
/// <c>DoorRequest</c>, and <c>DoorRequest</c> with no parameter for a patch action) is <see cref="SdkMessages.ToModel(OrganizationRequest)"/>
/// of today's SDK request (built by <see cref="ActionController.ToRequest"/>, or written here with today's SDK values for the functions
/// and the patch actions): the same name, the same keys in order, equal values of the same CLR types. A function input with two faults
/// answers today's first text; a POST of a door action reaches the model door, a POST of any other action the SDK member. The private
/// members are called by reflection. Fixed ids <c>d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}</c>,
/// n from 7200 to 7299.
/// </summary>
public class UnboundDoorRequestTests
{
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Table = "new_f6c5aseed", Column = "new_code";

    private static Guid Fixed(int n) => Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}"));

    private static readonly Guid Id = Fixed(7200), Other = Fixed(7201);

    private static readonly FakeStore Store = new(new EntityMetadata { LogicalName = "account", EntitySetName = "accounts" });

    // ---- the controller's private members --------------------------------------------------------------------------------------

    private static readonly Type Controller = typeof(ActionController);

    private static readonly Type DoorMessage = Controller.GetNestedType("DoorMessage", BindingFlags.NonPublic)
                                               ?? throw new InvalidOperationException("ActionController.DoorMessage not found");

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

    private static MethodInfo Method(string name) =>
        Controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static).SingleOrDefault(m => m.Name == name)
        ?? throw new InvalidOperationException($"ActionController.{name} not found");

    /// <summary>The operation <paramref name="name"/> of the controller's table.</summary>
    private static object Operation(string name) =>
        ((Array)Controller.GetField("Operations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Cast<object>()
        .Single(o => (string)o.GetType().GetProperty("Name")!.GetValue(o)! == name);

    /// <summary><c>DoorRequest(message, parameters)</c>.</summary>
    private static Request DoorRequest(string message, ParameterBag parameters) =>
        (Request)Call(Method("DoorRequest"), Enum.Parse(DoorMessage, message), parameters)!;

    /// <summary>The request of <c>GET {function}({parameters})</c> of the two autonumber functions, as its handler builds it.</summary>
    private static Request StringFunction(string function, string parameters, Func<string, string?> alias) =>
        DoorRequest(function, (ParameterBag)Call(Method("ToStringFunctionParameters"), Operation(function), parameters, alias)!);

    /// <summary>The request of <c>GET RetrieveFormattedImportJobResults({parameters})</c>, as its handler builds it.</summary>
    private static Request ImportJobResults(string parameters, Func<string, string?> alias) =>
        DoorRequest("RetrieveFormattedImportJobResults", new ParameterBag { ["ImportJobId"] = ActionController.ParseImportJobId(parameters, alias) });

    /// <summary>The request of <c>GET RetrieveExchangeRate({parameters})</c>, as its handler builds it.</summary>
    private static Request ExchangeRate(string parameters, Func<string, string?> alias) =>
        DoorRequest("RetrieveExchangeRate", new ParameterBag
        {
            ["TransactionCurrencyId"] = ActionController.ParseGuidParameter("RetrieveExchangeRate", "TransactionCurrencyId", parameters, alias),
        });

    private static Func<string, string?> Query(params (string Alias, string Value)[] values) =>
        alias => values.FirstOrDefault(v => v.Alias == alias) is { Value: { } value } ? value : null;

    private static OrganizationRequest Sdk(string name, params (string Key, object Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static string Target(Guid id) => $$"""{ "@odata.type": "{{Ns}}.account", "accountid": "{{id}}" }""";

    // ---- the inputs ------------------------------------------------------------------------------------------------------------

    /// <summary>The POST bodies of the door actions (each body form; with and without <c>IEEE754Compatible</c> where it matters).</summary>
    private static IEnumerable<(string Action, string Json, bool Ieee754)> ActionBodies()
    {
        var token = "f6c5a-token";
        var block = Convert.ToBase64String([1, 2, 3, 250]);
        (string, string)[] bodies =
        [
            ("InitializeFileBlocksUpload", $$"""{ "Target": {{Target(Id)}}, "FileName": "f6c5a.txt", "FileAttributeName": "new_doc" }"""),
            ("InitializeFileBlocksUpload", $$"""{ "FileAttributeName": "new_doc", "FileName": "f6c5a.txt", "Target": {{Target(Other)}} }"""),
            ("InitializeFileBlocksUpload", $$"""{ "@odata.type": "#{{Ns}}.x", "Target": {{Target(Id)}}, "FileName@odata.type": "String", "FileName": "a", "FileAttributeName": "new_pic" }"""),
            ("InitializeFileBlocksUpload", $$"""{ "Target": { "accountid": "{{Id}}", "@odata.type": "{{Ns}}.account" }, "FileName": "", "FileAttributeName": "new_doc" }"""),
            ("InitializeFileBlocksUpload", """{ "FileName": "f6c5a.txt" }"""),
            ("UploadBlock", $$"""{ "BlockId": "ZjZjNWEtYmxvY2s=", "BlockData": "{{block}}", "FileContinuationToken": "{{token}}" }"""),
            ("UploadBlock", $$"""{ "FileContinuationToken": "{{token}}", "BlockData": "", "BlockId": "" }"""),
            ("CommitFileBlocksUpload", $$"""{ "FileName": "f6c5a.txt", "MimeType": "text/plain", "BlockList": ["ZjZjNWEtYmxvY2s="], "FileContinuationToken": "{{token}}" }"""),
            ("CommitFileBlocksUpload", $$"""{ "FileName": "f6c5a.txt", "BlockList": ["a", "b"], "FileContinuationToken": "{{token}}" }"""),
            ("CommitFileBlocksUpload", $$"""{ "BlockList": [], "FileContinuationToken": "{{token}}", "FileName": "x" }"""),
            ("InitializeFileBlocksDownload", $$"""{ "Target": {{Target(Id)}}, "FileAttributeName": "new_doc" }"""),
            ("InitializeFileBlocksDownload", $$"""{ "FileAttributeName": "new_pic", "Target": {{Target(Other)}} }"""),
            ("DownloadBlock", $$"""{ "Offset": 0, "BlockLength": 600, "FileContinuationToken": "{{token}}" }"""),
            ("DownloadBlock", $$"""{ "FileContinuationToken": "{{token}}", "BlockLength": 5000000000, "Offset": 5 }"""),
            ("DownloadBlock", $$"""{ "Offset": "5", "BlockLength": "600", "FileContinuationToken": "{{token}}" }"""),
            ("DeleteFile", $$"""{ "FileId": "{{Id}}" }"""),
            ("DeleteFile", $$"""{ "@odata.context": "x", "FileId": "{{Other}}" }"""),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": 2500 }"""),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": 5000000000 }"""),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": "3000" }"""),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": 0 }"""),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": -1 }"""),
            ("SetAutoNumberSeed", $$"""{ "Value": 7, "AttributeName": "NEW_CODE", "EntityName": "NEW_F6C5ASEED" }"""),
            ("SetAutoNumberSeed", """{ "EntityName": "new_f6c5anosuch" }"""),
            ("GetTrackingTokenEmail", "{}"),
            ("GetTrackingTokenEmail", """{ "Subject": null }"""),
            ("GetTrackingTokenEmail", """{ "Subject": "f6c5a subject" }"""),
            ("GetTrackingTokenEmail", """{ "Subject": "" }"""),
            ("GetTrackingTokenEmail", """{ "Subject": 5 }"""),
            ("GetTrackingTokenEmail", """{ "Subject": "s", "Foo": 1 }"""),
            ("InitializeFileBlocksUpload", """{ "Target": { "@odata.type": "Microsoft.Dynamics.CRM.new_nosuch", "new_nosuchid": "x" }, "FileName": "a", "FileAttributeName": "b" }"""),
            ("InitializeFileBlocksDownload", $$"""{ "Target": { "@odata.type": "{{Ns}}.account", "accountid": "{{Id}}", "name": "x" }, "FileAttributeName": "b" }"""),
            ("InitializeFileBlocksDownload", $$"""{ "Target": { "@odata.type": "{{Ns}}.account" }, "FileAttributeName": "b" }"""),
            ("DeleteFile", """{ "FileId": null }"""),
            ("DeleteFile", """{ "FileId": "not a guid" }"""),
        ];
        foreach (var (action, json) in bodies)
            foreach (var ieee in new[] { false, true })
                yield return (action, json, ieee);
    }

    /// <summary>The function inputs: the parameter list and the query's aliases.</summary>
    private static IEnumerable<(string Function, string Parameters, (string, string)[] Query, OrganizationRequest Today)> FunctionInputs()
    {
        foreach (var function in new[] { "GetAutoNumberSeed", "GetNextAutoNumberValue" })
        {
            var both = Sdk(function, ("EntityName", Table), ("AttributeName", Column));
            yield return (function, $"EntityName='{Table}',AttributeName='{Column}'", [], both);
            yield return (function, $" EntityName = '{Table}' , AttributeName = '{Column}' ", [], both);
            yield return (function, $"AttributeName='{Column}',EntityName='{Table}'", [], Sdk(function, ("AttributeName", Column), ("EntityName", Table)));
            yield return (function, "EntityName=@e,AttributeName=@a", [("@e", $"'{Table}'"), ("@a", $"'{Column}'")], both);
            yield return (function, "EntityName=@e,AttributeName=@a", [("@e", Table), ("@a", Column)], both);
            yield return (function, $"EntityName=@e,AttributeName='{Column}'", [("@e", Table)], both);
            yield return (function, "AttributeName=@a,EntityName=@e", [("@e", $"'{Table}'"), ("@a", Column)],
                Sdk(function, ("AttributeName", Column), ("EntityName", Table)));
            yield return (function, "EntityName='NEW_F6C5ASEED',AttributeName='it''s'", [],
                Sdk(function, ("EntityName", "NEW_F6C5ASEED"), ("AttributeName", "it's")));
            yield return (function, "EntityName='a,b',AttributeName=''", [], Sdk(function, ("EntityName", "a,b"), ("AttributeName", "")));
            yield return (function, "EntityName=@e,AttributeName=@a", [("@e", "'x"), ("@a", "''")],
                Sdk(function, ("EntityName", "'x"), ("AttributeName", "")));
        }
        foreach (var (function, name) in new[] { ("RetrieveFormattedImportJobResults", "ImportJobId"), ("RetrieveExchangeRate", "TransactionCurrencyId") })
        {
            yield return (function, $"{name}={Id}", [], Sdk(function, (name, Id)));
            yield return (function, $" {name} = {Other} ", [], Sdk(function, (name, Other)));
            yield return (function, $"{name}=@p1", [("@p1", Id.ToString())], Sdk(function, (name, Id)));
            yield return (function, $"{name}=@p", [("@p", Other.ToString("D").ToUpperInvariant())], Sdk(function, (name, Other)));
        }
    }

    private static Request Build(string function, string parameters, Func<string, string?> alias) => function switch
    {
        "RetrieveFormattedImportJobResults" => ImportJobResults(parameters, alias),
        "RetrieveExchangeRate" => ExchangeRate(parameters, alias),
        _ => StringFunction(function, parameters, alias),
    };

    // ---- the tests -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Each input of the fourteen operations that builds a request (each action body form, each function with inline and aliased
    /// values, quoted and unquoted alias values, the patch actions) builds the model twin of today's request: the same name, the same keys
    /// in order, equal values of the same CLR types. An action body today refuses is refused alike (the same exception type and text).
    /// </summary>
    [Fact]
    public void Unbound_requests_are_the_model_twins_of_todays()
    {
        var compared = 0;
        var refused = 0;
        using (new AssertionScope())
        {
            foreach (var (action, json, ieee) in ActionBodies())
            {
                var label = $"{action} {json} ieee={ieee}";
                OrganizationRequest? today = null;
                Request? door = null;
                var todayFault = Thrown(() => today = ActionController.ToRequest(action, Body(json), Store, ieee));
                var doorFault = Thrown(() => door = ActionController.ToDoorRequest(action, Body(json), Store, ieee));
                Describe(doorFault).Should().Be(Describe(todayFault), label);
                if (today is null || door is null)
                {
                    refused++;
                    continue;
                }
                Same(door, today, label);
                compared++;
            }
            foreach (var (function, parameters, query, today) in FunctionInputs())
            {
                var label = $"{function}({parameters}) {string.Join("&", query.Select(q => q.Item1 + "=" + q.Item2))}";
                Same(Build(function, parameters, Query(query)), today, label);
                compared++;
            }
            foreach (var patch in new[] { "CloneAsPatch", "CloneAsSolution" })
            {
                Same(DoorRequest(patch, new ParameterBag()), new OrganizationRequest(patch), patch);
                compared++;
            }
        }
        compared.Should().BeGreaterThan(80);
        refused.Should().BeGreaterThan(10);
    }

    // ---- the publish and solution component actions (S.2f6c5b1) ------------------------------------------------------------------

    /// <summary>A fixed id of the publish and solution component inputs: <c>d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}</c>, 7200 to 7299.</summary>
    private static Guid ComponentFixed(int n) =>
        n is >= 7200 and <= 7299
            ? Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}"))
            : throw new ArgumentOutOfRangeException(nameof(n), n, "The component inputs take the ids 7200 to 7299.");

    /// <summary>A JSON object of <paramref name="properties"/> in their order, a name given twice kept twice.</summary>
    private static string Raw(params (string Name, JsonNode? Value)[] properties) =>
        "{ " + string.Join(", ", properties.Select(p => $"{JsonValue.Create(p.Name).ToJsonString()}: {p.Value?.ToJsonString() ?? "null"}")) + " }";

    /// <summary>One parameter of an operation: its valid value, a value of another JSON type, a first value for "given twice", its annotation.</summary>
    private sealed record ComponentParameter(string Name, Func<JsonNode?> Valid, Func<JsonNode?> OtherType, Func<JsonNode?> First, string Annotation);

    /// <summary>The bodies of an operation that differ from its valid body by one input (as the component probe's <c>faults.txt</c>).</summary>
    private static IEnumerable<string> ByOne(ComponentParameter[] parameters)
    {
        (string, JsonNode?)[] Valid() => [.. parameters.Select(p => (p.Name, p.Valid()))];
        yield return Raw(Valid());
        yield return Raw([.. Valid(), ("Foo", 1)]);
        foreach (var p in parameters)
        {
            yield return Raw([.. parameters.Where(q => q != p).Select(q => (q.Name, q.Valid()))]);
            yield return Raw([.. parameters.Select(q => (q.Name, q == p ? null : q.Valid()))]);
            yield return Raw([.. parameters.Select(q => (q.Name, q == p ? p.OtherType() : q.Valid()))]);
            yield return Raw([.. parameters.SelectMany(q => q == p
                ? new (string, JsonNode?)[] { (q.Name, q.Valid()), (q.Name + "@odata.type", p.Annotation) }
                : new (string, JsonNode?)[] { (q.Name, q.Valid()) })]);
            yield return Raw([.. parameters.Select(q => (q == p ? q.Name.ToLowerInvariant() : q.Name, q.Valid()))]);
            yield return Raw([.. parameters.SelectMany(q => q == p
                ? new (string, JsonNode?)[] { (q.Name, p.First()), (q.Name, q.Valid()) }
                : new (string, JsonNode?)[] { (q.Name, q.Valid()) })]);
            yield return Raw([.. parameters.Reverse().Select(q => (q.Name, q.Valid()))]);
        }
    }

    /// <summary>
    /// The POST bodies of PublishXml, PublishAllXml, AddSolutionComponent and RemoveSolutionComponent: each parameter missing, <c>null</c>,
    /// of another JSON type, with an annotation, in another casing and given twice; an unknown parameter; <c>{}</c> (an empty body is read
    /// as <c>{}</c>); the collection empty, <c>null</c>, not empty and of numbers; <c>SolutionComponent</c> not an object, without its key,
    /// with another property and of another <c>@odata.type</c>; <c>SolutionUniqueName</c> empty and unknown; <c>ParameterXml</c> empty,
    /// malformed and naming an unknown table; with and without <c>IEEE754Compatible</c> (S.2f6c5b1, Decision 6).
    /// </summary>
    private static IEnumerable<(string Action, string Json, bool Ieee754)> ComponentBodies()
    {
        var id = ComponentFixed(7200).ToString("D");
        var unknown = ComponentFixed(7201).ToString("D");
        const int webResource = 61, unsupported = 300;
        JsonObject Component(string key) => new() { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = key };
        ComponentParameter[] publish = [new("ParameterXml", () => "<importexportxml><entities><entity>new_f6c5bcomp</entity></entities></importexportxml>", () => 1, () => "<importexportxml/>", "Edm.String")];
        ComponentParameter[] add =
        [
            new("ComponentId", () => id, () => 1, () => unknown, "Edm.Guid"),
            new("ComponentType", () => webResource, () => "61", () => unsupported, "Edm.Int32"),
            new("SolutionUniqueName", () => "f6c5bsolution", () => 1, () => "f6c5bother", "Edm.String"),
            new("AddRequiredComponents", () => false, () => "false", () => true, "Edm.Boolean"),
            new("DoNotIncludeSubcomponents", () => false, () => 0, () => true, "Edm.Boolean"),
            new("IncludedComponentSettingsValues", () => new JsonArray(), () => "x", () => new JsonArray("x"), "Collection(Edm.String)"),
        ];
        ComponentParameter[] remove =
        [
            new("SolutionComponent", () => Component(id), () => id, () => Component(unknown), $"#{Ns}.solutioncomponent"),
            new("ComponentType", () => webResource, () => "61", () => unsupported, "Edm.Int32"),
            new("SolutionUniqueName", () => "f6c5bsolution", () => 1, () => "f6c5bother", "Edm.String"),
        ];
        (string Name, JsonNode? Value)[] AddWith(params (string Name, JsonNode? Value)[] more) =>
            [("ComponentId", id), ("ComponentType", webResource), ("SolutionUniqueName", "f6c5bsolution"), .. more];
        (string Name, JsonNode? Value)[] RemoveWith(JsonNode? component, string solution = "f6c5bsolution") =>
            [("SolutionComponent", component), ("ComponentType", webResource), ("SolutionUniqueName", solution)];

        var bodies = new List<(string, string)>();
        bodies.AddRange(ByOne(publish).Select(b => ("PublishXml", b)));
        foreach (var xml in new[] { "", "<importexportxml", "<importexportxml><entities><entity>new_f6c5bnosuch</entity></entities></importexportxml>" })
            bodies.Add(("PublishXml", Raw(("ParameterXml", xml))));
        bodies.Add(("PublishXml", "{}"));
        bodies.Add(("PublishXml", Raw(("@odata.context", "x"), ("ParameterXml", "<importexportxml/>"))));
        bodies.Add(("PublishAllXml", "{}"));
        bodies.Add(("PublishAllXml", Raw(("Foo", 1))));
        bodies.Add(("PublishAllXml", Raw(("ParameterXml", "<importexportxml/>"))));
        bodies.Add(("PublishAllXml", Raw(("Foo", 1), ("Foo", 2))));
        bodies.Add(("PublishAllXml", Raw(("@odata.context", "x"))));
        bodies.AddRange(ByOne(add).Select(b => ("AddSolutionComponent", b)));
        foreach (var more in new (string, JsonNode?)[][]
                 {
                     [("IncludedComponentSettingsValues", new JsonArray("x"))], [("IncludedComponentSettingsValues", new JsonArray("a", "b"))],
                     [("IncludedComponentSettingsValues", new JsonArray(1))], [("IncludedComponentSettingsValues", new JsonArray((JsonNode?)null))],
                     [("DoNotIncludeSubcomponents", null)], [("AddRequiredComponents", true), ("DoNotIncludeSubcomponents", true)],
                 })
            bodies.Add(("AddSolutionComponent", Raw(AddWith(more))));
        foreach (var componentId in new[] { "f6c5b", "{" + id + "}", Guid.Empty.ToString("D"), unknown })
            bodies.Add(("AddSolutionComponent", Raw(("ComponentId", componentId), ("ComponentType", webResource), ("SolutionUniqueName", "f6c5bsolution"))));
        bodies.Add(("AddSolutionComponent", Raw(("ComponentId", id), ("ComponentType", 61.5), ("SolutionUniqueName", "f6c5bsolution"))));
        bodies.Add(("AddSolutionComponent", Raw(("ComponentId", id), ("ComponentType", 3), ("SolutionUniqueName", "f6c5bsolution"))));
        foreach (var solution in new[] { "", "f6c5bnosuch", "f6c5bmanaged" })
            bodies.Add(("AddSolutionComponent", Raw(("ComponentId", id), ("ComponentType", webResource), ("SolutionUniqueName", solution))));
        bodies.Add(("AddSolutionComponent", "{}"));
        bodies.AddRange(ByOne(remove).Select(b => ("RemoveSolutionComponent", b)));
        bodies.Add(("RemoveSolutionComponent", Raw(("ComponentId", id), ("ComponentType", webResource), ("SolutionUniqueName", "f6c5bsolution"))));
        foreach (var component in new JsonNode?[]
                 {
                     new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent" },
                     new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = id, ["componenttype"] = webResource },
                     new JsonObject { ["@odata.type"] = $"{Ns}.account", ["solutioncomponentid"] = id },
                     new JsonObject { ["solutioncomponentid"] = id },
                     new JsonObject { ["solutioncomponentid"] = id, ["objectid"] = unknown },
                     new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = "f6c5b" },
                     new JsonObject { ["@odata.type"] = $"{Ns}.solutioncomponent", ["solutioncomponentid"] = null },
                     new JsonArray(id),
                 })
            bodies.Add(("RemoveSolutionComponent", Raw(RemoveWith(component))));
        foreach (var solution in new[] { "", "f6c5bnosuch", "f6c5bmanaged", "Default" })
            bodies.Add(("RemoveSolutionComponent", Raw(RemoveWith(Component(id), solution))));
        bodies.Add(("RemoveSolutionComponent", "{}"));
        foreach (var (action, json) in bodies)
            foreach (var ieee in new[] { false, true })
                yield return (action, json, ieee);
    }

    /// <summary>
    /// Each body of PublishXml, PublishAllXml, AddSolutionComponent and RemoveSolutionComponent (<see cref="ComponentBodies"/>) that builds
    /// a request builds through <see cref="ActionController.ToDoorRequest"/> the model twin of today's request
    /// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/> of <see cref="ActionController.ToRequest"/>): the same name, the same keys in
    /// order, equal values of the same CLR types; each body today refuses is refused alike, the same exception type and text
    /// (S.2f6c5b1, Decision 6).
    /// </summary>
    [Fact]
    public void Component_requests_are_the_model_twins_of_todays()
    {
        var compared = 0;
        var refused = 0;
        var actions = new HashSet<string>();
        using (new AssertionScope())
        {
            foreach (var (action, json, ieee) in ComponentBodies())
            {
                var label = $"{action} {json} ieee={ieee}";
                OrganizationRequest? today = null;
                Request? door = null;
                var todayFault = Thrown(() => today = ActionController.ToRequest(action, Body(json), Store, ieee));
                var doorFault = Thrown(() => door = ActionController.ToDoorRequest(action, Body(json), Store, ieee));
                Describe(doorFault).Should().Be(Describe(todayFault), label);
                if (today is null || door is null)
                {
                    refused++;
                    continue;
                }
                Same(door, today, label);
                actions.Add(action);
                compared++;
            }
        }
        actions.Should().BeEquivalentTo(["PublishXml", "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent"]);
        compared.Should().BeGreaterThan(60);
        refused.Should().BeGreaterThan(60);
    }

    // ---- the option value actions (S.2f6c5b2) -------------------------------------------------------------------------------------

    /// <summary>A <c>Microsoft.Dynamics.CRM.Label</c> body with one localized label.</summary>
    private static JsonObject OptionLabel(string text, int language = 1033) =>
        new() { ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = language }) };

    /// <summary>
    /// The POST bodies of InsertOptionValue and UpdateOptionValue: on the global choice and on a column, each parameter missing,
    /// <c>null</c>, of another JSON type, with an annotation, in another casing and given twice; an unknown parameter; <c>{}</c>;
    /// <c>Label</c> and <c>Description</c> a string, <c>{ "LocalizedLabels": 5 }</c>, <c>[]</c>, <c>{ "LocalizedLabels": null }</c>,
    /// a localized label <c>null</c>, without text, with a <c>null</c> text, with <c>LanguageCode</c> 0 or without it, with
    /// <c>UserLocalizedLabel</c>, <c>IsManaged</c>, <c>MetadataId</c>, <c>HasChanged</c>, <c>@odata.type</c> annotations and an unknown
    /// property, in two languages; <c>ParentValues</c> <c>[]</c>, <c>[1]</c>, <c>["a"]</c>; <c>ExternalValue</c> <c>null</c> and
    /// <c>"x"</c>; <c>IsHidden</c> <c>false</c> and <c>true</c>; a malformed and a lower case colour; both <c>OptionSetName</c> and the
    /// column, neither; with and without <c>IEEE754Compatible</c> (S.2f6c5b2, Decision 7).
    /// </summary>
    private static IEnumerable<(string Action, string Json, bool Ieee754)> OptionBodies()
    {
        var bodies = new List<(string, string)>();
        foreach (var update in new[] { false, true })
        {
            var action = update ? "UpdateOptionValue" : "InsertOptionValue";
            ComponentParameter[] common =
            [
                new("Color", () => "#0078D4", () => 5, () => "#FFFFFF", "Edm.String"),
                new("ExternalValue", () => "x", () => true, () => "y", "Edm.String"),
                new("IsHidden", () => false, () => "false", () => true, "Edm.Boolean"),
                new("Value", () => 100000000, () => "100000000", () => 100000001, "Edm.Int32"),
                new("Label", () => OptionLabel("L"), () => "L", () => OptionLabel("First"), $"#{Ns}.Label"),
                new("Description", () => OptionLabel("D"), () => new JsonArray(), () => OptionLabel("First"), $"#{Ns}.Label"),
                .. update ? (ComponentParameter[])[new("MergeLabels", () => true, () => 1, () => false, "Edm.Boolean")] : [],
                new("ParentValues", () => new JsonArray(), () => new JsonArray("a"), () => new JsonArray(1), "Collection(Edm.Int32)"),
                new("SolutionUniqueName", () => "f6c5b2solution", () => 1, () => "f6c5b2other", "Edm.String"),
            ];
            ComponentParameter[] global = [new("OptionSetName", () => "new_f6c5b2choice", () => 1, () => "new_f6c5b2other", "Edm.String"), .. common];
            ComponentParameter[] column =
            [
                new("EntityLogicalName", () => "new_f6c5b2opt", () => 1, () => "account", "Edm.String"),
                new("AttributeLogicalName", () => "new_f6c5b2pick", () => false, () => "new_f6c5b2multi", "Edm.String"),
                .. common,
            ];
            bodies.AddRange(ByOne(global).Select(b => (action, b)));
            bodies.AddRange(ByOne(column).Select(b => (action, b)));

            (string Name, JsonNode? Value)[] With(params (string Name, JsonNode? Value)[] more) =>
                [("OptionSetName", "new_f6c5b2choice"), .. update ? (ValueTuple<string, JsonNode?>[])[("Value", 100000000), ("MergeLabels", true)] : [], .. more];
            var labels = new JsonNode?[]
            {
                "L", 5, new JsonArray(), new JsonObject(), JsonNode.Parse("""{ "LocalizedLabels": 5 }"""),
                JsonNode.Parse("""{ "LocalizedLabels": null }"""), JsonNode.Parse("""{ "LocalizedLabels": [] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [null] }"""), JsonNode.Parse("""{ "LocalizedLabels": [5] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "LanguageCode": 1033 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": null, "LanguageCode": 1033 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "", "LanguageCode": 1033 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 0 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": -1 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L" }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": "1033" }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": 5, "LanguageCode": 1033 }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }, { "Label": "Lf", "LanguageCode": 1036 }] }"""),
                JsonNode.Parse("""
                    { "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }],
                      "UserLocalizedLabel": { "Label": "U", "LanguageCode": 1033 } }
                    """),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }], "UserLocalizedLabel": null }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }], "UserLocalizedLabel": { "Label": "U" } }"""),
                JsonNode.Parse("""
                    { "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033, "IsManaged": true,
                                            "MetadataId": "d0d0d0d0-0000-4000-8000-00f6c5b27200", "HasChanged": false }] }
                    """),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033, "IsManaged": null, "MetadataId": null }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033, "MetadataId": "x" }] }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }], "IsManaged": true }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }], "Foo": 1 }"""),
                JsonNode.Parse("""{ "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033, "Foo": 1 }] }"""),
                JsonNode.Parse("""
                    { "@odata.type": "#Microsoft.Dynamics.CRM.Label",
                      "LocalizedLabels": [{ "@odata.type": "#Microsoft.Dynamics.CRM.LocalizedLabel", "Label": "L", "LanguageCode": 1033 }] }
                    """),
                JsonNode.Parse("""{ "@odata.type": "Microsoft.Dynamics.CRM.Label", "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }] }"""),
                JsonNode.Parse("""{ "@odata.type": "#Microsoft.Dynamics.CRM.LocalizedLabel", "LocalizedLabels": [] }"""),
                JsonNode.Parse("""{ "localizedlabels": [{ "label": "L", "languagecode": 1033 }] }"""),
            };
            foreach (var label in labels)
            {
                bodies.Add((action, Raw(With(("Label", label?.DeepClone())))));
                bodies.Add((action, Raw(With(("Label", OptionLabel("L")), ("Description", label?.DeepClone())))));
            }
            foreach (var parents in new JsonNode?[] { new JsonArray(), new JsonArray(1), new JsonArray("a"), new JsonArray(1, 2), new JsonArray((JsonNode?)null) })
                bodies.Add((action, Raw(With(("Label", OptionLabel("L")), ("ParentValues", parents)))));
            foreach (var external in new JsonNode?[] { null, "x", "" })
                bodies.Add((action, Raw(With(("Label", OptionLabel("L")), ("ExternalValue", external)))));
            foreach (var hidden in new JsonNode?[] { false, true, null })
                bodies.Add((action, Raw(With(("Label", OptionLabel("L")), ("IsHidden", hidden)))));
            foreach (var color in new JsonNode?[] { "red", "#0078d4", "#0078D4", "", null, "#12345" })
                bodies.Add((action, Raw(With(("Label", OptionLabel("L")), ("Color", color)))));
            bodies.Add((action, Raw(With(("EntityLogicalName", "new_f6c5b2opt"), ("AttributeLogicalName", "new_f6c5b2pick"), ("Label", OptionLabel("L"))))));
            bodies.Add((action, Raw([.. With(("Label", OptionLabel("L"))).Where(p => p.Name != "OptionSetName")])));
            foreach (var (table, attribute) in new[] { ("new_f6c5b2opt", "new_f6c5b2text"), ("new_f6c5b2opt", "new_f6c5b2flag"),
                                                       ("new_f6c5b2opt", "statecode"), ("new_f6c5b2nosuch", "new_nosuch") })
                bodies.Add((action, Raw([.. With(("EntityLogicalName", table), ("AttributeLogicalName", attribute), ("Label", OptionLabel("L")))
                    .Where(p => p.Name != "OptionSetName")])));
            bodies.Add((action, Raw(("OptionSetName", "new_f6c5b2nosuch"), ("Value", 5), ("Label", OptionLabel("L")), ("MergeLabels", true))));
            bodies.Add((action, "{}"));
            bodies.Add((action, Raw(("@odata.context", "x"))));
        }
        foreach (var (action, json) in bodies)
            foreach (var ieee in new[] { false, true })
                yield return (action, json, ieee);
    }

    /// <summary>
    /// Each body of InsertOptionValue and UpdateOptionValue (<see cref="OptionBodies"/>) that builds a request builds through
    /// <see cref="ActionController.ToDoorRequest"/> the model twin of today's request (<see cref="SdkMessages.ToModel(OrganizationRequest)"/>
    /// of <see cref="ActionController.ToRequest"/>, each SDK <see cref="Label"/> as its model <c>SdkTwin.Model(label)</c>, the conversion of
    /// the SDK member's shim): the same name, the same keys in order, equal values of the same CLR types; each body today refuses is
    /// refused alike, the same exception type and text (S.2f6c5b2, Decision 7).
    /// </summary>
    [Fact]
    public void Option_requests_are_the_model_twins_of_todays()
    {
        var compared = 0;
        var refused = 0;
        var labels = 0;
        var actions = new HashSet<string>();
        using (new AssertionScope())
        {
            foreach (var (action, json, ieee) in OptionBodies())
            {
                var label = $"{action} {json} ieee={ieee}";
                OrganizationRequest? today = null;
                Request? door = null;
                var todayFault = Thrown(() => today = ActionController.ToRequest(action, Body(json), Store, ieee));
                var doorFault = Thrown(() => door = ActionController.ToDoorRequest(action, Body(json), Store, ieee));
                Describe(doorFault).Should().Be(Describe(todayFault), label);
                if (today is null || door is null)
                {
                    refused++;
                    continue;
                }
                var expected = today.ToModel();
                door.Name.Should().Be(expected.Name, label);
                door.Name.Should().Be(today.RequestName, label);
                door.Parameters.Keys.Should().Equal(expected.Parameters.Keys, label);
                foreach (var (key, sdkValue) in expected.Parameters)
                {
                    var value = sdkValue is Label sdkLabel ? Xrmd.Metadata.Sdk.SdkTwin.Model(sdkLabel) : sdkValue;
                    if (sdkValue is Label) labels++;
                    (door.Parameters[key]?.GetType()).Should().Be(value?.GetType(), $"{label}: {key}");
                    door.Parameters[key].Should().BeEquivalentTo(value, o => o.WithStrictOrdering().RespectingRuntimeTypes(), $"{label}: {key}");
                }
                actions.Add(action);
                compared++;
            }
        }
        actions.Should().BeEquivalentTo(["InsertOptionValue", "UpdateOptionValue"]);
        compared.Should().BeGreaterThan(100);
        refused.Should().BeGreaterThan(100);
        labels.Should().BeGreaterThan(100);
    }

    /// <summary>
    /// A function input with two faults answers today's first text: an unknown parameter and a missing one; a parameter given twice and
    /// an alias without a value, in both orders.
    /// </summary>
    [Fact]
    public void First_fault_is_todays()
    {
        using (new AssertionScope())
        {
            foreach (var function in new[] { "GetAutoNumberSeed", "GetNextAutoNumberValue" })
            {
                Fault(() => Build(function, "Foo='x'", Query()),
                    $"The parameter 'Foo' is not a valid parameter for the function '{function}'.");
                Fault(() => Build(function, $"EntityName='{Table}',Foo='x'", Query()),
                    $"The parameter 'Foo' is not a valid parameter for the function '{function}'.");
                Fault(() => Build(function, $"EntityName='{Table}'", Query()),
                    $"Required parameter 'AttributeName' of function '{function}' is missing.");
                Fault(() => Build(function, "", Query()), $"Required parameter 'EntityName' of function '{function}' is missing.");
                Fault(() => Build(function, $"EntityName='{Table}',EntityName=@x", Query()),
                    $"The parameter 'EntityName' of function '{function}' is given more than once.");
                Fault(() => Build(function, $"EntityName=@x,EntityName='{Table}'", Query()),
                    $"Parameter alias '@x' of function '{function}' has no value.");
                Fault(() => Build(function, $"EntityName={Table},AttributeName=@x", Query()),
                    $"The parameter 'EntityName' of function '{function}' must be an Edm.String ('text').");
                Fault(() => Build(function, "EntityName,AttributeName='x'", Query()),
                    $"The parameter 'EntityName' is not a valid parameter for the function '{function}'.");
            }
            foreach (var (function, name) in new[] { ("RetrieveFormattedImportJobResults", "ImportJobId"), ("RetrieveExchangeRate", "TransactionCurrencyId") })
            {
                Fault(() => Build(function, "Foo=1", Query()), $"Invalid parameters 'Foo=1' for function {function}: expected {name}=<guid>.");
                Fault(() => Build(function, "", Query()), $"Invalid parameters '' for function {function}: expected {name}=<guid>.");
                Fault(() => Build(function, $"{name}={Id},{name}=@x", Query()),
                    $"Invalid {name} '{Id},{name}=@x' for function {function}: a GUID is expected.");
                Fault(() => Build(function, $"{name}=@x,{name}={Id}", Query()),
                    $"Parameter alias '@x,{name}={Id}' of function {function} has no value.");
                Fault(() => Build(function, $"{name}=@x", Query()), $"Parameter alias '@x' of function {function} has no value.");
                Fault(() => Build(function, $"{name}=@x", Query(("@x", "f6c5a"))), $"Invalid {name} 'f6c5a' for function {function}: a GUID is expected.");
            }
        }
    }

    /// <summary>
    /// <c>PostAsync</c> sends each of the door actions to the organization service's model door (<c>ExecuteAsync(Request)</c>,
    /// never the SDK member), and <c>PatchAsync</c> each patch action; the actions not on the door yet still reach the SDK member
    /// (<c>ExecuteAsync(OrganizationRequest)</c>). The service is an uninitialized <see cref="Xrmd.Core.OrganizationService"/>: its first
    /// check fails on the missing collaborator, and the fault's stack shows which member was entered (S.2f6c5a, Decision 6). PublishXml,
    /// PublishAllXml, AddSolutionComponent and RemoveSolutionComponent are door actions now (S.2f6c5b1, Decision 6), and InsertOptionValue
    /// and UpdateOptionValue too (S.2f6c5b2, Decision 8), so fourteen actions reach the door; DeleteAndPromote remains the example of the
    /// SDK member.
    /// </summary>
    [Fact]
    public async Task Door_posts_reach_the_model_door()
    {
        var service = (Xrmd.Core.OrganizationService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Xrmd.Core.OrganizationService));
        var token = "f6c5a-token";
        (string Action, string Json, bool Door)[] posts =
        [
            ("InitializeFileBlocksUpload", $$"""{ "Target": {{Target(Id)}}, "FileName": "f6c5a.txt", "FileAttributeName": "new_doc" }""", true),
            ("UploadBlock", $$"""{ "BlockId": "ZjZjNWEtYmxvY2s=", "BlockData": "AQID", "FileContinuationToken": "{{token}}" }""", true),
            ("CommitFileBlocksUpload", $$"""{ "FileName": "f6c5a.txt", "BlockList": ["a"], "FileContinuationToken": "{{token}}" }""", true),
            ("InitializeFileBlocksDownload", $$"""{ "Target": {{Target(Id)}}, "FileAttributeName": "new_doc" }""", true),
            ("DownloadBlock", $$"""{ "Offset": 0, "BlockLength": 600, "FileContinuationToken": "{{token}}" }""", true),
            ("DeleteFile", $$"""{ "FileId": "{{Id}}" }""", true),
            ("SetAutoNumberSeed", $$"""{ "EntityName": "{{Table}}", "AttributeName": "{{Column}}", "Value": 2500 }""", true),
            ("GetTrackingTokenEmail", "{}", true),
            ("UpdateOptionValue", """{ "EntityLogicalName": "account", "AttributeLogicalName": "x", "Value": 1 }""", true),
            ("InsertOptionValue", """{ "OptionSetName": "x", "Label": { "LocalizedLabels": [{ "Label": "L", "LanguageCode": 1033 }] } }""", true),
            ("DeleteAndPromote", """{ "UniqueName": "f6c5a" }""", false),
            ("PublishAllXml", "{}", true),
            ("PublishXml", """{ "ParameterXml": "<importexportxml/>" }""", true),
            ("AddSolutionComponent", $$"""{ "ComponentId": "{{Id}}", "ComponentType": 61, "SolutionUniqueName": "f6c5a" }""", true),
            ("RemoveSolutionComponent", $$"""{ "SolutionComponent": { "@odata.type": "{{Ns}}.solutioncomponent", "solutioncomponentid": "{{Id}}" }, "ComponentType": 61, "SolutionUniqueName": "f6c5a" }""", true),
        ];
        var doors = 0;
        using (new AssertionScope())
        {
            foreach (var (action, json, door) in posts)
            {
                var fault = await Thrown(() => (Task)Call(Method("PostAsync"), Context(json), service, Store, Operation(action))!);
                Entered(fault, action).Should().Be(door ? "model door" : "SDK member", action);
                if (door) doors++;
            }
            foreach (var patch in new[] { "CloneAsPatch", "CloneAsSolution" })
            {
                var fault = await Thrown(() => (Task)Call(Method("PatchAsync"), Context(""), service, Enum.Parse(DoorMessage, patch))!);
                Entered(fault, patch).Should().Be("model door", patch);
            }
        }
        doors.Should().Be(14);
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext Context(string json)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        return context;
    }

    /// <summary>Which member of the organization service the fault's stack entered: its model door or its SDK member.</summary>
    private static string Entered(Exception? fault, string label)
    {
        fault.Should().NotBeNull(label);
        var stack = fault!.StackTrace ?? "";
        var model = stack.Contains("OrganizationService.ExecuteModelAsync(", StringComparison.Ordinal);
        var sdk = stack.Contains("OrganizationService.ExecuteAsync(OrganizationRequest", StringComparison.Ordinal);
        return (model, sdk) switch
        {
            (true, false) => "model door",
            (false, true) => "SDK member",
            _ => $"unknown ({fault.GetType().Name}: {stack})",
        };
    }

    private static async Task<Exception?> Thrown(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    /// <summary><paramref name="door"/> is <see cref="SdkMessages.ToModel(OrganizationRequest)"/> of <paramref name="today"/>.</summary>
    private static void Same(Request door, OrganizationRequest today, string label)
    {
        var expected = today.ToModel();
        door.Name.Should().Be(expected.Name, label);
        door.Name.Should().Be(today.RequestName, label);
        door.Parameters.Keys.Should().Equal(expected.Parameters.Keys, label);
        foreach (var (key, value) in expected.Parameters)
        {
            (door.Parameters[key]?.GetType()).Should().Be(value?.GetType(), $"{label}: {key}");
            door.Parameters[key].Should().BeEquivalentTo(value, o => o.WithStrictOrdering().RespectingRuntimeTypes(), $"{label}: {key}");
        }
    }

    private static void Fault(Func<Request> build, string text)
    {
        var fault = Thrown(() => build());
        fault.Should().BeOfType<XrmdFaultException>(text);
        var x = (XrmdFaultException)fault!;
        x.HttpStatus.Should().Be(400, text);
        x.Message.Should().Be(text);
    }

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

    private static string Describe(Exception? e) => e switch
    {
        null => "none",
        XrmdFaultException x => $"{x.GetType().Name} {x.ErrorCode} {x.HttpStatus} {x.Message}",
        _ => $"{e.GetType().Name} {e.Message}",
    };
}
