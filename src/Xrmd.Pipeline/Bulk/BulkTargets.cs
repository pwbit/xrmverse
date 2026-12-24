using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Pipeline.Bulk;

/// <summary>
/// The targets of the bulk messages (<see cref="SdkMessageCatalog.BulkMessages"/>), shared by the elastic path (plan 3.4, ruling
/// E5: <c>ElasticBulkMessages</c>) and the standard-table pipeline (#76, rulings B1–B4 and B14): reading <c>Targets</c>, the one
/// table they belong to, the record id each names, the repeated-id rules, the request the standard-table pipeline runs
/// (<see cref="Prepare(Request, IMetadataStore, out TableDefinition)"/>) and the response built from the single-record responses
/// (<see cref="Response(string, IReadOnlyList{Response})"/>).
/// It lives in the pipeline project so the pipeline's bulk stage and the organization service can both use it.
/// </summary>
/// <remarks>
/// This class is the model half (S.2e3c3a Decision 3) and names no SDK type; the SDK half, for the callers still on the SDK, is
/// <c>BulkTargetsSdk</c> in <c>Xrmd.Sdk.Adapters/Pipeline/Sdk/MergeStages.Sdk.cs</c> (in the SDK adapters since S.2i3c4,
/// Decision 2; a class of its own since S.2i3a, Decision 2; S.2e3c3a, Decision 4). Both raise their faults through the text helpers below,
/// so a fault has the same code, status and text whichever half raises it.
/// </remarks>
public static class BulkTargets
{
    /// <summary>The bulk message names.</summary>
    public const string CreateMultiple = "CreateMultiple";

    /// <inheritdoc cref="CreateMultiple"/>
    public const string UpdateMultiple = "UpdateMultiple";

    /// <inheritdoc cref="CreateMultiple"/>
    public const string UpsertMultiple = "UpsertMultiple";

    /// <inheritdoc cref="CreateMultiple"/>
    public const string DeleteMultiple = "DeleteMultiple";

    /// <summary>The parameter that holds the targets.</summary>
    public const string TargetsParameter = "Targets";

    /// <summary>The canonical name of the bulk message <paramref name="name"/> (ignoring case); null for any other message.</summary>
    public static string? MessageOf(string? name) =>
        SdkMessageCatalog.BulkMessages.FirstOrDefault(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The targets of a model bulk request: each target (<see cref="Record"/>, or <see cref="RecordReference"/> for DeleteMultiple)
    /// with its table name (null for a null target or a target without a name), the collection's <c>EntityName</c>, and the model
    /// single-record request of a target.
    /// </summary>
    public sealed record RecordTargetList(string Message, string? CollectionName, string?[] Names, object?[] Items, Func<int, Request> Single)
    {
        /// <summary>The number of targets.</summary>
        public int Count => Names.Length;
    }

    /// <summary>
    /// Reads the targets of <paramref name="request"/>, a model bulk request: a <see cref="RecordCollection"/>, or a
    /// <see cref="RecordReferenceCollection"/> for DeleteMultiple. A null target and a target without a name are kept as they are.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 when <c>Targets</c> is missing, of the wrong type or empty.</exception>
    public static RecordTargetList Read(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var message = MessageOf(request.Name) ?? throw new ArgumentException(NotBulk(request.Name), nameof(request));
        request.Parameters.TryGetValue(TargetsParameter, out var value);
        if (message == DeleteMultiple)
        {
            var references = value as RecordReferenceCollection ?? throw MissingTargets(message);
            DemandAny(message, references.Count);
            var list = references.ToList();
            return new RecordTargetList(message, null, [.. list.Select(r => (string?)r?.LogicalName)], [.. list],
                i => SingleRequest("Delete", list[i]));
        }
        var records = value as RecordCollection ?? throw MissingTargets(message);
        DemandAny(message, records.Records.Count);
        var rows = records.Records.ToList();
        return new RecordTargetList(message, records.EntityName, [.. rows.Select(r => (string?)r?.LogicalName)], [.. rows],
            i => message switch
            {
                CreateMultiple => SingleRequest("Create", rows[i]),
                UpdateMultiple => SingleRequest("Update", rows[i]),
                _ => SingleRequest("Upsert", rows[i]),
            });
    }

    /// <summary>
    /// The one table every target of a model bulk request belongs to: the collection's <c>EntityName</c>, else the first target's
    /// (S.2e4d2 Decision 4).
    /// </summary>
    /// <exception cref="XrmdFaultException">400 for a target of another table or an unknown table.</exception>
    public static TableDefinition TableOf(RecordTargetList targets, IMetadataStore store)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(store);
        var name = string.IsNullOrEmpty(targets.CollectionName) ? targets.Names[0] : targets.CollectionName;
        DemandOneTable(targets, name);
        return (name is null ? null : store.GetTable(name)) ?? throw UnknownTable(name);
    }

