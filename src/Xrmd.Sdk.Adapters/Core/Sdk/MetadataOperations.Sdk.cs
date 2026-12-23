using System.Runtime.ExceptionServices;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline;

namespace Xrmd.Core;

/// <summary>
/// The SDK half of <see cref="MetadataOperations"/>, an extension class (S.2i3a, Decision 2): its SDK member, an edge (S.2f6d1,
/// Decision 5). A write message is read in (<see cref="ModelRequestOf(OrganizationRequest)"/>), run by the model entry and answered as
/// today's typed response; the metadata reads are answered here on the model (<see cref="ReadSdk"/>). It moves to the adapters in
/// S.2i3c.
/// </summary>
public static class MetadataOperationsSdk
{
    /// <summary>
    /// A value the SDK member was given for a definition parameter that it refuses but the model body would take (a model definition): the
    /// edge hands it on as this mark, which is no model type, so the body refuses it with the SDK member's text (S.2f6d1, Decision 5).
    /// Only the SDK half names it, so it moved here from the model half (S.2i3a, Decision 3).
    /// </summary>
    /// <param name="TypeName">The CLR type name of the value the SDK member was given.</param>
    private sealed record NotAnSdkDefinition(string TypeName);

    /// <summary>
    /// Runs the metadata message <paramref name="request"/> for <paramref name="caller"/>. A write message
    /// (<see cref="MetadataOperations.IsModelMessage"/>) is read in (<see cref="ModelRequestOf"/>), run by the model entry
    /// (<see cref="MetadataOperations.ExecuteAsync(Xrmd.Model.Messages.Request, Caller, DataSession?, CancellationToken)"/>) and answered as today's typed
    /// response (S.2f6d1, Decision 5): it runs in <paramref name="session"/> when given (its owner commits and reports the outcome;
    /// publishing is then a no-op) and in a transaction of its own otherwise. Without a session, unknown components are 404
    /// ObjectDoesNotExist and existing ones (on create) 412 DuplicateRecord, checked against the published metadata; in a session the
    /// store checks them against the session's own view (unknown components are 400). A metadata read is answered on the model
    /// (<see cref="ReadSdk"/>).
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter or a component that
    /// cannot be deleted; 404; 412.</exception>
    /// <exception cref="InvalidOperationException">A write in a session without a transaction.</exception>
    /// <exception cref="NotSupportedException">Not a metadata message.</exception>
    public static async Task<OrganizationResponse> ExecuteAsync(this MetadataOperations ops, OrganizationRequest request, Caller caller,
        DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        // Every write message: the request read in, the model body, then today's typed response named as the canonical message
        // (S.2f6c5b1, Decision 3; S.2f6c5b2, Decision 4; S.2f6d1, Decision 5).
        if (MetadataOperations.IsModelMessage(request.RequestName))
            return TypedOf(await ops.ExecuteAsync(ModelRequestOf(request), caller, session, ct));
        if (MetadataOperations.ReadMessages.Contains(request.RequestName ?? "")) return ReadSdk(ops.Store, request);
        throw new NotSupportedException($"Request '{request.RequestName}' is not a metadata message.");
    }

