using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Solution;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// The SDK request <c>ActionController</c> built for an action's JSON body before every action moved to the organization service's model
/// door, frozen as the reference of the request twin tests (S.2f6c5c, Decision 8): the loop of today's
/// <c>ToRequest(Operation, JsonObject, IMetadataStore, bool)</c> with its SDK value readers written out (<c>ReadLabel</c>,
/// <c>ReadEntityCollection</c>, <c>ReadSolutionParameters</c>, the SDK entity reference as <see cref="SdkRecords.ToSdk(Xrmd.Model.Records.RecordReference)"/>
/// of the model reference), the readers that do not depend on the kind of request (<c>ReadBoolean</c>, <c>ReadInt64</c>, <c>ReadGuid</c>,
/// <c>ReadText</c>, <c>ReadBinary</c>, <c>SolutionComponentId</c>, <c>ReadRecordReference</c>) still the controller's own, called by
/// reflection; and the mapping of an SDK value to the model value the Web API reads for it (<see cref="DoorValueOf"/>).
/// </summary>
internal static class ActionRequestsAsBefore
{
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string ODataType = "@odata.type";

    private static readonly Type Controller = typeof(ActionController);

    private sealed record ParameterView(object Raw, string Name, string Kind, bool Nullable, string? Refusal, bool NullIsEmpty)
    {
        public bool WebApiOnly => Refusal is not null;
    }

    private sealed record OperationView(object Raw, string Name, bool IsFunction, ParameterView[] Parameters);

    private static T Get<T>(object instance, string property) =>
        (T)instance.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.GetValue(instance)!;