    /// <summary>Every target must be a record of <paramref name="table"/>.</summary>
    /// <exception cref="XrmdFaultException">400 naming the first target of another table.</exception>
    public static void DemandOneTable(RecordTargetList targets, string? table)
    {
        ArgumentNullException.ThrowIfNull(targets);
        DemandOneTable(targets.Message, targets.Names, table);
    }

    /// <summary>The table a model bulk request's <c>Targets</c> name (the collection's <c>EntityName</c>, else the first target's);
    /// null when it names none. No check: <see cref="TableOf"/> validates (S.2i3b1, Decision 4).</summary>
    public static string? TableNameOf(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Parameters.TryGetValue(TargetsParameter, out var value) && value is RecordCollection targets
            ? string.IsNullOrEmpty(targets.EntityName) ? targets.Records.FirstOrDefault()?.LogicalName : targets.EntityName
            : null;
    }

    /// <summary>
    /// The id a target names: <see cref="Record.Id"/> (<see cref="RecordReference.Id"/>), else the primary id in its key
    /// attributes, else (a record) its primary id attribute; empty when none.
    /// </summary>
    public static Guid IdOf(TableDefinition table, object? target)
    {
        ArgumentNullException.ThrowIfNull(table);
        var pk = SystemAttributes.PrimaryIdName(table);
        var (id, keys, attributes) = target switch
        {
            Record r => (r.Id, r.KeyAttributes, (IDictionary<string, object?>?)r.Attributes),
            RecordReference r => (r.Id, r.KeyAttributes, null),
            _ => (Guid.Empty, null, null),
        };
        if (id != Guid.Empty) return id;
        if (keys is not null && keys.TryGetValue(pk, out var key)) return KeyId(key);
        return attributes is not null && attributes.TryGetValue(pk, out var value) && value is Guid attribute ? attribute : Guid.Empty;
    }

    /// <summary>
    /// The record id of each target of a model bulk execution, in target order, for its image collections (ruling B6):
    /// <paramref name="created"/> when given (the <c>Ids</c> of a CreateMultiple after stage 30), else from <c>Targets</c>
    /// (<see cref="IdOf(TableDefinition, object?)"/>; empty for a target that names none).
    /// </summary>
    public static Guid[] TargetIds(Request bulk, TableDefinition table, Guid[]? created)
    {
        ArgumentNullException.ThrowIfNull(bulk);
        ArgumentNullException.ThrowIfNull(table);
        if (created is not null) return created;
        return bulk.Parameters.TryGetValue(TargetsParameter, out var t) && t is RecordCollection targets
            ? [.. targets.Records.Select(r => IdOf(table, r))]
            : [];
    }

    /// <summary>UpsertMultiple: the same id twice fails the whole request, before anything runs (ruling B3).</summary>
    /// <exception cref="XrmdFaultException">400 naming the repeated record.</exception>
    public static void DemandDistinctIds(TableDefinition table, IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(table);
        DemandDistinctIds(table.LogicalName, ids);
    }

    /// <summary>
    /// UpdateMultiple: true when <paramref name="id"/> was already named by an earlier target (added to <paramref name="seen"/>
    /// otherwise): the first one wins, the later one is ignored (ruling B3 and plan 3.4).
    /// </summary>
    public static bool IsRepeated(Guid id, ISet<Guid> seen) => id != Guid.Empty && !seen.Add(id);

