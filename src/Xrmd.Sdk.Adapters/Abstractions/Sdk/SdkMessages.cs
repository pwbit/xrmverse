using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;

namespace Xrmd.Abstractions.Sdk;

/// <summary>
/// Converters between the SDK's request and response objects and our own model (<c>Xrmd.Model.Messages</c>). Parameter and
/// result values are converted with <see cref="SdkRecords.ValueToModel"/> / <see cref="SdkRecords.ValueToSdk"/>. A typed SDK
/// request (RetrieveMultipleRequest, UpsertRequest, ...) converts to the plain <see cref="Request"/> (name plus parameters,
/// which carry everything), and a <see cref="Request"/> always converts back to the base <see cref="OrganizationRequest"/>.
/// Query parameters pass through unchanged (the query model in messages is not part of this step).
/// <para>
/// S.2f5c (Decision 2): a <em>top-level value</em> is a value directly in a request's parameters, a response's results or a context
/// bag crossed as a whole. A top-level value that is a top-level part (<see cref="IsTopLevelPart"/>: a <c>PagingInfo</c> and its
/// <see cref="QueryPaging"/> twin, a <c>BusinessEntityChanges</c> and its <see cref="RecordChanges"/> twin) crosses as a query part
/// does, through <see cref="IFillMap.Child"/>; every other top-level value, and every value anywhere else (an attribute, a condition
/// value, a value inside a <c>ParameterCollection</c> held as a value, a query's own <c>PageInfo</c>), keeps the value rule through
/// <see cref="IFillMap.Value"/>.
/// </para>
/// </summary>
public static class SdkMessages
{
    public static Request ToModel(this OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = new Request();
        Fill(request, result, SdkRecords.ToModelMap);
        return result;
    }

    public static OrganizationRequest ToSdk(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = new OrganizationRequest();
        Fill(request, result, SdkRecords.ToSdkMap);
        return result;
    }

    public static Response ToModel(this OrganizationResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var result = new Response();
        Fill(response, result, SdkRecords.ToModelMap);
        return result;
    }

    public static OrganizationResponse ToSdk(this Response response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var result = new OrganizationResponse();
        Fill(response, result, SdkRecords.ToSdkMap);
        return result;
    }

    /// <summary>
    /// The model form of a top-level value (see the class remarks): a top-level part converted as a query part
    /// (<see cref="SdkRecords.ToModelAny"/>), any other value as <see cref="SdkRecords.ValueToModel"/>.
    /// </summary>
    public static object? TopValueToModel(object? value) => IsTopLevelPart(value) ? SdkRecords.ToModelAny(value) : SdkRecords.ValueToModel(value);

    /// <summary>
    /// The SDK form of a top-level value (see the class remarks): a top-level part converted as a query part
    /// (<see cref="SdkRecords.ToSdkAny"/>), any other value as <see cref="SdkRecords.ValueToSdk"/>.
    /// </summary>
    public static object? TopValueToSdk(object? value) => IsTopLevelPart(value) ? SdkRecords.ToSdkAny(value) : SdkRecords.ValueToSdk(value);

    /// <summary>
    /// True for a value that crosses as a part when it is a top-level value (see the class remarks): a <c>PagingInfo</c> or a
    /// <see cref="QueryPaging"/>, and (S.2f5c Task 3, Decision 3) a <c>BusinessEntityChanges</c> or a <see cref="RecordChanges"/> (a
    /// page the model cannot carry whole, <see cref="SdkRecords.HasChangesTwin"/>, then stays its own twin).
    /// </summary>
    internal static bool IsTopLevelPart(object? value) => value is PagingInfo or QueryPaging or BusinessEntityChanges or RecordChanges;

    /// <summary>
    /// Whether <paramref name="value"/>, a request parameter the SDK mirror kept as it is, is an argument collection of the SDK without
    /// an argument (S.2h1d, Decision 8): <c>Count == 0</c> for an <see cref="Microsoft.Crm.Sdk.Messages.InputArgumentCollection"/>, which is no enumerable; null
    /// for any other value, which the caller then reads itself.
    /// </summary>
    public static bool? EmptyArguments(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value is Microsoft.Crm.Sdk.Messages.InputArgumentCollection collection ? collection.Count == 0 : null;
    }

    // Fill: see SdkRecords. The parameter containers are written by key (SdkRecords.Refill).

    internal static void Fill(OrganizationRequest from, Request into, IFillMap map)
    {
        into.Name = from.RequestName;
        into.RequestId = from.RequestId;
        Fill(from.Parameters, into.Parameters, map);
    }

    internal static void Fill(Request from, OrganizationRequest into, IFillMap map)
    {
        into.RequestName = from.Name;
        into.RequestId = from.RequestId;
        Fill(from.Parameters, into.Parameters, map);
    }

    internal static void Fill(OrganizationResponse from, Response into, IFillMap map)
    {
        into.Name = from.ResponseName;
        Fill(from.Results, into.Results, map);
    }

    internal static void Fill(Response from, OrganizationResponse into, IFillMap map)
    {
        into.ResponseName = from.Name;
        Fill(from.Results, into.Results, map);
    }

    /// <summary>The way in: a top-level bag (parameters, results, a context bag crossed whole): a top-level part through <see cref="IFillMap.Child"/>.</summary>
    internal static void Fill(ParameterCollection from, ParameterBag into, IFillMap map)
    {
        into.Clear();
        foreach (var p in from) into[p.Key] = IsTopLevelPart(p.Value) ? map.Child(p.Value) : map.Value(p.Value, null);
    }

    /// <summary>The way out: a top-level bag (parameters, results, a context bag crossed whole): a top-level part through <see cref="IFillMap.Child"/>.</summary>
    internal static void Fill(ParameterBag from, ParameterCollection into, IFillMap map)
    {
        var old = SdkRecords.Snapshot(into);
        SdkRecords.Refill(into, [.. from.Select(p => KeyValuePair.Create(p.Key,
            IsTopLevelPart(p.Value) ? map.Child(p.Value) : map.Value(p.Value, SdkRecords.Slot(old, p.Key))))]);
    }

    /// <summary>A bag held as a value (S.2e4d2 F1): every value through <see cref="IFillMap.Value"/>, a <c>PagingInfo</c> or a change page included.</summary>
    internal static void FillNested(ParameterCollection from, ParameterBag into, IFillMap map)
    {
        into.Clear();
        foreach (var p in from) into[p.Key] = map.Value(p.Value, null);
    }

    /// <summary>A bag held as a value (S.2e4d2 F1): every value through <see cref="IFillMap.Value"/>, a <c>QueryPaging</c> or a change page included.</summary>
    internal static void FillNested(ParameterBag from, ParameterCollection into, IFillMap map)
    {
        var old = SdkRecords.Snapshot(into);
        SdkRecords.Refill(into, [.. from.Select(p => KeyValuePair.Create(p.Key, map.Value(p.Value, SdkRecords.Slot(old, p.Key))))]);
    }
}