    /// <summary>
    /// Today's typed response of a model entry's <paramref name="response"/>: the typed response of its name, with
    /// <c>ResponseName</c> the model response's name and the results copied in their order (S.2f6c5b1, Decision 3; S.2f6c5b2, Decision 4;
    /// S.2f6d1, Decision 5).
    /// </summary>
    /// <exception cref="InvalidOperationException">A name that is not one of the model entry's messages.</exception>
    private static OrganizationResponse TypedOf(Xrmd.Model.Messages.Response response)
    {
        OrganizationResponse typed = response.Name switch
        {
            "CreateEntity" => new CreateEntityResponse(),
            "CreateAttribute" => new CreateAttributeResponse(),
            "CreateOneToMany" => new CreateOneToManyResponse(),
            "CreateManyToMany" => new CreateManyToManyResponse(),
            "CreateCustomerRelationships" => new CreateCustomerRelationshipsResponse(),
            "CreateOptionSet" => new CreateOptionSetResponse(),
            "UpdateEntity" => new UpdateEntityResponse(),
            "UpdateAttribute" => new UpdateAttributeResponse(),
            "UpdateOptionSet" => new UpdateOptionSetResponse(),
            "DeleteEntity" => new DeleteEntityResponse(),
            "DeleteAttribute" => new DeleteAttributeResponse(),
            "DeleteRelationship" => new DeleteRelationshipResponse(),
            "DeleteOptionSet" => new DeleteOptionSetResponse(),
            "PublishXml" => new PublishXmlResponse(),
            "PublishAllXml" => new PublishAllXmlResponse(),
            "AddSolutionComponent" => new AddSolutionComponentResponse(),
            "RemoveSolutionComponent" => new RemoveSolutionComponentResponse(),
            "InsertOptionValue" => new InsertOptionValueResponse(),
            "UpdateOptionValue" => new UpdateOptionValueResponse(),
            _ => throw new InvalidOperationException(
                $"The model entry answered '{response.Name}', which is not one of its messages (S.2f6c5b1, Decision 3; S.2f6c5b2, Decision 4; S.2f6d1, Decision 5)."),
        };
        typed.ResponseName = response.Name;
        foreach (var (key, value) in response.Results) typed.Results[key] = value;
        return typed;
    }

    /// <summary>
    /// The model request of <paramref name="request"/> for the model entry: the request read in (<see cref="SdkMirror.In(OrganizationRequest)"/>),
    /// then for InsertOptionValue and UpdateOptionValue each of <c>Label</c>, <c>Description</c>, <c>MergeLabels</c> and <c>Color</c> the
    /// SDK request holds: an SDK <see cref="Label"/> under <c>Label</c> or <c>Description</c> becomes its model
    /// <see cref="Xrmd.Model.Metadata.LabelSet"/>, null stays null, a model
    /// <see cref="Xrmd.Model.Metadata.LabelSet"/> under <c>Label</c> or <c>Description</c> becomes a mark the body refuses as the SDK member
    /// refused it, and any other value is the SDK request's own object, so a fault names the CLR type the caller gave (S.2f6c5b2, Decision 4).
    /// For the thirteen messages of S.2f6d1 (Decision 5) each parameter value is replaced by: for an SDK <see cref="EntityMetadata"/>,
    /// <see cref="AttributeMetadata"/>, <see cref="OptionSetMetadataBase"/> or <see cref="RelationshipMetadataBase"/>, its model twin (a fresh
    /// object: the caller's is never changed); for an array of exactly <see cref="OneToManyRelationshipMetadata"/>, a
    /// <see cref="Xrmd.Model.Metadata.OneToManyRelationship"/> array of the same length, each item its twin and a null item null; for a model
    /// definition, a mark the body refuses as the SDK member refused a model value; for a conversion that throws, a mark the body rethrows
    /// where the SDK member's clone threw; any other value stays the same instance.
    /// </summary>
    internal static Xrmd.Model.Messages.Request ModelRequestOf(OrganizationRequest request)
    {
        var model = new SdkMirror().In(request)!;
        var message = MetadataOperations.Canonical(request.RequestName!);
        if (message is "InsertOptionValue" or "UpdateOptionValue")
        {
            foreach (var name in new[] { "Label", "Description", "MergeLabels", "Color" })
            {
                if (!request.Parameters.TryGetValue(name, out var value)) continue;
                model.Parameters[name] = value switch
                {
                    null => null,
                    Label label when name is "Label" or "Description" => ModelLabel(label),
                    Xrmd.Model.Metadata.LabelSet set when name is "Label" or "Description" => new MetadataOperations.NotAnSdkLabel(set.GetType().Name),
                    _ => value,
                };
            }
            return model;
        }
        if (message is "PublishXml" or "PublishAllXml" or "AddSolutionComponent" or "RemoveSolutionComponent") return model;
        foreach (var name in model.Parameters.Keys.ToList()) model.Parameters[name] = ModelDefinitionOf(model.Parameters[name]);
        return model;
    }

