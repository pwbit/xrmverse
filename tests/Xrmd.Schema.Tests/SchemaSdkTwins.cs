using System.Text.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;

namespace Xrmd.Schema.Tests;

/// <summary>
/// The model twins of the SDK metadata the schema tests build, and the SDK twins of the plans the schema diff makes (S.2h3a,
/// Decision 9): the tests keep their SDK organizations and assertions and convert at the call of a member that takes or gives the
/// model.
/// </summary>
internal static class SchemaSdkTwins
{
    /// <summary>The model tables of <paramref name="entities"/> (<see cref="SdkMetadataBridge.ToModel(EntityMetadata)"/>), in their order.</summary>
    public static IReadOnlyList<TableDefinition> Tables(IEnumerable<EntityMetadata> entities) =>
        [.. entities.Select(SdkMetadataBridge.ToModel)];

    /// <summary>The model choices of <paramref name="optionSets"/> (<see cref="SdkMetadataBridge.ToModel(OptionSetMetadataBase)"/>), in their order.</summary>
    public static IReadOnlyList<ChoiceSetBase> ChoiceSets(IEnumerable<OptionSetMetadataBase> optionSets) =>
        [.. optionSets.Select(SdkMetadataBridge.ToModel)];

    /// <summary>The model label of an SDK <paramref name="label"/>, through its JSON; null stays null.</summary>
    public static LabelSet? Label(Label? label) => label is null
        ? null
        : JsonSerializer.Deserialize<LabelSet>(JsonSerializer.Serialize(label, MetadataSerializer.Options), MetadataJson.Options);

    /// <summary>
    /// The plan as the SDK requests the schema diff made before it moved to the model: each change through <see cref="ToSdk"/>, the
    /// extras and the rejections as they are.
    /// </summary>
    public static SdkPlan Plan(SchemaPlan plan) => new([.. plan.Changes.Select(ToSdk)], plan.Extras, plan.Rejections);

    /// <summary>
    /// The typed SDK request of the model request's name, with each parameter in its order: a definition through
    /// <see cref="SdkMetadataBridge"/>, a <see cref="OneToManyRelationship"/> array as a <see cref="OneToManyRelationshipMetadata"/>
    /// array, a <see cref="LabelSet"/> as the SDK <see cref="Microsoft.Xrm.Sdk.Label"/> read from its JSON, any other value as it is.
    /// </summary>
    public static OrganizationRequest ToSdk(Request request)
    {
        OrganizationRequest typed = request.Name switch
        {
            "CreateOptionSet" => new CreateOptionSetRequest(),
            "UpdateOptionSet" => new UpdateOptionSetRequest(),
            "InsertOptionValue" => new InsertOptionValueRequest(),
            "CreateEntity" => new CreateEntityRequest(),
            "UpdateEntity" => new UpdateEntityRequest(),
            "CreateAttribute" => new CreateAttributeRequest(),
            "UpdateAttribute" => new UpdateAttributeRequest(),
            "CreateOneToMany" => new CreateOneToManyRequest(),
            "CreateCustomerRelationships" => new CreateCustomerRelationshipsRequest(),
            "CreateManyToMany" => new CreateManyToManyRequest(),
            _ => throw new InvalidOperationException($"Unexpected request {request.Name}."),
        };
        foreach (var (key, value) in request.Parameters)
        {
            typed.Parameters[key] = value switch
            {
                TableDefinition table => SdkMetadataBridge.ToSdk(table),
                ColumnDefinition column => SdkMetadataBridge.ToSdk(column),
                ChoiceSetBase choiceSet => SdkMetadataBridge.ToSdk(choiceSet),
                RelationshipDefinition relationship => SdkMetadataBridge.ToSdk(relationship),
                OneToManyRelationship[] items => items.Select(r => (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(r)).ToArray(),
                LabelSet label => JsonSerializer.Deserialize<Label>(JsonSerializer.Serialize(label, MetadataJson.Options), MetadataSerializer.Options),
                _ => value,
            };
        }
        return typed;
    }
}

/// <summary>A <see cref="SchemaPlan"/> with its changes as SDK requests (<see cref="SchemaSdkTwins.Plan"/>).</summary>
internal sealed record SdkPlan(IReadOnlyList<OrganizationRequest> Changes, IReadOnlyList<string> Extras, IReadOnlyList<string> Rejections);