    private static readonly OperationView[] Operations =
    [
        .. ((Array)Controller.GetField("Operations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Cast<object>()
            .Select(o => new OperationView(o, Get<string>(o, "Name"), Get<bool>(o, "IsFunction"),
                [.. Get<Array>(o, "Parameters").Cast<object>().Select(p => new ParameterView(p, Get<string>(p, "Name"), Get<object>(p, "Kind").ToString()!,
                    Get<bool>(p, "Nullable"), (string?)p.GetType().GetProperty("Refusal")!.GetValue(p), Get<bool>(p, "NullIsEmpty")))])),
    ];

    /// <summary>The controller's private static <paramref name="name"/> of <paramref name="arity"/> parameters whose first is an <c>Operation</c>.</summary>
    private static MethodInfo Private(string name, int arity) =>
        Controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static).SingleOrDefault(m => m.Name == name && m.GetParameters().Length == arity
            && m.GetParameters()[0].ParameterType.Name == "Operation")
        ?? throw new InvalidOperationException($"ActionController.{name} ({arity} parameters) not found");

    private static readonly MethodInfo TypeNameMethod =
        Controller.GetMethod("TypeName", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string)])
        ?? throw new InvalidOperationException("ActionController.TypeName not found");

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

    /// <summary>
    /// The SDK request of action <paramref name="action"/> for its JSON <paramref name="body"/>, as <c>ActionController.ToRequest</c> built
    /// it: each parameter in the body's order, annotations skipped, an unknown parameter refused, a <c>null</c> of a nullable parameter
    /// left unset (an empty string for a parameter that reads <c>null</c> as a clear), a Web API-only option refused when set, the
    /// <c>SolutionComponent</c> of RemoveSolutionComponent read as <c>ComponentId</c>, each value of the SDK's type.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="action"/> is not an action of the controller.</exception>
    /// <exception cref="XrmdFaultException">400, as the controller's readers answer.</exception>
    internal static OrganizationRequest ToRequest(string action, JsonObject body, IMetadataStore store, bool ieee754Compatible = false)
    {
        var operation = Operations.FirstOrDefault(o => o.Name == action && !o.IsFunction)
                        ?? throw new ArgumentException($"'{action}' is not an action of this controller.", nameof(action));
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
                if (ReadBoolean(operation, parameter, node)) throw XrmdFaultException.InvalidArgument(parameter.Refusal!);
                continue;
            }
            if (parameter.Kind == "SolutionComponent")
                request["ComponentId"] = Call(Private("SolutionComponentId", 3), operation.Raw, parameter.Raw, node);
            else
                request[name] = ReadValue(operation, parameter, node, store, ieee754Compatible);
        }
        return request;
    }

    /// <summary>The SDK value of <paramref name="parameter"/> (the SDK side of the controller's <c>ReadValue</c>, written out).</summary>
    private static object ReadValue(OperationView operation, ParameterView parameter, JsonNode node, IMetadataStore store, bool ieee754Compatible) =>
        parameter.Kind switch
        {
            "EntityReference" => SdkRecords.ToSdk((Xrmd.Model.Records.RecordReference)Call(Private("ReadRecordReference", 4), operation.Raw, parameter.Raw, node, store)!),
            "Boolean" => ReadBoolean(operation, parameter, node),
            "Int32" => node is JsonValue v && v.TryGetValue<int>(out var number) ? number : throw Invalid(operation, parameter, "must be an Edm.Int32"),
            "Int64" => Call(Private("ReadInt64", 4), operation.Raw, parameter.Raw, node, ieee754Compatible)!,
            "Guid" => ReadGuid(operation, parameter, node),
            "String" => Call(Private("ReadText", 4), operation.Raw, parameter.Raw, node, "must be an Edm.String")!,
            "Binary" => Call(Private("ReadBinary", 3), operation.Raw, parameter.Raw, node)!,
            "StringCollection" => node is JsonArray strings
                ? strings.Select(s => s is JsonValue sv && sv.TryGetValue<string>(out var text) ? text
                    : throw Invalid(operation, parameter, "must be a Collection(Edm.String)")).ToArray()
                : throw Invalid(operation, parameter, "must be a Collection(Edm.String)"),
            "EntityCollection" => ReadEntityCollection(operation, parameter, node),
            "SolutionParameters" => ReadSolutionParameters(operation, parameter, node),
            "LayerDesiredOrder" => node is JsonObject
                ? new LayerDesiredOrder()
                : throw Invalid(operation, parameter, $"must be a {Ns}.LayerDesiredOrder object"),
            "ExportComponentsParams" => node is JsonObject
                ? new ExportComponentsParams()
                : throw Invalid(operation, parameter, $"must be a {Ns}.ExportComponentsParams object"),
            "Label" => ReadLabel(operation, parameter, node),
            "Int32Collection" => node is JsonArray numbers
                ? numbers.Select(n => n is JsonValue nv && nv.TryGetValue<int>(out var item) ? item
                    : throw Invalid(operation, parameter, "must be a Collection(Edm.Int32)")).ToArray()
                : throw Invalid(operation, parameter, "must be a Collection(Edm.Int32)"),
            _ => throw new InvalidOperationException($"Unhandled parameter kind {parameter.Kind}."),
        };

    private static bool ReadBoolean(OperationView operation, ParameterView parameter, JsonNode node) =>
        (bool)Call(Private("ReadBoolean", 3), operation.Raw, parameter.Raw, node)!;

    private static Guid ReadGuid(OperationView operation, ParameterView parameter, JsonNode node) =>
        (Guid)Call(Private("ReadGuid", 3), operation.Raw, parameter.Raw, node)!;

    /// <summary>The controller's parameter <paramref name="parameter"/> under another name (the name a nested property's fault gives).</summary>
    private static ParameterView Renamed(ParameterView parameter, string name)
    {
        var raw = parameter.Raw.GetType().GetMethod("<Clone>$")!.Invoke(parameter.Raw, null)!;
        raw.GetType().GetProperty("Name")!.SetValue(raw, name);
        return parameter with { Raw = raw, Name = name };
    }

    /// <summary>Today's <c>ReadLabel</c>: a <c>Microsoft.Dynamics.CRM.Label</c> as the SDK's <see cref="Label"/>.</summary>
    private static Label ReadLabel(OperationView operation, ParameterView parameter, JsonNode node)
    {
        var expected = $"must be a {Ns}.Label object ({{ \"LocalizedLabels\": [{{ \"Label\": \"…\", \"LanguageCode\": 1033 }}] }})";
        if (node is not JsonObject) throw Invalid(operation, parameter, expected);
        Label? label;
        try
        {
            label = System.Text.Json.JsonSerializer.Deserialize<Label>(node, MetadataSerializer.Options);
        }
        catch (System.Text.Json.JsonException)
        {
            throw Invalid(operation, parameter, expected);
        }
        if (label is null || label.LocalizedLabels.Any(l => l is null || l.Label is null || l.LanguageCode <= 0))
            throw Invalid(operation, parameter, expected);
        return label;
    }

    /// <summary>Today's <c>ReadEntityCollection</c>: one SDK <see cref="Entity"/> per object, of the entity its <c>@odata.type</c> names.</summary>
    private static EntityCollection ReadEntityCollection(OperationView operation, ParameterView parameter, JsonNode node)
    {
        if (node is not JsonArray items) throw Invalid(operation, parameter, $"must be a Collection({Ns}.crmbaseentity)");
        var collection = new EntityCollection();
        foreach (var item in items)
        {
            if (item is not JsonObject entity) throw Invalid(operation, parameter, $"must be a Collection({Ns}.crmbaseentity)");
            var type = entity[ODataType] is JsonValue t && t.TryGetValue<string>(out var typeName) ? (string)Call(TypeNameMethod, typeName)! : null;
            collection.Entities.Add(type is null ? new Entity() : new Entity(type));
        }
        return collection;
    }

    /// <summary>Today's <c>ReadSolutionParameters</c>: the SDK's <see cref="SolutionParameters"/>, the two properties it does not carry refused when set.</summary>
    private static SolutionParameters ReadSolutionParameters(OperationView operation, ParameterView parameter, JsonNode node)
    {
        if (node is not JsonObject properties) throw Invalid(operation, parameter, $"must be a {Ns}.SolutionParameters object");
        var result = new SolutionParameters();
        foreach (var (name, value) in properties)
        {
            switch (name)
            {
                case ODataType:
                    break;
                case "StageSolutionUploadId":
                    if (value is not null) result.StageSolutionUploadId = ReadGuid(operation, Renamed(parameter, $"{parameter.Name}/{name}"), value);
                    break;
                case "SolutionComponentOptions":
                    if (value is JsonArray options)
                        result.SolutionComponentOptions = options.Select(_ => new SolutionComponentOption()).ToList();
                    else if (value is not null)
                        throw Invalid(operation, Renamed(parameter, $"{parameter.Name}/{name}"), $"must be a Collection({Ns}.SolutionComponentOption)");
                    break;
                case "DeployMissingPackagesBeforeSolutionImport":
                    if (value is not null && ReadBoolean(operation, Renamed(parameter, $"{parameter.Name}/{name}"), value))
                        throw XrmdFaultException.InvalidArgument(SolutionImporter.SolutionParametersNotSupported);
                    break;
                case "PackageHistoryReference":
                    if (value is not null) throw XrmdFaultException.InvalidArgument(SolutionImporter.SolutionParametersNotSupported);
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument(
                        $"The property '{name}' of parameter '{parameter.Name}' is not a property of {Ns}.SolutionParameters.");
            }
        }
        return result;
    }

    private static XrmdFaultException Invalid(OperationView operation, ParameterView parameter, string problem) =>
        XrmdFaultException.InvalidArgument($"The parameter '{parameter.Name}' of operation '{operation.Name}' {problem}.");

    /// <summary>
    /// The model value the Web API reads for the SDK value <paramref name="sdkValue"/> the frozen builder reads (S.2f6c5c, Decision 6;
    /// the SDK's <c>StageSolutionUploadId</c> is a non-nullable id, so its empty value stands for no id): an SDK <see cref="Label"/> is its <see cref="SdkTwin.Model(Label)"/>; an
    /// <see cref="EntityCollection"/> what <see cref="SdkMessages.ToModel(OrganizationRequest)"/> makes of it; a
    /// <see cref="SolutionParameters"/> a <see cref="SolutionStagingValue"/> (the empty id read as no id, since the SDK's id is not
    /// nullable; one <see cref="OpaqueValue"/> per component option, or <c>null</c>); a <see cref="LayerDesiredOrder"/> or an
    /// <see cref="ExportComponentsParams"/> an <see cref="OpaqueValue"/> of that name; any other value as
    /// <see cref="SdkMessages.ToModel(OrganizationRequest)"/> gives it. The same mapping as <c>SolutionRequestTwinTests</c> and
    /// <c>OrganizationSolutionDoorTests</c>.
    /// </summary>
    internal static object? DoorValueOf(object? sdkValue) => sdkValue switch
    {
        Label label => SdkTwin.Model(label),
        SolutionParameters p => new SolutionStagingValue
        {
            StagedUploadId = p.StageSolutionUploadId == Guid.Empty ? null : p.StageSolutionUploadId,
            ComponentOptions = p.SolutionComponentOptions?.Select(_ => new OpaqueValue("SolutionComponentOption")).ToList(),
        },
        LayerDesiredOrder => new OpaqueValue("LayerDesiredOrder"),
        ExportComponentsParams => new OpaqueValue("ExportComponentsParams"),
        _ => new OrganizationRequest("value") { ["value"] = sdkValue }.ToModel().Parameters["value"],
    };

    /// <summary>
    /// <paramref name="doorValue"/> as it is compared with <see cref="DoorValueOf"/>: a <see cref="SolutionStagingValue"/> whose
    /// <see cref="SolutionStagingValue.StagedUploadId"/> is the empty id compared as one with no id, the one value the SDK's non-nullable
    /// id cannot tell apart, since <c>StageSolutionUploadId</c> is a <see cref="Guid"/>, not a <c>Guid?</c> (S.2f6c5c, Decision 6); any
    /// other value itself.
    /// </summary>
    internal static object? Compared(object? doorValue) => doorValue is SolutionStagingValue { StagedUploadId: { } id } staging && id == Guid.Empty
        ? new SolutionStagingValue { StagedUploadId = null, ComponentOptions = staging.ComponentOptions }
        : doorValue;
}
