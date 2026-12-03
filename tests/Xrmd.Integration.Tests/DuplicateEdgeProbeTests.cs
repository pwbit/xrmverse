using System.Globalization;
using System.Net.Http.Headers;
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
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Metadata.DuplicateDetectionSchema;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4b, Task 1: the probes of duplicate detection, written on the code before <c>PublishDuplicateRule</c>,
/// <c>UnpublishDuplicateRule</c>, <c>RetrieveDuplicates</c>, <c>BulkDetectDuplicates</c>, the match codes and the jobs move from the SDK
/// types onto the model; Tasks 2 to 4 keep them green and unchanged. Each test runs on the shared organization (the duplicates kit,
/// <see cref="CoreScenarioKit.DuplicatesAsync"/>, works on it, as <c>CoreResponseGoldenTests</c> uses it) with values unique to the run
/// (<see cref="DuplicateDetectionTestKit.Mail"/>; the run id is written <c>{run}</c>). The goldens are under
/// <c>tests/fixtures/duplicate-edge-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class DuplicateEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "duplicate-edge-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM.";
    private const string Contact = DuplicateDetectionTestKit.Contact;
    private const string Email = DuplicateDetectionTestKit.Email;
    private const string Publish = "PublishDuplicateRule", Unpublish = "UnpublishDuplicateRule", Retrieve = "RetrieveDuplicates",
        Bulk = "BulkDetectDuplicates";

    /// <summary>The account <c>parentcustomerid</c> names in <c>codes.txt</c>: a fixed id, so the codes are the same on every run.</summary>
    private static readonly Guid CodesAccount = new("d0d0d0d0-0000-4000-8000-00000000ac01");

    /// <summary>The user that owns the rows of <c>codes.txt</c>: a fixed id, so the codes are the same on every run.</summary>
    private static readonly Guid CodesOwner = new("d0d0d0d0-0000-4000-8000-00000000ac02");

    /// <summary>The marker (<c>firstname</c>) of the rows of <c>codes.txt</c>, whose values are fixed.</summary>
    private const string CodesMarker = "crg-dup-codes";

    private static readonly Regex IsoDate = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?");

    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    // ---- paths --------------------------------------------------------------------------------------------------------------

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return (await kit.Admin.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaPipelineAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        var (response, fault) = await CoreScenarios.ViaPipelineAsync(kit, request);
        return (response, fault is null ? null : Unwrap(fault));
    }

    /// <summary>
    /// The request through the core's SDK boundary (the plug-in path, <see cref="IPipelineCore.ExecuteCoreAsync"/> as
    /// <see cref="PipelineCoreSdk"/> calls it) as the administrator, with <paramref name="serverSetValues"/> when given, in a transaction
    /// rolled back after (as <c>RollupEdgeProbeTests.ViaBoundaryAsync</c>).
    /// </summary>
    private static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request,
        IReadOnlyDictionary<string, object?>? serverSetValues = null)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return (await core.ExecuteCoreAsync(request, kit.Caller, session, null, serverSetValues, default), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
            kit.Cache.Invalidate();
        }
    }

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private static IEnumerable<(string Name, Func<CoreScenarioKit, OrganizationRequest, Task<(OrganizationResponse? Response, Exception? Fault)>> Run)> Paths() =>
    [
        ("service", ViaServiceAsync),
        ("pipeline", ViaPipelineAsync),
        ("boundary", (kit, request) => ViaBoundaryAsync(kit, request)),
    ];

    // ---- arrangement helpers ------------------------------------------------------------------------------------------------

    /// <summary>The golden text of <paramref name="text"/>: the kit's ids by role or number, then the run id <c>{run}</c>.</summary>
    private static string Text(CoreScenarioKit kit, DuplicateDetectionTestKit dup, string text) =>
        kit.Normalize(text).Replace(dup.Run, "{run}", StringComparison.Ordinal);

    private static Task UnpublishAsync(CoreScenarioKit kit, Guid rule) =>
        kit.Admin.ExecuteAsync(new UnpublishDuplicateRuleRequest { DuplicateRuleId = rule });

    /// <summary>A rule of <c>contact</c> with the conditions given (<c>operatorparam</c> and <c>ignoreblankvalues</c> included).</summary>
    private static async Task<Guid> RuleWithAsync(CoreScenarioKit kit, DuplicateDetectionTestKit dup, int index, bool caseSensitive,
        params (string Attribute, DuplicateOperator Operator, int? Param, bool IgnoreBlank)[] conditions)
    {
        var rule = await dup.RuleAsync(withCondition: false, caseSensitive: caseSensitive);
        var position = 1;
        foreach (var (attribute, op, param, ignoreBlank) in conditions)
        {
            // A fixed id per rule and position (FixedConditionId): the conditions join a code in duplicateruleconditionid order, so the
            // codes of a rule with two conditions are the same on every run (ids that differ in their last group sort alike on both
            // engines).
            var condition = new Entity(Condition, FixedConditionId(index, position++))
            {
                [RegardingObjectId] = new EntityReference(DuplicateDetectionSchema.Rule, rule),
                [BaseAttributeName] = attribute, [MatchingAttributeName] = attribute, [OperatorCode] = new OptionSetValue((int)op),
                [IgnoreBlankValues] = ignoreBlank,
            };
            if (param is { } n) condition[OperatorParam] = n;
            await kit.Admin.CreateAsync(condition);
        }
        return rule;
    }

    /// <summary>The fixed id of the condition at <paramref name="position"/> of the rule <paramref name="index"/> of <c>codes.txt</c>.</summary>
    private static Guid FixedConditionId(int index, int position) =>
        new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000000c{index:D2}{position:D2}"));

    /// <summary>The fixed condition ids <see cref="RuleWithAsync"/> gives in <c>codes.txt</c> (rules 1 to 3, positions 1 and 2).</summary>
    private static IEnumerable<Guid> CodesConditionIds() =>
        from index in Enumerable.Range(1, 3) from position in Enumerable.Range(1, 2) select FixedConditionId(index, position);

    private static BulkDetectDuplicatesRequest BulkRequest(QueryBase query, string jobName) => new()
    {
        Query = query, JobName = jobName, SendEmailNotification = false, ToRecipients = [], CCRecipients = [], TemplateId = Guid.Empty,
    };

    private static QueryExpression ByLastName(string lastName) =>
        new(Contact) { Criteria = { Conditions = { new ConditionExpression("lastname", ConditionOperator.Equal, lastName) } } };

    /// <summary>
    /// The columns of the brief the seeded <c>contact</c> lacks (<c>gendercode</c>, <c>donotemail</c>, <c>numberofchildren</c>,
    /// <c>creditlimit</c>, <c>address1_latitude</c>, <c>birthdate</c>), added to the shared organization's <c>contact</c> for the test
    /// and removed by <see cref="RemoveColumnsAsync"/> (see the README).
    /// </summary>
    private static readonly string[] AddedColumns = ["gendercode", "donotemail", "numberofchildren", "creditlimit", "address1_latitude", "birthdate"];

    /// <returns>The columns this call added (a column already there is left alone).</returns>
    private static async Task<List<string>> AddColumnsAsync(CoreScenarioKit kit)
    {
        var added = new List<string>();
        var store = kit.Store;
        Label L(string text) => SystemAttributes.CreateLabel(text, 1033);
        AttributeMetadata[] columns =
        [
            new PicklistAttributeMetadata
            {
                OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new OptionMetadata(L("Male"), 1), new OptionMetadata(L("Female"), 2)]))
                {
                    IsGlobal = false, OptionSetType = OptionSetType.Picklist,
                },
            },
            new BooleanAttributeMetadata { OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(L("Do Not Allow"), 1), new OptionMetadata(L("Allow"), 0)) },
            new IntegerAttributeMetadata { MinValue = 0, MaxValue = 1000 },
            new MoneyAttributeMetadata { PrecisionSource = 2 },
            new DoubleAttributeMetadata { Precision = 5, MinValue = -90, MaxValue = 90 },
            new DateTimeAttributeMetadata { Format = DateTimeFormat.DateOnly, DateTimeBehavior = DateTimeBehavior.DateOnly },
        ];
        for (var i = 0; i < columns.Length; i++)
        {
            if (store.GetEntity(Contact)!.Attributes.Any(a => a.LogicalName == AddedColumns[i])) continue;
            var column = columns[i];
            column.LogicalName = AddedColumns[i];
            column.SchemaName = AddedColumns[i];
            column.DisplayName = L(AddedColumns[i]);
            await store.AddAttributeAsync(Contact, column);
            added.Add(AddedColumns[i]);
        }
        kit.Cache.Invalidate();
        return added;
    }

    /// <summary>Deletes the rules of <paramref name="dup"/> (their conditions name the columns), then the columns <paramref name="added"/>.</summary>
    private static async Task RemoveColumnsAsync(CoreScenarioKit kit, DuplicateDetectionTestKit dup, IReadOnlyList<string> added)
    {
        await dup.DisposeAsync();
        var store = (MetadataStore)kit.Store;
        foreach (var column in added)
            if (store.GetEntity(Contact)!.Attributes.Any(a => a.LogicalName == column))
                await TestEntities.InSessionAsync(kit.ConnectionString, s => store.DeleteAttributeAsync(s, Contact, column, default));
        kit.Cache.Invalidate();
    }

    // ---- lines and blocks ---------------------------------------------------------------------------------------------------

    /// <summary><c>{path} {case}: {type}|0x{code:X8}|{status}|{message}</c>, or <c>OK {type}|{ResponseName}</c>; then <paramref name="tail"/>.</summary>
    private static string FaultLine(string path, string name, OrganizationResponse? response, Exception? fault, string tail = "")
    {
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        return $"{path} {name}: {outcome}{tail}\n";
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// A section of <c>answers.txt</c>: the response's CLR type, <c>ResponseName</c>, its result keys and each result by name (for a
    /// <c>DuplicateCollection</c>, a summary line first), or the fault; then the request after the call.
    /// </summary>
    private static string Answer(string path, string message, OrganizationRequest request, (OrganizationResponse? Response, Exception? Fault) outcome)
    {
        var file = new StringBuilder("=== ").Append(path).Append(' ').Append(message).Append(" ===\n");
        if (outcome.Fault is not null) file.Append(CoreDump.Response(null, outcome.Fault));
        else
        {
            var response = outcome.Response!;
            file.Append("Type: ").Append(response.GetType().FullName).Append('\n');
            file.Append("ResponseName: ").Append(response.ResponseName).Append('\n');
            var keys = response.Results.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            file.Append("Results: ").Append(string.Join(", ", keys)).Append('\n');
            foreach (var key in keys)
            {
                var value = response.Results[key];
                if (value is EntityCollection collection)
                    file.Append(key).Append(": EntityName=").Append(collection.EntityName ?? "null")
                        .Append(", MoreRecords=").Append(collection.MoreRecords)
                        .Append(", PagingCookie=").Append(collection.PagingCookie ?? "null")
                        .Append(", rows=").Append(collection.Entities.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                file.Append(CoreDump.ValueText(key, value, byName: true));
            }
        }
        file.Append("--- request after ---\n").Append(CoreDump.RequestText(request));
        return file.ToString();
    }

    /// <summary>A Web API call as the administrator on the shared host: <c>Status: {code}</c> and the normalized body.</summary>
    private async Task<string> WebAsync(HttpClient client, HttpMethod method, string uri, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, Api + uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var answer = await client.SendAsync(request);
        var text = await answer.Content.ReadAsStringAsync();
        return "Status: " + ((int)answer.StatusCode).ToString(CultureInfo.InvariantCulture) + "\n" + WebText(text) + "\n";
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A Web API body with its properties by name (all columns come in the cached metadata's order), dates <c>{date}</c>, etags
    /// <c>{etag}</c>, <c>versionnumber</c> <c>{rowversion}</c>.
    /// </summary>
    private static string WebText(string body)
    {
        if (body.Length == 0) return "(no body)";
        return Sorted(JsonNode.Parse(body))?.ToJsonString(Relaxed) ?? "null";
    }

    private static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var sorted = new JsonObject();
                foreach (var (key, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                    sorted[key] = key == "versionnumber" ? JsonValue.Create("{rowversion}") : Sorted(value);
                return sorted;
            case JsonArray a:
                return new JsonArray([.. a.Select(Sorted)]);
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(s.StartsWith("W/\"", StringComparison.Ordinal) ? "{etag}" : IsoDate.Replace(s, "{date}"));
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>The rows of <paramref name="sql"/>, one line each (<c>column=value</c>), in the order of their <see cref="CoreScenarioKit.Mask"/>.</summary>
    private static async Task<string> RowsAsync(CoreScenarioKit kit, string title, string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = new List<string>();
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        await using (var cmd = TestSql.Command(conn, sql, parameters))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync())
            {
                var row = new StringBuilder();
                for (var i = 0; i < rd.FieldCount; i++)
                    row.Append(i == 0 ? "" : ", ").Append(rd.GetName(i)).Append('=').Append(Cell(rd.IsDBNull(i) ? null : rd.GetValue(i)));
                rows.Add(row.ToString());
            }
        var text = new StringBuilder("--- ").Append(title).Append(": ").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append(" row(s) ---\n");
        foreach (var row in rows.OrderBy(kit.Mask, StringComparer.Ordinal).ThenBy(r => r, StringComparer.Ordinal)) text.Append(row).Append('\n');
        return text.ToString();
    }

    /// <summary>A stored value without its engine's CLR type (the goldens hold for both engines).</summary>
    private static string Cell(object? value) => value switch
    {
        null => "null",
        DateTime => "{date}",
        byte[] bytes => Convert.ToHexString(bytes),
        bool b => b ? "1" : "0",
        Guid g => g.ToString("D"),
        string s => CoreDump.Quote(s),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ---- the answers --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Each message on each path, then the Web API: per path the response's CLR type, <c>ResponseName</c>, result keys, each result by
    /// name and the request after the call; for the Web API the status and the body. RetrieveDuplicates is asked with a
    /// <c>BusinessEntity</c> whose attributes are in no alphabetical order and a page of one over two matches (MoreRecords true); the
    /// two matches have the same values and the same name (<c>{a:match}</c>), so either can come first.
    /// </summary>
    [Fact]
    public async Task Duplicate_answers_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-answers");
        var lastName = "crg-answers " + dup.Run;
        for (var i = 0; i < 2; i++)
            kit.Name(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail, ["telephone1"] = "555-0101" }), "match");
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        await dup.PublishAndRunAsync(rule);
        Entity Business() => new(Contact) { ["telephone1"] = "555-0199", [Email] = mail, ["lastname"] = "crg-asked" };

        var file = new StringBuilder();
        foreach (var (path, run) in Paths())
        {
            var publish = new PublishDuplicateRuleRequest { DuplicateRuleId = await dup.RuleAsync() };
            file.Append(Answer(path, Publish, publish, await run(kit, publish)));
            await UnpublishAsync(kit, publish.DuplicateRuleId);

            var published = await dup.RuleAsync();
            await dup.PublishAndRunAsync(published);
            var unpublish = new UnpublishDuplicateRuleRequest { DuplicateRuleId = published };
            file.Append(Answer(path, Unpublish, unpublish, await run(kit, unpublish)));
            await UnpublishAsync(kit, published);

            var retrieve = new RetrieveDuplicatesRequest
            {
                BusinessEntity = Business(), MatchingEntityName = Contact, PagingInfo = new PagingInfo { Count = 1, PageNumber = 1 },
            };
            file.Append(Answer(path, Retrieve, retrieve, await run(kit, retrieve)));

            var bulk = BulkRequest(ByLastName(lastName), "crg-answers " + path);
            file.Append(Answer(path, Bulk, bulk, await run(kit, bulk)));
        }

        using var client = kit.CreateClient();
        var webRule = await dup.RuleAsync();
        file.Append("=== webapi ").Append(Publish).Append(" ===\n")
            .Append(await WebAsync(client, HttpMethod.Post, $"duplicaterules({webRule})/{Ns}{Publish}"));
        await UnpublishAsync(kit, webRule);
        var webPublished = await dup.RuleAsync();
        await dup.PublishAndRunAsync(webPublished);
        file.Append("=== webapi ").Append(Unpublish).Append(" ===\n")
            .Append(await WebAsync(client, HttpMethod.Post, Unpublish, new JsonObject { ["DuplicateRuleId"] = webPublished.ToString() }));
        var business = Uri.EscapeDataString(
            $"{{'@odata.type':'Microsoft.Dynamics.CRM.contact','telephone1':'555-0199','{Email}':'{mail}','lastname':'crg-asked'}}");
        var paging = Uri.EscapeDataString("{'PageNumber':1,'Count':1}");
        file.Append("=== webapi ").Append(Retrieve).Append(" ===\n").Append(await WebAsync(client, HttpMethod.Get,
            $"{Retrieve}(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)?@b={business}&@m='{Contact}'&@p={paging}"));
        file.Append("=== webapi ").Append(Bulk).Append(" ===\n").Append(await WebAsync(client, HttpMethod.Post, Bulk, new JsonObject
        {
            ["Query"] = new JsonObject { ["@odata.type"] = "#Microsoft.Dynamics.CRM.QueryExpression", ["EntityName"] = Contact },
            ["JobName"] = "crg-answers webapi", ["SendEmailNotification"] = false, ["TemplateId"] = "07B94C1D-C85F-492F-B120-F0A743C540E6",
            ["ToRecipients"] = new JsonArray(), ["CCRecipients"] = new JsonArray(), ["RecurrencePattern"] = "",
            ["RecurrenceStartTime"] = "2015-07-15T05:30:00Z",
        }));

        CoreDump.AssertGolden("answers.txt", Text(kit, dup, file.ToString()), Golden);
    }

    // ---- the faults ---------------------------------------------------------------------------------------------------------

    /// <summary>A fault case: its request, and what is done before and after it (with the path's name).</summary>
    private sealed record FaultCase(string Name, string Message, Func<string, Task<OrganizationRequest>> Arrange, Func<Task>? After = null);

    /// <summary>
    /// The refusals of the four messages through the organization service, the pipeline and the SDK boundary, one line each; the two
    /// job messages with <c>|jobs={n}</c>, the <c>asyncoperation</c> rows of their operation type (7 or 8) the call added; then server
    /// values on the boundary path for each of the four.
    /// </summary>
    [Fact]
    public async Task Duplicate_faults_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-faults");
        var lastName = "crg-faults " + dup.Run;
        await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail });
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        await dup.PublishAndRunAsync(rule);
        Entity Business() => new(Contact) { [Email] = mail };
        RetrieveDuplicatesRequest RetrieveRequest() => new() { BusinessEntity = Business(), MatchingEntityName = Contact };
        Guid publishing = default;

        var cases = new FaultCase[]
        {
            new("Publish no DuplicateRuleId", Publish, _ => Task.FromResult(new OrganizationRequest(Publish))),
            new("Publish a string id", Publish, async _ => new OrganizationRequest(Publish) { ["DuplicateRuleId"] = (await dup.RuleAsync()).ToString() }),
            new("Publish unknown rule", Publish, _ => Task.FromResult<OrganizationRequest>(new PublishDuplicateRuleRequest { DuplicateRuleId = CoreScenarioKit.UnknownId })),
            new("Publish organization switch off", Publish, async _ =>
            {
                var request = new PublishDuplicateRuleRequest { DuplicateRuleId = await dup.RuleAsync() };
                await dup.SetOrganizationAsync(false);
                return request;
            }, async () =>
            {
                await dup.SetOrganizationAsync(true);
                await dup.PublishAndRunAsync(rule); // the switch turned off unpublished every rule
            }),
            new("Publish matching table without IsDuplicateDetectionEnabled", Publish, async _ =>
                new PublishDuplicateRuleRequest { DuplicateRuleId = await dup.RuleAsync(matchingTable: "account") }),
            new("Publish rule without condition", Publish, async _ =>
                new PublishDuplicateRuleRequest { DuplicateRuleId = await dup.RuleAsync(withCondition: false) }),
            new("Publish rule already Publishing", Publish, async _ =>
            {
                publishing = await dup.RuleAsync();
                await dup.PublishAsync(publishing);
                return new PublishDuplicateRuleRequest { DuplicateRuleId = publishing };
            }, () => UnpublishAsync(kit, publishing)),
            new("Unpublish no id", Unpublish, _ => Task.FromResult(new OrganizationRequest(Unpublish))),
            new("Unpublish unknown rule", Unpublish, _ => Task.FromResult<OrganizationRequest>(new UnpublishDuplicateRuleRequest { DuplicateRuleId = CoreScenarioKit.UnknownId })),
            new("RetrieveDuplicates no BusinessEntity", Retrieve, _ => Task.FromResult(new OrganizationRequest(Retrieve) { ["MatchingEntityName"] = Contact })),
            new("RetrieveDuplicates EntityReference as BusinessEntity", Retrieve, _ => Task.FromResult(new OrganizationRequest(Retrieve)
            {
                ["BusinessEntity"] = new EntityReference(Contact, CoreScenarioKit.UnknownId), ["MatchingEntityName"] = Contact,
            })),
            new("RetrieveDuplicates no MatchingEntityName", Retrieve, _ => Task.FromResult(new OrganizationRequest(Retrieve) { ["BusinessEntity"] = Business() })),
            new("RetrieveDuplicates MatchingEntityName empty", Retrieve, _ => Task.FromResult<OrganizationRequest>(new RetrieveDuplicatesRequest
            {
                BusinessEntity = Business(), MatchingEntityName = "",
            })),
            new("RetrieveDuplicates BusinessEntity of nosuch", Retrieve, _ => Task.FromResult<OrganizationRequest>(new RetrieveDuplicatesRequest
            {
                BusinessEntity = new Entity("nosuch") { [Email] = mail }, MatchingEntityName = Contact,
            })),
            new("RetrieveDuplicates MatchingEntityName nosuch", Retrieve, _ => Task.FromResult<OrganizationRequest>(new RetrieveDuplicatesRequest
            {
                BusinessEntity = Business(), MatchingEntityName = "nosuch",
            })),
            new("RetrieveDuplicates Count 5001", Retrieve, _ =>
            {
                var request = RetrieveRequest();
                request.PagingInfo = new PagingInfo { Count = 5001, PageNumber = 1 };
                return Task.FromResult<OrganizationRequest>(request);
            }),
            new("RetrieveDuplicates PageNumber -1", Retrieve, _ =>
            {
                var request = RetrieveRequest();
                request.PagingInfo = new PagingInfo { Count = 10, PageNumber = -1 };
                return Task.FromResult<OrganizationRequest>(request);
            }),
            new("RetrieveDuplicates UnMaskedData true", Retrieve, _ =>
            {
                var request = RetrieveRequest();
                request["UnMaskedData"] = true;
                return Task.FromResult<OrganizationRequest>(request);
            }),
            new("BulkDetectDuplicates no Query", Bulk, path => Task.FromResult(new OrganizationRequest(Bulk) { ["JobName"] = path + " no Query" })),
            new("BulkDetectDuplicates Query a string", Bulk, path => Task.FromResult(new OrganizationRequest(Bulk)
            {
                ["Query"] = $"<fetch><entity name='{Contact}' /></fetch>", ["JobName"] = path + " Query a string",
            })),
            new("BulkDetectDuplicates SendEmailNotification true", Bulk, path =>
            {
                var request = BulkRequest(ByLastName(lastName), path + " SendEmailNotification true");
                request.SendEmailNotification = true;
                return Task.FromResult<OrganizationRequest>(request);
            }),
            new("BulkDetectDuplicates RecurrencePattern FREQ=DAILY", Bulk, path =>
            {
                var request = BulkRequest(ByLastName(lastName), path + " RecurrencePattern");
                request.RecurrencePattern = "FREQ=DAILY";
                return Task.FromResult<OrganizationRequest>(request);
            }),
            new("BulkDetectDuplicates aggregate FetchXML", Bulk, path => Task.FromResult<OrganizationRequest>(BulkRequest(new FetchExpression(
                $"<fetch aggregate='true'><entity name='{Contact}'><attribute name='contactid' alias='n' aggregate='count' /></entity></fetch>"),
                path + " aggregate"))),
            new("BulkDetectDuplicates table nosuch", Bulk, path => Task.FromResult<OrganizationRequest>(BulkRequest(new QueryExpression("nosuch"), path + " nosuch"))),
            new("BulkDetectDuplicates table without detection", Bulk, path =>
                Task.FromResult<OrganizationRequest>(BulkRequest(new QueryExpression("account"), path + " without detection"))),
            new("BulkDetectDuplicates table without a published rule", Bulk, async path =>
            {
                await dup.SetFlagAsync("account", true);
                return BulkRequest(new QueryExpression("account"), path + " without a published rule");
            }, () => dup.SetFlagAsync("account", false)),
        };

        var file = new StringBuilder();
        foreach (var (path, run) in Paths())
            foreach (var c in cases)
            {
                OrganizationRequest request;
                try
                {
                    request = await c.Arrange(path);
                }
                catch (Exception ex)
                {
                    // Today refuses the arrangement itself (e.g. the rule's Create): its answer is recorded instead.
                    file.Append(FaultLine(path, c.Name + " (arrangement)", null, Unwrap(ex)));
                    if (c.After is not null) await c.After();
                    continue;
                }
                var type = c.Message switch { Publish => 7, Bulk => 8, _ => 0 };
                var before = type == 0 ? 0 : await JobCountAsync(kit, type);
                var (response, fault) = await run(kit, request);
                var tail = type == 0 ? "" : "|jobs=" + (await JobCountAsync(kit, type) - before).ToString(CultureInfo.InvariantCulture);
                file.Append(FaultLine(path, c.Name, response, fault, tail));
                if (c.After is not null) await c.After();
            }

        var server = new Dictionary<string, object?> { ["name"] = "crg server" };
        var fresh = await dup.RuleAsync();
        foreach (var (name, request) in new (string, OrganizationRequest)[]
                 {
                     (Publish, new PublishDuplicateRuleRequest { DuplicateRuleId = fresh }),
                     (Unpublish, new UnpublishDuplicateRuleRequest { DuplicateRuleId = rule }),
                     (Retrieve, RetrieveRequest()),
                     (Bulk, BulkRequest(ByLastName(lastName), "boundary server values")),
                 })
        {
            var (response, fault) = await ViaBoundaryAsync(kit, request, server);
            file.Append(FaultLine("boundary", name + " server values", response, fault));
        }

        CoreDump.AssertGolden("faults.txt", Text(kit, dup, file.ToString()), Golden);
    }

    private static async Task<long> JobCountAsync(CoreScenarioKit kit, int operationType) =>
        await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.asyncoperation WHERE operationtype = @t", ("@t", operationType));

    // ---- the values ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// RetrieveDuplicates on the service and the boundary paths with values of each kind (Review Focus 2 and 3), each case under the one
    /// rule it needs (published for its cases, unpublished after): the matched ids (by name, in name order) or the fault line, and the
    /// <c>BusinessEntity</c> after the call.
    /// </summary>
    [Fact]
    public async Task Duplicate_values_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var added = await AddColumnsAsync(kit);
        try
        {
            var mail = dup.Mail("crg-values");
            var account = await kit.Admin.CreateAsync(new Entity("account") { ["name"] = "crg-values " + dup.Run });
            kit.Name(account, "account");
            var currency = await kit.Admin.CreateAsync(new Entity("transactioncurrency")
            {
                ["currencyname"] = "crg-values " + dup.Run, ["isocurrencycode"] = "QXD", ["currencytype"] = new OptionSetValue(1), ["currencysymbol"] = "B",
                ["currencyprecision"] = 2,
                ["exchangerate"] = 1.5m,
            });
            kit.Name(currency, "currency");
            var birth = new DateTime(1901, 2, 3, 0, 0, 0, DateTimeKind.Unspecified);
            Entity Row(string label) => new(Contact)
            {
                ["lastname"] = "crg-values " + label + " " + dup.Run, [Email] = mail, ["parentcustomerid"] = new EntityReference("account", account),
                ["transactioncurrencyid"] = new EntityReference("transactioncurrency", currency), ["birthdate"] = birth,
            };
            var anna = await kit.Admin.CreateAsync(Row("anna"));
            kit.Name(anna, "anna");
            kit.Name(await kit.Admin.CreateAsync(Row("twin")), "twin");

            var localNoon = new DateTime(1901, 2, 3, 12, 0, 0, DateTimeKind.Utc).ToLocalTime();
            var groups = new (string Label, Func<Task<Guid>> Rule, (string Name, Func<RetrieveDuplicatesRequest> Request)[] Cases)[]
            {
                ("emailaddress1", () => dup.RuleAsync(), [
                    ("emailaddress1 OptionSetValue(5)", () => Ask(new Entity(Contact) { [Email] = new OptionSetValue(5) })),
                    ("emailaddress1 Money(5)", () => Ask(new Entity(Contact) { [Email] = new Money(5m) })),
                    ("stored row by Id with one overlaid attribute", () => Ask(new Entity(Contact, anna) { ["lastname"] = "crg-values overlay" })),
                    ("stored row by its contactid attribute only", () => Ask(new Entity(Contact) { ["contactid"] = anna })),
                    ("MatchingEntityName Contact", () => Ask(new Entity(Contact) { [Email] = mail }, "Contact")),
                    ("BusinessEntity named Contact", () => Ask(new Entity("Contact") { [Email] = mail })),
                ]),
                ("parentcustomerid", () => dup.RuleAsync("parentcustomerid"), [
                    ("parentcustomerid EntityReference without LogicalName", () => Ask(new Entity(Contact) { ["parentcustomerid"] = new EntityReference { Id = account } })),
                    ("parentcustomerid bare Guid", () => Ask(new Entity(Contact) { ["parentcustomerid"] = account })),
                ]),
                ("transactioncurrencyid", () => dup.RuleAsync("transactioncurrencyid"), [
                    ("transactioncurrencyid bare Guid (single target)", () => Ask(new Entity(Contact) { ["transactioncurrencyid"] = currency })),
                ]),
                ("birthdate Same Date", () => dup.RuleAsync("birthdate", op: DuplicateOperator.SameDate), [
                    ("birthdate Local", () => Ask(new Entity(Contact) { ["birthdate"] = localNoon })),
                    ("birthdate Unspecified", () => Ask(new Entity(Contact) { ["birthdate"] = new DateTime(1901, 2, 3, 12, 0, 0, DateTimeKind.Unspecified) })),
                ]),
            };

            var file = new StringBuilder();
            foreach (var (label, create, cases) in groups)
            {
                var rule = await create();
                await dup.PublishAndRunAsync(rule);
                file.Append("=== rule ").Append(label).Append(" ===\n");
                foreach (var (path, run) in Paths().Where(p => p.Name != "pipeline"))
                    foreach (var (name, build) in cases)
                    {
                        var request = build();
                        var (response, fault) = await run(kit, request);
                        file.Append(fault is null
                            ? $"{path} {name}: [{string.Join(", ", ((EntityCollection)response!.Results["DuplicateCollection"]).Entities.Select(e => kit.Normalize(e.Id.ToString("D"))).Order(StringComparer.Ordinal))}]\n"
                            : FaultLine(path, name, response, fault));
                        file.Append(CoreDump.ValueText("BusinessEntity", request.BusinessEntity));
                    }
                await UnpublishAsync(kit, rule);
            }

            CoreDump.AssertGolden("values.txt", Text(kit, dup, file.ToString()), Golden);
        }
        finally
        {
            await RemoveColumnsAsync(kit, dup, added);
        }

        static RetrieveDuplicatesRequest Ask(Entity business, string matching = Contact) =>
            new() { BusinessEntity = business, MatchingEntityName = matching };
    }

    // ---- the columns --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 5: on each path, each row RetrieveDuplicates returns has the columns of a RetrieveMultiple with all columns of the
    /// same row on the same path, in the same order, each value of the same CLR type.
    /// </summary>
    [Fact]
    public async Task RetrieveDuplicates_columns_follow_RetrieveMultiple()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-columns");
        for (var i = 0; i < 2; i++)
            await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = "crg-columns " + dup.Run, [Email] = mail, ["telephone1"] = "555-0103" });
        await dup.PublishAndRunAsync(await dup.RuleAsync());

        foreach (var (path, run) in Paths())
        {
            var (response, fault) = await run(kit, new RetrieveDuplicatesRequest { BusinessEntity = new Entity(Contact) { [Email] = mail }, MatchingEntityName = Contact });
            fault.Should().BeNull(path);
            var rows = ((EntityCollection)response!.Results["DuplicateCollection"]).Entities;
            rows.Should().HaveCount(2, path);
            var query = new QueryExpression(Contact) { ColumnSet = new ColumnSet(true) };
            query.Criteria.AddCondition("contactid", ConditionOperator.In, [.. rows.Select(r => (object)r.Id)]);
            var (listed, listFault) = await run(kit, new RetrieveMultipleRequest { Query = query });
            listFault.Should().BeNull(path);
            var byId = ((RetrieveMultipleResponse)listed!).EntityCollection.Entities.ToDictionary(e => e.Id);
            foreach (var row in rows)
            {
                var other = byId[row.Id];
                row.Attributes.Keys.Should().Equal(other.Attributes.Keys, $"{path}: the columns of {row.Id} in RetrieveMultiple's order");
                foreach (var (key, value) in row.Attributes)
                    value?.GetType().Should().Be(other[key]?.GetType(), $"{path}: {key}");
            }
        }
    }

    // ---- masking and steps --------------------------------------------------------------------------------------------------

    /// <summary>
    /// A reader whose field security cannot read <c>telephone1</c> (secured in memory, as <c>RetrieveDuplicatesTests</c> arranges it)
    /// gets the match with the column masked, and is refused a rule on it (F3) → <c>masked.txt</c>; synchronous post-operation steps
    /// on <c>RetrieveDuplicates</c> and <c>BulkDetectDuplicates</c> with the context dump plug-in → <c>steps.txt</c>: today the
    /// catalog has no <c>sdkmessage</c> row for either message, so each step's registration is refused (its fault line is recorded),
    /// then both messages run and the number of dumps written (with any dump's <c>InputParameters</c> and <c>OutputParameters</c>).
    /// </summary>
    [Fact]
    public async Task RetrieveDuplicates_masking_and_steps_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-masked");
        var lastName = "crg-masked " + dup.Run;
        kit.Name(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail, ["telephone1"] = "555-0102" }), "match");
        var emailRule = await dup.RuleAsync();
        kit.Name(emailRule, "rule");
        await dup.PublishAndRunAsync(emailRule);
        var phoneRule = await dup.RuleAsync("telephone1");
        kit.Name(phoneRule, "phone rule");
        var oid = Guid.NewGuid();
        var reader = await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), oid);
        kit.Name(reader, "reader");
        await GrantAsync(fx, reader, false, ("prvReadContact", DepthMask.Global));

        var file = new StringBuilder();
        InMemoryMetadata.ChangeColumn(kit.Store, Contact, "telephone1", c => c.IsSecured = true);
        Cache(fx).Invalidate();
        try
        {
            OrganizationResponse? masked = null;
            Exception? maskedFault = null;
            try
            {
                masked = await ServiceFor(fx, oid).ExecuteAsync(new RetrieveDuplicatesRequest
                {
                    BusinessEntity = new Entity(Contact) { [Email] = mail }, MatchingEntityName = Contact,
                });
            }
            catch (Exception ex)
            {
                maskedFault = Unwrap(ex);
            }
            file.Append("=== reader, rule on emailaddress1 ===\n").Append(CoreDump.Response(masked, maskedFault, byName: true));

            await UnpublishAsync(kit, emailRule);
            await dup.PublishAndRunAsync(phoneRule);
            OrganizationResponse? refused = null;
            Exception? refusedFault = null;
            try
            {
                refused = await ServiceFor(fx, oid).ExecuteAsync(new RetrieveDuplicatesRequest
                {
                    BusinessEntity = new Entity(Contact) { ["telephone1"] = "555-0102" }, MatchingEntityName = Contact,
                });
            }
            catch (Exception ex)
            {
                refusedFault = Unwrap(ex);
            }
            file.Append("=== reader, rule on telephone1 ===\n").Append(FaultLine("service", "rule on telephone1", refused, refusedFault));
        }
        finally
        {
            InMemoryMetadata.ChangeColumn(kit.Store, Contact, "telephone1", c => c.IsSecured = false);
            Cache(fx).Invalidate();
        }
        CoreDump.AssertGolden("masked.txt", Text(kit, dup, file.ToString()), Golden);

        await UnpublishAsync(kit, phoneRule);
        await dup.PublishAndRunAsync(emailRule);
        await kit.EnsurePipeAsync();
        await kit.ExecAsync($"DELETE FROM data.{TestEntities.PipeLog2}");
        var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
        var type = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
        var steps = new StringBuilder();
        foreach (var message in new[] { Retrieve, Bulk })
            try
            {
                await PluginTestHelper.RegisterStepAsync(kit.Admin, type, message, null, 40, config: TestEntities.PipeLog2);
                steps.Append("step on ").Append(message).Append(": registered\n");
            }
            catch (Exception ex)
            {
                // Today's catalog has no sdkmessage row for the duplicate messages: the step's Create is refused (recorded as is).
                steps.Append(FaultLine("service", "step on " + message, null, Unwrap(ex)));
            }
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();

        await kit.Admin.ExecuteAsync(new RetrieveDuplicatesRequest
        {
            BusinessEntity = new Entity(Contact) { ["telephone1"] = "555-0199", [Email] = mail }, MatchingEntityName = Contact,
            PagingInfo = new PagingInfo { Count = 1, PageNumber = 1 },
        });
        var job = (Guid)(await kit.Admin.ExecuteAsync(BulkRequest(ByLastName(lastName), "crg-masked steps"))).Results["JobId"];
        kit.Name(job, "job");
        var dumps = await DumpsAsync(kit);
        steps.Append("dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var (name, data) in dumps)
            steps.Append("--- dump ").Append(name).Append(" ---\n").Append(Block(data, "InputParameters")).Append(Block(data, "OutputParameters"));
        CoreDump.AssertGolden("steps.txt", Text(kit, dup, Tokens(steps.ToString())), Golden);
    }

    /// <summary>The dumps <c>ContextDumpPlugin</c> wrote (name and data without the <c>Seq:</c> line), in the order they were written.</summary>
    private static async Task<List<(string Name, string Data)>> DumpsAsync(CoreScenarioKit kit)
    {
        var dumps = new List<(int Seq, string Name, string Data)>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{TestEntities.PipeLog2}");
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), rd.GetString(0), data[(eol + 1)..]));
        }
        return [.. dumps.OrderBy(d => d.Seq).Select(d => (d.Name, d.Data))];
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

    /// <summary>The plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order (the same instance, the same number).</summary>
    private static string Tokens(string text)
    {
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
    }

    // ---- the match codes ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 1: the stored match code of each row for rules on each value kind, with the organization's Create/Update switch on,
    /// the rules published in batches of at most <see cref="MaxPublishedPerBaseTable"/> (unpublished between batches). The rows have
    /// fixed values (their lookups name a fixed account and a fixed owner), so the codes are the same on every run: the rows created
    /// before a batch is published get their code from the publish job, the rows created after it from the Create. Then the Create/Update
    /// check under the case-insensitive rule on <c>emailaddress1</c>.
    /// </summary>
    [Fact]
    public async Task Match_codes_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var added = await AddColumnsAsync(kit);
        try
        {
            await dup.SetOrganizationAsync(true, true);
            await kit.ExecAsync($"DELETE FROM data.contact WHERE firstname = '{CodesMarker}'");
            // A rule left by an earlier run holds the fixed condition ids: it goes first (with its conditions and match code table).
            foreach (var conditionId in CodesConditionIds())
                if (await TestSql.ScalarAsync(kit.ConnectionString,
                        $"SELECT {RegardingObjectId} FROM data.{Condition} WHERE {ConditionId} = @id", ("@id", conditionId)) is Guid left)
                    await kit.Admin.DeleteAsync(DuplicateDetectionSchema.Rule, left);
            if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.account WHERE accountid = @id", ("@id", CodesAccount)) == 0)
                await kit.Admin.CreateAsync(new Entity("account", CodesAccount) { ["name"] = CodesMarker });
            if (await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM data.systemuser WHERE systemuserid = @id", ("@id", CodesOwner)) == 0)
            {
                await TestSql.ExecAsync(kit.ConnectionString, """
                    INSERT INTO data.systemuser (systemuserid, fullname, domainname, azureactivedirectoryobjectid, businessunitid, isdisabled,
                        owningbusinessunit, createdon, createdby, modifiedon, modifiedby, statecode, statuscode)
                    VALUES (@id, @name, @name, @oid, @bu, 0, @bu, SYSUTCDATETIME(), @id, SYSUTCDATETIME(), @id, 0, 1)
                    """, ("@id", CodesOwner), ("@name", CodesMarker), ("@oid", Guid.NewGuid()), ("@bu", await RootBusinessUnitAsync(fx)));
                await GrantAsync(fx, CodesOwner, false, ("prvReadContact", DepthMask.Global));
            }
            kit.Cache.Invalidate();

            var owner = new EntityReference("systemuser", CodesOwner);
            var rows = new (string Label, Func<Entity> Row)[]
            {
                ("full", () => new Entity(Contact)
                {
                    ["firstname"] = CodesMarker, ["lastname"] = "Lovelace", [Email] = "Crg.Codes@Example.com", ["telephone1"] = "+1 555 0100",
                    ["parentcustomerid"] = new EntityReference("account", CodesAccount), ["ownerid"] = owner, ["gendercode"] = new OptionSetValue(2),
                    ["donotemail"] = true, ["numberofchildren"] = 3, ["creditlimit"] = new Money(1234.56789m), ["address1_latitude"] = 0.1d,
                    ["birthdate"] = new DateTime(1901, 2, 3, 0, 0, 0, DateTimeKind.Unspecified),
                }),
                ("variant", () => new Entity(Contact)
                {
                    ["firstname"] = CodesMarker, ["lastname"] = "  lovelace ", [Email] = "crg.codes@example.com", ["telephone1"] = null,
                    ["ownerid"] = owner, ["gendercode"] = new OptionSetValue(1), ["donotemail"] = false, ["numberofchildren"] = 0,
                    ["creditlimit"] = new Money(-2.5m), ["address1_latitude"] = -2.5d,
                    ["birthdate"] = new DateTime(1901, 2, 3, 23, 30, 0, DateTimeKind.Unspecified),
                }),
                ("blank", () => new Entity(Contact)
                {
                    ["firstname"] = CodesMarker, ["lastname"] = "   ", [Email] = "  ", ["telephone1"] = "", ["ownerid"] = owner,
                }),
            };
            var stored = new List<(string Label, Guid Id)>();
            foreach (var (label, row) in rows) stored.Add((label + " before", await kit.Admin.CreateAsync(row())));

            var file = new StringBuilder();
            var rules = new (string Label, Func<Task<Guid>> Create)[]
            {
                ("emailaddress1 case-insensitive", () => dup.RuleAsync(Email)),
                ("emailaddress1 case-sensitive", () => dup.RuleAsync(Email, caseSensitive: true)),
                ("lastname first 3", () => RuleWithAsync(kit, dup, 1, false, ("lastname", DuplicateOperator.SameFirstCharacters, 3, false))),
                ("telephone1 last 4", () => RuleWithAsync(kit, dup, 2, false, ("telephone1", DuplicateOperator.SameLastCharacters, 4, false))),
                ("parentcustomerid", () => dup.RuleAsync("parentcustomerid")),
                ("ownerid", () => dup.RuleAsync("ownerid")),
                ("gendercode", () => dup.RuleAsync("gendercode")),
                ("donotemail", () => dup.RuleAsync("donotemail")),
                ("numberofchildren", () => dup.RuleAsync("numberofchildren")),
                ("creditlimit", () => dup.RuleAsync("creditlimit")),
                ("address1_latitude", () => dup.RuleAsync("address1_latitude")),
                ("birthdate Same Date", () => dup.RuleAsync("birthdate", op: DuplicateOperator.SameDate)),
                ("lastname + telephone1", () => RuleWithAsync(kit, dup, 3, false,
                    ("lastname", DuplicateOperator.ExactMatch, null, false), ("telephone1", DuplicateOperator.ExactMatch, null, false))),
            };
            var ids = new Dictionary<string, Guid>();
            foreach (var batch in rules.Chunk(MaxPublishedPerBaseTable))
            {
                var published = new List<(string Label, Guid Rule)>();
                foreach (var (label, create) in batch)
                {
                    Guid rule;
                    try
                    {
                        rule = await create();
                    }
                    catch (Exception ex)
                    {
                        file.Append(FaultLine("service", label + " rule", null, Unwrap(ex)));
                        continue;
                    }
                    ids[label] = rule;
                    var (response, fault) = await ViaServiceAsync(kit, new PublishDuplicateRuleRequest { DuplicateRuleId = rule });
                    if (fault is not null)
                    {
                        file.Append(FaultLine("service", label + " publish", response, fault));
                        continue;
                    }
                    var job = (Guid)response!.Results["JobId"];
                    await dup.RunJobAsync(job);
                    var (state, status, message) = await dup.JobAsync(job);
                    file.Append(label).Append(" job: ").Append(state.ToString(CultureInfo.InvariantCulture)).Append('/')
                        .Append(status.ToString(CultureInfo.InvariantCulture)).Append('/').Append(message ?? "null").Append('\n');
                    published.Add((label, rule));
                }
                var created = new List<(string Label, Guid Id)>();
                foreach (var (label, row) in rows) created.Add((label + " after", await kit.Admin.CreateAsync(row())));
                foreach (var (label, rule) in published)
                    foreach (var (row, id) in stored.Concat(created))
                        file.Append(label).Append(' ').Append(row).Append(": ")
                            .Append(await dup.CodeAsync(rule, id) is { } code ? Convert.ToHexString(code) : "null").Append('\n');
                foreach (var (_, id) in created) await kit.Admin.DeleteAsync(Contact, id);
                foreach (var (_, rule) in published) await UnpublishAsync(kit, rule);
            }

            // The Create/Update check (the organization's Create/Update switch is on) under the case-insensitive rule on emailaddress1.
            await dup.PublishAndRunAsync(ids["emailaddress1 case-insensitive"]);
            var full = stored.Single(s => s.Label == "full before").Id;
            var blank = stored.Single(s => s.Label == "blank before").Id;
            var checks = new (string Name, OrganizationRequest Request)[]
            {
                ("duplicate Create", new CreateRequest
                {
                    Target = new Entity(Contact) { ["firstname"] = CodesMarker, ["lastname"] = "crg copy", [Email] = "CRG.codes@example.com" },
                }),
                ("Update re-sending the matched value", new UpdateRequest { Target = new Entity(Contact, full) { [Email] = "Crg.Codes@Example.com" } }),
                ("Update changing only the case", new UpdateRequest { Target = new Entity(Contact, full) { [Email] = "CRG.CODES@EXAMPLE.COM" } }),
                ("Update to a duplicate value", new UpdateRequest { Target = new Entity(Contact, blank) { [Email] = "crg.codes@example.com" } }),
            };
            foreach (var (name, request) in checks)
            {
                request["SuppressDuplicateDetection"] = false;
                var (response, fault) = await ViaServiceAsync(kit, request);
                file.Append(FaultLine("service", name, response, fault));
            }

            CoreDump.AssertGolden("codes.txt", Text(kit, dup, file.ToString()), Golden);
        }
        finally
        {
            await kit.ExecAsync($"DELETE FROM data.contact WHERE firstname = '{CodesMarker}'");
            await RemoveColumnsAsync(kit, dup, added);
        }
    }

    // ---- the bulk detection jobs --------------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 4: BulkDetectDuplicates through the service with queries of each kind: the stored <c>asyncoperation</c> row (its
    /// <c>data</c> is the query as the job reads it), then the job run (state, status, message) and the <c>duplicaterecord</c> rows it
    /// wrote. The three duplicates have one name (<c>{a:dup}</c>), so a TopCount takes any two of them.
    /// </summary>
    [Fact]
    public async Task Bulk_detect_jobs_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-jobs");
        var lastName = "crg-jobs " + dup.Run;
        var parent = Guid.Empty;
        for (var i = 0; i < 3; i++)
        {
            var id = await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail });
            kit.Name(id, "dup");
            if (i == 0) parent = id;
        }
        kit.Name(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = dup.Mail("crg-jobs-single") }), "single");
        for (var i = 0; i < 2; i++)
            kit.Name(await kit.Admin.CreateAsync(new Entity(Contact)
            {
                ["lastname"] = "crg-jobs child " + dup.Run, [Email] = dup.Mail("crg-jobs-child" + i), ["parentcustomerid"] = new EntityReference(Contact, parent),
            }), "child");
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        await dup.PublishAndRunAsync(rule);

        var paged = ByLastName(lastName);
        paged.ColumnSet = new ColumnSet("lastname");
        paged.PageInfo = new PagingInfo { Count = 1, PageNumber = 1 };
        var top = new QueryExpression(Contact) { TopCount = 2, Criteria = { Conditions = { new ConditionExpression(Email, ConditionOperator.Equal, mail) } } };
        var money = new QueryExpression(Contact);
        money.Criteria.Conditions.Add(new ConditionExpression("lastname", ConditionOperator.In, (object)new[] { new Money(1m), new Money(2m) }));
        var queries = new (string Label, QueryBase Query)[]
        {
            ("QueryExpression with a filter and PageInfo", paged),
            ("QueryByAttribute", new QueryByAttribute(Contact) { ColumnSet = new ColumnSet("lastname"), Attributes = { "lastname" }, Values = { lastName } }),
            ("FetchExpression with a one-to-many link", new FetchExpression($"""
                <fetch><entity name='{Contact}'><attribute name='contactid' /><filter><condition attribute='lastname' operator='eq' value='{lastName}' /></filter><link-entity name='{Contact}' from='parentcustomerid' to='contactid' link-type='inner' alias='child'><attribute name='lastname' /></link-entity></entity></fetch>
                """)),
            ("QueryExpression with TopCount", top),
            ("QueryExpression with a Money[] condition value", money),
        };

        var file = new StringBuilder();
        foreach (var (label, query) in queries)
        {
            file.Append("=== ").Append(label).Append(" ===\n");
            var (response, fault) = await ViaServiceAsync(kit, BulkRequest(query, "crg-jobs " + label));
            if (fault is not null)
            {
                file.Append(FaultLine("service", label, response, fault));
                continue;
            }
            var job = (Guid)response!.Results["JobId"];
            kit.Name(job, "job " + label);
            file.Append(await RowsAsync(kit, "asyncoperation",
                "SELECT name, operationtype, primaryentitytype, messagename, data FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job)));
            await dup.RunJobAsync(job);
            var (state, status, message) = await dup.JobAsync(job);
            file.Append("job: ").Append(state.ToString(CultureInfo.InvariantCulture)).Append('/').Append(status.ToString(CultureInfo.InvariantCulture))
                .Append('/').Append(message ?? "null").Append('\n');
            file.Append(await RowsAsync(kit, "duplicaterecord",
                "SELECT baserecordid, duplicateruleid, asyncoperationid, ownerid FROM data.duplicaterecord WHERE asyncoperationid = @id", ("@id", job)));
        }

        CoreDump.AssertGolden("jobs.txt", Text(kit, dup, file.ToString()), Golden);
    }

    // ---- the publish rows ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The rows a Publish writes (the rule's state and match code table columns, its job, the <c>meta.matchcode_table</c> row), the
    /// rule and the codes of this test's rows after the job runs, and the rule's columns and registry rows after Unpublish. The rule's
    /// id in a table name (<c>matchcode_{N}</c>) is written <c>{rule:N}</c>.
    /// </summary>
    [Fact]
    public async Task Publish_rows_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-publish");
        var rows = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            rows.Add(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = "crg-publish " + dup.Run, [Email] = mail }));
            kit.Name(rows[^1], "row");
        }
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        const string RuleRow = "SELECT statecode, statuscode, baseentitymatchcodetable, matchingentitymatchcodetable, modifiedby FROM data.duplicaterule WHERE duplicateruleid = @id";
        const string Registry = "SELECT table_name, matching_entity, publish_job FROM meta.matchcode_table WHERE duplicateruleid = @id";

        var file = new StringBuilder("=== after Publish ===\n");
        var job = await dup.PublishAsync(rule);
        kit.Name(job, "job");
        file.Append(await RowsAsync(kit, "duplicaterule", RuleRow, ("@id", rule)));
        file.Append(await RowsAsync(kit, "asyncoperation",
            "SELECT operationtype, name, regardingobjectid, ownerid, statecode FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job)));
        file.Append(await RowsAsync(kit, "meta.matchcode_table", Registry, ("@id", rule)));

        file.Append("=== after the job ===\n");
        await dup.RunJobAsync(job);
        file.Append(await RowsAsync(kit, "duplicaterule", RuleRow, ("@id", rule)));
        file.Append("codes of this test's rows: ").Append((await TestSql.CountAsync(kit.ConnectionString,
            $"SELECT COUNT(*) FROM meta.{MatchCodeTableName(rule)} WHERE objectid IN (@a, @b)", ("@a", rows[0]), ("@b", rows[1])))
            .ToString(CultureInfo.InvariantCulture)).Append('\n');

        file.Append("=== after Unpublish ===\n");
        await UnpublishAsync(kit, rule);
        file.Append(await RowsAsync(kit, "duplicaterule", RuleRow, ("@id", rule)));
        file.Append(await RowsAsync(kit, "meta.matchcode_table", Registry, ("@id", rule)));
        file.Append("match code table exists: ")
            .Append(await TestSql.TableExistsAsync(kit.ConnectionString, "meta", MatchCodeTableName(rule))).Append('\n');

        CoreDump.AssertGolden("publish.txt", Text(kit, dup, file.ToString()).Replace(rule.ToString("N"), "{rule:N}", StringComparison.Ordinal), Golden);
    }

    // ---- S.2e4b, Task 2: the match codes and the duplicate lookups on the model ------------------------------------------------

    /// <summary>
    /// Review Focus 1, Decision 3: with the duplicate bridge gone, the Create/Update check runs on the model row, so a Create and an
    /// Update of <c>contact</c> (detection on, a Published rule) cross no bridge and keep the outcomes of <c>codes.txt</c> (412 for the
    /// duplicate, a pass for the matched value re-sent). The finder's own guard, the table's flag, returns before reading anything (no
    /// session), as the bridge's guard did (replaces <c>CoreSdkBridgeTests</c>' two DemandNoDuplicate tests).
    /// </summary>
    [Fact]
    public async Task Create_and_update_check_cross_no_bridge()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        await dup.SetOrganizationAsync(true, true);
        var mail = dup.Mail("crg-crossings");
        var stored = await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = "crg-crossings " + dup.Run, [Email] = mail });
        var rule = await dup.RuleAsync();
        await dup.PublishAndRunAsync(rule);
        var golden = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "codes.txt"));
        try
        {
            var checks = new (string Name, OrganizationRequest Request)[]
            {
                ("duplicate Create", new CreateRequest
                {
                    Target = new Entity(Contact) { ["lastname"] = "crg-crossings copy " + dup.Run, [Email] = mail.ToUpperInvariant() },
                }),
                ("Update re-sending the matched value", new UpdateRequest { Target = new Entity(Contact, stored) { [Email] = mail } }),
            };
            foreach (var (name, request) in checks)
            {
                request["SuppressDuplicateDetection"] = false;
                using var count = Xrmd.Core.CoreSdkBridges.CountCrossings();
                var (response, fault) = await ViaServiceAsync(kit, request);
                count.Value.Should().Be(0, $"the {name} crosses no bridge");
                golden.Should().Contain(FaultLine("service", name, response, fault), $"the {name} answers as in codes.txt");
            }
        }
        finally
        {
            await UnpublishAsync(kit, rule);
            await kit.ExecAsync($"DELETE FROM data.contact WHERE lastname LIKE 'crg-crossings%{dup.Run}'");
        }

        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<Xrmd.Core.CoreOperations>();
        var off = new Xrmd.Model.Metadata.TableDefinition
        {
            LogicalName = "new_crbnone", IsDuplicateDetectionEnabled = new Xrmd.Model.Metadata.ManagedFlag { Value = false },
        };
        using (var count = Xrmd.Core.CoreSdkBridges.CountCrossings())
        {
            await core.DuplicateFinder.DemandNoDuplicateAsync(null!, off, new Xrmd.Model.Records.Record("new_crbnone"), CoreScenarioKit.UnknownId,
                null, default);
            count.Value.Should().Be(0);
        }
    }

    /// <summary>
    /// Decisions 2 and 3: the match codes, the lookups and the rule cache name no SDK type, no SDK view and no <c>GetEntity</c>; the SDK
    /// twins of the row mapper are gone from the product, and so are the four duplicate bridges.
    /// </summary>
    [Fact]
    public void Lookup_files_are_sdk_free()
    {
        string[] files =
        [
            "src/Xrmd.Core/Duplicates/MatchCode.cs", "src/Xrmd.Core/Duplicates/MatchCodeStore.cs", "src/Xrmd.Core/Duplicates/DuplicateFinder.cs",
            "src/Xrmd.Core/Duplicates/DuplicateRuleCache.cs", "src/Xrmd.Core/Duplicates/DuplicateRulePublishJob.cs",
        ];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[] { "Xrmd.Metadata.Sdk", "SdkView", "GetEntity(", "EntityMetadata", "AttributeMetadata" })
                text.Should().NotContain(name, $"{file} is on the model");
        }
        File.Exists(Path.Combine(RepositoryRoot(), "src/Xrmd.Core/Sdk/EntityRowMapper.Sdk.cs")).Should().BeFalse("the row mapper's SDK twins are gone");
        var members = typeof(Xrmd.Core.CoreSdkBridges)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        members.Should().NotContain(["DemandNoDuplicateAsync", "RefreshMatchCodesAsync", "RowsReferencingAsync", "RefreshManyMatchCodesAsync"]);
    }

    // ---- S.2e4b, Task 3: the publisher and the bulk job's run on the model ---------------------------------------------------

    /// <summary>
    /// Review Focus 4, Decision 4: the jobs of <c>jobs.txt</c> queued and run again (the job reads its query with
    /// <c>DeserializeQueryDefinition</c>, pages with the model reader and writes model rows) write the same <c>duplicaterecord</c> rows
    /// and end with the same outcomes, and the run of each job crosses no bridge.
    /// </summary>
    [Fact]
    public async Task Bulk_job_run_is_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-jobs");
        var lastName = "crg-jobs " + dup.Run;
        var parent = Guid.Empty;
        for (var i = 0; i < 3; i++)
        {
            var id = await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail });
            kit.Name(id, "dup");
            if (i == 0) parent = id;
        }
        kit.Name(await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = dup.Mail("crg-jobs-single") }), "single");
        for (var i = 0; i < 2; i++)
            kit.Name(await kit.Admin.CreateAsync(new Entity(Contact)
            {
                ["lastname"] = "crg-jobs child " + dup.Run, [Email] = dup.Mail("crg-jobs-child" + i), ["parentcustomerid"] = new EntityReference(Contact, parent),
            }), "child");
        var rule = await dup.RuleAsync();
        kit.Name(rule, "rule");
        await dup.PublishAndRunAsync(rule);

        var paged = ByLastName(lastName);
        paged.ColumnSet = new ColumnSet("lastname");
        paged.PageInfo = new PagingInfo { Count = 1, PageNumber = 1 };
        var top = new QueryExpression(Contact) { TopCount = 2, Criteria = { Conditions = { new ConditionExpression(Email, ConditionOperator.Equal, mail) } } };
        var money = new QueryExpression(Contact);
        money.Criteria.Conditions.Add(new ConditionExpression("lastname", ConditionOperator.In, (object)new[] { new Money(1m), new Money(2m) }));
        var queries = new (string Label, QueryBase Query)[]
        {
            ("QueryExpression with a filter and PageInfo", paged),
            ("QueryByAttribute", new QueryByAttribute(Contact) { ColumnSet = new ColumnSet("lastname"), Attributes = { "lastname" }, Values = { lastName } }),
            ("FetchExpression with a one-to-many link", new FetchExpression($"""
                <fetch><entity name='{Contact}'><attribute name='contactid' /><filter><condition attribute='lastname' operator='eq' value='{lastName}' /></filter><link-entity name='{Contact}' from='parentcustomerid' to='contactid' link-type='inner' alias='child'><attribute name='lastname' /></link-entity></entity></fetch>
                """)),
            ("QueryExpression with TopCount", top),
            ("QueryExpression with a Money[] condition value", money),
        };

        var file = new StringBuilder();
        foreach (var (label, query) in queries)
        {
            file.Append("=== ").Append(label).Append(" ===\n");
            var (response, fault) = await ViaServiceAsync(kit, BulkRequest(query, "crg-jobs " + label));
            if (fault is not null)
            {
                file.Append(FaultLine("service", label, response, fault));
                continue;
            }
            var job = (Guid)response!.Results["JobId"];
            kit.Name(job, "job " + label);
            file.Append(await RowsAsync(kit, "asyncoperation",
                "SELECT name, operationtype, primaryentitytype, messagename, data FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job)));
            using (var count = Xrmd.Core.CoreSdkBridges.CountCrossings())
            {
                await dup.RunJobAsync(job);
                count.Value.Should().Be(0, $"the run of the job of '{label}' crosses no bridge");
            }
            var (state, status, message) = await dup.JobAsync(job);
            file.Append("job: ").Append(state.ToString(CultureInfo.InvariantCulture)).Append('/').Append(status.ToString(CultureInfo.InvariantCulture))
                .Append('/').Append(message ?? "null").Append('\n');
            file.Append(await RowsAsync(kit, "duplicaterecord",
                "SELECT baserecordid, duplicateruleid, asyncoperationid, ownerid FROM data.duplicaterecord WHERE asyncoperationid = @id", ("@id", job)));
        }

        CoreDump.AssertGolden("jobs.txt", Text(kit, dup, file.ToString()), Golden);
    }

    /// <summary>
    /// Decision 4: the publisher names no SDK type, no SDK view and no <c>GetEntity</c> (its state check reads the model table's
    /// <see cref="Xrmd.Model.Metadata.StateColumn"/>), as <see cref="Lookup_files_are_sdk_free"/> checks the lookups.
    /// </summary>
    [Fact]
    public void Publisher_file_is_sdk_free()
    {
        const string file = "src/Xrmd.Core/Duplicates/DuplicateRulePublisher.cs";
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), file));
        new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b").IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
        foreach (var name in new[] { "Xrmd.Metadata.Sdk", "SdkView", "GetEntity(", "EntityMetadata", "AttributeMetadata" })
            text.Should().NotContain(name, $"{file} is on the model");
    }

    // ---- S.2e4b, Task 4: the four duplicate messages leave the bridge ------------------------------------------------------------

    private static readonly string[] DuplicateMessages = [Publish, Unpublish, Retrieve, Bulk];

    /// <summary>
    /// Decisions 5 and 6: the four duplicate messages are no longer bridged (the bridge kept 15 names; 13 since S.2e4c2 moved the two mail messages, 12 since S.2e4d2 moved ExecuteCosmosSqlQuery, 11 since it moved the elastic Upsert, then 6 since S.2f2 moved the five audit messages; 0 since S.2f4), the core's SDK boundary pairs
    /// each model response with today's typed SDK response, and through the pipeline each reaches the core as a model request
    /// (<c>BusinessEntity</c> a <see cref="Xrmd.Model.Records.Record"/>, <c>Query</c> a model query definition), answered there: the SDK
    /// handler seam (<see cref="CoreHandOff.HandlerRequest"/>) never fires. RetrieveDuplicates' <c>PagingInfo</c> is a top-level SDK
    /// <c>PagingInfo</c>, which the mirror carries as its own twin (as RetrieveEntityChanges' <c>PageInfo</c>): the core reads it as a
    /// <see cref="Xrmd.Model.Query.QueryPaging"/> (a model caller's) or through the paging bridge (an SDK caller's).
    /// </summary>
    [Fact]
    public async Task Duplicate_messages_left_the_bridge()
    {
        Xrmd.Core.CoreSdkMessages.Bridged.Should().BeEmpty();
        Xrmd.Core.CoreSdkMessages.Bridged.Should().NotContain(DuplicateMessages);
        (string Name, Type Type)[] typed =
        [
            (Publish, typeof(PublishDuplicateRuleResponse)), (Unpublish, typeof(UnpublishDuplicateRuleResponse)),
            (Retrieve, typeof(RetrieveDuplicatesResponse)), (Bulk, typeof(BulkDetectDuplicatesResponse)),
        ];
        foreach (var (name, type) in typed)
        {
            var response = CoreResponses.Typed(name);
            response.Should().BeOfType(type, name);
            response.ResponseName.Should().Be(name);
        }

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-left");
        for (var i = 0; i < 2; i++)
            await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = "crg-left " + dup.Run, [Email] = mail });
        var rule = await dup.RuleAsync();
        var entered = new List<Xrmd.Model.Messages.Request>();
        var handled = new List<string?>();
        Xrmd.Core.CoreOperations.MessageRequest.Value = entered.Add;
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        try
        {
            var (published, publishFault) = await ViaPipelineAsync(kit, new PublishDuplicateRuleRequest { DuplicateRuleId = rule });
            publishFault.Should().BeNull();
            published.Should().BeOfType<PublishDuplicateRuleResponse>().Which.ResponseName.Should().Be(Publish);
            await dup.RunJobAsync((Guid)published!.Results["JobId"]);

            var paging = new PagingInfo { Count = 1, PageNumber = 1 };
            var (found, retrieveFault) = await ViaPipelineAsync(kit, new RetrieveDuplicatesRequest
            {
                BusinessEntity = new Entity(Contact) { [Email] = mail }, MatchingEntityName = Contact, PagingInfo = paging,
            });
            retrieveFault.Should().BeNull();
            var collection = found.Should().BeOfType<RetrieveDuplicatesResponse>().Which.DuplicateCollection;
            found!.ResponseName.Should().Be(Retrieve);
            collection.Entities.Should().ContainSingle();
            collection.MoreRecords.Should().BeTrue();

            var (queued, bulkFault) = await ViaPipelineAsync(kit, BulkRequest(ByLastName("crg-left " + dup.Run), "crg-left"));
            bulkFault.Should().BeNull();
            queued.Should().BeOfType<BulkDetectDuplicatesResponse>().Which.ResponseName.Should().Be(Bulk);
            queued!.Results["JobId"].Should().BeOfType<Guid>();

            var (unpublished, unpublishFault) = await ViaPipelineAsync(kit, new UnpublishDuplicateRuleRequest { DuplicateRuleId = rule });
            unpublishFault.Should().BeNull();
            unpublished.Should().BeOfType<UnpublishDuplicateRuleResponse>().Which.ResponseName.Should().Be(Unpublish);

            foreach (var name in DuplicateMessages) entered.Where(r => r.Name == name).Should().ContainSingle(name);
            var retrieve = entered.Single(r => r.Name == Retrieve);
            retrieve.Parameters["BusinessEntity"].Should().BeOfType<Xrmd.Model.Records.Record>();
            retrieve.Parameters["PagingInfo"].Should().BeSameAs(paging, "a top-level PagingInfo is its own twin, read by the paging bridge");
            entered.Single(r => r.Name == Bulk).Parameters["Query"].Should().BeOfType<Xrmd.Model.Query.RecordQuery>();
            handled.Should().NotContain(DuplicateMessages, "the duplicate messages never reach an SDK handler");
        }
        finally
        {
            Xrmd.Core.CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
            await kit.Admin.ExecuteAsync(new UnpublishDuplicateRuleRequest { DuplicateRuleId = rule });
        }
    }

    /// <summary>
    /// Review Focus 4, Decision 5: the job's <c>data</c> is written from the caller's own query (the request's SDK twin), so the five
    /// queries of <c>jobs.txt</c> through the pipeline and through the core's SDK boundary store the <c>data</c> the service path stores
    /// (pinned by <c>jobs.txt</c>), or fail as it fails (the <c>Money[]</c> value the SDK serializer fallback refuses); a model caller (no mirror) storing a
    /// QueryExpression gets the same <c>data</c> as the service path.
    /// </summary>
    [Fact]
    public async Task Job_query_data_is_the_callers_twin()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-jobs");
        var lastName = "crg-jobs " + dup.Run;
        await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = lastName, [Email] = mail });
        var rule = await dup.RuleAsync();
        await dup.PublishAndRunAsync(rule);
        var golden = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "jobs.txt"));
        const string JobRow = "SELECT name, operationtype, primaryentitytype, messagename, data FROM data.asyncoperation WHERE asyncoperationid = @id";
        var jobs = new List<Guid>();

        Func<QueryBase>[] queries =
        [
            () =>
            {
                var paged = ByLastName(lastName);
                paged.ColumnSet = new ColumnSet("lastname");
                paged.PageInfo = new PagingInfo { Count = 1, PageNumber = 1 };
                return paged;
            },
            () => new QueryByAttribute(Contact) { ColumnSet = new ColumnSet("lastname"), Attributes = { "lastname" }, Values = { lastName } },
            () => new FetchExpression($"""
                <fetch><entity name='{Contact}'><attribute name='contactid' /><filter><condition attribute='lastname' operator='eq' value='{lastName}' /></filter><link-entity name='{Contact}' from='parentcustomerid' to='contactid' link-type='inner' alias='child'><attribute name='lastname' /></link-entity></entity></fetch>
                """),
            () => new QueryExpression(Contact) { TopCount = 2, Criteria = { Conditions = { new ConditionExpression(Email, ConditionOperator.Equal, mail) } } },
            () =>
            {
                var money = new QueryExpression(Contact);
                money.Criteria.Conditions.Add(new ConditionExpression("lastname", ConditionOperator.In, (object)new[] { new Money(1m), new Money(2m) }));
                return money;
            },
        ];
        string[] labels =
        [
            "QueryExpression with a filter and PageInfo", "QueryByAttribute", "FetchExpression with a one-to-many link", "QueryExpression with TopCount",
            "QueryExpression with a Money[] condition value",
        ];

        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        var model = scope.ServiceProvider.GetRequiredService<Xrmd.Core.CoreOperations>();

        // The data a call stores in its own rolled-back transaction (the boundary and the model caller).
        async Task<string> InTransactionAsync(Func<DataSession, Task<Guid>> run)
        {
            await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
            await using var tx = await conn.BeginTransactionAsync();
            var session = new DataSession(conn, tx);
            try
            {
                var job = await run(session);
                await using var cmd = TestSql.Command(conn, "SELECT data FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job));
                cmd.Transaction = tx;
                return (string)(await cmd.ExecuteScalarAsync())!;
            }
            finally
            {
                await tx.RollbackAsync();
                session.RolledBack();
                kit.Cache.Invalidate();
            }
        }

        try
        {
            for (var i = 0; i < queries.Length; i++)
            {
                var label = labels[i];
                var (served, serviceFault) = await ViaServiceAsync(kit, BulkRequest(queries[i](), "crg-jobs " + label));
                var (piped, pipelineFault) = await ViaPipelineAsync(kit, BulkRequest(queries[i](), "crg-jobs " + label));
                string? boundary = null;
                Exception? boundaryFault = null;
                try
                {
                    boundary = await InTransactionAsync(async s =>
                        (Guid)(await core.ExecuteCoreAsync(BulkRequest(queries[i](), "crg-jobs " + label), kit.Caller, s, null, null, default)).Results["JobId"]);
                }
                catch (Exception ex)
                {
                    boundaryFault = Unwrap(ex);
                }
                if (serviceFault is not null)
                {
                    // The query the SDK serializer fallback refuses (jobs.txt): every path fails with today's fault, nothing is stored.
                    golden.Should().Contain(FaultLine("service", label, served, serviceFault), $"the service path faults as in jobs.txt for '{label}'");
                    foreach (var (path, fault) in new[] { ("pipeline", pipelineFault), ("boundary", boundaryFault) })
                    {
                        fault.Should().NotBeNull($"{path}: '{label}'");
                        fault!.GetType().Should().Be(serviceFault.GetType(), $"{path}: '{label}'");
                        fault.Message.Should().Be(serviceFault.Message, $"{path}: '{label}'");
                    }
                    continue;
                }
                var serviceJob = (Guid)served!.Results["JobId"];
                jobs.Add(serviceJob);
                var serviceRow = await RowsAsync(kit, "asyncoperation", JobRow, ("@id", serviceJob));
                golden.Should().Contain(Text(kit, dup, serviceRow), $"the service path stores the data of jobs.txt for '{label}'");
                var data = (string)(await dup.ScalarAsync("SELECT data FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", serviceJob)))!;

                pipelineFault.Should().BeNull(label);
                var pipelineJob = (Guid)piped!.Results["JobId"];
                jobs.Add(pipelineJob);
                golden.Should().Contain(Text(kit, dup, await RowsAsync(kit, "asyncoperation", JobRow, ("@id", pipelineJob))),
                    $"the pipeline stores the data of jobs.txt for '{label}'");

                boundaryFault.Should().BeNull(label);
                boundary.Should().Be(data, $"the boundary stores the service's data for '{label}'");

                if (i == 0)
                {
                    var request = new Xrmd.Model.Messages.Request { Name = Bulk };
                    request.Parameters["Query"] = Xrmd.Abstractions.Sdk.SdkQueries.ToModel(queries[i]());
                    request.Parameters["JobName"] = "crg-jobs " + label;
                    var modelCaller = await InTransactionAsync(async s =>
                        (Guid)(await model.ExecuteCoreAsync(request, new CoreCall(kit.Caller, s), default)).Results["JobId"]!);
                    Xrmd.Abstractions.Sdk.SdkMirror.For(request).Should().BeNull("a model caller holds no mirror");
                    modelCaller.Should().Be(data, "a model caller's QueryExpression is stored as the service path stores it");
                }
            }
        }
        finally
        {
            foreach (var job in jobs) await dup.ExecAsync($"DELETE FROM data.asyncoperation WHERE asyncoperationid = '{job:D}'");
            await UnpublishAsync(kit, rule);
        }
    }

    /// <summary>
    /// Decision 6 (ruling 8a): through the service the rows of <c>DuplicateCollection</c> are plain copies (written out by the boundary's
    /// <c>CopyReadResults</c>, not through the chain mirror): <see cref="Entity"/> objects whose values have the CLR types of a
    /// RetrieveMultiple of the same rows (<see cref="RetrieveDuplicates_columns_follow_RetrieveMultiple"/>), none with a model twin in
    /// the request's mirror.
    /// </summary>
    [Fact]
    public async Task RetrieveDuplicates_rows_are_plain_copies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var dup = await kit.DuplicatesAsync();
        var mail = dup.Mail("crg-copies");
        for (var i = 0; i < 2; i++)
            await kit.Admin.CreateAsync(new Entity(Contact) { ["lastname"] = "crg-copies " + dup.Run, [Email] = mail, ["telephone1"] = "555-0104" });
        var rule = await dup.RuleAsync();
        await dup.PublishAndRunAsync(rule);
        var entered = new List<Xrmd.Model.Messages.Request>();
        Xrmd.Core.CoreOperations.MessageRequest.Value = entered.Add;
        try
        {
            var (response, fault) = await ViaServiceAsync(kit,
                new RetrieveDuplicatesRequest { BusinessEntity = new Entity(Contact) { [Email] = mail }, MatchingEntityName = Contact });
            fault.Should().BeNull();
            var rows = ((EntityCollection)response!.Results["DuplicateCollection"]).Entities;
            rows.Should().HaveCount(2);
            rows.Should().AllSatisfy(r => r.GetType().Should().Be(typeof(Entity)));
            var mirror = Xrmd.Abstractions.Sdk.SdkMirror.For(entered.Single(r => r.Name == Retrieve));
            mirror.Should().NotBeNull("the service's request crossed the chain mirror");
            rows.Where(r => mirror!.TryGetModel(r, out _)).Should().BeEmpty("the rows are plain copies, not mirror twins");

            var query = new QueryExpression(Contact) { ColumnSet = new ColumnSet(true) };
            query.Criteria.AddCondition("contactid", ConditionOperator.In, [.. rows.Select(r => (object)r.Id)]);
            var byId = ((RetrieveMultipleResponse)await kit.Admin.ExecuteAsync(new RetrieveMultipleRequest { Query = query })).EntityCollection.Entities
                .ToDictionary(e => e.Id);
            foreach (var row in rows)
            foreach (var (key, value) in row.Attributes)
                value?.GetType().Should().Be(byId[row.Id][key]?.GetType(), key);
        }
        finally
        {
            Xrmd.Core.CoreOperations.MessageRequest.Value = null;
            await UnpublishAsync(kit, rule);
        }
    }

    /// <summary>
    /// Decision 5: the model bodies of the four messages and the bulk job name no SDK type, no SDK view and no <c>GetEntity</c>, as
    /// <see cref="Lookup_files_are_sdk_free"/> checks the lookups.
    /// </summary>
    [Fact]
    public void Duplicate_message_file_is_sdk_free()
    {
        string[] files = ["src/Xrmd.Core/CoreOperations.Duplicates.cs", "src/Xrmd.Core/Duplicates/BulkDetectDuplicatesJob.cs"];
        var sdk = new Regex(@"Microsoft\.(Xrm|Crm|PowerPlatform)\b");
        foreach (var file in files)
        {
            var path = Path.Combine(RepositoryRoot(), file);
            File.Exists(path).Should().BeTrue(file);
            var text = File.ReadAllText(path);
            sdk.IsMatch(text).Should().BeFalse($"{file} names no SDK namespace");
            foreach (var name in new[] { "Xrmd.Metadata.Sdk", "SdkView", "GetEntity(", "EntityMetadata", "AttributeMetadata", "QueryBase", "OrganizationRequest" })
                text.Should().NotContain(name, $"{file} is on the model");
        }
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }
}