    /// <summary>A parameter value of one of the thirteen writes, as the model body takes it (S.2f6d1, Decision 5).</summary>
    private static object? ModelDefinitionOf(object? value) => value switch
    {
        EntityMetadata entity => Converted(() => SdkMetadataBridge.ToModel(entity)),
        AttributeMetadata attribute => Converted(() => SdkMetadataBridge.ToModel(attribute)),
        OptionSetMetadataBase optionSet => Converted(() => SdkMetadataBridge.ToModel(optionSet)),
        RelationshipMetadataBase relationship => Converted(() => SdkMetadataBridge.ToModel(relationship)),
        OneToManyRelationshipMetadata[] items when items.GetType() == typeof(OneToManyRelationshipMetadata[]) => Converted(() =>
            items.Select(r => r is null ? null! : (Xrmd.Model.Metadata.OneToManyRelationship)SdkMetadataBridge.ToModel(r)).ToArray()),
        Xrmd.Model.Metadata.TableDefinition or Xrmd.Model.Metadata.ColumnDefinition or Xrmd.Model.Metadata.ChoiceSetBase
            or Xrmd.Model.Metadata.RelationshipDefinition or Xrmd.Model.Metadata.OneToManyRelationship[] => new NotAnSdkDefinition(value.GetType().Name),
        _ => value,
    };

    /// <summary>The model twin <paramref name="convert"/> makes, or the mark of its exception (S.2f6d1, Decision 5).</summary>
    private static object Converted(Func<object> convert)
    {
        try
        {
            return convert();
        }
        catch (Exception ex)
        {
            return new MetadataOperations.UnreadDefinition(ExceptionDispatchInfo.Capture(ex));
        }
    }

    /// <summary>The model of an SDK <see cref="Label"/> through its JSON, as the SDK twins convert a label (S.2f6c5b2, Decision 4).</summary>
    private static Xrmd.Model.Metadata.LabelSet ModelLabel(Label label) =>
        System.Text.Json.JsonSerializer.Deserialize<Xrmd.Model.Metadata.LabelSet>(
            System.Text.Json.JsonSerializer.Serialize(label, MetadataSerializer.Options), Xrmd.Model.Metadata.MetadataJson.Options)!;

    /// <summary>
    /// The SDK form of a metadata read of <see cref="ExecuteAsync"/> (S.2e3c3b2b2, Decision 5), written as the organization service's
    /// edge: the request crosses into the model in a mirror of its own (an <see cref="EntityFilters"/> as the
    /// <see cref="Xrmd.Model.Metadata.MetadataFilters"/> of the same value), <see cref="MetadataReads"/> answers it, and the model
    /// response is paired with today's typed SDK response (<see cref="CoreResponses.Typed"/>) and written out once.
    /// </summary>
    /// <remarks>
    /// A property a kept empty element made null on the model copy travels as that copy's mark (<see cref="Xrmd.Model.Metadata.EmptiedSettings"/>),
    /// which the bridge sets back to null on the SDK copy (S.2e3c3b2b2, Decision 2); a stored null still comes back as the constructor default.
    /// </remarks>
    /// <exception cref="XrmdFaultException">400 for a missing parameter; 404 for an unknown component.</exception>
    private static OrganizationResponse ReadSdk(IMetadataStore store, OrganizationRequest request)
    {
        var mirror = new SdkMirror();
        var response = MetadataReads.Execute(store, mirror.In(request)!);
        mirror.Pair(response, CoreResponses.Typed(response.Name!));
        return mirror.Out(response)!;
    }
}
