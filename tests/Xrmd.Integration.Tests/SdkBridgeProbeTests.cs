using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using ColumnSelection = Xrmd.Model.Records.ColumnSelection;
using ModelRecord = Xrmd.Model.Records.Record;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using QueryPaging = Xrmd.Model.Query.QueryPaging;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f5c, Task 1: the probes of what the four <c>CoreSdkBridges</c> members the core still calls besides <c>JobQueryData</c> decide,
/// written on the code before a top-level <c>PagingInfo</c> crosses the mirror as its <c>QueryPaging</c> twin, before the change page has
/// a model twin, before the nested answer is read at the boundary and before the core reads model query definitions only; Tasks 2 to 4
/// keep them green and the goldens unchanged. Each test runs on the shared organization (<see cref="CoreScenarioKit"/>) with the probe
/// table <c>new_f5ctracked</c> (user-owned, change tracking on, made once and kept), fixed ids in the <c>f5c</c> range
/// (<see cref="Fixed"/>), and removes, by id, the rows, plug-in steps, plug-in types and service endpoint it created. The goldens are
/// under <c>tests/fixtures/sdk-bridge-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class SdkBridgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "sdk-bridge-golden";
    private const string Tracked = "new_f5ctracked", TrackedId = "new_f5ctrackedid";
    private const string Audited = "new_f2audited", AuditedId = "new_f2auditedid";
    private const string Probe = "Xrmd.TestPlugins.BridgeProbePlugin", Dump = "Xrmd.TestPlugins.ContextDumpPlugin";
    private const string Changes = "RetrieveEntityChanges";

    private static readonly SemaphoreSlim TableLock = new(1, 1);

    /// <summary>A change tracking token: <c>{version}!{yyyy-MM-dd HH:mm:ss}</c>.</summary>
    private static readonly Regex TokenPattern = new(@"\b\d+!\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}");

    /// <summary>A change tracking paging cookie: <c>{to}!{phase}!{lastVersion}!{issuedUnixSeconds}</c>.</summary>
    private static readonly Regex CookiePattern = new(@"\b\d+![ud]!\d+!\d+");

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");
    private static readonly Regex PayloadDate =
        new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?|\\?/Date\(-?\d+([+-]\d{4})?\)\\?/");
    private static readonly Regex PayloadRowVersion = new(@"(""RowVersion"": "")[^""]*");
    private static readonly Regex XmlRowVersion = new(@"(<(\w+:)?RowVersion>)[^<]+");
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-000000f5c{n:D3}</c> (paging 1xx, changes 2xx, nested 3xx, query 4xx, Tasks 2 to 4 5xx,
    /// misplaced values 6xx).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000000f5c{n:D3}"));

    /// <summary>The fixed ids this class may put in the probe table (paging 1xx, changes 2xx, misplaced values 6xx); the 5xx ids of Tasks 2 to 4 are left alone.</summary>
    private static IEnumerable<Guid> AllIds => Enumerable.Range(100, 200).Concat(Enumerable.Range(600, 100)).Select(Fixed);

    // ---- shared helpers -----------------------------------------------------------------------------------------------------

    /// <summary><c>new_f5ctracked</c>: user-owned, primary column <c>new_name</c>, change tracking on; made once if missing and kept.</summary>
    internal static async Task EnsureTrackedTableAsync(CoreScenarioKit kit)
    {
        await TableLock.WaitAsync();
        try
        {
            if (kit.Store.GetTable(Tracked) is not null) return;
            await kit.Admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = TestHelpers.Entity(Tracked, Tracked, "F5c tracked"),
                PrimaryAttribute = new StringAttributeMetadata
                {
                    LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                },
            });
            await kit.Admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Tracked, ChangeTrackingEnabled = true } });
        }
        finally
        {
            TableLock.Release();
        }
    }

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    /// <summary>Removes the <c>new_f5ctracked</c> rows of <paramref name="ids"/> and their entries in the deletion log.</summary>
    private static async Task ForgetTrackedAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = InList(ids);
        await kit.ExecAsync($"DELETE FROM data.{Tracked} WHERE {TrackedId} IN ({list})");
        await kit.ExecAsync($"DELETE FROM meta.deleted_record WHERE object_id IN ({list})");
    }

    /// <summary>Deletes the steps and plug-in types of <paramref name="steps"/> and <paramref name="types"/> by id, then invalidates the step registry.</summary>
    private static async Task ForgetRegistrationsAsync(CoreScenarioKit kit, IEnumerable<Guid> steps, IEnumerable<Guid> types)
    {
        foreach (var step in steps.ToList())
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id", ("@id", step));
        foreach (var type in types.ToList())
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.plugintype WHERE plugintypeid = @id", ("@id", type));
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>Deletes the service endpoint <paramref name="endpoint"/>, its steps and its secret, by id.</summary>
    private static async Task ForgetEndpointAsync(CoreScenarioKit kit, Guid endpoint)
    {
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE eventhandler = @id", ("@id", endpoint));
        if (await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{ServiceEndpointSchema.Table} WHERE serviceendpointid = @id",
                ("@id", endpoint)) > 0)
            await kit.Admin.DeleteAsync(ServiceEndpointSchema.Table, endpoint);
        await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM meta.serviceendpoint_secret WHERE serviceendpointid = @id", ("@id", endpoint));
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private delegate Task<(OrganizationResponse? Response, Exception? Fault)> Door(CoreScenarioKit kit, OrganizationRequest request);

    /// <summary>The organization service, as the administrator.</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ServiceAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return (await kit.Admin.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    /// <summary>The pipeline's SDK entry (<see cref="CoreScenarios.ViaPipelineAsync"/>).</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> PipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaPipelineAsync(kit, request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>The core's public boundary outside the pipeline (<see cref="CoreScenarios.ViaCoreAsync"/> of a non-pipeline scenario).</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> NonPipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaCoreAsync(kit,
            new CoreScenario(request.RequestName, true, _ => Task.FromResult(request)), request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>The core's public boundary with an SDK nested delegate that runs the pipeline (<see cref="CoreScenarios.ViaCoreAsync"/>).</summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> BoundaryAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaCoreAsync(kit,
            new CoreScenario(request.RequestName, false, _ => Task.FromResult(request)), request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>The pipeline's model entry (<see cref="PipelineExecutor.ExecuteModelAsync"/>), as the administrator at depth 1.</summary>
    private static async Task<(ModelResponse? Response, Exception? Fault)> ModelEntryAsync(CoreScenarioKit kit, ModelRequest request)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<PipelineExecutor>();
        try
        {
            return (await executor.ExecuteModelAsync(request, new InvocationContext(kit.Caller, kit.Caller.UserId, 1, null, null, Guid.NewGuid()), default), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    /// <summary><see cref="IPipelineCore.ExecuteNonPipelineAsync"/> on a model request, in a transaction of its own.</summary>
    private static async Task<(ModelResponse? Response, Exception? Fault)> ModelNonPipelineAsync(CoreScenarioKit kit, ModelRequest request)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var response = await core.ExecuteNonPipelineAsync(request, kit.Caller, new DataSession(conn, tx), default);
            await tx.CommitAsync();
            return (response, null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary><c>{type}|0x{code:X8}|{status}|{message}</c> of a fault, or <c>OK {type}|{ResponseName}</c>.</summary>
    private static string Outcome(OrganizationResponse? response, Exception? fault) => fault is null
        ? "OK " + response!.GetType().Name + "|" + response.ResponseName
        : FaultText(fault);

    /// <summary>The outcome of a model call: <c>OK {Name}</c> (the answer only), or the fault.</summary>
    private static string Outcome(ModelResponse? response, Exception? fault) => fault is null ? "OK " + response!.Name : FaultText(fault);

    private static string FaultText(Exception fault) => fault is XrmdFaultException x
        ? string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}")
        : fault.GetType().Name + "|-|-|" + OneLine(fault.Message);

    /// <summary><paramref name="text"/> with every line indented by <paramref name="by"/> spaces.</summary>
    private static string Indent(string text, int by = 2) =>
        string.Concat(text.Split('\n').Where(l => l.Length > 0).Select(l => new string(' ', by) + l + "\n"));

    /// <summary>Tokens and cookies of change tracking by role, then the ids by role (<see cref="CoreScenarioKit.Normalize"/>).</summary>
    private static string Normalized(CoreScenarioKit kit, string text)
    {
        text = TokenPattern.Replace(text, "{token}");
        text = CookiePattern.Replace(text, "{cookie}");
        return kit.Normalize(text);
    }

    private static string Q(string? s) => s is null ? "null" : CoreDump.Quote(s);

    private static string B(bool b) => b ? "true" : "false";

    private static string I(int i) => i.ToString(CultureInfo.InvariantCulture);

    /// <summary>The five members of a paging value as the caller holds it, or the value's type (and text, for a string).</summary>
    private static string PagingText(object? value) => value switch
    {
        null => "null",
        PagingInfo p => $"PagingInfo PageNumber={I(p.PageNumber)} Count={I(p.Count)} PagingCookie={Q(p.PagingCookie)} "
            + $"ReturnTotalRecordCount={B(p.ReturnTotalRecordCount)} ReturnRecordCountLessThanMarv={B(p.ReturnRecordCountLessThanMarv)}",
        string s => "String " + Q(s),
        _ => value.GetType().FullName!,
    };

    private static object? Property(object value, string name) =>
        value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { } p ? p.GetValue(value) : null;

    private static bool Has(object value, string name) => value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is not null;

    /// <summary>The pairs of a bag (an SDK <c>ParameterCollection</c> or <c>AttributeCollection</c>, a model bag or attribute set).</summary>
    private static List<(string Key, object? Value)> Pairs(IEnumerable bag)
    {
        var pairs = new List<(string, object?)>();
        foreach (var item in bag)
        {
            var t = item!.GetType();
            pairs.Add(((string)t.GetProperty("Key")!.GetValue(item)!, t.GetProperty("Value")!.GetValue(item)));
        }
        return pairs;
    }

    // ---- a neutral text of an answer (the same for an SDK and a model response that answer alike) ------------------------------------

    /// <summary>
    /// A neutral text of the results of a response (an SDK or a model one): by name, each value written by what it holds, not by its
    /// class, so an SDK answer and a model answer that answer alike give the same lines (see the README, "Normalisation").
    /// </summary>
    private static string Answer(IEnumerable results)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in Pairs(results).OrderBy(p => p.Key, StringComparer.Ordinal)) NeutralValue(text, 2, key, value, rowAttributes: true);
        return text.ToString();
    }

    private static string Scalar(object value) => value switch
    {
        string s => Q(s),
        bool b => B(b),
        Guid g => g.ToString("D"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static void NeutralValue(StringBuilder text, int indent, string label, object? value, bool rowAttributes)
    {
        var pad = new string(' ', indent);
        if (value is null or string or bool or Guid or IFormattable)
        {
            text.Append(pad).Append(label).Append(": ").Append(value is null ? "null" : Scalar(value)).Append('\n');
            return;
        }
        if (Property(value, "AuditDetails") is IEnumerable details)
        {
            var list = details.Cast<object>().ToList();
            text.Append(pad).Append(label).Append(": audit details ").Append(I(list.Count)).Append(", MoreRecords=").Append(Scalar(Property(value, "MoreRecords")!))
                .Append(", PagingCookie=").Append(Q((string?)Property(value, "PagingCookie"))).Append(", TotalRecordCount=").Append(Scalar(Property(value, "TotalRecordCount")!))
                .Append('\n');
            for (var k = 0; k < list.Count; k++)
            {
                var detail = list[k];
                var kind = detail.GetType().Name.Replace("AuditDetail", "", StringComparison.Ordinal).Replace("AuditEntry", "", StringComparison.Ordinal);
                text.Append(pad).Append("  [").Append(I(k)).Append("] ").Append(kind.Length == 0 ? "plain" : kind).Append(" audit ")
                    .Append(Property(detail, "AuditRecord") is { } audit ? Scalar(Property(audit, "Id")!) : "null").Append('\n');
                foreach (var side in new[] { "OldValue", "NewValue" })
                    if (Has(detail, side)) NeutralValue(text, indent + 4, side, Property(detail, side), rowAttributes: true);
            }
            return;
        }
        if (Property(value, "Changes") is var changes && Has(value, "Changes"))
        {
            var list = changes is IEnumerable items ? items.Cast<object?>().ToList() : null;
            text.Append(pad).Append(label).Append(": change page, ").Append(list is null ? "Changes null" : I(list.Count) + " item(s)")
                .Append(", DataToken=").Append(Q((string?)Property(value, "DataToken"))).Append(", MoreRecords=").Append(Scalar(Property(value, "MoreRecords")!))
                .Append(", PagingCookie=").Append(Q((string?)Property(value, "PagingCookie")))
                .Append(", GlobalMetadataVersion=").Append(Q((string?)Property(value, "GlobalMetadataVersion"))).Append('\n');
            for (var k = 0; k < (list?.Count ?? 0); k++)
            {
                var item = list![k];
                var at = "[" + I(k) + "]";
                if (item is null) text.Append(pad).Append("  ").Append(at).Append(" null\n");
                else if (Has(item, "NewOrUpdatedEntity")) NeutralValue(text, indent + 2, at + " updated", Property(item, "NewOrUpdatedEntity"), rowAttributes: true);
                else if (Has(item, "RemovedItem")) NeutralValue(text, indent + 2, at + " removed", Property(item, "RemovedItem"), rowAttributes: false);
                else text.Append(pad).Append("  ").Append(at).Append(" item of another kind\n");
            }
            return;
        }
        if ((Property(value, "Entities") ?? Property(value, "Records")) is IEnumerable rows)
        {
            var list = rows.Cast<object>().ToList();
            text.Append(pad).Append(label).Append(": rows ").Append(I(list.Count)).Append(", EntityName=").Append(Q((string?)Property(value, "EntityName")))
                .Append(", MoreRecords=").Append(Scalar(Property(value, "MoreRecords")!)).Append(", PagingCookie=").Append(Q((string?)Property(value, "PagingCookie")))
                .Append(", TotalRecordCount=").Append(Scalar(Property(value, "TotalRecordCount")!))
                .Append(", TotalRecordCountLimitExceeded=").Append(Scalar(Property(value, "TotalRecordCountLimitExceeded")!)).Append('\n');
            for (var k = 0; k < list.Count; k++) NeutralValue(text, indent + 2, "[" + I(k) + "]", list[k], rowAttributes: false);
            return;
        }
        if (Has(value, "LogicalName") && Has(value, "Id"))
        {
            text.Append(pad).Append(label).Append(": ").Append((string?)Property(value, "LogicalName")).Append(' ').Append(Scalar(Property(value, "Id")!)).Append('\n');
            if (rowAttributes && Property(value, "Attributes") is IEnumerable attributes)
                foreach (var (key, attribute) in Pairs(attributes).OrderBy(p => p.Key, StringComparer.Ordinal))
                    NeutralValue(text, indent + 2, key, attribute is null || attribute is string or bool or Guid or IFormattable ? attribute
                        : Has(attribute, "Value") ? Property(attribute, "Value") : attribute.GetType().Name, rowAttributes: false);
            return;
        }
        text.Append(pad).Append(label).Append(": ").Append(value.GetType().Name).Append('\n');
    }

    // ---- an SDK change page as its caller holds it ------------------------------------------------------------------------------

    /// <summary>The caller's <c>EntityChanges</c>: the page's class and four scalars, then each item's class, <c>Type</c> and row.</summary>
    private static string PageText(object? value)
    {
        if (value is not BusinessEntityChanges page) return "  EntityChanges: " + (value is null ? "null" : value.GetType().FullName) + "\n";
        var text = new StringBuilder("  EntityChanges: BusinessEntityChanges DataToken=").Append(Q(page.DataToken)).Append(" MoreRecords=").Append(B(page.MoreRecords))
            .Append(" PagingCookie=").Append(Q(page.PagingCookie)).Append(" GlobalMetadataVersion=").Append(Q(page.GlobalMetadataVersion)).Append('\n');
        if (page.Changes is null)
        {
            text.Append("    Changes: null\n");
            return text.ToString();
        }
        text.Append("    Changes: ").Append(page.Changes.GetType().Name).Append('[').Append(I(page.Changes.Count)).Append("]\n");
        for (var k = 0; k < page.Changes.Count; k++)
        {
            var item = page.Changes[k];
            text.Append("    [").Append(I(k)).Append("] ");
            switch (item)
            {
                case null:
                    text.Append("null\n");
                    break;
                case NewOrUpdatedItem updated:
                    text.Append("NewOrUpdatedItem Type=").Append(updated.Type.ToString()).Append(' ');
                    if (updated.NewOrUpdatedEntity is not { } entity) text.Append("NewOrUpdatedEntity=null\n");
                    else
                    {
                        text.Append("Entity(").Append(entity.LogicalName).Append(") Id=").Append(entity.Id.ToString("D"))
                            .Append(" RowVersion=").Append(entity.RowVersion is null ? "null" : "{rowversion}").Append('\n');
                        foreach (var (key, attribute) in entity.Attributes)
                            text.Append("        ").Append(key).Append('=').Append(attribute is null ? "null" : attribute.GetType().Name + ":" + Scalar(attribute)).Append('\n');
                    }
                    break;
                case RemovedOrDeletedItem removed:
                    text.Append("RemovedOrDeletedItem Type=").Append(removed.Type.ToString()).Append(' ')
                        .Append(removed.RemovedItem is { } reference ? "EntityReference " + reference.LogicalName + ":" + reference.Id.ToString("D") + " Name=" + Q(reference.Name)
                            : "RemovedItem=null").Append('\n');
                    break;
                default:
                    text.Append(item.GetType().Name).Append(" Type=").Append(item.Type.ToString()).Append('\n');
                    break;
            }
        }
        return text.ToString();
    }

    // ---- Review Focus 1 and 2: the paging --------------------------------------------------------------------------------------

    private static RetrieveEntityChangesRequest ChangesRequest(PagingInfo? paging, string? token = null) =>
        new() { EntityName = Tracked, Columns = new ColumnSet("new_name"), PageInfo = paging, DataVersion = token };

    private static ModelRequest ModelChanges(QueryPaging paging, string? token = null)
    {
        var request = new ModelRequest
        {
            Name = Changes,
            Parameters = { ["EntityName"] = Tracked, ["Columns"] = new ColumnSelection { Columns = ["new_name"] }, ["PageInfo"] = paging },
        };
        if (token is not null) request.Parameters["DataVersion"] = token;
        return request;
    }

    /// <summary>The paging of page 2 with every member set: <c>PageNumber</c> 2 with page 1's cookie, <c>Count</c> 1 and both flags.</summary>
    private static PagingInfo SecondPage(string? cookie) =>
        new() { PageNumber = 2, Count = 1, ReturnTotalRecordCount = true, ReturnRecordCountLessThanMarv = true, PagingCookie = cookie };

    private static QueryPaging ModelSecondPage(string? cookie) =>
        new() { PageNumber = 2, Count = 1, ReturnTotalRecordCount = true, ReturnRecordCountLessThanMarv = true, PagingCookie = cookie };

    /// <summary>The paging cookie a page 1 answered: the <c>PagingCookie</c> of its one collection or page result.</summary>
    private static string? CookieOf(IEnumerable? results)
    {
        if (results is null) return null;
        foreach (var (_, value) in Pairs(results))
            if (value is not null && Has(value, "PagingCookie")) return (string?)Property(value, "PagingCookie");
        return null;
    }

    /// <summary>
    /// Review Focus 1 and 2 (<c>paging.txt</c>). Section <c>registrations</c>: which steps the organization takes on RetrieveEntityChanges,
    /// RetrieveDuplicates and the audit reads. Section <c>steps</c>: a stage 20 step on RetrieveEntityChanges of the probe table (three
    /// rows) that leaves the caller's <c>PagingInfo { Count = 50, PageNumber = 1 }</c> as it is, sets its <c>Count</c> to 1 in place, replaces
    /// it with a new <c>PagingInfo { Count = 2, PageNumber = 1 }</c>, or with the string <c>"no paging"</c>; a second step captures what is
    /// held after the first. Per door (the organization service, the pipeline) the answer and the caller's <c>PageInfo</c> after the call.
    /// Section <c>members</c>: RetrieveEntityChanges, RetrieveDuplicates, RetrieveRecordChangeHistory and RetrieveAttributeChangeHistory
    /// with page 2 of a <c>PagingInfo</c> with every member set, through the organization service, the pipeline (or the core's public
    /// boundary outside the pipeline for the audit reads) and the model entry: the answer and the caller's <c>PagingInfo</c> after the call.
    /// </summary>
    [Fact]
    public async Task Paging_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "p";
        await EnsureTrackedTableAsync(kit);
        await AuditReadProbeTests.EnsureTableAsync(kit);
        var rows = new[] { Fixed(100), Fixed(101), Fixed(102) };
        var contacts = new[] { Fixed(110), Fixed(111), Fixed(112) };
        var audited = Fixed(150);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        const string CaptureKey = "f5c-paging-capture";
        var file = new StringBuilder();
        await ForgetTrackedAsync(kit, AllIds);
        await ForgetContactsAsync(kit, contacts);
        await ForgetAuditedAsync(kit, [audited]);
        try
        {
            for (var k = 0; k < rows.Length; k++)
            {
                kit.Name(rows[k], "row " + "abc"[k]);
                await kit.Admin.CreateAsync(new Entity(Tracked, rows[k]) { ["new_name"] = "f5c-row-" + "abc"[k] });
            }
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            foreach (var message in new[] { "RetrieveDuplicates", "RetrieveRecordChangeHistory", "RetrieveAttributeChangeHistory" })
                kit.Name(SdkMessageCatalog.MessageId(message), "sdkmessage id of " + message);

            // ---- registrations ----
            file.Append("=== registrations ===\n");
            foreach (var (message, stage, mode) in new[]
                     {
                         (Changes, 20, 0), (Changes, 40, 0), (Changes, 40, 1), ("RetrieveDuplicates", 20, 0), ("RetrieveRecordChangeHistory", 20, 0),
                         ("RetrieveAttributeChangeHistory", 20, 0),
                     })
            {
                var label = $"{message} stage {I(stage)} {(mode == 0 ? "synchronous" : "asynchronous")}";
                try
                {
                    var step = await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, message, null, stage, mode: mode, config: "page|capture|" + CaptureKey);
                    file.Append(label).Append(": registered\n");
                    await ForgetRegistrationsAsync(kit, [step], []);
                }
                catch (Exception ex)
                {
                    file.Append(label).Append(": ").Append(FaultText(Unwrap(ex))).Append('\n');
                }
            }

            // ---- steps ----
            file.Append("=== steps ===\n");
            var cases = new (string Name, string? Config)[]
            {
                ("the step leaves PageInfo as it is", null),
                ("the step sets Count to 1 in place", "page|count=1"),
                ("the step replaces PageInfo with a new PagingInfo { Count = 2, PageNumber = 1 }", "page|replace=2"),
                ("the step replaces PageInfo with the string \"no paging\"", "page|string"),
            };
            foreach (var (name, config) in cases)
            {
                var registered = new List<Guid>();
                try
                {
                    if (config is not null) registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 20, rank: 1, config: config));
                    registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 20, rank: 2, config: "page|capture|" + CaptureKey));
                    steps.AddRange(registered);
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
                    {
                        AppDomain.CurrentDomain.SetData(CaptureKey, null);
                        var paging = new PagingInfo { Count = 50, PageNumber = 1 };
                        var request = ChangesRequest(paging);
                        var (response, fault) = await run(kit, request);
                        var captured = AppDomain.CurrentDomain.GetData(CaptureKey);
                        file.Append("--- ").Append(name).Append(" / ").Append(door).Append(" ---\n").Append(Outcome(response, fault)).Append('\n');
                        if (response is not null) file.Append(Indent(CoreDump.ValueText("EntityChanges", response.Results["EntityChanges"])));
                        var after = request.Parameters["PageInfo"];
                        file.Append("  caller's PageInfo after the call: ").Append(PagingText(after)).Append('\n')
                            .Append("    the caller's own instance: ").Append(B(ReferenceEquals(after, paging)))
                            .Append("; the instance the step at rank 2 held: ").Append(B(captured is not null && ReferenceEquals(after, captured))).Append('\n');
                    }
                }
                finally
                {
                    await ForgetRegistrationsAsync(kit, registered, []);
                }
            }

            // ---- members ----
            file.Append("=== members ===\n");
            await MembersAsync(kit, file, "RetrieveEntityChanges",
                p => ChangesRequest(p), p => ModelChanges(p), [("service", ServiceAsync), ("pipeline", PipelineAsync)], ModelEntryAsync);

            var duplicates = await kit.DuplicatesAsync();
            const string Mail = "f5c.paging@example.com";
            for (var k = 0; k < contacts.Length; k++)
            {
                kit.Name(contacts[k], "contact " + "abc"[k]);
                await kit.Admin.CreateAsync(new Entity(DuplicateDetectionTestKit.Contact, contacts[k])
                {
                    ["lastname"] = "f5c-paging", [DuplicateDetectionTestKit.Email] = Mail,
                });
            }
            await duplicates.PublishAndRunAsync(await duplicates.RuleAsync());
            await MembersAsync(kit, file, "RetrieveDuplicates",
                p => new RetrieveDuplicatesRequest
                {
                    BusinessEntity = new Entity(DuplicateDetectionTestKit.Contact) { [DuplicateDetectionTestKit.Email] = Mail },
                    MatchingEntityName = DuplicateDetectionTestKit.Contact, PagingInfo = p,
                },
                p => new ModelRequest
                {
                    Name = "RetrieveDuplicates",
                    Parameters =
                    {
                        ["BusinessEntity"] = AttributeRecord(DuplicateDetectionTestKit.Contact, DuplicateDetectionTestKit.Email, Mail),
                        ["MatchingEntityName"] = DuplicateDetectionTestKit.Contact, ["PagingInfo"] = p,
                    },
                },
                [("service", ServiceAsync), ("pipeline", PipelineAsync)], ModelEntryAsync);

            await AuditedRowAsync(kit, audited, async () =>
            {
                var target = new EntityReference(Audited, audited);
                var modelTarget = new RecordReference { LogicalName = Audited, Id = audited };
                await MembersAsync(kit, file, "RetrieveRecordChangeHistory",
                    p => new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = p },
                    p => new ModelRequest { Name = "RetrieveRecordChangeHistory", Parameters = { ["Target"] = modelTarget, ["PagingInfo"] = p } },
                    [("service", ServiceAsync), ("core boundary outside the pipeline", NonPipelineAsync)], ModelNonPipelineAsync);
                await MembersAsync(kit, file, "RetrieveAttributeChangeHistory",
                    p => new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_text", PagingInfo = p },
                    p => new ModelRequest
                    {
                        Name = "RetrieveAttributeChangeHistory",
                        Parameters = { ["Target"] = modelTarget, ["AttributeLogicalName"] = "new_text", ["PagingInfo"] = p },
                    },
                    [("service", ServiceAsync), ("core boundary outside the pipeline", NonPipelineAsync)], ModelNonPipelineAsync);
            });
            CoreDump.AssertGolden("paging.txt", Normalized(kit, file.ToString()), Golden);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally
            {
                try { await ForgetTrackedAsync(kit, AllIds); }
                finally
                {
                    try { await ForgetContactsAsync(kit, contacts); }
                    finally { await ForgetAuditedAsync(kit, [audited]); }
                }
            }
        }
    }

    /// <summary>A model record of <paramref name="table"/> with one attribute.</summary>
    private static ModelRecord AttributeRecord(string table, string column, object value)
    {
        var record = new ModelRecord(table);
        record.Attributes[column] = value;
        return record;
    }

    /// <summary>
    /// Section <c>members</c> of one message: per SDK door, page 1 (<c>Count</c> 1) for its cookie, then page 2 with every member set: the
    /// answer and the caller's <c>PagingInfo</c> after the call; then the model caller's page 2 on the model entry (the answer only).
    /// </summary>
    private static async Task MembersAsync(CoreScenarioKit kit, StringBuilder file, string message, Func<PagingInfo, OrganizationRequest> sdk,
        Func<QueryPaging, ModelRequest> model, (string Door, Door Run)[] doors, Func<CoreScenarioKit, ModelRequest, Task<(ModelResponse?, Exception?)>> entry)
    {
        foreach (var (door, run) in doors)
        {
            file.Append("--- ").Append(message).Append(" / ").Append(door).Append(" ---\n");
            var first = new PagingInfo { PageNumber = 1, Count = 1 };
            var (page1, fault1) = await run(kit, sdk(first));
            file.Append("page 1: ").Append(Outcome(page1, fault1)).Append('\n');
            var cookie = CookieOf(page1?.Results);
            file.Append("  cookie of page 1: ").Append(Q(cookie)).Append('\n');
            var paging = SecondPage(cookie);
            var request = sdk(paging);
            var (response, fault) = await run(kit, request);
            file.Append("page 2: ").Append(Outcome(response, fault)).Append('\n');
            if (response is not null) file.Append(Answer(response.Results));
            var after = request.Parameters.TryGetValue("PagingInfo", out var a) ? a : request.Parameters["PageInfo"];
            file.Append("  caller's PagingInfo after the call: ").Append(PagingText(after)).Append('\n')
                .Append("    the caller's own instance: ").Append(B(ReferenceEquals(after, paging))).Append('\n');
        }
        file.Append("--- ").Append(message).Append(" / model entry ---\n");
        var (modelPage1, modelFault1) = await entry(kit, model(new QueryPaging { PageNumber = 1, Count = 1 }));
        file.Append("page 1: ").Append(Outcome(modelPage1, modelFault1)).Append('\n');
        var modelCookie = CookieOf(modelPage1?.Results);
        file.Append("  cookie of page 1: ").Append(Q(modelCookie)).Append('\n');
        var (modelResponse, modelFault) = await entry(kit, model(ModelSecondPage(modelCookie)));
        file.Append("page 2: ").Append(Outcome(modelResponse, modelFault)).Append('\n');
        if (modelResponse is not null) file.Append(Answer(modelResponse.Results));
    }

    /// <summary>Deletes the contacts of <paramref name="ids"/> that exist, through the service.</summary>
    private static async Task ForgetContactsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT contactid FROM data.contact WHERE contactid IN ({InList(ids)})"))
            await kit.Admin.DeleteAsync("contact", (Guid)row[0]!);
    }

    /// <summary>Removes the <c>new_f2audited</c> rows of <paramref name="ids"/> and every audit row of them.</summary>
    private static async Task ForgetAuditedAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = InList(ids);
        await kit.ExecAsync($"DELETE FROM data.{Audited} WHERE {AuditedId} IN ({list})");
        await kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({list})");
    }

    /// <summary>
    /// With the organization's auditing on (restored in a <c>finally</c>): the <c>new_f2audited</c> row <paramref name="id"/> created
    /// (<c>new_text</c> <c>t0</c>) and updated twice (<c>t1</c>, <c>t2</c>), its three audit rows named <c>audit 1</c> to <c>audit 3</c> in
    /// their order; then <paramref name="body"/>.
    /// </summary>
    private static async Task AuditedRowAsync(CoreScenarioKit kit, Guid id, Func<Task> body)
    {
        var organization = (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;
        var was = Convert.ToBoolean(await kit.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);
        await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = true });
        try
        {
            kit.Name(id, "audited row");
            await kit.Admin.CreateAsync(new Entity(Audited, id) { ["new_name"] = "f5c-audited", ["new_text"] = "t0" });
            await kit.Admin.UpdateAsync(new Entity(Audited, id) { ["new_text"] = "t1" });
            await kit.Admin.UpdateAsync(new Entity(Audited, id) { ["new_text"] = "t2" });
            var audits = await TestSql.RowsAsync(kit.ConnectionString, "SELECT auditid FROM data.audit WHERE objectid = @id ORDER BY createdon, auditid", ("@id", id));
            for (var k = 0; k < audits.Count; k++) kit.Name((Guid)audits[k][0]!, "audit " + I(k + 1));
            await body();
        }
        finally
        {
            await kit.Admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = was });
        }
    }

    // ---- Review Focus 3: the change page ---------------------------------------------------------------------------------------

    /// <summary>How a change page case runs: the stage 40 steps before the capture, and whether a webhook step follows them.</summary>
    private sealed record PageCase(string Name, string[] Configs, bool Webhook = false, bool Async = false);

    /// <summary>
    /// Review Focus 3 (<c>changes.txt</c>). Section <c>members</c>: the public signatures of <c>BusinessEntityChanges</c>,
    /// <c>NewOrUpdatedItem</c> and <c>RemovedOrDeletedItem</c>. Then per case and door (the organization service, the pipeline): the probe
    /// table holds rows 0 to 2, a sync gives a token, row 1 is updated, row 2 deleted and row 3 created; RetrieveEntityChanges with that
    /// token answers row 1 and row 3 updated and row 2 removed. Stage 40 steps change the page (in place: <c>DataToken</c>, the first item
    /// removed, <c>new_name</c> of every updated row; a replacement page; an item with a null entity), a last step captures the page it
    /// holds, and a webhook step at stage 40 may follow. The caller's <c>EntityChanges</c> after the call, whether it is the captured
    /// instance, and each webhook body.
    /// </summary>
    [Fact]
    public async Task Change_pages_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "c";
        await EnsureTrackedTableAsync(kit);
        var rows = new[] { Fixed(200), Fixed(201), Fixed(202), Fixed(203) };
        var endpoint = Fixed(290);
        const string CaptureKey = "f5c-changes-capture";
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var options = kit.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PipelineOptions>>().Value;
        var allowAnyPort = options.WebhookAllowAnyPort;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var file = new StringBuilder("=== members ===\n");
        foreach (var type in new[] { typeof(BusinessEntityChanges), typeof(NewOrUpdatedItem), typeof(RemovedOrDeletedItem) })
            file.Append(Signature(type));
        await ForgetTrackedAsync(kit, AllIds);
        await ForgetEndpointAsync(kit, endpoint);
        try
        {
            for (var k = 0; k < rows.Length; k++) kit.Name(rows[k], "row " + I(k));
            kit.Name(endpoint, "endpoint");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            options.WebhookAllowAnyPort = true;
            await kit.Admin.CreateAsync(new Entity(ServiceEndpointSchema.Table, endpoint)
            {
                ["name"] = "f5c changes hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url, [ServiceEndpointSchema.AuthValue] = "f5c-k3y",
            });
            var cases = new PageCase[]
            {
                new("the steps leave the page as it is", []),
                new("in place: DataToken set, the first item removed, new_name of every updated row set",
                    ["changes|token=f5c-token", "changes|dropfirst", "changes|set=new_name=f5c-set"]),
                new("a replacement page with no item", ["changes|replace"]),
                new("an item with a null entity appended", ["changes|nullitem"]),
                new("a webhook step after no change", [], Webhook: true),
                new("a webhook step after the in-place changes", ["changes|token=f5c-token", "changes|dropfirst", "changes|set=new_name=f5c-set"], Webhook: true),
                new("a webhook step after an item with a null entity", ["changes|nullitem"], Webhook: true),
                new("an asynchronous step at 40 (queued, not run) after the in-place changes",
                    ["changes|token=f5c-token", "changes|dropfirst", "changes|set=new_name=f5c-set"], Async: true),
            };
            foreach (var page in cases)
                foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
                {
                    // The arrangement runs before the case's steps are registered: its sync is a RetrieveEntityChanges too.
                    var token = await ArrangeChangesAsync(kit, rows);
                    var registered = new List<Guid>();
                    var jobsBefore = await JobIdsAsync(kit);
                    try
                    {
                        for (var r = 0; r < page.Configs.Length; r++)
                            registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 40, rank: r + 1, config: page.Configs[r]));
                        registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 40, rank: 7, config: "changes|capture|" + CaptureKey));
                        if (page.Webhook) registered.Add(await WebhookStepAsync(kit, endpoint, Changes, 40, rank: 8));
                        if (page.Async)
                            registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 40, mode: 1, rank: 8, config: "changes|token=f5c-async"));
                        steps.AddRange(registered);
                        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                        AppDomain.CurrentDomain.SetData(CaptureKey, null);
                        receiver.Requests.Clear();
                        var request = ChangesRequest(new PagingInfo { Count = 50, PageNumber = 1 }, token);
                        var (response, fault) = await run(kit, request);
                        var captured = AppDomain.CurrentDomain.GetData(CaptureKey);
                        file.Append("--- ").Append(page.Name).Append(" / ").Append(door).Append(" ---\n").Append(Outcome(response, fault)).Append('\n');
                        if (response is not null)
                        {
                            var held = response.Results.TryGetValue("EntityChanges", out var v) ? v : null;
                            file.Append(PageText(held)).Append("  the instance the step at rank 7 held: ").Append(B(held is not null && ReferenceEquals(held, captured))).Append('\n');
                        }
                        var bodies = receiver.Requests.ToList();
                        if (page.Webhook)
                        {
                            file.Append("  webhook bodies: ").Append(I(bodies.Count)).Append('\n');
                            foreach (var body in bodies) file.Append(Indent(Payload(body.Text), 4));
                        }
                        receiver.Errors.Should().BeEmpty();
                        if (page.Async) file.Append(await JobsAsync(kit, jobsBefore));
                    }
                    finally
                    {
                        try { await ForgetRegistrationsAsync(kit, registered, []); }
                        finally { await ForgetJobsAsync(kit, jobsBefore); }
                    }
                }
            CoreDump.AssertGolden("changes.txt", Normalized(kit, file.ToString()), Golden);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            options.WebhookAllowAnyPort = allowAnyPort;
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally
            {
                try { await ForgetEndpointAsync(kit, endpoint); }
                finally { await ForgetTrackedAsync(kit, AllIds); }
            }
        }
    }

    /// <summary>The public properties of <paramref name="type"/> (getter, public setter) and its public constructors, by name.</summary>
    private static string Signature(Type type)
    {
        var text = new StringBuilder(type.FullName).Append('\n');
        foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                     .Select(c => "  ctor(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")")
                     .Order(StringComparer.Ordinal))
            text.Append(ctor).Append('\n');
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
            text.Append("  ").Append(property.PropertyType.Name).Append(' ').Append(property.Name).Append(" { ")
                .Append(property.GetMethod is { IsPublic: true } ? "get; " : "").Append(property.SetMethod is { IsPublic: true } ? "set; " : "").Append("}\n");
        return text.ToString();
    }

    /// <summary>A synchronous webhook step of <paramref name="endpoint"/> on <paramref name="message"/> (no table filter) at <paramref name="rank"/>.</summary>
    private static Task<Guid> WebhookStepAsync(CoreScenarioKit kit, Guid endpoint, string message, int stage, int rank) =>
        kit.Admin.CreateAsync(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = $"f5c hook {message} {stage}",
            ["sdkmessageid"] = new EntityReference("sdkmessage", SdkMessageCatalog.MessageId(message)),
            ["eventhandler"] = new EntityReference(ServiceEndpointSchema.Table, endpoint),
            ["stage"] = new OptionSetValue(stage),
            ["mode"] = new OptionSetValue(0),
            ["rank"] = rank,
        });

    /// <summary>
    /// The change page arrangement (no step of the case registered yet): rows 0 to 2 created, a sync without a token (its
    /// <c>DataToken</c> returned), row 1 updated, row 2 deleted (logged), row 3 created.
    /// </summary>
    private static async Task<string> ArrangeChangesAsync(CoreScenarioKit kit, Guid[] rows)
    {
        await ForgetTrackedAsync(kit, rows);
        for (var k = 0; k < 3; k++) await kit.Admin.CreateAsync(new Entity(Tracked, rows[k]) { ["new_name"] = "f5c-change-" + I(k) });
        var sync = (RetrieveEntityChangesResponse)await kit.Admin.ExecuteAsync(ChangesRequest(new PagingInfo { Count = 50, PageNumber = 1 }));
        await kit.Admin.UpdateAsync(new Entity(Tracked, rows[1]) { ["new_name"] = "f5c-change-1 updated" });
        await kit.Admin.DeleteAsync(Tracked, rows[2]);
        await kit.Admin.CreateAsync(new Entity(Tracked, rows[3]) { ["new_name"] = "f5c-change-3" });
        return sync.EntityChanges.DataToken;
    }

    /// <summary>The ids of the <c>asyncoperation</c> rows.</summary>
    private static async Task<HashSet<Guid>> JobIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid FROM data.asyncoperation")).Select(r => (Guid)r[0]!)];

    /// <summary>The jobs the call queued (the <c>asyncoperation</c> rows not in <paramref name="before"/>): name, message, state and the stored context.</summary>
    private static async Task<string> JobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var jobs = (await TestSql.RowsAsync(kit.ConnectionString, "SELECT asyncoperationid, messagename, operationtype, statecode, data FROM data.asyncoperation"))
            .Where(r => !before.Contains((Guid)r[0]!)).ToList();
        var text = new StringBuilder("  queued jobs: ").Append(I(jobs.Count)).Append('\n');
        foreach (var job in jobs)
        {
            text.Append("    messagename=").Append(Q(job[1] as string)).Append(", operationtype=").Append(Convert.ToString(job[2], CultureInfo.InvariantCulture))
                .Append(", statecode=").Append(Convert.ToString(job[3], CultureInfo.InvariantCulture)).Append('\n');
            var data = job[4] as string ?? "";
            string pretty;
            try
            {
                pretty = System.Xml.Linq.XDocument.Parse(data).ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            }
            catch (System.Xml.XmlException)
            {
                pretty = data;
            }
            pretty = PayloadDate.Replace(pretty, "{date}");
            pretty = XmlRowVersion.Replace(pretty, m => m.Groups[1].Value + "{rowversion}");
            text.Append(Indent(pretty, 6));
        }
        return text.ToString();
    }

    /// <summary>
    /// Deletes, one id at a time, the <c>asyncoperation</c> rows not in the whole-table snapshot <paramref name="before"/>: the jobs the
    /// case queued, as long as nothing else writes the table during the case (the <c>xrmd</c> collection runs one test at a time and the
    /// fixture's async worker is off).
    /// </summary>
    private static async Task ForgetJobsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await JobIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", id));
    }

    /// <summary>A webhook body, indented with its members in the order received; dates and row versions by role (ids by the kit).</summary>
    private static string Payload(string body)
    {
        var text = JsonNode.Parse(body)!.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal);
        text = PayloadDate.Replace(text, "{date}");
        return PayloadRowVersion.Replace(text, m => m.Groups[1].Value + "{rowversion}");
    }

    // ---- Review Focus 4: the nested answer -------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 4 (<c>nested.txt</c>): AddToQueue of an email to a queue of its own per case, through the organization service (plain,
    /// and with a stage 40 step on Create of <c>queueitem</c> that sets <c>OutputParameters["id"]</c> to a fixed id), through the pipeline
    /// and the core's public boundary with an SDK nested delegate that runs the pipeline (each with that step; their plain twins are
    /// <c>core-response-golden/AddToQueue.txt</c>), through the public boundary with a delegate that
    /// answers a <c>CreateResponse</c> holding a fixed id without writing, and without a delegate. Per case the <c>QueueItemId</c> by role
    /// (or the fault) and the <c>queueitem</c> rows of the case's queue.
    /// </summary>
    [Fact]
    public async Task Nested_answers_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "n";
        var stepId = Fixed(301);
        var answerId = Fixed(302);
        kit.Name(stepId, "id the step sets");
        kit.Name(answerId, "id the delegate answers");
        var queues = Enumerable.Range(0, 6).Select(c => Fixed(310 + c)).ToArray();
        var emails = Enumerable.Range(0, 6).Select(c => Fixed(320 + c)).ToArray();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        var file = new StringBuilder();
        await ForgetQueuesAsync(kit, queues, emails);
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            var cases = new (string Name, bool Step, Door Run)[]
            {
                ("organization service", false, ServiceAsync),
                ("organization service, step at 40 on the queueitem Create sets id", true, ServiceAsync),
                ("pipeline, step at 40 on the queueitem Create sets id", true, PipelineAsync),
                ("public boundary, nested delegate runs the pipeline, step at 40 on the queueitem Create sets id", true, BoundaryAsync),
                ("public boundary, nested delegate answers a CreateResponse with a fixed id and writes nothing", false,
                    (k, r) => DirectAsync(k, r, (_, _) => Task.FromResult<OrganizationResponse>(new CreateResponse { Results = { ["id"] = answerId } }))),
                ("public boundary without a nested delegate", false, (k, r) => DirectAsync(k, r, null)),
            };
            for (var c = 0; c < cases.Length; c++)
            {
                var (name, step, run) = cases[c];
                kit.Name(queues[c], $"case {I(c)} queue");
                kit.Name(emails[c], $"case {I(c)} email");
                await kit.Admin.CreateAsync(new Entity("queue", queues[c])
                {
                    ["name"] = "f5c queue " + I(c), ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1),
                });
                await kit.Admin.CreateAsync(new Entity("email", emails[c]) { ["subject"] = "f5c email " + I(c) });
                var registered = new List<Guid>();
                try
                {
                    if (step)
                        registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, "Create", "queueitem", 40, config: "id|" + stepId.ToString("D")));
                    steps.AddRange(registered);
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    var (response, fault) = await run(kit, new AddToQueueRequest { Target = new EntityReference("email", emails[c]), DestinationQueueId = queues[c] });
                    var stored = await TestSql.RowsAsync(kit.ConnectionString, "SELECT queueitemid, objectid FROM data.queueitem WHERE queueid = @q", ("@q", queues[c]));
                    foreach (var row in stored) kit.Name((Guid)row[0]!, $"case {I(c)} stored queueitem");
                    file.Append("--- ").Append(name).Append(" ---\n").Append(Outcome(response, fault)).Append('\n');
                    if (response is not null)
                        file.Append("  QueueItemId: ").Append(response.Results.TryGetValue("QueueItemId", out var id) && id is not null ? Scalar(id) : "absent").Append('\n');
                    file.Append("  queueitem rows of the queue: ").Append(I(stored.Count)).Append('\n');
                    foreach (var row in stored)
                        file.Append("    queueitemid=").Append(((Guid)row[0]!).ToString("D")).Append(", objectid=").Append(row[1] is Guid o ? o.ToString("D") : "null").Append('\n');
                }
                finally
                {
                    await ForgetRegistrationsAsync(kit, registered, []);
                }
            }
            CoreDump.AssertGolden("nested.txt", Normalized(kit, file.ToString()), Golden);
        }
        finally
        {
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally { await ForgetQueuesAsync(kit, queues, emails); }
        }
    }

    /// <summary>
    /// <see cref="SdkCoreSdkBoundary.ExecuteCoreAsync"/> with the SDK nested delegate <paramref name="nested"/> (or none), as the
    /// administrator, in a transaction of its own committed when the call succeeds.
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> DirectAsync(CoreScenarioKit kit, OrganizationRequest request,
        SdkNestedRequest? nested)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var response = await SdkCoreSdkBoundary.ExecuteCoreAsync(core, request, kit.Caller, new DataSession(conn, tx), nested);
            await tx.CommitAsync();
            return (response, null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }

    /// <summary>Removes the queue items of <paramref name="queues"/> (the rows the cases' calls created), then the emails and the queues, by id.</summary>
    private static async Task ForgetQueuesAsync(CoreScenarioKit kit, Guid[] queues, Guid[] emails)
    {
        await kit.ExecAsync($"DELETE FROM data.queueitem WHERE queueid IN ({InList(queues)}) OR objectid IN ({InList(emails)})");
        foreach (var (table, key, ids) in new[] { ("email", "activityid", emails), ("queue", "queueid", queues) })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {key} FROM data.{table} WHERE {key} IN ({InList(ids)})"))
                await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
    }

    // ---- Review Focus 5: the query read ----------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 5 (<c>query.txt</c>): RetrieveMultiple through the pipeline and the organization service with <c>Query</c> absent,
    /// null and a string: per case the outcome. No <c>QueryBase</c> subclass can be declared outside the SDK (its abstract <c>Accept</c>
    /// takes a type the SDK does not make public; see the README).
    /// </summary>
    [Fact]
    public async Task Queries_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "q";
        var file = new StringBuilder();
        var cases = new (string Name, Func<OrganizationRequest> Request)[]
        {
            ("Query absent", () => new OrganizationRequest("RetrieveMultiple")),
            ("Query null", () => new OrganizationRequest("RetrieveMultiple") { ["Query"] = null }),
            ("Query a string", () => new OrganizationRequest("RetrieveMultiple") { ["Query"] = "account" }),
        };
        foreach (var (door, run) in new (string, Door)[] { ("pipeline", PipelineAsync), ("service", ServiceAsync) })
            foreach (var (name, build) in cases)
            {
                var (response, fault) = await run(kit, build());
                file.Append(name).Append(" / ").Append(door).Append(": ").Append(Outcome(response, fault)).Append('\n');
            }
        CoreDump.AssertGolden("query.txt", Normalized(kit, file.ToString()), Golden);
    }

    // ---- Decision 6: misplaced values ------------------------------------------------------------------------------------------

    /// <summary>
    /// Decision 6 (<c>misplaced.txt</c>): the run-time text of a <c>PagingInfo</c> and a <c>BusinessEntityChanges</c>; then each fault
    /// site of the model side that prints a parameter value or its type, with a <c>PagingInfo</c> and a <c>BusinessEntityChanges</c> as
    /// that parameter, through the organization service and the pipeline (the core's public boundary outside the pipeline for the audit
    /// read); the same values as an attribute of a Create of the probe table
    /// and as a value in <c>ExecuteCosmosSqlQuery</c>'s <c>QueryParameters</c>; and a <c>PagingInfo</c> as a parameter a Create does not
    /// read, which a stage 20 step replaces or captures and a context dump step at 20 reads.
    /// </summary>
    [Fact]
    public async Task Misplaced_values_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        kit.Section = "m";
        await EnsureTrackedTableAsync(kit);
        await AuditReadProbeTests.EnsureTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        var row = Fixed(600);
        kit.Name(row, "created row");
        kit.Name(Fixed(601), "team template id");
        kit.Name(Fixed(602), "audited id");
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        const string CaptureKey = "f5c-misplaced-capture";
        var file = new StringBuilder("=== ToString ===\n")
            .Append("new PagingInfo { Count = 3, PageNumber = 1 }: ").Append(Q(new PagingInfo { Count = 3, PageNumber = 1 }.ToString())).Append('\n')
            .Append("new BusinessEntityChanges { DataToken = \"f5c\" }: ").Append(Q(new BusinessEntityChanges { DataToken = "f5c" }.ToString())).Append('\n');
        await ForgetTrackedAsync(kit, AllIds);
        try
        {
            var values = new (string Name, Func<object> Value)[]
            {
                ("PagingInfo", () => new PagingInfo { Count = 3, PageNumber = 1 }),
                ("BusinessEntityChanges", () => new BusinessEntityChanges { DataToken = "f5c" }),
            };
            var sites = new (string Name, Func<object, OrganizationRequest> Request, bool NonPipeline)[]
            {
                ("Create of new_f5ctracked with SuppressDuplicateDetection = value",
                    v => new CreateRequest { Target = new Entity(Tracked, row) { ["new_name"] = "f5c-misplaced" }, ["SuppressDuplicateDetection"] = v }, false),
                ("Create with Target = value", v => new OrganizationRequest("Create") { ["Target"] = v }, false),
                ("AddUserToRecordTeam with Record = value",
                    v => new OrganizationRequest("AddUserToRecordTeam") { ["Record"] = v, ["SystemUserId"] = kit.Caller.UserId, ["TeamTemplateId"] = Fixed(601) }, false),
                ("RetrieveMultiple with Query = value", v => new OrganizationRequest("RetrieveMultiple") { ["Query"] = v }, false),
                ("RetrieveEntityChanges of new_f5ctracked with PageInfo = value",
                    v => new OrganizationRequest(Changes) { ["EntityName"] = Tracked, ["Columns"] = new ColumnSet("new_name"), ["PageInfo"] = v }, false),
                ("RetrieveRecordChangeHistory with PagingInfo = value",
                    v => new OrganizationRequest("RetrieveRecordChangeHistory") { ["Target"] = new EntityReference(Audited, Fixed(602)), ["PagingInfo"] = v }, true),
                ("ExecuteCosmosSqlQuery with QueryParameters { @p = value }",
                    v => new OrganizationRequest("ExecuteCosmosSqlQuery")
                    {
                        ["QueryText"] = "SELECT c.props.pb_name AS n FROM c WHERE c.props.pb_name = @p", ["EntityLogicalName"] = "new_ed2cosmos",
                        ["QueryParameters"] = new ParameterCollection { ["@p"] = v },
                    }, false),
                ("Create of new_f5ctracked with new_name = value", v => new CreateRequest { Target = new Entity(Tracked, row) { ["new_name"] = v } }, false),
            };
            file.Append("=== sites ===\n");
            foreach (var (site, build, nonPipeline) in sites)
                foreach (var (valueName, value) in values)
                    foreach (var (door, run) in new (string, Door)[]
                             {
                                 ("service", ServiceAsync),
                                 nonPipeline ? ("core boundary outside the pipeline", NonPipelineAsync) : ("pipeline", PipelineAsync),
                             })
                    {
                        await ForgetTrackedAsync(kit, [row]);
                        var (response, fault) = await run(kit, build(value()));
                        file.Append(site).Append(" / ").Append(valueName).Append(" / ").Append(door).Append(": ").Append(Outcome(response, fault)).Append('\n');
                        if (response is not null) file.Append(Answer(response.Results));
                        var stored = await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{Tracked} WHERE {TrackedId} = @id", ("@id", row));
                        if (stored > 0) file.Append("  the row is stored\n");
                    }

            // A PagingInfo as a parameter a Create does not read.
            file.Append("=== extra parameters ===\n");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            var dump = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Dump);
            types.AddRange([probe, dump]);
            var extra = new (string Name, string Parameter, string Config)[]
            {
                ("Extra sent by the caller, replaced by a step at 20 (put|Extra)", "Extra", "put|Extra|" + CaptureKey),
                ("PageInfo sent by the caller, captured by a step at 20", "PageInfo", "page|capture|" + CaptureKey),
            };
            foreach (var (name, parameter, config) in extra)
            {
                var registered = new List<Guid>();
                var before = await DumpIdsAsync(kit);
                try
                {
                    registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, "Create", Tracked, 20, rank: 1, config: config));
                    registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dump, "Create", Tracked, 20, rank: 2, config: TestEntities.PipeLog2));
                    steps.AddRange(registered);
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();
                    foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
                    {
                        await ForgetTrackedAsync(kit, [row]);
                        AppDomain.CurrentDomain.SetData(CaptureKey, null);
                        var sent = new PagingInfo { Count = 3, PageNumber = 1 };
                        var request = new CreateRequest { Target = new Entity(Tracked, row) { ["new_name"] = "f5c-extra" }, [parameter] = sent };
                        var (response, fault) = await run(kit, request);
                        var captured = AppDomain.CurrentDomain.GetData(CaptureKey);
                        var after = request.Parameters[parameter];
                        file.Append("--- ").Append(name).Append(" / ").Append(door).Append(" ---\n").Append(Outcome(response, fault)).Append('\n')
                            .Append("  caller's ").Append(parameter).Append(" after the call: ").Append(PagingText(after)).Append('\n')
                            .Append("    the caller's own instance: ").Append(B(ReferenceEquals(after, sent)))
                            .Append("; the instance the step at rank 1 held: ").Append(B(captured is not null && ReferenceEquals(after, captured))).Append('\n')
                            .Append("  the step at rank 1 held the caller's instance: ").Append(B(captured is not null && ReferenceEquals(captured, sent))).Append('\n')
                            .Append(await DumpsAsync(kit, before));
                        await ForgetDumpsAsync(kit, before);
                    }
                }
                finally
                {
                    try { await ForgetRegistrationsAsync(kit, registered, []); }
                    finally { await ForgetDumpsAsync(kit, before); }
                }
            }
            CoreDump.AssertGolden("misplaced.txt", Normalized(kit, file.ToString()), Golden);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally { await ForgetTrackedAsync(kit, AllIds); }
        }
    }

    /// <summary>The ids of the <c>pb_pipe2log</c> rows (the context dump's log).</summary>
    private static async Task<HashSet<Guid>> DumpIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id FROM data.{TestEntities.PipeLog2}")).Select(r => (Guid)r[0]!)];

    /// <summary>The dumps the call wrote (the <c>pb_pipe2log</c> rows not in <paramref name="before"/>), in their order: the <c>InputParameters</c> block of each.</summary>
    private static async Task<string> DumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id, pb_name, pb_data FROM data.{TestEntities.PipeLog2}"))
        {
            if (before.Contains((Guid)row[0]!)) continue;
            var data = ((string?)row[2] ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), (string)row[1]!, data[(eol + 1)..]));
        }
        var text = new StringBuilder("  dumps: ").Append(I(dumps.Count)).Append('\n');
        foreach (var (_, name, data) in dumps.OrderBy(d => d.Seq))
            text.Append("  --- dump ").Append(name).Append(" ---\n").Append(Indent(Block(data, "InputParameters")));
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text.ToString(), m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + I(tokens.Count + 1);
            return n;
        });
    }

    /// <summary>
    /// Deletes, one id at a time, the <c>pb_pipe2log</c> rows not in the whole-table snapshot <paramref name="before"/>: the rows the
    /// case's steps wrote, as long as nothing else writes the table during the case (the <c>xrmd</c> collection runs one test at a time).
    /// </summary>
    private static async Task ForgetDumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await DumpIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, $"DELETE FROM data.{TestEntities.PipeLog2} WHERE {TestEntities.PipeLog2}id = @id", ("@id", id));
    }

    /// <summary>The context property <paramref name="name"/> of a dump with its nested lines (the lines up to the next property).</summary>
    private static string Block(string dump, string name)
    {
        var lines = dump.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("  " + name + ":", StringComparison.Ordinal));
        start.Should().BeGreaterThan(0, $"the dump has {name}");
        var text = new StringBuilder(lines[start]).Append('\n');
        for (var i = start + 1; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++) text.Append(lines[i]).Append('\n');
        return text.ToString();
    }

    // ---- Task 2: a top-level PagingInfo crosses the mirror as its QueryPaging twin ----------------------------------------------

    /// <summary>The fixed ids Task 2 puts in the probe table, the contacts and <c>new_f2audited</c> (500 to 549).</summary>
    private static IEnumerable<Guid> TopLevelIds => Enumerable.Range(500, 50).Select(Fixed);

    /// <summary>
    /// Records, at each core message, the request's name and its paging parameter (<c>PageInfo</c> or <c>PagingInfo</c>) with the
    /// <c>Count</c> a <see cref="QueryPaging"/> holds at that moment.
    /// </summary>
    private sealed class PagingSeam
    {
        public List<(string? Name, object? Paging, int? Count)> Seen { get; } = [];

        public void Add(ModelRequest request)
        {
            var paging = request.Parameters.TryGetValue("PageInfo", out var a) ? a : request.Parameters.TryGetValue("PagingInfo", out var b) ? b : null;
            lock (Seen) Seen.Add((request.Name, paging, (paging as QueryPaging)?.Count));
        }

        public (object? Paging, int? Count) Single(string name)
        {
            lock (Seen)
            {
                var hits = Seen.Where(s => s.Name == name).ToList();
                hits.Should().ContainSingle(name);
                return (hits[0].Paging, hits[0].Count);
            }
        }
    }

    /// <summary>
    /// S.2f5c Task 2, Review Focus 1: with a stage 20 step on RetrieveEntityChanges that sets the caller's <c>PageInfo.Count</c> to 1 in
    /// place and a second step that captures what it holds, the captured instance is the caller's own <c>PagingInfo</c> (one instance
    /// across the mirror), and the core (the <c>CoreOperations.MessageRequest</c> seam) sees a <see cref="QueryPaging"/> whose
    /// <c>Count</c> is the step's in-place value; the answer is one row of three. Through the organization service and the pipeline.
    /// </summary>
    [Fact]
    public async Task Top_level_paging_is_one_instance()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTrackedTableAsync(kit);
        var rows = new[] { Fixed(500), Fixed(501), Fixed(502) };
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        const string CaptureKey = "f5c-top-level-capture";
        await ForgetTrackedAsync(kit, TopLevelIds);
        try
        {
            for (var k = 0; k < rows.Length; k++)
                await kit.Admin.CreateAsync(new Entity(Tracked, rows[k]) { ["new_name"] = "f5c-top-" + "abc"[k] });
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 20, rank: 1, config: "page|count=1"));
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 20, rank: 2, config: "page|capture|" + CaptureKey));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
            {
                AppDomain.CurrentDomain.SetData(CaptureKey, null);
                var seam = new PagingSeam();
                Xrmd.Core.CoreOperations.MessageRequest.Value = seam.Add;
                try
                {
                    var paging = new PagingInfo { Count = 50, PageNumber = 1 };
                    var request = ChangesRequest(paging);
                    var (response, fault) = await run(kit, request);
                    fault.Should().BeNull(door);
                    var page = (BusinessEntityChanges)response!.Results["EntityChanges"];
                    page.Changes.Should().ContainSingle(door);
                    page.MoreRecords.Should().BeTrue(door);
                    AppDomain.CurrentDomain.GetData(CaptureKey).Should().BeSameAs(paging, $"{door}: the step holds the caller's own PagingInfo");
                    request.Parameters["PageInfo"].Should().BeSameAs(paging, door);
                    paging.Count.Should().Be(1, door);
                    var (seen, count) = seam.Single(Changes);
                    seen.Should().BeOfType<QueryPaging>($"{door}: the core reads the twin");
                    count.Should().Be(1, $"{door}: the twin holds the step's in-place value");
                }
                finally
                {
                    Xrmd.Core.CoreOperations.MessageRequest.Value = null;
                }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally { await ForgetTrackedAsync(kit, TopLevelIds); }
        }
    }

    /// <summary>
    /// S.2f5c Task 2, Review Focus 2: the core (the <c>CoreOperations.MessageRequest</c> seam) sees a <see cref="QueryPaging"/> with the
    /// caller's five members for RetrieveEntityChanges and RetrieveDuplicates through the organization service and the pipeline, and for
    /// the two audit reads through the core's boundary outside the pipeline (the organization service answers those itself: there the
    /// answer is page 2); the caller's <c>PagingInfo</c> after the call is its own instance with the five members as sent. Decision 6: a model caller's
    /// <see cref="QueryPaging"/> on RetrieveEntityChanges reaches a stage 20 <c>page|capture</c> step as a <c>PagingInfo</c> with its
    /// values, and the core gets the model caller's own instance back. <c>CoreSdkBridges</c> has no member <c>Paging</c>, and no source
    /// file names it.
    /// </summary>
    [Fact]
    public async Task Paging_reaches_the_core_as_a_model_value()
    {
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMember("Paging", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance) ?? []).Should().BeEmpty();
        var root = ElasticEdgeProbeTests.RepositoryRoot();
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("CoreSdkBridges.Paging", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f)).Should().BeEmpty();

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTrackedTableAsync(kit);
        await AuditReadProbeTests.EnsureTableAsync(kit);
        var rows = new[] { Fixed(510), Fixed(511), Fixed(512) };
        var contacts = new[] { Fixed(520), Fixed(521), Fixed(522) };
        var audited = Fixed(530);
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        const string CaptureKey = "f5c-model-capture";
        await ForgetTrackedAsync(kit, TopLevelIds);
        await ForgetContactsAsync(kit, contacts);
        await ForgetAuditedAsync(kit, [audited]);
        try
        {
            for (var k = 0; k < rows.Length; k++)
                await kit.Admin.CreateAsync(new Entity(Tracked, rows[k]) { ["new_name"] = "f5c-model-" + "abc"[k] });

            // The four messages, each with page 2 of Count 1 and every member set (with page 1's cookie).
            // The organization service answers the audit reads itself (no core message seam): there the answer's cookie of page 2
            // shows that the twin was read.
            async Task CheckAsync(string message, string door, Door run, Func<PagingInfo, OrganizationRequest> build, bool seamed = true)
            {
                var (page1, fault1) = await run(kit, build(new PagingInfo { PageNumber = 1, Count = 1 }));
                fault1.Should().BeNull($"{message} / {door}: page 1");
                var cookie = CookieOf(page1!.Results);
                var seam = new PagingSeam();
                Xrmd.Core.CoreOperations.MessageRequest.Value = seam.Add;
                try
                {
                    var paging = SecondPage(cookie);
                    var request = build(paging);
                    var (response, fault) = await run(kit, request);
                    fault.Should().BeNull($"{message} / {door}");
                    var after = request.Parameters.TryGetValue("PagingInfo", out var a) ? a : request.Parameters["PageInfo"];
                    after.Should().BeSameAs(paging, $"{message} / {door}");
                    paging.Should().BeEquivalentTo(SecondPage(cookie), $"{message} / {door}: the five members as sent");
                    if (!seamed)
                    {
                        CookieOf(response!.Results).Should().Be("<cookie page=\"2\" />", $"{message} / {door}: page 2 was read");
                        return;
                    }
                    var (seen, _) = seam.Single(message);
                    var twin = seen.Should().BeOfType<QueryPaging>($"{message} / {door}: the core reads the twin").Subject;
                    twin.Should().BeEquivalentTo(new { PageNumber = 2, Count = 1, ReturnTotalRecordCount = true, ReturnRecordCountLessThanMarv = true, PagingCookie = cookie });
                }
                finally
                {
                    Xrmd.Core.CoreOperations.MessageRequest.Value = null;
                }
            }

            foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
                await CheckAsync(Changes, door, run, p => ChangesRequest(p));

            var duplicates = await kit.DuplicatesAsync();
            const string Mail = "f5c.top-level@example.com";
            foreach (var contact in contacts)
                await kit.Admin.CreateAsync(new Entity(DuplicateDetectionTestKit.Contact, contact)
                {
                    ["lastname"] = "f5c-top-level", [DuplicateDetectionTestKit.Email] = Mail,
                });
            await duplicates.PublishAndRunAsync(await duplicates.RuleAsync());
            foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
                await CheckAsync("RetrieveDuplicates", door, run, p => new RetrieveDuplicatesRequest
                {
                    BusinessEntity = new Entity(DuplicateDetectionTestKit.Contact) { [DuplicateDetectionTestKit.Email] = Mail },
                    MatchingEntityName = DuplicateDetectionTestKit.Contact, PagingInfo = p,
                });

            await AuditedRowAsync(kit, audited, async () =>
            {
                var target = new EntityReference(Audited, audited);
                foreach (var (door, run, seamed) in new (string, Door, bool)[]
                         { ("service", ServiceAsync, false), ("core boundary outside the pipeline", NonPipelineAsync, true) })
                {
                    await CheckAsync("RetrieveRecordChangeHistory", door, run, p => new RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = p }, seamed);
                    await CheckAsync("RetrieveAttributeChangeHistory", door, run,
                        p => new RetrieveAttributeChangeHistoryRequest { Target = target, AttributeLogicalName = "new_text", PagingInfo = p }, seamed);
                }
            });

            // Decision 6: a model caller's QueryPaging reaches a step as its PagingInfo twin.
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 20, rank: 1, config: "page|capture|" + CaptureKey));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            var modelSeam = new PagingSeam();
            Xrmd.Core.CoreOperations.MessageRequest.Value = modelSeam.Add;
            try
            {
                var modelPaging = new QueryPaging { Count = 50, PageNumber = 1 };
                var (modelResponse, modelFault) = await ModelEntryAsync(kit, ModelChanges(modelPaging));
                modelFault.Should().BeNull();
                modelResponse.Should().NotBeNull();
                var held = AppDomain.CurrentDomain.GetData(CaptureKey).Should().BeOfType<PagingInfo>("the step holds the twin of the model caller's paging").Subject;
                held.Count.Should().Be(50);
                held.PageNumber.Should().Be(1);
                modelSeam.Single(Changes).Paging.Should().BeSameAs(modelPaging, "the core gets the model caller's own paging back");
            }
            finally
            {
                Xrmd.Core.CoreOperations.MessageRequest.Value = null;
            }
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally
            {
                try { await ForgetTrackedAsync(kit, TopLevelIds); }
                finally
                {
                    try { await ForgetContactsAsync(kit, contacts); }
                    finally { await ForgetAuditedAsync(kit, [audited]); }
                }
            }
        }
    }

    // ---- Task 3: the change page has a model twin the mirror pairs --------------------------------------------------------------

    /// <summary>The fixed ids Task 3 puts in the probe table (550 to 569).</summary>
    private static IEnumerable<Guid> ChangePageIds => Enumerable.Range(550, 20).Select(Fixed);

    /// <summary>
    /// S.2f5c Task 3, Review Focus 3: with a stage 40 step on RetrieveEntityChanges that sets the page's <c>DataToken</c> in place and a
    /// <c>changes|capture</c> step after it, the page the caller gets is the instance the step held (one instance across the mirror),
    /// with the step's token, through the organization service and the pipeline. Decision 6: a model caller's RetrieveEntityChanges
    /// answer holds a <see cref="Xrmd.Model.Records.RecordChanges"/>, without a step (the rows and the reference the change tracker
    /// built) and with the same steps (the step held a <c>BusinessEntityChanges</c>, and the answer carries its token).
    /// <c>CoreSdkBridges</c> has no member <c>EntityChanges</c>, and no source file names it.
    /// </summary>
    [Fact]
    public async Task Change_page_is_one_instance()
    {
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMember("EntityChanges", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance) ?? []).Should().BeEmpty();
        var root = ElasticEdgeProbeTests.RepositoryRoot();
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("CoreSdkBridges.EntityChanges", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f)).Should().BeEmpty();

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureTrackedTableAsync(kit);
        var rows = new[] { Fixed(550), Fixed(551), Fixed(552), Fixed(553) };
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        const string CaptureKey = "f5c-change-page-capture";
        await ForgetTrackedAsync(kit, ChangePageIds);
        try
        {
            // Without a step: the model caller's answer is the model page (rows 1 and 3 updated, then row 2 removed).
            var token = await ArrangeChangesAsync(kit, rows);
            var (plain, plainFault) = await ModelEntryAsync(kit, ModelChanges(new QueryPaging { Count = 50, PageNumber = 1 }, token));
            plainFault.Should().BeNull();
            var page = plain!.Results["EntityChanges"].Should().BeOfType<Xrmd.Model.Records.RecordChanges>("a model caller gets the model page").Subject;
            page.DataToken.Should().NotBeNullOrEmpty();
            page.MoreRecords.Should().BeFalse();
            page.Changes.Should().HaveCount(3);
            page.Changes.Take(2).Select(c => c.Should().BeOfType<Xrmd.Model.Records.ChangedRecord>().Subject.NewOrUpdatedEntity!.Id)
                .Should().Equal(rows[1], rows[3]);
            var removed = page.Changes[2].Should().BeOfType<Xrmd.Model.Records.RemovedRecord>().Subject.RemovedItem!;
            (removed.LogicalName, removed.Id, removed.Name, removed.KeyAttributes.Count).Should().Be((Tracked, rows[2], (string?)null, 0));

            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            var probe = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, Probe);
            types.Add(probe);
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 40, rank: 1, config: "changes|token=f5c-one"));
            steps.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, probe, Changes, null, 40, rank: 7, config: "changes|capture|" + CaptureKey));
            kit.Services.GetRequiredService<StepRegistry>().Invalidate();
            foreach (var (door, run) in new (string, Door)[] { ("service", ServiceAsync), ("pipeline", PipelineAsync) })
            {
                AppDomain.CurrentDomain.SetData(CaptureKey, null);
                var (response, fault) = await run(kit, ChangesRequest(new PagingInfo { Count = 50, PageNumber = 1 }, token));
                fault.Should().BeNull(door);
                var held = response!.Results["EntityChanges"].Should().BeOfType<BusinessEntityChanges>(door).Subject;
                held.Should().BeSameAs(AppDomain.CurrentDomain.GetData(CaptureKey), $"{door}: the caller gets the page the step held");
                held.DataToken.Should().Be("f5c-one", door);
                held.Changes.Should().HaveCount(3, door);
            }

            // With the steps: the step holds the SDK twin, and the model caller's answer is the model page with the step's token.
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            var (modelResponse, modelFault) = await ModelEntryAsync(kit, ModelChanges(new QueryPaging { Count = 50, PageNumber = 1 }, token));
            modelFault.Should().BeNull();
            AppDomain.CurrentDomain.GetData(CaptureKey).Should().BeOfType<BusinessEntityChanges>("the step holds the SDK twin");
            var stepped = modelResponse!.Results["EntityChanges"].Should().BeOfType<Xrmd.Model.Records.RecordChanges>("a model caller gets the model page").Subject;
            stepped.DataToken.Should().Be("f5c-one");
            stepped.Changes.Should().HaveCount(3);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(CaptureKey, null);
            try { await ForgetRegistrationsAsync(kit, steps, types); }
            finally { await ForgetTrackedAsync(kit, ChangePageIds); }
        }
    }

    // ---- Task 4: the nested answer is read at the boundary; the core reads model queries only ---------------------------------

    /// <summary>
    /// S.2f5c Task 4, Review Focus 4: with the <c>CoreOperations.MessageRequest</c> seam unset, AddToQueue through the core's public
    /// boundary with an SDK nested delegate that answers a <c>CreateResponse</c> holding a fixed id without writing answers that id as
    /// <c>QueueItemId</c>: the boundary reads the nested answer in before the core reads it. <c>CoreSdkBridges</c> has no member
    /// <c>NestedResponse</c>.
    /// </summary>
    [Fact]
    public async Task Nested_answers_are_current()
    {
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMember("NestedResponse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance) ?? []).Should().BeEmpty();

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        Xrmd.Core.CoreOperations.MessageRequest.Value = null;
        var answerId = Fixed(572);
        Guid[] queues = [Fixed(570)], emails = [Fixed(571)];
        await ForgetQueuesAsync(kit, queues, emails);
        try
        {
            await kit.Admin.CreateAsync(new Entity("queue", queues[0])
            {
                ["name"] = "f5c queue current", ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1),
            });
            await kit.Admin.CreateAsync(new Entity("email", emails[0]) { ["subject"] = "f5c email current" });
            var (response, fault) = await DirectAsync(kit,
                new AddToQueueRequest { Target = new EntityReference("email", emails[0]), DestinationQueueId = queues[0] },
                (_, _) => Task.FromResult<OrganizationResponse>(new CreateResponse { Results = { ["id"] = answerId } }));
            fault.Should().BeNull();
            response.Should().BeOfType<AddToQueueResponse>();
            response!.Results["QueueItemId"].Should().Be(answerId, "the core reads the nested answer the delegate gave");
            (await TestSql.RowsAsync(kit.ConnectionString, "SELECT queueitemid FROM data.queueitem WHERE queueid = @q", ("@q", queues[0])))
                .Should().BeEmpty("the delegate writes nothing");
        }
        finally
        {
            await ForgetQueuesAsync(kit, queues, emails);
        }
    }

    /// <summary>
    /// S.2f5c Task 4, Review Focus 5, Decision 6: a model RetrieveMultiple whose <c>Query</c> is an SDK <c>QueryExpression</c> (no mirror
    /// read it in) is refused with today's 400 for a parameter that is missing or not a <c>QueryBase</c>, through
    /// <see cref="IPipelineCore.ExecuteCoreAsync"/> and through the pipeline's model entry without a step (before S.2f5c both were
    /// answered: the core read the SDK query). <c>CoreSdkBridges</c> has no member <c>ReadQuery</c>.
    /// </summary>
    [Fact]
    public async Task Queries_are_model_definitions()
    {
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        (bridges?.GetMember("ReadQuery", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance) ?? []).Should().BeEmpty();

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        static ModelRequest Request() => new() { Name = "RetrieveMultiple", Parameters = { ["Query"] = new QueryExpression("account") } };
        const string Expected = "Required parameter 'Query' of request 'RetrieveMultiple' is missing or not a QueryBase.";
        foreach (var (door, (response, fault)) in new[]
                 {
                     ("core", await ModelCoreAsync(kit, Request())),
                     ("model entry", await ModelEntryAsync(kit, Request())),
                 })
        {
            response.Should().BeNull(door);
            var x = fault.Should().BeOfType<XrmdFaultException>(door).Subject;
            x.HttpStatus.Should().Be(400, door);
            x.Message.Should().Be(Expected, door);
        }

        // A model query definition of the caller's own class is a definition the core does not support.
        static ModelRequest OwnRequest() => new() { Name = "RetrieveMultiple", Parameters = { ["Query"] = new OwnQuery() } };
        const string ExpectedOwn = "Query type 'OwnQuery' is not supported.";
        foreach (var (door, (response, fault)) in new[]
                 {
                     ("core", await ModelCoreAsync(kit, OwnRequest())),
                     ("model entry", await ModelEntryAsync(kit, OwnRequest())),
                 })
        {
            response.Should().BeNull(door);
            var x = fault.Should().BeOfType<XrmdFaultException>(door).Subject;
            x.HttpStatus.Should().Be(400, door);
            x.Message.Should().Be(ExpectedOwn, door);
        }
    }

    private sealed class OwnQuery : Xrmd.Model.Query.QueryDefinition;

    /// <summary>
    /// S.2f5c Task 4: the static methods <c>CoreSdkBridges</c> declares are exactly <c>JobQueryData</c>, and the only source files that
    /// name a member of it are <c>Duplicates/BulkDetectDuplicatesJob.cs</c> (its call and summary) and <c>Sdk/CoreSdkBridges.cs</c>.
    /// S.2i2b (Decision 3): once <c>JobQueryData</c> moved to <c>AsyncContextSerializer.SerializeJobQuery</c>, the type is gone, no source
    /// file names a member of it, and <c>Duplicates/BulkDetectDuplicatesJob.cs</c> calls the serializer.
    /// </summary>
    [Fact]
    public void Bridges_left_are_job_data_only()
    {
        // The bridge type is gone: its last member moved to the serializer (S.2i2b, Decision 3).
        var bridges = typeof(Xrmd.Core.CoreOperations).Assembly.GetType("Xrmd.Core.CoreSdkBridges");
        bridges.Should().BeNull("the bridges went with S.2i2b");
        var root = ElasticEdgeProbeTests.RepositoryRoot();
        File.Exists(Path.Combine(root, "src", "Xrmd.Core", "Sdk", "CoreSdkBridges.cs")).Should().BeFalse("the bridge file is gone");
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("CoreSdkBridges.", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Should().BeEmpty("no source file names a bridge member");
        File.ReadAllText(Path.Combine(root, "src", "Xrmd.Core", "Duplicates", "BulkDetectDuplicatesJob.cs"))
            .Should().Contain("AsyncContextSerializer.SerializeJobQuery(", "the job's data is written by the serializer");
    }

    /// <summary><see cref="IPipelineCore.ExecuteCoreAsync"/> on a model request, without a nested delegate, in a transaction of its own.</summary>
    private static async Task<(ModelResponse? Response, Exception? Fault)> ModelCoreAsync(CoreScenarioKit kit, ModelRequest request)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var response = await core.ExecuteCoreAsync(request, new CoreCall(kit.Caller, new DataSession(conn, tx)), default);
            await tx.CommitAsync();
            return (response, null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return (null, Unwrap(ex));
        }
        finally
        {
            kit.Cache.Invalidate();
        }
    }
}
