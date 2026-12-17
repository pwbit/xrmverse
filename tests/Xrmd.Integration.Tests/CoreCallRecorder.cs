using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// An <see cref="IPipelineCore"/> that forwards every member to the core it wraps and writes one block per call of
/// <see cref="ExecuteCoreAsync"/>, <see cref="ExecuteNonPipelineAsync"/> and <see cref="RetrieveImageAsync"/> into a list, as the call
/// was handed over (before the core runs it): the model request's name, its <c>Target</c> (logical name and id), each attribute of the
/// Target in order with its value's CLR type and value, the other parameters, the <see cref="CoreCall"/>'s caller (<c>internal</c> or the
/// user's id), whether it carries a nested delegate, and its server values; for an image read, the reference and the columns asked for.
/// A call the core refuses is followed by its fault. Ids and dates are written as they are: the test normalises the text (ids by role).
/// </summary>
internal sealed class CoreCallRecorder(IPipelineCore inner, List<string> calls) : IPipelineCore
{
    public async Task<Response> ExecuteCoreAsync(Request request, CoreCall call, CancellationToken ct)
    {
        var text = new StringBuilder("ExecuteCoreAsync ").Append(RequestText(request));
        text.Append("\n  caller ").Append(CallerText(call.Caller)).Append(", nested ").Append(call.Nested is null ? "none" : "set")
            .Append(", server values ").Append(call.ServerSetValues is null ? "none" : ValuesText(call.ServerSetValues));
        return await RecordAsync(text, () => inner.ExecuteCoreAsync(request, call, ct));
    }

    public bool IsCoreMessage(string messageName) => inner.IsCoreMessage(messageName);

    public IReadOnlyCollection<string> WrittenEntities(Request request) => inner.WrittenEntities(request);

    public bool IsNonPipelineMessage(string messageName) => inner.IsNonPipelineMessage(messageName);

    public async Task<Response> ExecuteNonPipelineAsync(Request request, Caller caller, DataSession session, CancellationToken ct)
    {
        var text = new StringBuilder("ExecuteNonPipelineAsync ").Append(RequestText(request)).Append("\n  caller ").Append(CallerText(caller));
        return await RecordAsync(text, () => inner.ExecuteNonPipelineAsync(request, caller, session, ct));
    }

    public Task<bool> LockExistsAsync(RecordReference target, DataSession session, CancellationToken ct) => inner.LockExistsAsync(target, session, ct);

    public async Task<Record?> RetrieveImageAsync(RecordReference target, string[]? attributes, DataSession session, CancellationToken ct)
    {
        var text = new StringBuilder("RetrieveImageAsync ").Append(Value(target)).Append(", columns ")
            .Append(attributes is null ? "all" : "[" + string.Join(", ", attributes) + "]");
        return await RecordAsync(text, () => inner.RetrieveImageAsync(target, attributes, session, ct), found => found is null ? "  answer: none" : "  answer: a record");
    }

    public Task<Caller> ResolveUserAsync(Guid systemUserId, DataSession session, CancellationToken ct) => inner.ResolveUserAsync(systemUserId, session, ct);

    public Task<Guid> SystemUserIdAsync(DataSession session, CancellationToken ct) => inner.SystemUserIdAsync(session, ct);

