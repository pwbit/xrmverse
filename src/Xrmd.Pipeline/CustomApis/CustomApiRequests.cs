using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Security;

namespace Xrmd.Pipeline.CustomApis;

/// <summary>
/// The request rules of a custom API and of a XAML action on the model request (S.2i3b1, Decision 5): the model counterparts of
/// <see cref="CustomApiValidator.Validate"/> and <see cref="CustomApiValidator.ValidateRequest"/>, which share one rule body,
/// <see cref="ValidateValues"/>. A text that names a value's type names it with the type namer the caller gives (S.2i3b2a,
/// Decision 5): in the pipeline the chain's edge (<see cref="Sandbox.IChainEdge.TypeName"/>), which names the SDK type the caller
/// sent.
/// </summary>
public static class CustomApiRequests
{
    private const string Target = "Target";

    /// <summary>The request parameter every message accepts (it travels to the plug-ins as <c>tag</c>).</summary>
    private const string Tag = "tag";

    /// <summary>
    /// Checks <paramref name="request"/> against <paramref name="api"/>, in the order of <see cref="CustomApiValidator.Validate"/>:
    /// the <c>Target</c> of an entity-bound API (a <see cref="RecordReference"/> to a record of the bound table); every required
    /// parameter present and not null; every present value of its model type, and of the declared table for the record types; no
    /// other parameter than the declared ones, <c>tag</c>, and <c>Target</c> on an entity-bound API.
    /// </summary>
    /// <param name="typeName">The name a text gives a refused value's type (S.2i3b2a, Decision 5).</param>
    /// <exception cref="XrmdFaultException">400 <c>0x80040203</c> naming the parameter.</exception>
    public static void Validate(CustomApiDefinition api, Request request, Func<object, string> typeName)
    {
        ArgumentNullException.ThrowIfNull(api);
        ValidateRequest(api.BindingType == 1 ? api.BoundEntity : null, api.RequestParameters, request,
            problem => XrmdFaultException.CustomApiInvalidArgument(api.UniqueName, problem), typeName);
    }

    /// <summary>
    /// The checks of <see cref="Validate"/> on a model request of any message whose parameters are declared as
    /// <paramref name="parameters"/> (a custom API, or a XAML action).
    /// </summary>
    /// <param name="invalid">The fault of a problem (its text says which parameter and how).</param>
    /// <param name="typeName">The name a text gives a refused value's type (S.2i3b2a, Decision 5).</param>
    public static void ValidateRequest(string? boundEntity, IReadOnlyList<CustomApiField> parameters, Request request,
        Func<string, Exception> invalid, Func<object, string> typeName)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(invalid);
        ArgumentNullException.ThrowIfNull(typeName);
        ValidateValues(boundEntity, parameters, [.. request.Parameters], invalid, CustomApiValueRules.Model(typeName));
    }

    /// <summary>
    /// The one body of the request rules (S.2i3b1, Decision 5), in this order: with <paramref name="boundEntity"/> set, a
    /// <c>Target</c> referencing a record of that table; the required parameters; each present value's type, then its table; the
    /// names of <paramref name="given"/> the declaration lacks, in <paramref name="given"/>'s order (<c>tag</c> and the bound
    /// <c>Target</c> allowed). What a value is and how it is named come from <paramref name="rules"/>.
    /// </summary>
    internal static void ValidateValues(string? boundEntity, IReadOnlyList<CustomApiField> parameters,
        IReadOnlyList<KeyValuePair<string, object?>> given, Func<string, Exception> invalid, CustomApiValueRules rules)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(given);
        ArgumentNullException.ThrowIfNull(invalid);
        ArgumentNullException.ThrowIfNull(rules);
        var entityBound = boundEntity is not null;

        if (entityBound)
        {
            var (isReference, table) = rules.Target(Find(given, Target, out var target) ? target : null);
            if (!isReference)
                throw invalid($"it is bound to the table '{boundEntity}', so it needs a '{Target}' parameter holding an "
                              + $"EntityReference to a '{boundEntity}' record.");
            if (!string.Equals(table, boundEntity, StringComparison.OrdinalIgnoreCase))
                throw invalid($"its '{Target}' must reference a '{boundEntity}' record, not a '{table}' record.");
        }

        foreach (var field in parameters)
            if (!field.IsOptional && (!Find(given, field.UniqueName, out var value) || value is null))
                throw invalid($"the required parameter '{field.UniqueName}' has no value.");

        foreach (var field in parameters)
        {
            if (!Find(given, field.UniqueName, out var value) || value is null) continue;
            if (!rules.Fits(field.Type, value))
                throw invalid($"the parameter '{field.UniqueName}' takes a value of type {CustomApiTexts.Describe(field.Type)}, "
                              + $"not {rules.TypeName(value)}.");
            if (field.LogicalEntityName is { Length: > 0 } table && rules.OtherTable(value, table) is { } other)
                throw invalid($"the parameter '{field.UniqueName}' takes '{table}' records only, not a '{other}' record.");
        }

        foreach (var (name, _) in given)
        {
            if (string.Equals(name, Tag, StringComparison.Ordinal) || (entityBound && string.Equals(name, Target, StringComparison.Ordinal)))
                continue;
            if (!parameters.Any(f => string.Equals(f.UniqueName, name, StringComparison.Ordinal)))
                throw invalid($"it has no request parameter named '{name}'.");
        }
    }

    /// <summary>The value of <paramref name="name"/> in <paramref name="given"/>, matched exactly, as a parameter bag matches it.</summary>
    private static bool Find(IReadOnlyList<KeyValuePair<string, object?>> given, string name, out object? value)
    {
        foreach (var (key, item) in given)
        {
            if (!string.Equals(key, name, StringComparison.Ordinal)) continue;
            value = item;
            return true;
        }
        value = null;
        return false;
    }
}

/// <summary>
/// What the request rules ask of a value (S.2i3b1, Decision 5): whether it is of a type's kind, the type name a text shows for
/// it, whether a <c>Target</c> is a reference and to which table, and the table of its first record not of a given table (null
/// when all are).
/// </summary>
internal sealed record CustomApiValueRules(
    Func<CustomApiType, object, bool> Fits,
    Func<object, string> TypeName,
    Func<object?, (bool IsReference, string? Table)> Target,
    Func<object, string, string?> OtherTable)
{
    /// <summary>
    /// The rules of model values: their model types, <see cref="RecordReference"/>, and the type names of
    /// <paramref name="typeName"/>, the caller's namer.
    /// </summary>
    internal static CustomApiValueRules Model(Func<object, string> typeName) => new(
        (type, value) => CustomApiTypes.ModelType(type).IsInstanceOfType(value),
        typeName,
        target => target is RecordReference reference ? (true, reference.LogicalName) : (false, null),
        ModelOtherTable);

    /// <summary>The name of a record's table when it is not <paramref name="table"/>; null when it is.</summary>
    internal static string? Check(string? name, string table) =>
        string.Equals(name, table, StringComparison.OrdinalIgnoreCase) ? null : name ?? "(none)";

    private static string? ModelOtherTable(object value, string table) => value switch
    {
        RecordReference r => Check(r.LogicalName, table),
        Record e => Check(e.LogicalName, table),
        RecordCollection c => c.Records.Select(e => Check(e.LogicalName, table)).FirstOrDefault(n => n is not null),
        _ => null,
    };
}