    /// <summary>
    /// Validates a model bulk request for the standard-table pipeline (#76) and returns the request to run there: the same message
    /// with only its <c>Targets</c> (the caller copies the optional parameters it forwards), an UpdateMultiple without its repeated
    /// ids (ruling B3: no plug-in sees them). DeleteMultiple answers <paramref name="bulk"/> itself. The model twin of the SDK half's
    /// <c>Prepare</c>: the same checks in the same order, the same texts.
    /// </summary>
    /// <remarks>
    /// The kept targets are the caller's own instances, in a new <see cref="RecordCollection"/> whose <c>EntityName</c> is the
    /// table's. Its other members keep the model defaults, which are the values a new SDK collection carries (its
    /// <c>TotalRecordCount</c> included, 0 as observed), so a step sees the same collection on either half.
    /// </remarks>
    /// <param name="table">The one table of the targets.</param>
    /// <exception cref="XrmdFaultException">400 for missing or empty targets, targets of another table, an unknown table, or an
    /// UpsertMultiple naming the same id twice.</exception>
    public static Request Prepare(Request bulk, IMetadataStore store, out TableDefinition table)
    {
        ArgumentNullException.ThrowIfNull(bulk);
        ArgumentNullException.ThrowIfNull(store);
        var targets = Read(bulk);
        table = TableOf(targets, store);
        var definition = table;
        if (targets.Message == DeleteMultiple) return bulk;
        var ids = targets.Items.Select(item => IdOf(definition, item)).ToArray();
        if (targets.Message == UpsertMultiple) DemandDistinctIds(table, ids);

        var seen = new HashSet<Guid>();
        var kept = new RecordCollection { EntityName = table.LogicalName };
        for (var i = 0; i < targets.Count; i++)
            if (targets.Message != UpdateMultiple || !IsRepeated(ids[i], seen))
                kept.Records.Add((Record)targets.Items[i]!);
        return new Request { Name = targets.Message, RequestId = bulk.RequestId, Parameters = { [TargetsParameter] = kept } };
    }

    /// <summary>
    /// The model response of a bulk message from the model responses of its single-record requests, in target order (ruling B14):
    /// CreateMultiple <c>Ids</c> (a <see cref="Guid"/> array), an empty UpdateMultiple response, UpsertMultiple <c>Results</c> (one
    /// <c>Upsert</c> response per target) or an empty DeleteMultiple response, named by the canonical message name. A null response
    /// (a target that did not run) has no entry, except in <c>Ids</c>, where it
    /// throws a <see cref="NullReferenceException"/> as the SDK half does, and in <c>Results</c>, where it is an empty
    /// <c>Upsert</c> response. The model twin of the SDK half's <c>Response</c>.
    /// </summary>
    public static Response Response(string message, IReadOnlyList<Response?> singles)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(singles);
        return MessageOf(message) switch
        {
            CreateMultiple => new Response
            {
                Name = CreateMultiple,
                Results = { ["Ids"] = singles.Select(r => (Guid)r!.Results["id"]!).ToArray() },
            },
            UpdateMultiple => new Response { Name = UpdateMultiple },
            UpsertMultiple => new Response { Name = UpsertMultiple, Results = { ["Results"] = singles.Select(AsUpsert).ToArray() } },
            _ => new Response { Name = DeleteMultiple },
        };
    }

    // A single named Upsert is kept as it is; any other response is copied into a new Upsert response, a null one is empty.
    private static Response AsUpsert(Response? response)
    {
        if (response is { Name: "Upsert" }) return response;
        var converted = new Response { Name = "Upsert" };
        if (response is not null)
            foreach (var result in response.Results) converted.Results.Add(result.Key, result.Value);
        return converted;
    }

    private static Request SingleRequest(string name, object? target) => new() { Name = name, Parameters = { ["Target"] = target } };

    // The texts both halves share (Decision 3).

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static string NotBulk(string? name) => $"'{name}' is not a bulk message.";

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static XrmdFaultException MissingTargets(string message) =>
        XrmdFaultException.InvalidArgument($"Required parameter 'Targets' of request '{message}' is missing.");

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static void DemandAny(string message, int count)
    {
        if (count == 0) throw XrmdFaultException.InvalidArgument($"Request '{message}' needs at least one target.");
    }

    // Exact Dataverse text, as CoreOperations.TableOf: client code matches on it to detect an unknown table.
    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static XrmdFaultException UnknownTable(string? name) =>
        XrmdFaultException.InvalidArgument($"The entity with a name = '{name}' with namemapping = 'Logical' was not found in the MetadataCache.");

    private static XrmdFaultException RepeatedId(string? table, Guid id) =>
        XrmdFaultException.InvalidArgument(
            $"UpsertMultiple names the '{table}' record {id} more than once: each target must be a different record.");

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static void DemandDistinctIds(string? table, IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var seen = new HashSet<Guid>();
        foreach (var id in ids)
            if (id != Guid.Empty && !seen.Add(id))
                throw RepeatedId(table, id);
    }

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static void DemandOneTable(string message, string?[] names, string? table)
    {
        for (var i = 0; i < names.Length; i++)
            if (!string.Equals(names[i], table, StringComparison.Ordinal))
                throw XrmdFaultException.InvalidArgument(
                    $"Target {i} of request '{message}' is a '{names[i] ?? "(none)"}' record: every target must be a record of '{table}'.");
    }

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static Guid KeyId(object? key) =>
        key switch { Guid g => g, string text when Guid.TryParse(text, out var parsed) => parsed, _ => Guid.Empty };
}
