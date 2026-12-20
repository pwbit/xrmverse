using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Solution;
using Xrmd.Solution.Layers;

namespace Xrmd.Core;

/// <summary>
/// InsertOptionValue and UpdateOptionValue on the model (S.2f6c5b2, Decision 3): the body the SDK member ran, on the model types, run by
/// the model entry (<see cref="ExecuteAsync(Request, Caller, DataSession?, CancellationToken)"/>). This part names no SDK type.
/// </summary>
public sealed partial class MetadataOperations
{
    /// <summary>InsertOptionValue or UpdateOptionValue on a global choice (a non-empty <c>OptionSetName</c>), else on a column's own
    /// choice (S.2f6c5b2, Decision 3).</summary>
    private static bool IsGlobalTarget(Request request) =>
        request.Parameters.TryGetValue("OptionSetName", out var name) && name is string { Length: > 0 };

    /// <summary>
    /// A system component: a column of a system (seeded) table, or a system column of any table (primary key and name, generated
    /// columns). Only an unrestricted caller (SYSTEM, System Administrator) may change more than its labels (S.2f6c5b2, Decision 3).
    /// </summary>
    private static bool IsSystemComponent(TableDefinition table, ColumnDefinition column) =>
        MetadataStore.IsSystemEntity(table) || MetadataStore.IsSystemAttribute(table, column);

    /// <summary>403 for a change beyond the labels of a system component, with the SDK member's text (S.2f6c5b2, Decision 3).</summary>
    private static XrmdFaultException OnlyLabels(TableDefinition table, ColumnDefinition column, string change) =>
        new(ErrorCodes.PrivilegeDenied,
            $"Attribute '{column.LogicalName}' of entity '{table.LogicalName}' is a system component: only its labels can be changed ({change} was requested).",
            403);

    /// <summary>
    /// A value the SDK member was given for <c>Label</c> or <c>Description</c> that it refuses but the model body would take (a model
    /// <see cref="LabelSet"/>): the shim hands it on as this mark, which the body refuses naming the type it was given, as the SDK member did
    /// (S.2f6c5b2, Decision 4). Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    /// <param name="TypeName">The CLR type name of the value the SDK member was given.</param>
    internal sealed record NotAnSdkLabel(string TypeName);