    public Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct) => inner.OrganizationAsync(session, ct);

    public Task<int> PluginTraceLogSettingAsync(DataSession session, CancellationToken ct) => inner.PluginTraceLogSettingAsync(session, ct);

    /// <summary>Adds <paramref name="text"/>, then runs <paramref name="call"/>; a fault is added after the block, then rethrown.</summary>
    private async Task<T> RecordAsync<T>(StringBuilder text, Func<Task<T>> call, Func<T, string>? answer = null)
    {
        var index = Add(text.ToString());
        try
        {
            var result = await call();
            if (answer is not null) Append(index, answer(result));
            return result;
        }
        catch (Exception ex)
        {
            Append(index, "  fault: " + ex.GetType().Name + (ex is Xrmd.Core.Errors.XrmdFaultException f
                ? "|" + f.ErrorCode.ToString("X8", CultureInfo.InvariantCulture) + "|" + f.HttpStatus.ToString(CultureInfo.InvariantCulture)
                : "") + "|" + ex.Message);
            throw;
        }
    }

    private int Add(string block)
    {
        lock (calls)
        {
            calls.Add(block);
            return calls.Count - 1;
        }
    }

    private void Append(int index, string line)
    {
        lock (calls) calls[index] += "\n" + line;
    }

    /// <summary>The caller: <c>internal</c>, or the user with its business unit and, when set, the impersonator.</summary>
    private static string CallerText(Caller caller) =>
        ReferenceEquals(caller, Caller.Internal) || caller == Caller.Internal ? "internal"
        : "user " + caller.UserId.ToString("D") + " of " + caller.BusinessUnitId.ToString("D")
          + (caller.ImpersonatorId is { } impersonator ? " for " + impersonator.ToString("D") : "");

    /// <summary>
    /// The request's name (and its <c>RequestId</c> when set), then its <c>Target</c> (its keys, each attribute in order, and its row
    /// version, state, formatted values and related records when set), then its other parameters in order.
    /// </summary>
    internal static string RequestText(Request request)
    {
        var text = new StringBuilder(request.Name ?? "(no name)");
        if (request.RequestId is { } requestId) text.Append(" (request id ").Append(requestId.ToString("D")).Append(')');
        foreach (var (name, value) in request.Parameters)
        {
            if (name == "Target" && value is Record target)
            {
                text.Append("\n  Target ").Append(target.LogicalName).Append(' ').Append(target.Id.ToString("D"));
                foreach (var (key, keyValue) in target.KeyAttributes) text.Append("\n    key ").Append(key).Append(": ").Append(Value(keyValue));
                foreach (var (attribute, attributeValue) in target.Attributes) text.Append("\n    ").Append(attribute).Append(": ").Append(Value(attributeValue));
                if (target.RowVersion is { } rowVersion) text.Append("\n    row version: ").Append(CoreDump.Quote(rowVersion));
                if (target.State is { } state) text.Append("\n    state: ").Append(Value(state));
                foreach (var (formatted, formattedValue) in target.FormattedValues)
                    text.Append("\n    formatted ").Append(formatted).Append(": ").Append(CoreDump.Quote(formattedValue));
                foreach (var (relationship, related) in target.RelatedRecords)
                    text.Append("\n    related ").Append(relationship).Append(": ").Append(Value(related));
                continue;
            }
            text.Append("\n  ").Append(name).Append(": ").Append(Value(value));
        }
        return text.ToString();
    }

    private static string ValuesText(IReadOnlyDictionary<string, object?> values) =>
        "{" + string.Join(", ", values.Select(v => v.Key + ": " + Value(v.Value))) + "}";

    /// <summary>A value with its CLR type: <c>Type value</c>; a record, a reference and a collection with their parts.</summary>
    internal static string Value(object? value) => value switch
    {
        null => "null",
        string s => "String " + CoreDump.Quote(s),
        Guid g => "Guid " + g.ToString("D"),
        bool b => "Boolean " + (b ? "true" : "false"),
        DateTime d => "DateTime " + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) + " (" + d.Kind + ")",
        decimal m => "Decimal " + m.ToString(CultureInfo.InvariantCulture),
        double x => "Double " + x.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes => "Byte[] " + bytes.Length.ToString(CultureInfo.InvariantCulture) + " bytes, sha256 " + Convert.ToHexString(SHA256.HashData(bytes))[..16],
        ChoiceValue c => "ChoiceValue " + c.Value.ToString(CultureInfo.InvariantCulture),
        ChoiceValues cs => "ChoiceValues [" + string.Join(", ", cs.Select(c => c is null ? "null" : c.Value.ToString(CultureInfo.InvariantCulture))) + "]",
        MoneyValue m => "MoneyValue " + m.Value.ToString(CultureInfo.InvariantCulture),
        RecordReference r => "RecordReference " + r.LogicalName + " " + r.Id.ToString("D") + (r.Name is null ? "" : " " + CoreDump.Quote(r.Name))
                             + (r.KeyAttributes.Count == 0 ? "" : " keys " + ValuesText(r.KeyAttributes.ToDictionary())),
        Record r => "Record " + r.LogicalName + " " + r.Id.ToString("D") + (r.KeyAttributes.Count == 0 ? "" : " keys " + ValuesText(r.KeyAttributes.ToDictionary()))
                    + " " + ValuesText(r.Attributes),
        RecordCollection c => "RecordCollection " + (c.EntityName ?? "(no entity)") + " [" + string.Join(", ", c.Records.Select(Value)) + "]",
        Enum e => e.GetType().Name + " " + e,
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        IDictionary d => value.GetType().Name + " {" + string.Join(", ", d.Keys.Cast<object>().Select(k => k + ": " + Value(d[k]))) + "}",
        IEnumerable e => value.GetType().Name + " [" + string.Join(", ", e.Cast<object?>().Select(Value)) + "]",
        _ => value.GetType().Name + " " + value,
    };
}