    /// <summary>One option value message on a session (S.2f6c5b2, Decision 3), beside the <c>Write</c> record of <c>MetadataOperations.Writes.cs</c> (S.2f6d1, Decision 4).</summary>
    /// <param name="Checked">Check existence against the published metadata first (404/412); false in a caller's session.</param>
    /// <param name="Unrestricted">The caller may change system components beyond their labels.</param>
    /// <param name="Internal">The caller is <see cref="Caller.Internal"/> (a layer operation): no Active marker (ruling M4).</param>
    /// <param name="Bypass">The managed properties and the managed-component rules do not apply (<see cref="ManagedProperties.Bypassed"/>).</param>
    private sealed record OptionValueWrite(MetadataOperations Ops, Request Request, string Message, bool Checked, bool Unrestricted,
        bool Internal, bool Bypass)
    {
        private IMetadataStore Store => Ops.Store;

        public Task<Response> RunAsync(DataSession session, CancellationToken ct) => Message switch
        {
            "InsertOptionValue" => InsertOptionValueAsync(session, ct),
            "UpdateOptionValue" => UpdateOptionValueAsync(session, ct),
            _ => throw new InvalidOperationException($"'{Message}' is not an option value message (S.2f6c5b2, Decision 3)."),
        };

        /// <summary>
        /// Adds one option to a global choice (<c>OptionSetName</c>) or to the choice of a Picklist or MultiSelectPicklist column
        /// (<c>EntityLogicalName</c>, <c>AttributeLogicalName</c>); without <c>Value</c>, the next value from <see cref="FirstOptionValue"/>.
        /// A value already in the choice is 412 DuplicateRecord. A non-empty <c>Color</c> is the option's colour (S.2f6c5b2, Decision 3).
        /// </summary>
        private async Task<Response> InsertOptionValueAsync(DataSession session, CancellationToken ct)
        {
            var label = CoreOperations.Parameter<LabelSet>(Request, "Label", "Label");
            var description = OptionalParameter<LabelSet>("Description", "Label");
            int? given = Request.Parameters.TryGetValue("Value", out var v) && v is int value ? value : null;
            var color = ColorParameter();
            DemandNoUnsupportedOptionParameters();

            var target = OptionTargetOf(update: false);
            var values = (target.OptionSet?.Options ?? []).Select(x => x.Value).OfType<int>().ToList();
            if (given is { } taken && values.Contains(taken))
                throw Duplicate($"The value {taken} is already used by an option of the option set.");
            var newValue = given ?? Math.Max(FirstOptionValue, values.Count == 0 ? FirstOptionValue : values.Max() + 1);
            var option = new ChoiceOption { Value = newValue, Label = WithUserLabel(MetadataJson.Clone(label)) };
            if (description is not null) option.Description = WithUserLabel(MetadataJson.Clone(description));
            if (color is { Length: > 0 }) option.Color = color;
            OptionColor.Demand(target.Owner, option);

            await WriteOptionAsync(session, target, option, replaceLabels: false, ct);
            return new Response { Name = Message, Results = { ["NewOptionValue"] = newValue } };
        }

        /// <summary>
        /// Changes the label, description and colour of one option (<c>Value</c>, required) of a global choice or of the choice of a
        /// Picklist, MultiSelectPicklist or Status column. With <c>MergeLabels</c> the localized labels given replace those of their
        /// languages and the others stay; without it the label given is the whole label. A parameter not given leaves its property;
        /// <c>Color</c> given empty (or null) clears the colour (S.2f6c5b2, Decision 3).
        /// </summary>
        private async Task<Response> UpdateOptionValueAsync(DataSession session, CancellationToken ct)
        {
            var value = Request.Parameters.TryGetValue("Value", out var v) && v is int given
                ? given
                : throw XrmdFaultException.InvalidArgument($"Required parameter 'Value' of request '{Request.Name}' is missing or not an Int32.");
            var label = OptionalParameter<LabelSet>("Label", "Label");
            if (label is { LocalizedLabels.Count: 0 })
                throw XrmdFaultException.InvalidArgument(
                    $"Parameter 'Label' of request '{Request.Name}' has no localized label: an option keeps a label (leave Label out to keep it).");
            var description = OptionalParameter<LabelSet>("Description", "Label");
            var merge = OptionalParameter<object>("MergeLabels", "Object") switch
            {
                null => false,
                bool flag => flag,
                var other => throw XrmdFaultException.InvalidArgument(
                    $"Parameter 'MergeLabels' of request '{Request.Name}' must be a Boolean, not a {TypeNameOf(other)}."),
            };
            var color = ColorParameter();
            DemandNoUnsupportedOptionParameters();

            var target = OptionTargetOf(update: true);
            var existing = target.OptionSet?.Options?.FirstOrDefault(o => o.Value == value);
            if (existing is null)
            {
                var message = $"Option value {value} does not exist in {target.What}.";
                throw Checked ? NotFound(message) : XrmdFaultException.InvalidArgument(message);
            }
            var option = MetadataJson.Clone(existing);
            if (label is not null) option.Label = Relabelled(option.Label, label, merge);
            if (description is not null) option.Description = Relabelled(option.Description, description, merge);
            if (color is not null) option.Color = color.Length == 0 ? null : color;
            OptionColor.Demand(target.Owner, option);

            // The option is complete: written as the whole option (its labels and colour replace the stored ones).
            await WriteOptionAsync(session, target, option, replaceLabels: true, ct);
            return new Response { Name = Message };
        }

        /// <summary>The choice an option value message changes: a global one, or the one of a column (S.2f6c5b2, Decision 3).</summary>
        /// <param name="OptionSet">Its current definition (null for a column not published).</param>
        /// <param name="EntityName">The column's table; null for a global choice.</param>
        /// <param name="Column">The column; null for a global choice.</param>
        private sealed record OptionTarget(ChoiceSet? OptionSet, string? EntityName, ColumnDefinition? Column)
        {
            /// <summary>Names the choice at the start of a validation message.</summary>
            public string Owner => Column is null ? $"Global option set '{OptionSet?.Name}'" : $"Attribute '{EntityName}.{Column.LogicalName}'";

            /// <summary>Names the choice inside a message.</summary>
            public string What => Column is null ? $"global option set '{OptionSet?.Name}'" : $"attribute '{EntityName}.{Column.LogicalName}'";
        }

        /// <summary>
        /// The target of InsertOptionValue (<paramref name="update"/> false) or UpdateOptionValue: a global choice (<c>OptionSetName</c>,
        /// 404 when unknown) or the choice of the column <c>EntityLogicalName</c>, <c>AttributeLogicalName</c>: a Picklist or
        /// MultiSelectPicklist, and for an update a Status column too (400 otherwise). A new option on a system component is refused for a
        /// caller that is not unrestricted (403) (S.2f6c5b2, Decision 3).
        /// </summary>
        private OptionTarget OptionTargetOf(bool update)
        {
            if (IsGlobalTarget(Request))
            {
                var optionSetName = (string)Request.Parameters["OptionSetName"]!;
                var current = Store.GetChoiceSet(optionSetName) as ChoiceSet;
                if (Checked && current is null) throw NotFound($"Could not find optionset with Name '{optionSetName}'.");
                return new OptionTarget(current ?? new ChoiceSet { Name = optionSetName }, null, null);
            }

            var entityName = CoreOperations.StringParameter(Request, "EntityLogicalName");
            var attributeName = CoreOperations.StringParameter(Request, "AttributeLogicalName");
            var column = Checked
                ? EnsureColumn(entityName, attributeName)
                : Store.GetTable(entityName)?.Attributes?.FirstOrDefault(a => a.LogicalName == attributeName);
            // A new option is never only a label.
            if (!update && !Unrestricted && Published(entityName, attributeName) is var (owner, published) && IsSystemComponent(owner, published))
                throw OnlyLabels(owner, published, "a new option");
            if (update)
            {
                if (column is not (ChoiceColumn or MultiChoiceColumn or StatusColumn))
                    throw XrmdFaultException.InvalidArgument(
                        $"Attribute '{attributeName}' of entity '{entityName}' is {(column?.AttributeType is { } type ? $"a {type}" : "not a published")} attribute: " +
                        "UpdateOptionValue changes the options of a Picklist, MultiSelectPicklist or Status attribute (the options of a State or Boolean attribute are not supported here).");
            }
            else if (column is not (ChoiceColumn or MultiChoiceColumn))
                throw XrmdFaultException.InvalidArgument(
                    $"Attribute '{attributeName}' of entity '{entityName}' is not a Picklist or MultiSelectPicklist attribute.");
            return new OptionTarget(((ChoiceColumnBase)column).OptionSet, entityName, column);
        }

        /// <summary>
        /// Writes <paramref name="option"/> to <paramref name="target"/> (the store adds a new value and merges an existing one;
        /// <paramref name="replaceLabels"/>: its labels and colour replace the stored ones) after the customizable check, and adds the
        /// changed component to the <c>SolutionUniqueName</c> solution. The store is handed the model objects the SDK member handed it
        /// (S.2f6c5b2, Decision 5).
        /// </summary>
        private async Task WriteOptionAsync(DataSession session, OptionTarget target, ChoiceOption option, bool replaceLabels, CancellationToken ct)
        {
            if (target.Column is not { } column)
            {
                var name = target.OptionSet!.Name;
                await DemandCustomizableAsync(session, ComponentType.OptionSet, OptionSetIdOf(name), target.What, ct);
                await Store.UpdateOptionSetAsync(session, new ChoiceSet { Name = name, Options = [option] }, replaceLabels, ct);
                await TrackChangedAsync(session, ComponentType.OptionSet, OptionSetIdOf(name), ct);
                return;
            }
            await DemandCustomizableAsync(session, ComponentType.Attribute, column.MetadataId, target.What, ct);
            var changes = (ChoiceColumnBase)Activator.CreateInstance(column.GetType())!;
            changes.LogicalName = column.LogicalName;
            changes.OptionSet = new ChoiceSet { Options = [option], IsGlobal = false };
            await Store.UpdateAttributeAsync(session, target.EntityName!, changes, replaceLabels, ct);
            await TrackChangedAsync(session, ComponentType.Attribute, column.MetadataId, ct);
        }

        /// <summary>
        /// The <c>Color</c> parameter: null when absent; empty when given empty or null (UpdateOptionValue: a clear) (S.2f6c5b2,
        /// Decision 3).
        /// </summary>
        /// <exception cref="XrmdFaultException">400 naming <c>Color</c> when it is not a string.</exception>
        private string? ColorParameter()
        {
            if (!Request.Parameters.TryGetValue("Color", out var value)) return null;
            return value switch
            {
                null => "",
                string text => text,
                _ => throw XrmdFaultException.InvalidArgument(
                    $"Parameter 'Color' of request '{Request.Name}' must be a string (#RRGGBB), not a {TypeNameOf(value)}."),
            };
        }

        /// <summary>
        /// 400 naming <c>ParentValues</c> (non-empty), <c>ExternalValue</c> (non-null) or <c>IsHidden</c> (true): xrmverse does not model
        /// dependent options, external values or hidden options, and never drops them silently. <c>IsHidden</c> false is accepted
        /// (S.2f6c5b2, Decision 3).
        /// </summary>
        private void DemandNoUnsupportedOptionParameters()
        {
            if (Request.Parameters.TryGetValue("ParentValues", out var parents) && parents is not (null or System.Collections.ICollection { Count: 0 }))
                throw NotSupportedParameter("ParentValues");
            if (Request.Parameters.TryGetValue("ExternalValue", out var external) && external is not null)
                throw NotSupportedParameter("ExternalValue");
            if (Request.Parameters.TryGetValue("IsHidden", out var hidden) && hidden is not (null or false))
                throw NotSupportedParameter("IsHidden");
        }

        private XrmdFaultException NotSupportedParameter(string name) =>
            XrmdFaultException.InvalidArgument($"Parameter '{name}' of request '{Request.Name}' is not supported by xrmverse.");

        /// <summary>
        /// <paramref name="current"/> with the localized labels of <paramref name="given"/>: each replaces the one of its language
        /// (<paramref name="merge"/>) or the given label is the whole label; the user label is the 1033 one, else the first (S.2f6c5b2,
        /// Decision 3).
        /// </summary>
        private static LabelSet Relabelled(LabelSet? current, LabelSet given, bool merge)
        {
            var result = merge && current is not null ? MetadataJson.Clone(current) : new LabelSet();
            var labels = result.LocalizedLabels!;
            foreach (var localized in given.LocalizedLabels!)
            {
                var copy = new LocalizedText { Label = localized.Label, LanguageCode = localized.LanguageCode };
                var index = labels.FindIndex(l => l.LanguageCode == localized.LanguageCode);
                if (index >= 0) labels[index] = copy;
                else labels.Add(copy);
            }
            result.UserLocalizedLabel = null;
            return WithUserLabel(result);
        }

        /// <summary><paramref name="label"/> with its user label set (the 1033 one, else the first) when it has none (S.2f6c5b2, Decision 3).</summary>
        private static LabelSet WithUserLabel(LabelSet label)
        {
            if (label.UserLocalizedLabel is null && label.LocalizedLabels is { Count: > 0 } labels)
                label.UserLocalizedLabel = labels.FirstOrDefault(l => l.LanguageCode == 1033) ?? labels[0];
            return label;
        }

        /// <summary>
        /// The parameter <paramref name="name"/>: null when absent or null; 400 naming it when not a <typeparamref name="T"/>, the type
        /// named <paramref name="typeName"/> as the SDK member named it (S.2f6c5b2, Decision 3).
        /// </summary>
        private T? OptionalParameter<T>(string name, string typeName) where T : class =>
            !Request.Parameters.TryGetValue(name, out var value) || value is null
                ? null
                : value as T ?? throw XrmdFaultException.InvalidArgument(
                    $"Parameter '{name}' of request '{Request.Name}' must be a {typeName}, not a {TypeNameOf(value)}.");

        /// <summary>The CLR type name a fault names for <paramref name="value"/>: the one the SDK member was given (S.2f6c5b2, Decision 4).</summary>
        private static string TypeNameOf(object value) => value is NotAnSdkLabel mark ? mark.TypeName : value.GetType().Name;

        /// <summary>The <c>SolutionUniqueName</c> parameter; null when absent or empty (a twin of the one in the <c>Write</c> record of
        /// <c>MetadataOperations.Writes.cs</c>, which keeps its own copy) (S.2f6c5b2, Decision 3; S.2f6d1, Decision 4).</summary>
        private string? SolutionUniqueName =>
            Request.Parameters.TryGetValue("SolutionUniqueName", out var value) && value is string { Length: > 0 } name ? name : null;

        /// <summary>
        /// A changed component whose id is known: added to the <c>SolutionUniqueName</c> solution when one is given, and given its Active
        /// marker when it is layered (plan 2.6, ruling M4), unless the caller is <see cref="Caller.Internal"/> (a twin of the one in
        /// the <c>Write</c> record of <c>MetadataOperations.Writes.cs</c>) (S.2f6c5b2, Decision 3).
        /// </summary>
        private async Task TrackChangedAsync(DataSession session, int type, Guid? objectId, CancellationToken ct)
        {
            if (objectId is not { } id) return;
            if (SolutionUniqueName is not null) await Ops.Tracker.TrackAsync(session, type, id, SolutionUniqueName, ct, markActive: !Internal);
            else if (!Internal) await Ops.Tracker.MarkChangedAsync(session, type, id, ct);
        }

        private static Guid? OptionSetIdOf(string? name) => name is null ? null : MetadataStore.OptionSetId(name);

        /// <summary>The managed state of a published component; null when the rules do not apply (<see cref="Bypass"/>), the id is unknown
        /// or the component has no Managed layer (a twin of the one in the <c>Write</c> record of <c>MetadataOperations.Writes.cs</c>) (S.2f6c5b2, Decision 3).</summary>
        private async Task<ManagedState?> ManagedAsync(DataSession session, int type, Guid? id, CancellationToken ct) =>
            Bypass || id is not { } value ? null : await ManagedProperties.StateAsync(session, type, value, ct);

        /// <summary>400 when a managed solution delivers the component with <c>IsCustomizable</c> false (ruling M13; a twin of the one in the
        /// <c>Write</c> record of <c>MetadataOperations.Writes.cs</c>) (S.2f6c5b2, Decision 3).</summary>
        private async Task DemandCustomizableAsync(DataSession session, int type, Guid? id, string what, CancellationToken ct)
        {
            if (await ManagedAsync(session, type, id, ct) is { Flags.IsCustomizable: false } state)
                throw ManagedProperties.NotCustomizable(what, state);
        }

        /// <summary>The published table and column; null when either is not published (S.2f6c5b2, Decision 3).</summary>
        private (TableDefinition Table, ColumnDefinition Column)? Published(string entityLogicalName, string? attributeLogicalName) =>
            Store.GetTable(entityLogicalName) is { } table
            && (table.Attributes ?? []).FirstOrDefault(a => a.LogicalName == attributeLogicalName) is { } column
                ? (table, column)
                : null;

        /// <summary>The published column; 404 when the table or the column does not exist (only when <see cref="Checked"/>; null
        /// otherwise) (S.2f6c5b2, Decision 3).</summary>
        private ColumnDefinition? EnsureColumn(string entityLogicalName, string attributeLogicalName)
        {
            if (!Checked) return null;
            var table = Store.GetTable(entityLogicalName) ?? throw NotFound($"Could not find an entity with name {entityLogicalName}.");
            return (table.Attributes ?? []).FirstOrDefault(a => a.LogicalName == attributeLogicalName)
                   ?? throw NotFound($"Could not find attribute {attributeLogicalName} of entity {entityLogicalName}.");
        }
    }
}
