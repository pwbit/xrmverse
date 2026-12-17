using System.Collections;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Mcp.Tools;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Security;
using Record = Xrmd.Model.Records.Record;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins of the MCP server and of the hierarchy security settings of the Admin API, written on the code before they move from the
/// Microsoft SDK types onto xrmverse's model types, into <c>tests/fixtures/mcp-admin-twin/</c>: <c>tools.txt</c>, <c>tables.txt</c> and
/// <c>hierarchy.txt</c>. Each test runs on a host of its own (a database of its own) whose <see cref="IPipelineCore"/> is wrapped by a
/// <see cref="CoreCallRecorder"/>, with auditing on for the tables the scenarios write (set back before the database is dropped) and
/// <c>ContextDumpPlugin</c> steps at stages 20 and 40 of the messages the tools and the settings send (removed on dispose). Per scenario
/// the files hold the answer (the tool's text, its error, the JSON-RPC error of a resource, or the Admin API's status and body), the core
/// calls, the dumps, and the rows a write leaves (read back with the core's <c>RetrieveImageAsync</c>, each value with its CLR type) with
/// their audit rows. Ids are named or numbered, identity tokens numbered, dates from 2020 to 2099 and row versions masked, and privilege
/// names in texts masked. A missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of
/// the MCP server and the settings, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class McpAdminTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "mcp-admin-twin";
    private const string Table = "new_mcptwin";
    private const string Plain = "new_mcptwinplain";
    private const string DumpLog = TestEntities.PipeLog2;

    /// <summary>The configuration of the dump steps: <see cref="DumpLog"/> with the order of every keyed collection.</summary>
    private const string DumpConfig = DumpLog + "#order";

    /// <summary>The fixed dates the scenarios write (kept in the files: only dates from 2020 to 2099 are masked).</summary>
    private static readonly DateTime FixedDate = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    /// <summary>The JSON options of the tools' text: non-ASCII and markup characters kept as they are.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions RelaxedJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The tables <c>tables.txt</c> describes: each kind of column and table setting the compact metadata reads.</summary>
    private static readonly string[] DescribedTables =
    [
        "account", "annotation", "asyncoperation", "businessunit", "contact", KnowledgeSchema.GlossaryTerm, "organization", "systemuser", "task",
        Table, Plain,
    ];

    // ==== Tables_are_todays =========================================================================================================

    /// <summary>
    /// <c>tables.txt</c>: <c>describe_table</c> of system tables and of the pin's own tables (a column of every kind: text and memo with a
    /// length, lookups and a customer column with targets, a choice, a multi-select choice, a status and a state, an entity name, a two
    /// options column, a column with only a localized label, one with no label, required, read-only and secured columns, helper columns,
    /// a table description, column synonyms and glossary terms), and <c>list_tables</c> without the <c>pb_</c> tables
    /// <c>TestEntities.EnsurePipeAsync</c> creates in this test's own database.
    /// </summary>
    [Fact]
    public async Task Tables_are_todays()
    {
        await using var twin = await Twin.StartAsync(fx, writes: false);
        await twin.KnowledgeAsync();
        await using var client = await twin.McpAsync(fx.AdminObjectId);
        foreach (var table in DescribedTables)
            await twin.TextCaseAsync("describe_table " + table, () => ToolAsync(client, "describe_table", new() { ["table"] = table }));

        var list = await client.CallToolAsync("list_tables", new Dictionary<string, object?>());
        list.IsError.Should().NotBe(true, McpTests.Text(list));
        var tables = JsonNode.Parse(McpTests.Text(list))!["tables"]!.AsArray();
        var kept = new JsonArray(tables.Where(t => !t!["logicalName"]!.GetValue<string>().StartsWith("pb_", StringComparison.Ordinal))
            .Select(t => t!.DeepClone()).ToArray());
        await twin.TextCaseAsync("list_tables (the pb_ tables EnsurePipeAsync creates in this test's database left out)",
            () => Task.FromResult("text: " + new JsonObject { ["tables"] = kept }.ToJsonString(RelaxedJson)));
        AssertTwin("tables.txt", twin.Normalized());
    }

    // ==== Tools_are_todays ==========================================================================================================

    /// <summary>
    /// <c>tools.txt</c>: each tool and resource of the metadata, query, record, diagnostics and solution tools, as the administrator and as
    /// other callers where the answer depends on the caller: <c>describe_table</c> and the table resource with the knowledge of each caller,
    /// <c>list_glossary_terms</c> with each filter, <c>list_custom_apis</c> with each binding across pages, <c>query</c> in FetchXML and
    /// OData with each option, paging and refusal, the writes with a value of each kind and their refusals, the traces and the jobs with
    /// each filter, the audit history of a record and of a column, paged, the solutions, the component layers, the export under and over
    /// the limit, and the schema resource with the default publisher's prefix and with another. The whole test holds
    /// <see cref="McpTests.MetadataPageSize"/>: the core calls it writes depend on <see cref="MetadataTools.PageSize"/>.
    /// </summary>
    [Fact]
    public async Task Tools_are_todays()
    {
        await McpTests.MetadataPageSize.WaitAsync();
        try
        {
            await ToolsAsync();
        }
        finally
        {
            McpTests.MetadataPageSize.Release();
        }
    }

    private async Task ToolsAsync()
    {
        await using var twin = await Twin.StartAsync(fx, writes: true);
        await twin.KnowledgeAsync();
        await twin.RowsAsync();
        await twin.CustomApisAsync();
        await twin.TracesAndJobsAsync();
        var solution = await twin.SolutionsAsync();
        var reader = await twin.CallerAsync("{reader}", [(Table, AccessMask.ReadAccess), ("account", AccessMask.ReadAccess), ("solution", AccessMask.ReadAccess)]);
        var partial = await twin.CallerAsync("{partial}", [(Table, AccessMask.ReadAccess), (KnowledgeSchema.Source, AccessMask.ReadAccess),
            (KnowledgeSchema.SourceEntity, AccessMask.ReadAccess), (KnowledgeSchema.Synonyms, AccessMask.ReadAccess)]);
        var knowing = await twin.CallerAsync("{knowing}", [(Table, AccessMask.ReadAccess), (KnowledgeSchema.Source, AccessMask.ReadAccess),
            (KnowledgeSchema.SourceEntity, AccessMask.ReadAccess), (KnowledgeSchema.Synonyms, AccessMask.ReadAccess),
            (KnowledgeSchema.GlossaryTerm, AccessMask.ReadAccess)]);
        await twin.AuditOnAsync();
        await twin.DumpsAsync(("RetrieveMultiple", Table), ("RetrieveMultiple", "account"), ("RetrieveMultiple", KnowledgeSchema.Source),
            ("RetrieveMultiple", KnowledgeSchema.SourceEntity), ("RetrieveMultiple", KnowledgeSchema.Synonyms),
            ("RetrieveMultiple", KnowledgeSchema.GlossaryTerm), ("RetrieveMultiple", CustomApiTables.Api),
            ("RetrieveMultiple", CustomApiTables.RequestParameter), ("RetrieveMultiple", CustomApiTables.ResponseProperty),
            ("RetrieveMultiple", "plugintype"), ("RetrieveMultiple", "plugintracelog"), ("RetrieveMultiple", "asyncoperation"),
            ("RetrieveMultiple", "solution"), ("Retrieve", "publisher"), ("Create", Table), ("Update", Table), ("Delete", Table));

        await using var admin = await twin.McpAsync(fx.AdminObjectId);
        await using var readerClient = await twin.McpAsync(reader);
        await using var partialClient = await twin.McpAsync(partial);
        await using var knowingClient = await twin.McpAsync(knowing);

        // ---- metadata and knowledge ----
        await twin.CaseAsync("describe_table, administrator", () => ToolAsync(admin, "describe_table", new() { ["table"] = Table }));
        await twin.CaseAsync("describe_table, {reader}", () => ToolAsync(readerClient, "describe_table", new() { ["table"] = Table }));
        await twin.CaseAsync("describe_table, {partial}", () => ToolAsync(partialClient, "describe_table", new() { ["table"] = Table }));
        await twin.CaseAsync("describe_table, {knowing}", () => ToolAsync(knowingClient, "describe_table", new() { ["table"] = Table }));
        await twin.SecuredKnowledgeColumnAsync(async () =>
        {
            await twin.CaseAsync("describe_table, {knowing}, entitylogicalname secured", () => ToolAsync(knowingClient, "describe_table",
                new() { ["table"] = Table }));
            await twin.CaseAsync("list_glossary_terms by table, {knowing}, entitylogicalname secured", () => ToolAsync(knowingClient,
                "list_glossary_terms", new() { ["table"] = Table }));
        });
        await twin.CaseAsync("describe_table, an unknown table", () => ToolAsync(admin, "describe_table", new() { ["table"] = "new_nosuchtable" }));
        await twin.CaseAsync("describe_table, an empty name", () => ToolAsync(admin, "describe_table", new() { ["table"] = "" }));
        await twin.CaseAsync("resource xrmverse://tables/" + Table, () => ResourceAsync(admin, "xrmverse://tables/" + Table));
        await twin.CaseAsync("resource xrmverse://tables/" + Table + ", {partial}", () => ResourceAsync(partialClient, "xrmverse://tables/" + Table));
        await twin.CaseAsync("resource xrmverse://tables/new_nosuchtable", () => ResourceAsync(admin, "xrmverse://tables/new_nosuchtable"));
        await twin.CaseAsync("list_glossary_terms", () => ToolAsync(admin, "list_glossary_terms", new()));
        await twin.CaseAsync("list_glossary_terms by table", () => ToolAsync(admin, "list_glossary_terms", new() { ["table"] = Table }));
        await twin.CaseAsync("list_glossary_terms by a table no source names", () => ToolAsync(admin, "list_glossary_terms", new() { ["table"] = "contact" }));
        await twin.CaseAsync("list_glossary_terms by source", () => ToolAsync(admin, "list_glossary_terms", new() { ["source"] = "Twin source two" }));
        await twin.CaseAsync("list_glossary_terms by table and source", () => ToolAsync(admin, "list_glossary_terms",
            new() { ["table"] = "account", ["source"] = " Twin source two " }));
        await twin.CaseAsync("list_glossary_terms, {partial}", () => ToolAsync(partialClient, "list_glossary_terms", new()));
        await twin.CaseAsync("list_glossary_terms, {knowing}", () => ToolAsync(knowingClient, "list_glossary_terms", new()));
        await twin.CaseAsync("list_glossary_terms, {reader}", () => ToolAsync(readerClient, "list_glossary_terms", new()));

        // ---- custom APIs ----
        await twin.CaseAsync("list_custom_apis", () => ToolAsync(admin, "list_custom_apis", new()));
        await twin.CaseAsync("list_custom_apis by name, another case", () => ToolAsync(admin, "list_custom_apis", new() { ["name"] = " XT_TWINECHO " }));
        await twin.CaseAsync("list_custom_apis by an unknown name", () => ToolAsync(admin, "list_custom_apis", new() { ["name"] = "xt_Missing" }));
        var pageSize = MetadataTools.PageSize;
        MetadataTools.PageSize = 1;
        try
        {
            await twin.CaseAsync("list_custom_apis, one row per page", () => ToolAsync(admin, "list_custom_apis", new()));
            await twin.CaseAsync("describe_table, one row per page", () => ToolAsync(admin, "describe_table", new() { ["table"] = Table }));
        }
        finally
        {
            MetadataTools.PageSize = pageSize;
        }
        await twin.CaseAsync("list_custom_apis, {reader}", () => ToolAsync(readerClient, "list_custom_apis", new()));

        // ---- query ----
        var fetch = $"""
            <fetch><entity name="{Table}"><attribute name="new_name" /><attribute name="new_count" /><attribute name="new_kind" />
            <attribute name="new_tags" /><attribute name="new_accountid" /><attribute name="new_customerid" /><attribute name="new_price" />
            <attribute name="new_due" /><attribute name="new_day" /><attribute name="new_flag" /><attribute name="new_secret" />
            <attribute name="new_amount" /><attribute name="new_ratio" /><attribute name="new_memo" /><order attribute="new_name" />
            <link-entity name="account" from="accountid" to="new_accountid" link-type="outer" alias="acct"><attribute name="name" /></link-entity>
            <filter><condition attribute="new_name" operator="like" value="Twin %" /></filter></entity></fetch>
            """;
        string? cookie = null;
        await twin.CaseAsync("query fetchXml, pageSize 2, first page", async () =>
        {
            var text = await ToolAsync(admin, "query", new() { ["fetchXml"] = fetch, ["pageSize"] = 2 });
            cookie = CookieOf(text);
            return text;
        });
        await twin.CaseAsync("query fetchXml, pageSize 2, the next page", () => ToolAsync(admin, "query",
            new() { ["fetchXml"] = fetch, ["pageSize"] = 2, ["pagingCookie"] = cookie }));
        await twin.CaseAsync("query fetchXml, {reader} (a secured column)", () => ToolAsync(readerClient, "query", new() { ["fetchXml"] = fetch }));
        await twin.CaseAsync("query fetchXml with count 2", () => ToolAsync(admin, "query", new() { ["fetchXml"] = fetch.Replace("<fetch>", "<fetch count=\"2\">") }));
        await twin.CaseAsync("query fetchXml with top 2", () => ToolAsync(admin, "query", new() { ["fetchXml"] = fetch.Replace("<fetch>", "<fetch top=\"2\">") }));
        await twin.CaseAsync("query fetchXml aggregate", () => ToolAsync(admin, "query", new()
        {
            ["fetchXml"] = $"""<fetch aggregate="true"><entity name="{Table}"><attribute name="new_count" alias="total" aggregate="sum" /><attribute name="new_kind" alias="kind" groupby="true" /><order alias="kind" /><filter><condition attribute="new_kind" operator="not-null" /></filter></entity></fetch>""",
        }));
        await twin.CaseAsync("query fetchXml with top and pageSize", () => ToolAsync(admin, "query",
            new() { ["fetchXml"] = fetch.Replace("<fetch>", "<fetch top=\"2\">"), ["pageSize"] = 2 }));
        await twin.CaseAsync("query fetchXml with count 501", () => ToolAsync(admin, "query", new() { ["fetchXml"] = fetch.Replace("<fetch>", "<fetch count=\"501\">") }));
        await twin.CaseAsync("query fetchXml with top 501", () => ToolAsync(admin, "query", new() { ["fetchXml"] = fetch.Replace("<fetch>", "<fetch top=\"501\">") }));
        await twin.CaseAsync("query fetchXml of an unknown table", () => ToolAsync(admin, "query",
            new() { ["fetchXml"] = "<fetch><entity name=\"new_nosuchtable\"><attribute name=\"new_name\" /></entity></fetch>" }));
        await twin.CaseAsync("query fetchXml of an unknown column", () => ToolAsync(admin, "query",
            new() { ["fetchXml"] = $"<fetch><entity name=\"{Table}\"><attribute name=\"new_nosuchcolumn\" /></entity></fetch>" }));
        var set = twin.Set;
        var odata = $"{set}?$select=new_name,new_count,new_kind,new_tags,new_price,new_due,new_day,new_flag,new_secret,_new_customerid_value&$filter=startswith(new_name,'Twin ')&$orderby=new_name desc&$expand=new_accountid($select=name)";
        await twin.CaseAsync("query odata, pageSize 2, first page", async () =>
        {
            var text = await ToolAsync(admin, "query", new() { ["odata"] = odata, ["pageSize"] = 2 });
            cookie = CookieOf(text);
            return text;
        });
        await twin.CaseAsync("query odata, pageSize 2, the next page", () => ToolAsync(admin, "query",
            new() { ["odata"] = odata, ["pageSize"] = 2, ["pagingCookie"] = cookie }));
        await twin.CaseAsync("query odata, {reader} (a secured column)", () => ToolAsync(readerClient, "query", new() { ["odata"] = "/" + odata }));
        await twin.CaseAsync("query odata with $top", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}?$select=new_name&$orderby=new_name&$top=2" }));
        await twin.CaseAsync("query odata without options", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}" }));
        await twin.CaseAsync("query odata aggregate", () => ToolAsync(admin, "query",
            new() { ["odata"] = $"{set}?$apply=filter(new_kind ne null)/groupby((new_kind),aggregate(new_count with sum as total))" }));
        await twin.CaseAsync("query odata with $top 501", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}?$top=501" }));
        await twin.CaseAsync("query odata with $skiptoken", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}?$skiptoken=x" }));
        await twin.CaseAsync("query odata with fetchXml", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}?fetchXml=%3Cfetch%2F%3E" }));
        await twin.CaseAsync("query odata of an unknown entity set", () => ToolAsync(admin, "query", new() { ["odata"] = "new_nosuchtables?$select=new_name" }));
        await twin.CaseAsync("query odata with $skip", () => ToolAsync(admin, "query", new() { ["odata"] = $"{set}?$skip=1" }));
        await twin.CaseAsync("query with both arguments", () => ToolAsync(admin, "query", new() { ["odata"] = set, ["fetchXml"] = fetch }));
        await twin.CaseAsync("query with neither argument", () => ToolAsync(admin, "query", new()));
        await twin.CaseAsync("query with pageSize 0", () => ToolAsync(admin, "query", new() { ["odata"] = set, ["pageSize"] = 0 }));
        await twin.CaseAsync("query with pageSize 501", () => ToolAsync(admin, "query", new() { ["odata"] = set, ["pageSize"] = 501 }));

        // ---- records ----
        var account = twin.Known("{account}");
        var contact = twin.Known("{contact}");
        var full = new Dictionary<string, object?>
        {
            ["new_name"] = "Twin D", ["new_memo"] = "memo of D", ["new_count"] = 4, ["new_amount"] = 10.25m, ["new_ratio"] = 0.5,
            ["new_price"] = 7.75m, ["new_flag"] = true, ["new_due"] = "2001-02-03T04:05:06Z", ["new_day"] = "2001-02-03", ["new_kind"] = 3,
            ["new_tags"] = "1,2", ["new_secret"] = "secret of D", ["new_accountid@odata.bind"] = $"/accounts({account:D})",
            ["new_customerid_contact@odata.bind"] = $"/contacts({contact:D})",
        };
        Guid created = Guid.Empty;
        await twin.CaseAsync("create_record with a value of each kind", async () =>
        {
            var text = await ToolAsync(admin, "create_record", new() { ["table"] = Table, ["data"] = full });
            created = IdOf(text);
            return text;
        }, () => [(Table, created)]);
        await twin.CaseAsync("create_record with a value of another type", () => ToolAsync(admin, "create_record",
            new() { ["table"] = Table, ["data"] = new Dictionary<string, object?> { ["new_name"] = "Twin wrong", ["new_count"] = "four" } }));
        await twin.CaseAsync("create_record with an unknown column", () => ToolAsync(admin, "create_record",
            new() { ["table"] = Table, ["data"] = new Dictionary<string, object?> { ["new_name"] = "Twin wrong", ["new_nosuchcolumn"] = 1 } }));
        await twin.CaseAsync("create_record of an unknown table", () => ToolAsync(admin, "create_record",
            new() { ["table"] = "new_nosuchtable", ["data"] = new Dictionary<string, object?> { ["new_name"] = "x" } }));
        await twin.CaseAsync("create_record with data that is not an object", () => ToolAsync(admin, "create_record",
            new() { ["table"] = Table, ["data"] = new[] { 1, 2 } }));
        await twin.CaseAsync("create_record, {reader}", () => ToolAsync(readerClient, "create_record",
            new() { ["table"] = Table, ["data"] = new Dictionary<string, object?> { ["new_name"] = "Twin refused" } }));
        await twin.CaseAsync("update_record with a value of each kind and nulls", () => ToolAsync(admin, "update_record", new()
        {
            ["table"] = Table, ["id"] = created.ToString("D"), ["data"] = new Dictionary<string, object?>
            {
                ["new_memo"] = null, ["new_count"] = 5, ["new_kind"] = null, ["new_tags"] = "3", ["new_price"] = 8.5m, ["new_flag"] = false,
                ["new_accountid@odata.bind"] = null, ["new_customerid_account@odata.bind"] = $"/accounts({account:D})",
            },
        }), () => [(Table, created)]);
        await twin.CaseAsync("update_record with an invalid id", () => ToolAsync(admin, "update_record",
            new() { ["table"] = Table, ["id"] = "not-a-guid", ["data"] = new Dictionary<string, object?> { ["new_count"] = 1 } }));
        await twin.CaseAsync("update_record with the empty id", () => ToolAsync(admin, "update_record",
            new() { ["table"] = Table, ["id"] = Guid.Empty.ToString("D"), ["data"] = new Dictionary<string, object?> { ["new_count"] = 1 } }));
        await twin.CaseAsync("update_record of a missing record", () => ToolAsync(admin, "update_record",
            new() { ["table"] = Table, ["id"] = "5e1f0c3a-7b2d-4c19-9a8e-0d4b6f2a1c77", ["data"] = new Dictionary<string, object?> { ["new_count"] = 1 } }));
        await twin.CaseAsync("update_record, {reader}", () => ToolAsync(readerClient, "update_record",
            new() { ["table"] = Table, ["id"] = created.ToString("D"), ["data"] = new Dictionary<string, object?> { ["new_count"] = 9 } }),
            () => [(Table, created)]);
        await twin.CaseAsync("delete_record, {reader}", () => ToolAsync(readerClient, "delete_record",
            new() { ["table"] = Table, ["id"] = created.ToString("D") }), () => [(Table, created)]);

        // ---- audit ----
        await twin.CaseAsync("get_audit_history of a record", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D") }));
        await twin.CaseAsync("get_audit_history of a record, take 1", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D"), ["take"] = 1 }));
        await twin.CaseAsync("get_audit_history of a column", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D"), ["column"] = "new_count" }));
        await twin.CaseAsync("get_audit_history of a record of a table without audit", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = "account", ["id"] = account.ToString("D") }));
        await twin.CaseAsync("get_audit_history with an invalid id", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = "nope" }));
        await twin.CaseAsync("get_audit_history with take 0", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D"), ["take"] = 0 }));
        await twin.CaseAsync("get_audit_history of an unknown table", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = "new_nosuchtable", ["id"] = created.ToString("D") }));
        await twin.CaseAsync("get_audit_history, {reader}", () => ToolAsync(readerClient, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D") }));

        await twin.CaseAsync("delete_record", () => ToolAsync(admin, "delete_record", new() { ["table"] = Table, ["id"] = created.ToString("D") }),
            () => [(Table, created)]);
        await twin.CaseAsync("delete_record of a deleted record", () => ToolAsync(admin, "delete_record",
            new() { ["table"] = Table, ["id"] = created.ToString("D") }));
        await twin.CaseAsync("delete_record with an invalid id", () => ToolAsync(admin, "delete_record", new() { ["table"] = Table, ["id"] = "x" }));
        await twin.CaseAsync("get_audit_history of a deleted record", () => ToolAsync(admin, "get_audit_history",
            new() { ["table"] = Table, ["id"] = created.ToString("D") }));

        // ---- diagnostics ----
        await twin.CaseAsync("get_plugin_traces, take 2", () => ToolAsync(admin, "get_plugin_traces", new() { ["take"] = 2 }));
        await twin.CaseAsync("get_plugin_traces by type name", () => ToolAsync(admin, "get_plugin_traces",
            new() { ["take"] = 5, ["typeName"] = "Twin.Plugins.Second" }));
        await twin.CaseAsync("get_plugin_traces, take 0", () => ToolAsync(admin, "get_plugin_traces", new() { ["take"] = 0 }));
        await twin.CaseAsync("get_plugin_traces, take 501", () => ToolAsync(admin, "get_plugin_traces", new() { ["take"] = 501 }));
        await twin.CaseAsync("get_plugin_traces, {reader}", () => ToolAsync(readerClient, "get_plugin_traces", new() { ["take"] = 2 }));
        await twin.CaseAsync("get_async_jobs, take 3", () => ToolAsync(admin, "get_async_jobs", new() { ["take"] = 3 }));
        await twin.CaseAsync("get_async_jobs, status by name", () => ToolAsync(admin, "get_async_jobs", new() { ["take"] = 2, ["status"] = " succeeded " }));
        await twin.CaseAsync("get_async_jobs, status by value", () => ToolAsync(admin, "get_async_jobs", new() { ["take"] = 1, ["status"] = "31" }));
        await twin.CaseAsync("get_async_jobs, an unknown status", () => ToolAsync(admin, "get_async_jobs", new() { ["status"] = "Done" }));
        await twin.CaseAsync("get_async_jobs, a status value that is no status", () => ToolAsync(admin, "get_async_jobs", new() { ["status"] = "99" }));
        await twin.CaseAsync("get_async_jobs, {reader}", () => ToolAsync(readerClient, "get_async_jobs", new() { ["take"] = 2 }));

        // ---- solutions ----
        await twin.CaseAsync("list_solutions", () => ToolAsync(admin, "list_solutions", new()));
        await twin.CaseAsync("list_solutions, {reader}", () => ToolAsync(readerClient, "list_solutions", new()));
        await twin.CaseAsync("list_component_layers of a solution", () => ToolAsync(admin, "list_component_layers", new() { ["solutionName"] = solution }));
        await twin.CaseAsync("list_component_layers of a component", () => ToolAsync(admin, "list_component_layers",
            new() { ["componentType"] = 1, ["componentId"] = twin.TableId.ToString("D") }));
        await twin.CaseAsync("list_component_layers with both arguments", () => ToolAsync(admin, "list_component_layers",
            new() { ["solutionName"] = solution, ["componentType"] = 1 }));
        await twin.CaseAsync("list_component_layers with neither argument", () => ToolAsync(admin, "list_component_layers", new()));
        await twin.CaseAsync("list_component_layers, {reader}", () => ToolAsync(readerClient, "list_component_layers", new() { ["solutionName"] = solution }));
        await twin.CaseAsync("export_solution", () => ExportAsync(admin, solution));
        await twin.CaseAsync("export_solution of an unknown solution", () => ExportAsync(admin, "TwinNoSuchSolution"));
        await twin.CaseAsync("export_solution, {reader}", () => ExportAsync(readerClient, solution));
        var configuration = twin.Services.GetRequiredService<IConfiguration>();
        configuration[Xrmd.Mcp.McpLimits.ExportSolutionMaxBytesKey] = "100";
        try
        {
            await twin.CaseAsync("export_solution over a limit of 100 bytes", () => ExportAsync(admin, solution));
        }
        finally
        {
            configuration[Xrmd.Mcp.McpLimits.ExportSolutionMaxBytesKey] = null;
        }

        // ---- the schema resource ----
        await twin.CaseAsync("resource xrmverse://schema", () => ResourceAsync(admin, "xrmverse://schema"));
        var prefix = (string)(await twin.ScalarAsync("SELECT customizationprefix FROM data.publisher WHERE publisherid = @id", SystemSeed.DefaultPublisherId))!;
        await twin.ExecuteSqlAsync("UPDATE data.publisher SET customizationprefix = 'twinpfx' WHERE publisherid = @id", SystemSeed.DefaultPublisherId);
        try
        {
            await twin.CaseAsync("resource xrmverse://schema, a default prefix no table has", () => ResourceAsync(admin, "xrmverse://schema"));
        }
        finally
        {
            await twin.ExecuteSqlAsync("UPDATE data.publisher SET customizationprefix = '" + prefix + "' WHERE publisherid = @id", SystemSeed.DefaultPublisherId);
        }
        await twin.CaseAsync("resource xrmverse://schema?publisher=zz", () => ResourceAsync(admin, "xrmverse://schema?publisher=zz"));
        await twin.CaseAsync("resource xrmverse://schema, {reader}", () => ResourceAsync(readerClient, "xrmverse://schema"));

        AssertTwin("tools.txt", twin.Normalized());
    }

    // ==== Hierarchy_is_todays =======================================================================================================

    /// <summary>
    /// <c>hierarchy.txt</c>: <c>GET</c> and <c>PUT /admin/hierarchy-security</c> with each part alone and all together, an unknown table, a
    /// depth the organization rules refuse (and the exclusions read after it), another caller, and a step on <c>organization</c> Update
    /// that throws at stage 20 and one that throws at stage 40, after the core's Update (the row read after it); with
    /// <c>ContextDumpPlugin</c> steps at stages 20 and 40 of <c>organization</c> Update. Per scenario: the status and body, the core
    /// calls, the dumps, the two <c>organization</c> columns and the excluded tables.
    /// </summary>
    [Fact]
    public async Task Hierarchy_is_todays()
    {
        await using var twin = await Twin.StartAsync(fx, writes: false);
        var other = await twin.CallerAsync("{other}", [(Table, AccessMask.ReadAccess)]);
        await twin.DumpsAsync(("Update", "organization"));

        async Task Put(string title, JsonObject body, Guid? caller = null) =>
            await twin.CaseAsync(title, async () => await twin.AdminApiAsync(HttpMethod.Put, caller ?? fx.AdminObjectId, body) + "\n" + await twin.SettingsAsync());

        await twin.CaseAsync("GET", async () => await twin.AdminApiAsync(HttpMethod.Get, fx.AdminObjectId, null) + "\n" + await twin.SettingsAsync());
        await Put("PUT enabled alone", new JsonObject { ["enabled"] = true });
        await Put("PUT depth alone", new JsonObject { ["depth"] = 5 });
        await Put("PUT excludedTables alone", new JsonObject { ["excludedTables"] = new JsonArray(Table, "ACCOUNT", " contact ") });
        await Put("PUT all three", new JsonObject { ["enabled"] = false, ["depth"] = 7, ["excludedTables"] = new JsonArray("account") });
        await Put("PUT an empty body", new JsonObject());
        await Put("PUT an unknown table", new JsonObject { ["enabled"] = true, ["excludedTables"] = new JsonArray("account", "new_nosuchtable") });
        await Put("PUT a depth the organization rules refuse, with exclusions", new JsonObject
        {
            ["depth"] = 0, ["excludedTables"] = new JsonArray(Table),
        });
        await Put("PUT a depth over the range", new JsonObject { ["enabled"] = true, ["depth"] = 101 });
        await Put("PUT, {other}", new JsonObject { ["enabled"] = true, ["depth"] = 2 }, other);
        await twin.CaseAsync("GET, {other}", async () => await twin.AdminApiAsync(HttpMethod.Get, other, null) + "\n" + await twin.SettingsAsync());
        var thrower = await twin.PluginStepAsync("Xrmd.TestPlugins.ThrowPlugin", "Update", "organization", 20, "invalid:the twin step ran", rank: 2);
        await Put("PUT with a step that throws at stage 20", new JsonObject { ["enabled"] = true, ["depth"] = 9, ["excludedTables"] = new JsonArray(Table) });
        await twin.RemoveStepAsync(thrower);
        var late = await twin.PluginStepAsync("Xrmd.TestPlugins.ThrowPlugin", "Update", "organization", 40, "invalid:the twin step ran late", rank: 2);
        await Put("PUT with a step that throws at stage 40", new JsonObject { ["enabled"] = false, ["depth"] = 11, ["excludedTables"] = new JsonArray("contact") });
        await twin.RemoveStepAsync(late);
        await Put("PUT enabled and depth", new JsonObject { ["enabled"] = true, ["depth"] = 4 });
        AssertTwin("hierarchy.txt", twin.Normalized());
    }

    // ==== the types the tools name ==================================================================================================

    /// <summary>
    /// The table metadata, the metadata and knowledge tools, the resources and the <c>query</c> tool on the model: the members of
    /// <c>TableJson</c>, <c>KnowledgeReader</c> (with its records <c>TableKnowledge</c> and <c>GlossaryTerm</c>), <see cref="Xrmd.Mcp.XrmverseResources"/>,
    /// <see cref="MetadataTools"/>, <see cref="QueryTools"/> and of their nested types (compiler-generated ones and constructor parameters
    /// included), and <c>McpCall.Table</c>, name no type of an SDK namespace, generic arguments included; and their source files use no SDK
    /// namespace and no <c>Xrmd.Metadata.Sdk</c> outside comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Metadata_and_query_tools_name_no_sdk_type()
    {
        var mcp = typeof(MetadataTools).Assembly;
        var found = new List<string>();
        foreach (var name in new[] { "Xrmd.Mcp.TableJson", "Xrmd.Mcp.KnowledgeReader", "Xrmd.Mcp.TableKnowledge", "Xrmd.Mcp.GlossaryTerm" })
            found.AddRange(SdkTypesNamedBy(mcp.GetType(name, throwOnError: true)!));
        found.AddRange(SdkTypesNamedBy(typeof(Xrmd.Mcp.XrmverseResources)));
        found.AddRange(SdkTypesNamedBy(typeof(MetadataTools)));
        found.AddRange(SdkTypesNamedBy(typeof(QueryTools)));
        var table = mcp.GetType("Xrmd.Mcp.McpCall", throwOnError: true)!.GetMethod("Table", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        found.AddRange(new[] { ("McpCall.Table", table.ReturnType) }.Concat(table.GetParameters().Select(p => ($"McpCall.Table({p.Name})", p.ParameterType)))
            .Where(t => IsSdk(t.Item2)).Select(t => $"{t.Item1}: {t.Item2}"));
        foreach (var file in new[] { "TableJson.cs", "KnowledgeReader.cs", "Resources.cs", Path.Combine("Tools", "MetadataTools.cs"), Path.Combine("Tools", "QueryTools.cs") })
        {
            var code = WithoutComments(System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Mcp", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)) found.Add($"{file}: uses an SDK namespace");
            if (MetadataSdk.IsMatch(code)) found.Add($"{file}: uses Xrmd.Metadata.Sdk");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// MCP on the model: every type of the <c>Xrmd.Mcp</c> assembly (nested and compiler-generated types included) names no type of an
    /// SDK namespace in its base type, its fields, properties, constructor parameters, method returns and parameters, generic arguments
    /// included; and no source file of <c>src/Xrmd.Mcp</c> uses an SDK namespace or <c>Xrmd.Metadata.Sdk</c> outside comments and
    /// string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Mcp_names_no_sdk_type()
    {
        var found = new List<string>();
        foreach (var type in typeof(MetadataTools).Assembly.GetTypes().Where(t => !t.IsNested))
        {
            found.AddRange(SdkTypesNamedBy(type));
            if (type.BaseType is { } baseType && IsSdk(baseType)) found.Add($"{type.Name}: base {baseType}");
        }
        var root = Path.Combine(RepositoryRoot(), "src", "Xrmd.Mcp");
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(d => d is "bin" or "obj")))
        {
            var code = WithoutComments(System.IO.File.ReadAllText(path));
            var file = Path.GetRelativePath(root, path);
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)) found.Add($"{file}: uses an SDK namespace");
            if (MetadataSdk.IsMatch(code)) found.Add($"{file}: uses Xrmd.Metadata.Sdk");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The hierarchy security settings on the model: the members of <see cref="Xrmd.Admin.HierarchySecuritySettings"/> and of its
    /// nested types (compiler-generated ones and constructor parameters included) name no type of an SDK namespace, generic arguments
    /// included, and its source file uses no SDK namespace and no <c>Xrmd.Metadata.Sdk</c>; and no source file of <c>src/Xrmd.WebApi</c>
    /// uses an SDK namespace or <c>Xrmd.Metadata.Sdk</c>, outside comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Hierarchy_settings_name_no_sdk_type()
    {
        var found = SdkTypesNamedBy(typeof(Xrmd.Admin.HierarchySecuritySettings));
        var settings = WithoutComments(System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Admin", "HierarchySecuritySettings.cs")));
        if (SdkUsing.IsMatch(settings) || SdkQualifiedName.IsMatch(settings)) found.Add("HierarchySecuritySettings.cs: uses an SDK namespace");
        if (MetadataSdk.IsMatch(settings)) found.Add("HierarchySecuritySettings.cs: uses Xrmd.Metadata.Sdk");
        var root = Path.Combine(RepositoryRoot(), "src", "Xrmd.WebApi");
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(d => d is "bin" or "obj")))
        {
            var code = WithoutComments(System.IO.File.ReadAllText(path));
            var file = Path.GetRelativePath(root, path);
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)) found.Add($"{file}: uses an SDK namespace");
            if (MetadataSdk.IsMatch(code)) found.Add($"{file}: uses Xrmd.Metadata.Sdk");
        }
        found.Should().BeEmpty();
    }

    // The SDK views of the metadata (Xrmd.Metadata.Sdk), by a using or a qualified name.
    private static readonly Regex MetadataSdk = new(@"\bXrmd\.Metadata\.Sdk\b", RegexOptions.CultureInvariant);

    private const string SdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse)";

    // using X; global using X; using A = X...; using static X...; each optionally with global:: (the rule of SdkUsageTests).
    private static readonly Regex SdkUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + SdkNamespace + @"\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // A fully qualified member of an SDK namespace anywhere in the code (the rule of SdkUsageTests).
    private static readonly Regex SdkQualifiedName = new(@"\b" + SdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);

    /// <summary>The members of <paramref name="type"/> and of its nested types (compiler-generated included) that name an SDK type.</summary>
    private static List<string> SdkTypesNamedBy(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = new List<(string Member, Type Type)>();
        void Read(Type t)
        {
            var name = t.Name;
            types.AddRange(t.GetFields(all).Select(f => ($"{name}.{f.Name}", f.FieldType)));
            types.AddRange(t.GetProperties(all).Select(p => ($"{name}.{p.Name}", p.PropertyType)));
            types.AddRange(t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => ($"{name}({p.Name})", p.ParameterType))));
            foreach (var method in t.GetMethods(all))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
            }
            foreach (var nested in t.GetNestedTypes(all)) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];
    }

    private static bool IsSdk(Type t) =>
        (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
        || (t.HasElementType && IsSdk(t.GetElementType()!))
        || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));

    /// <summary>
    /// <paramref name="text"/> with every <c>//</c> (also <c>///</c>) and <c>/* */</c> comment and every string and character literal
    /// blanked out, line breaks kept (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    private static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();

        static void Blank(StringBuilder result, string text, int start, int end)
        {
            result.Append(' ');
            foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
        }
    }

    // ==== tool calls ================================================================================================================

    /// <summary>A tool call: its text (<c>text: …</c>, or <c>isError true: …</c>), or the exception the client raised.</summary>
    private static async Task<string> ToolAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        try
        {
            var result = await client.CallToolAsync(tool, args);
            return (result.IsError == true ? "isError true: " : "text: ") + McpTests.Text(result);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return "exception: " + ClientFault(ex);
        }
    }

    /// <summary>A resource read: its text (with its URI and MIME type), or the JSON-RPC error.</summary>
    private static async Task<string> ResourceAsync(McpClient client, string uri)
    {
        try
        {
            var read = await client.ReadResourceAsync(uri);
            var text = new StringBuilder("contents:");
            foreach (var content in read.Contents)
            {
                text.Append("\n  ").Append(content.GetType().Name).Append(' ').Append(content.Uri).Append(' ').Append(content.MimeType);
                if (content is TextResourceContents t) text.Append("\n  text: ").Append(OneLine(t.Text));
            }
            return text.ToString();
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return "JSON-RPC error: " + ClientFault(ex);
        }
    }

    private static string ClientFault(Exception ex) => ex switch
    {
        McpProtocolException p => p.GetType().Name + "|" + p.ErrorCode + "|" + OneLine(p.Message),
        _ => ex.GetType().Name + "|" + OneLine(ex.Message),
    };

    /// <summary>
    /// <c>export_solution</c>: its text with the base64 file and its size replaced, whether the size is the file's, and each entry of the
    /// file with its text (normalised with the rest of the file; a long text is hashed).
    /// </summary>
    private static async Task<string> ExportAsync(McpClient client, string solution)
    {
        var text = await ToolAsync(client, "export_solution", new() { ["solutionName"] = solution });
        if (!text.StartsWith("text: ", StringComparison.Ordinal)) return Regex.Replace(text, " is [0-9]+ bytes, over ", " is {size} bytes, over ");
        var json = JsonNode.Parse(text["text: ".Length..])!;
        var base64 = json["base64"]!.GetValue<string>();
        var bytes = Convert.FromBase64String(base64);
        var result = new StringBuilder(Regex.Replace(text.Replace(base64, "{base64}", StringComparison.Ordinal), "\"sizeBytes\":[0-9]+", "\"sizeBytes\":{size}"));
        result.Append("\n  sizeBytes is the file's size: ").Append(json["sizeBytes"]!.GetValue<long>() == bytes.LongLength ? "true" : "false");
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            result.Append("\n  entry ").Append(entry.FullName).Append(": ").Append(Twin.Later(await reader.ReadToEndAsync()));
        }
        return result.ToString();
    }

    /// <summary>The <c>pagingCookie</c> of a <c>query</c> answer.</summary>
    private static string? CookieOf(string text) =>
        text.StartsWith("text: ", StringComparison.Ordinal) ? JsonNode.Parse(text["text: ".Length..])!["pagingCookie"]?.GetValue<string>() : null;

    /// <summary>The <c>id</c> of a write's answer.</summary>
    private static Guid IdOf(string text) =>
        text.StartsWith("text: ", StringComparison.Ordinal) ? Guid.Parse(JsonNode.Parse(text["text: ".Length..])!["id"]!.GetValue<string>()) : Guid.Empty;

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    // ==== the twin files ============================================================================================================

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/mcp-admin-twin/{name}</c>: a missing file is written once and the test fails;
    /// an existing file is never rewritten.
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!System.IO.File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {name} written, review and commit");
        }

        // Compare as text first: a difference is readable; then the bytes.
        var because = $"tests/fixtures/{TwinDirectory}/{name} is a twin pin and never changes";
        text.Should().Be(Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(path)), because);
        actual.Should().Equal(System.IO.File.ReadAllBytes(path), because);
    }

    /// <summary>
    /// An <see cref="IPipelineCore"/> in front of a <see cref="CoreCallRecorder"/>: in the block the recorder adds for a call, a parameter the
    /// recorder writes by its type name alone (a column selection, a query) is written with its public members.
    /// </summary>
    internal sealed class ParametersShown(IPipelineCore recorder, List<string> calls) : IPipelineCore
    {
        public Task<Xrmd.Model.Messages.Response> ExecuteCoreAsync(Xrmd.Model.Messages.Request request, CoreCall call, CancellationToken ct)
        {
            int index;
            lock (calls) index = calls.Count;
            // The recorder adds its block before it awaits anything: it is the block at index.
            var task = recorder.ExecuteCoreAsync(request, call, ct);
            Show(index, request);
            return task;
        }

        public Task<Xrmd.Model.Messages.Response> ExecuteNonPipelineAsync(Xrmd.Model.Messages.Request request, Caller caller, DataSession session,
            CancellationToken ct)
        {
            int index;
            lock (calls) index = calls.Count;
            var task = recorder.ExecuteNonPipelineAsync(request, caller, session, ct);
            Show(index, request);
            return task;
        }

        private void Show(int index, Xrmd.Model.Messages.Request request)
        {
            lock (calls)
            {
                if (index >= calls.Count) return;
                foreach (var (name, value) in request.Parameters)
                    if (value is not null && CoreCallRecorder.Value(value) == value.GetType().Name + " " + value.GetType().FullName)
                        calls[index] = calls[index].Replace("\n  " + name + ": " + value.GetType().Name + " " + value.GetType().FullName,
                            "\n  " + name + ": " + Members(value, 0), StringComparison.Ordinal);
            }
        }

        /// <summary>A value with its public members (by name), nested values the same way, lists by element.</summary>
        internal static string Members(object? value, int depth)
        {
            if (value is null) return "null";
            var type = value.GetType();
            if (depth > 4 || value is string || type.IsPrimitive || type.IsEnum || value is Guid or decimal or DateTime) return CoreCallRecorder.Value(value);
            if (value is IEnumerable list) return "[" + string.Join(", ", list.Cast<object?>().Select(v => Members(v, depth + 1))) + "]";
            if (CoreCallRecorder.Value(value) != type.Name + " " + type.FullName) return CoreCallRecorder.Value(value);
            return type.Name + " {" + string.Join(", ", type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => p.Name + ": " + Members(p.GetValue(value), depth + 1))) + "}";
        }

        public bool IsCoreMessage(string messageName) => recorder.IsCoreMessage(messageName);

        public IReadOnlyCollection<string> WrittenEntities(Xrmd.Model.Messages.Request request) => recorder.WrittenEntities(request);

        public bool IsNonPipelineMessage(string messageName) => recorder.IsNonPipelineMessage(messageName);

        public Task<bool> LockExistsAsync(RecordReference target, DataSession session, CancellationToken ct) => recorder.LockExistsAsync(target, session, ct);

        public Task<Record?> RetrieveImageAsync(RecordReference target, string[]? attributes, DataSession session, CancellationToken ct) =>
            recorder.RetrieveImageAsync(target, attributes, session, ct);

        public Task<Caller> ResolveUserAsync(Guid systemUserId, DataSession session, CancellationToken ct) => recorder.ResolveUserAsync(systemUserId, session, ct);

        public Task<Guid> SystemUserIdAsync(DataSession session, CancellationToken ct) => recorder.SystemUserIdAsync(session, ct);

        public Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct) => recorder.OrganizationAsync(session, ct);

        public Task<int> PluginTraceLogSettingAsync(DataSession session, CancellationToken ct) => recorder.PluginTraceLogSettingAsync(session, ct);
    }

    // ==== one twin file =============================================================================================================

    /// <summary>
    /// The organization of one test: a host of its own (its own database) whose <see cref="IPipelineCore"/> is a <see cref="CoreCallRecorder"/>
    /// of the host's core, the pin's own tables and rows, the callers, the <c>ContextDumpPlugin</c> steps, auditing (set back on dispose),
    /// the hierarchy settings (set back on dispose), the recorded calls and the text of the twin file.
    /// </summary>
    private sealed class Twin : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("([0-9]{4})-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex FormattedDatePattern = new("\\b[0-9]{1,2}/[0-9]{1,2}/(20[2-9][0-9])( [0-9]{1,2}:[0-9]{2}( [AP]M)?)?");
        private static readonly Regex VersionPattern = new("(versionnumber: Int64 |\"versionnumber\":|W/\\\\?\")[0-9]+");
        private static readonly Regex TokenPattern = new("@obj[0-9a-f]{8}-[0-9]+");
        private static readonly Regex PrivilegePattern = new("\\bprv[A-Za-z0-9_]+");
        private static readonly Regex Pending = new("\u0001([^\u0002]*)\u0002");

        private readonly StringBuilder _file = new();
        private readonly List<string> _calls;
        private readonly List<(Guid Id, string Name)> _known = [];
        private readonly HashSet<Guid> _audits = [];
        private readonly List<AsyncServiceScope> _scopes = [];
        private readonly Dictionary<string, Guid> _types = [];
        private readonly List<Guid> _steps = [];
        private readonly List<(string Table, bool On)> _auditBefore = [];
        private bool? _organizationAudit;
        private JsonObject? _settingsBefore;
        private Guid _assembly;

        private Twin(WebApplicationFactory<Program> app, List<string> calls, XrmdFixture fx)
        {
            App = app;
            _calls = calls;
            Fx = fx;
        }

        public WebApplicationFactory<Program> App { get; }

        public XrmdFixture Fx { get; }

        public IServiceProvider Services => App.Services;

        public string ConnectionString => Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;

        public IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        public SecurityCache Cache => Services.GetRequiredService<SecurityCache>();

        /// <summary>The entity set of <see cref="Table"/>.</summary>
        public string Set => Store.GetTable(Table)!.EntitySetName!;

        /// <summary>The <c>MetadataId</c> of <see cref="Table"/>.</summary>
        public Guid TableId => Store.GetTable(Table)!.MetadataId!.Value;

        /// <summary>The administrator's organization service on a scope of the host (its executor runs on the recorded core).</summary>
        public OrganizationService Admin => Service(Fx.AdminObjectId);

        /// <summary>
        /// The host, the pin's tables, the administrator's ids named, and, with <paramref name="writes"/>, auditing of the organization and of
        /// <see cref="Table"/> on and of <c>account</c> off (set back on dispose) and the hierarchy settings kept to be set back.
        /// </summary>
        public static async Task<Twin> StartAsync(XrmdFixture fx, bool writes)
        {
            var calls = new List<string>();
            var app = fx.WithOwnDatabase(b => b.ConfigureTestServices(s =>
                s.AddScoped<IPipelineCore>(sp => new ParametersShown(new CoreCallRecorder(sp.GetRequiredService<CoreOperations>(), calls), calls))));
            _ = app.Server;
            var twin = new Twin(app, calls, fx);
            var sp = app.Services;
            await sp.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
            await TestEntities.EnsurePipeAsync(twin.Store);
            var caller = await TestServices.CallerAsync(sp, fx.AdminObjectId);
            twin.Name(caller.UserId, "{user}");
            twin.Name(caller.BusinessUnitId, "{businessunit}");
            twin.Name((Guid)(await twin.ScalarAsync("SELECT organizationid FROM data.organization"))!, "{organization}");
            twin.Name(fx.AdminObjectId, "{useraad}");
            twin.Name(SystemSeed.DefaultPublisherId, "{defaultpublisher}");
            await using (var conn = await TestProvider.OpenAsync(twin.ConnectionString))
            await using (var scope = sp.CreateAsyncScope())
                twin.Name(await scope.ServiceProvider.GetRequiredService<CoreOperations>().SystemUserIdAsync(new DataSession(conn, null), default), "{system}");
            twin._assembly = await PluginTestHelper.EnsureAssemblyAsync(twin.Admin, PluginTestHelper.TestPluginBytes);
            await twin.TablesAsync();
            twin._settingsBefore = JsonNode.Parse((await twin.AdminApiAsync(HttpMethod.Get, fx.AdminObjectId, null)).Split("\n  body: ")[1])!.AsObject();
            lock (calls) calls.Clear();
            return twin;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var step in _steps) await Admin.DeleteAsync("sdkmessageprocessingstep", step);
                if (_organizationAudit is { } organization) await SetAuditAsync(organization, _auditBefore);
                if (_settingsBefore is not null) await AdminApiAsync(HttpMethod.Put, Fx.AdminObjectId, _settingsBefore);
            }
            finally
            {
                foreach (var scope in _scopes) await scope.DisposeAsync();
                await App.DisposeAsync();
            }
        }

        /// <summary>Names <paramref name="id"/> <paramref name="name"/> in the file (an id named once keeps its first name).</summary>
        public void Name(Guid id, string name) => _known.Add((id, name));

        /// <summary>The id named <paramref name="name"/>.</summary>
        public Guid Known(string name) => _known.First(k => k.Name == name).Id;

        /// <summary>
        /// An organization service of <paramref name="objectId"/> on a new scope of the host, so that its executor runs on the recorded core
        /// (the scope lives until the twin is disposed).
        /// </summary>
        public OrganizationService Service(Guid objectId)
        {
            GitCallerScope.BeginRequest();
            var scope = Services.CreateAsyncScope();
            _scopes.Add(scope);
            var sp = scope.ServiceProvider;
            var callers = new CallerResolver(sp.GetRequiredService<IDbConnectionFactory>(), new TestServices.StubUser(objectId),
                sp.GetRequiredService<SecurityCache>());
            return ActivatorUtilities.CreateInstance<OrganizationService>(sp, callers);
        }

        public Task<McpClient> McpAsync(Guid objectId) => McpTests.ConnectAsync(App, Fx.BaseUrl, objectId);

        public async Task ExecuteSqlAsync(string sql, Guid parameter)
        {
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn, sql);
            cmd.Parameters.AddWithValue("@id", parameter);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<object?> ScalarAsync(string sql, Guid? parameter = null)
        {
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn, sql);
            if (parameter is { } id) cmd.Parameters.AddWithValue("@id", id);
            var value = await cmd.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }

        // ---- arrangements --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// <see cref="Table"/>: user-owned, with a description, through the metadata messages: a text primary name (required), a memo with a
        /// description, a whole number with only a localized label, a decimal with no label, a float, a currency, two options, a date and
        /// time, a date only, a choice, a multi-select choice, a secured text, a lookup to <c>account</c> and a customer column; and
        /// <see cref="Plain"/>: organization-owned, with no label, through the store.
        /// </summary>
        private async Task TablesAsync()
        {
            var admin = Admin;
            var entity = TestHelpers.Entity(Table, "new_McpTwin", "MCP twin");
            entity.Description = new Label("The table of the MCP twin pins", 1033);
            await admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = entity,
                PrimaryAttribute = new StringAttributeMetadata
                {
                    LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.ApplicationRequired),
                },
            });
            Task Column(AttributeMetadata column) => admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Table, Attribute = column });
            await Column(new MemoAttributeMetadata
            {
                LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 2000, DisplayName = TestHelpers.Label("Memo"),
                Description = TestHelpers.Label("A long text"),
            });
            var onlyLocalized = new Label();
            onlyLocalized.LocalizedLabels.Add(new LocalizedLabel("Count (localized only)", 1033));
            await Column(new IntegerAttributeMetadata { LogicalName = "new_count", SchemaName = "new_Count", DisplayName = onlyLocalized });
            await Column(new DecimalAttributeMetadata { LogicalName = "new_amount", SchemaName = "new_Amount", Precision = 2 });
            await Column(new DoubleAttributeMetadata { LogicalName = "new_ratio", SchemaName = "new_Ratio", Precision = 2, DisplayName = TestHelpers.Label("Ratio") });
            await Column(new MoneyAttributeMetadata { LogicalName = "new_price", SchemaName = "new_Price", PrecisionSource = 2, DisplayName = TestHelpers.Label("Price") });
            await Column(new BooleanAttributeMetadata
            {
                LogicalName = "new_flag", SchemaName = "new_Flag", DisplayName = TestHelpers.Label("Flag"),
                OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(TestHelpers.Label("Yes"), 1), new OptionMetadata(TestHelpers.Label("No"), 0)),
            });
            await Column(new DateTimeAttributeMetadata
            {
                LogicalName = "new_due", SchemaName = "new_Due", DisplayName = TestHelpers.Label("Due"), Format = DateTimeFormat.DateAndTime,
                DateTimeBehavior = DateTimeBehavior.UserLocal,
            });
            await Column(new DateTimeAttributeMetadata
            {
                LogicalName = "new_day", SchemaName = "new_Day", DisplayName = TestHelpers.Label("Day"), Format = DateTimeFormat.DateOnly,
                DateTimeBehavior = DateTimeBehavior.DateOnly,
            });
            await Column(new PicklistAttributeMetadata
            {
                LogicalName = "new_kind", SchemaName = "new_Kind", DisplayName = TestHelpers.Label("Kind"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("One"), 1), new OptionMetadata(TestHelpers.Label("Two"), 2),
                    new OptionMetadata(TestHelpers.Label("Three"), 3)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
            });
            await Column(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_tags", SchemaName = "new_Tags", DisplayName = TestHelpers.Label("Tags"),
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("Red"), 1), new OptionMetadata(TestHelpers.Label("Green"), 2),
                    new OptionMetadata(TestHelpers.Label("Blue"), 3)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
            });
            await Column(new StringAttributeMetadata
            {
                LogicalName = "new_secret", SchemaName = "new_Secret", MaxLength = 50, DisplayName = TestHelpers.Label("Secret"), IsSecured = true,
            });
            await admin.ExecuteAsync(new CreateOneToManyRequest
            {
                OneToManyRelationship = new OneToManyRelationshipMetadata
                {
                    SchemaName = "new_account_new_mcptwin", ReferencedEntity = "account", ReferencingEntity = Table,
                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                },
                Lookup = new LookupAttributeMetadata { LogicalName = "new_accountid", SchemaName = "new_accountid", DisplayName = TestHelpers.Label("Account") },
            });
            await admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
            {
                Lookup = new LookupAttributeMetadata
                {
                    LogicalName = "new_customerid", SchemaName = "new_customerid", DisplayName = TestHelpers.Label("Customer"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                },
                OneToManyRelationships =
                [
                    new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_mcptwin_customer_account", ReferencingEntity = Table, ReferencedEntity = "account",
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_mcptwin_customer_contact", ReferencingEntity = Table, ReferencedEntity = "contact",
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                ],
            });

            var plain = new EntityMetadata { LogicalName = Plain, SchemaName = "new_McpTwinPlain", OwnershipType = OwnershipTypes.OrganizationOwned };
            plain.SetAttributes([new IntegerAttributeMetadata { LogicalName = "new_number", SchemaName = "new_Number" }]);
            await Store.CreateEntityAsync(plain, new StringAttributeMetadata { LogicalName = "new_title", SchemaName = "new_Title", MaxLength = 40 });
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        private int _ordered;

        /// <summary>
        /// The next fixed id of a row the arrangement creates. Ids grow with the order of creation, and they sort the same way on SQL Server
        /// and PostgreSQL, so a read without an order returns the rows in one order on both providers.
        /// </summary>
        private Guid NextId() => new($"7a1e5eed-0000-4000-8000-{++_ordered:x12}");

        /// <summary>
        /// The knowledge of <see cref="Table"/>: two sources that contain it (the second also <c>account</c>), synonyms of two of its columns
        /// (one repeated in another case), and glossary terms, one of them in both sources.
        /// </summary>
        public async Task KnowledgeAsync()
        {
            var admin = Admin;
            async Task<Guid> Source(string name) => await admin.CreateAsync(new Entity(KnowledgeSchema.Source, NextId()) { [KnowledgeSchema.Name] = name });
            async Task<Guid> SourceEntity(Guid source, string table) => await admin.CreateAsync(new Entity(KnowledgeSchema.SourceEntity, NextId())
            {
                [KnowledgeSchema.Name] = table, [KnowledgeSchema.SourceLookup] = new EntityReference(KnowledgeSchema.Source, source),
                [KnowledgeSchema.EntityLogicalName] = table,
            });
            async Task Synonyms(Guid sourceEntity, string column, string text) => await admin.CreateAsync(new Entity(KnowledgeSchema.Synonyms, NextId())
            {
                [KnowledgeSchema.SkillEntity] = new EntityReference(KnowledgeSchema.SourceEntity, sourceEntity),
                [KnowledgeSchema.ColumnLogicalName] = column, [KnowledgeSchema.SynonymsText] = text,
            });
            async Task Term(Guid source, string term, string? description) => await admin.CreateAsync(new Entity(KnowledgeSchema.GlossaryTerm, NextId())
            {
                [KnowledgeSchema.Skill] = new EntityReference(KnowledgeSchema.Source, source), [KnowledgeSchema.Term] = term,
                [KnowledgeSchema.Description] = description,
            });
            var one = await Source("Twin source one");
            var two = await Source("Twin source two");
            var oneTable = await SourceEntity(one, Table);
            var twoTable = await SourceEntity(two, Table);
            await SourceEntity(two, "account");
            await Synonyms(oneTable, "new_name", "label, title");
            await Synonyms(twoTable, "new_name", "Title; heading");
            await Synonyms(oneTable, "new_count", "number;; quantity ");
            await Term(one, "Widget", "A thing the twin sells");
            await Term(two, "Widget", "A thing the twin sells");
            await Term(one, "gadget", null);
            await Term(two, "Account term", "Only in the second source");
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        /// <summary>An account, a contact and three rows of <see cref="Table"/>: one with a value of each kind, one with a name only, one more.</summary>
        public async Task RowsAsync()
        {
            var admin = Admin;
            var account = await admin.CreateAsync(new Entity("account", NextId()) { ["name"] = "Twin account" });
            Name(account, "{account}");
            var contact = await admin.CreateAsync(new Entity("contact", NextId()) { ["lastname"] = "Twin contact" });
            Name(contact, "{contact}");
            var a = await admin.CreateAsync(new Entity(Table, NextId())
            {
                ["new_name"] = "Twin A", ["new_memo"] = "memo of A", ["new_count"] = 3, ["new_amount"] = 12.5m, ["new_ratio"] = 0.75,
                ["new_price"] = new Money(20.25m), ["new_flag"] = true, ["new_due"] = FixedDate, ["new_day"] = FixedDate.Date,
                ["new_kind"] = new OptionSetValue(2), ["new_tags"] = new OptionSetValueCollection([new OptionSetValue(1), new OptionSetValue(3)]),
                ["new_secret"] = "secret of A", ["new_accountid"] = new EntityReference("account", account),
                ["new_customerid"] = new EntityReference("contact", contact),
            });
            Name(a, "{rowA}");
            var b = await admin.CreateAsync(new Entity(Table, NextId()) { ["new_name"] = "Twin B" });
            Name(b, "{rowB}");
            var c = await admin.CreateAsync(new Entity(Table, NextId())
            {
                ["new_name"] = "Twin C", ["new_count"] = 1, ["new_kind"] = new OptionSetValue(1), ["new_flag"] = false,
                ["new_accountid"] = new EntityReference("account", account), ["new_customerid"] = new EntityReference("account", account),
            });
            Name(c, "{rowC}");
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        /// <summary>Custom APIs of each binding and kind, one with a plug-in type, with request parameters and response properties.</summary>
        public async Task CustomApisAsync()
        {
            var ids = await CustomApiTestSolution.CreateAsync(Admin,
                new TestApi("xt_TwinEcho", AllowedStepType: 2, PluginTypeName: "Xrmd.TestPlugins.EchoActionPlugin",
                    Requests: [("Text", 10, false, null), ("Count", 7, true, null), ("Ref", 5, false, "account")], Responses: [("Echoed", 10), ("Total", 8)]),
                new TestApi("xt_TwinBound", BindingType: 1, BoundEntity: "account", IsFunction: true, Requests: [("Flag", 0, true, null)]),
                new TestApi("xt_TwinCollection", BindingType: 2, BoundEntity: "account", IsPrivate: true, Responses: [("Rows", 4)]));
            for (var i = 0; i < ids.Count; i++) Name(ids[i], "{api" + (i + 1).ToString(CultureInfo.InvariantCulture) + "}");
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        /// <summary>Three plug-in traces and four jobs written with SQL, dated after every row the host writes.</summary>
        public async Task TracesAndJobsAsync()
        {
            var traces = new[] { ("Twin.Plugins.First", 1), ("Twin.Plugins.Second", 2), ("Twin.Plugins.Second", 3) };
            foreach (var (type, day) in traces)
            {
                var id = Guid.NewGuid();
                await TestSql.ExecAsync(ConnectionString, """
                    INSERT INTO data.plugintracelog (plugintracelogid, typename, messageblock, messagename, primaryentity, mode, operationtype, depth,
                        createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @type, @block, 'Create', 'account', 0, 1, 1, @on, @on, 0, 1)
                    """, ("@id", id), ("@type", type), ("@block", "trace of " + type + " " + day.ToString(CultureInfo.InvariantCulture)),
                    ("@on", new DateTime(2101, 1, day, 0, 0, 0, DateTimeKind.Utc)));
                Name(id, "{trace" + day.ToString(CultureInfo.InvariantCulture) + "}");
            }
            var jobs = new[] { ("Twin job one", 30, 1), ("Twin job two", 31, 2), ("Twin job three", 30, 3), ("Twin job four", 0, 4) };
            foreach (var (name, status, day) in jobs)
            {
                var id = Guid.NewGuid();
                await TestSql.ExecAsync(ConnectionString, """
                    INSERT INTO data.asyncoperation (asyncoperationid, name, operationtype, statecode, statuscode, createdon, modifiedon)
                    VALUES (@id, @name, 10, @state, @status, @on, @on)
                    """, ("@id", id), ("@name", name), ("@state", status == 0 ? 0 : 3), ("@status", status),
                    ("@on", new DateTime(2101, 2, day, 0, 0, 0, DateTimeKind.Utc)));
                Name(id, "{job" + day.ToString(CultureInfo.InvariantCulture) + "}");
            }
        }

        /// <summary>The solution <c>TwinSolution</c> holding <see cref="Table"/>, and <c>TwinSolution_Upgrade</c>; returns the first name.</summary>
        public async Task<string> SolutionsAsync()
        {
            var admin = Admin;
            foreach (var name in new[] { "TwinSolution", "TwinSolution_Upgrade" })
            {
                var id = await admin.CreateAsync(new Entity("solution")
                {
                    ["uniquename"] = name, ["friendlyname"] = name.Replace('_', ' '), ["version"] = "1.0.0.0", ["description"] = "A twin solution",
                    ["publisherid"] = new EntityReference("publisher", SystemSeed.DefaultPublisherId),
                });
                Name(id, "{" + name + "}");
            }
            await admin.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.AddSolutionComponentRequest
            {
                ComponentType = 1, ComponentId = TableId, SolutionUniqueName = "TwinSolution", AddRequiredComponents = false,
            });
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
            return "TwinSolution";
        }

        /// <summary>
        /// A user with a role of <paramref name="rights"/> on the tables (organization-wide) and the right to create the dumps of its steps;
        /// its id and object id named <paramref name="label"/>. Returns the object id.
        /// </summary>
        public async Task<Guid> CallerAsync(string label, (string Table, AccessMask Right)[] rights)
        {
            var objectId = Guid.NewGuid();
            var user = await SecurityTestHelper.CreateUserAsync(ConnectionString, Cache, await SecurityTestHelper.RootBusinessUnitAsync(ConnectionString), objectId);
            var privileges = rights.Append((DumpLog, AccessMask.CreateAccess))
                .Select(r => (PrivilegeNames.For(r.Item2, Store.GetTable(r.Item1)!), DepthMask.Global)).ToArray();
            var role = await SecurityTestHelper.CreateRoleAsync(ConnectionString, Cache, "twin role " + label.Trim('{', '}'), privileges);
            await SecurityTestHelper.AssignRoleAsync(ConnectionString, Cache, user, role);
            Name(user, label);
            Name(objectId, label.TrimEnd('}') + "aad}");
            Name(role, label.TrimEnd('}') + "role}");
            return objectId;
        }

        /// <summary>Runs <paramref name="body"/> with the column <c>entitylogicalname</c> of the knowledge source tables secured, then not.</summary>
        public async Task SecuredKnowledgeColumnAsync(Func<Task> body)
        {
            InMemoryMetadata.ChangeColumn(Store, KnowledgeSchema.SourceEntity, KnowledgeSchema.EntityLogicalName, c => c.IsSecured = true);
            Cache.Invalidate();
            try
            {
                await body();
            }
            finally
            {
                InMemoryMetadata.ChangeColumn(Store, KnowledgeSchema.SourceEntity, KnowledgeSchema.EntityLogicalName, c => c.IsSecured = false);
                Cache.Invalidate();
            }
        }

        /// <summary>Auditing on for the organization and <see cref="Table"/>, off for <c>account</c> (set back on dispose).</summary>
        public async Task AuditOnAsync()
        {
            _organizationAudit = Convert.ToBoolean(await ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);
            foreach (var table in new[] { Table, "account" }) _auditBefore.Add((table, Store.GetTable(table)?.IsAuditEnabled?.Value ?? false));
            _file.Append("auditing: ").Append(await SetAuditAsync(true, [(Table, true), ("account", false)])).Append('\n');
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
        }

        /// <summary>Sets the audit flags; returns what each table reads back.</summary>
        private async Task<string> SetAuditAsync(bool organization, IEnumerable<(string Table, bool On)> tables)
        {
            var id = (Guid)(await ScalarAsync("SELECT organizationid FROM data.organization"))!;
            await Admin.UpdateAsync(new Entity("organization", id) { ["isauditenabled"] = organization });
            var text = new StringBuilder("organization ").Append(organization ? "on" : "off");
            foreach (var (table, on) in tables)
            {
                await Admin.ExecuteAsync(new UpdateEntityRequest
                {
                    Entity = new EntityMetadata { LogicalName = table, IsAuditEnabled = new BooleanManagedProperty(on) },
                });
                text.Append(", ").Append(table).Append(' ').Append(Store.GetTable(table)?.IsAuditEnabled?.Value ?? false ? "on" : "off");
            }
            return text.ToString();
        }

        /// <summary><c>ContextDumpPlugin</c> steps at stages 20 and 40 of each message on each table, dumping into <c>pb_pipe2log</c>.</summary>
        public async Task DumpsAsync(params (string Message, string? Table)[] steps)
        {
            foreach (var (message, table) in steps)
                foreach (var stage in new[] { 20, 40 })
                    await PluginStepAsync("Xrmd.TestPlugins.ContextDumpPlugin", message, table, stage, DumpConfig);
        }

        /// <summary>A synchronous step of the test plug-in <paramref name="type"/> (registered by the administrator), removed on dispose.</summary>
        public async Task<Guid> PluginStepAsync(string type, string message, string? table, int stage, string config, int rank = 1)
        {
            if (!_types.TryGetValue(type, out var typeId))
                _types[type] = typeId = await PluginTestHelper.RegisterTypeAsync(Admin, _assembly, type);
            var id = await PluginTestHelper.RegisterStepAsync(Admin, typeId, message, table, stage, mode: 0, rank: rank, config: config);
            _steps.Add(id);
            lock (_calls) _calls.Clear();
            return id;
        }

        /// <summary>Removes a step of <see cref="PluginStepAsync"/>.</summary>
        public async Task RemoveStepAsync(Guid step)
        {
            await Admin.DeleteAsync("sdkmessageprocessingstep", step);
            _steps.Remove(step);
            lock (_calls) _calls.Clear();
        }

        /// <summary>An Admin API request on <c>/admin/hierarchy-security</c>: the status and the body of the answer.</summary>
        public async Task<string> AdminApiAsync(HttpMethod method, Guid objectId, JsonObject? body)
        {
            using var client = App.CreateClient();
            using var request = new HttpRequestMessage(method, "/admin/hierarchy-security");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(objectId, Fx.BaseUrl));
            using var response = await client.SendAsync(request);
            return "status " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + "\n  body: " + OneLine(await response.Content.ReadAsStringAsync());
        }

        /// <summary>The two <c>organization</c> columns of hierarchy security and the excluded tables, read with SQL.</summary>
        public async Task<string> SettingsAsync()
        {
            var text = new StringBuilder("stored:");
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using (var cmd = TestSql.Command(conn, "SELECT ishierarchicalsecuritymodelenabled, maxdepthforhierarchicalsecuritymodel FROM data.organization"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                    text.Append("\n  organization ishierarchicalsecuritymodelenabled ").Append(rd.IsDBNull(0) ? "null" : Convert.ToBoolean(rd.GetValue(0), CultureInfo.InvariantCulture) ? "true" : "false")
                        .Append(", maxdepthforhierarchicalsecuritymodel ").Append(rd.IsDBNull(1) ? "null" : Convert.ToString(rd.GetValue(1), CultureInfo.InvariantCulture));
            var excluded = new List<string>();
            await using (var cmd = TestSql.Command(conn, "SELECT entity_logical_name FROM meta.hierarchy_security_exclusion"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync()) excluded.Add(rd.GetString(0));
            text.Append("\n  excluded [").Append(string.Join(", ", excluded.Order(StringComparer.Ordinal))).Append(']');
            return text.ToString();
        }

        // ---- scenarios -----------------------------------------------------------------------------------------------------------

        /// <summary>A scenario whose answer alone is written (no calls, no dumps).</summary>
        public async Task TextCaseAsync(string title, Func<Task<string>> call)
        {
            var answer = await call();
            _file.Append("=== ").Append(title).Append(" ===\n").Append(answer).Append('\n');
            lock (_calls) _calls.Clear();
        }

        /// <summary>
        /// One scenario: its core calls (but the dumps' own writes), the dumps of its plug-in steps in the order they ran, its answer, then the
        /// rows of <paramref name="rows"/> (read after the call) with their new audit rows.
        /// </summary>
        public async Task CaseAsync(string title, Func<Task<string>> call, Func<IEnumerable<(string Table, Guid Id)>>? rows = null)
        {
            await TakeDumpsAsync();
            lock (_calls) _calls.Clear();
            var answer = await call();
            List<string> calls;
            lock (_calls)
            {
                calls = [.. _calls.Where(c => !string.Join("\n", c.Split('\n').Take(2)).Contains(DumpLog, StringComparison.Ordinal))];
                _calls.Clear();
            }
            var dumps = await TakeDumpsAsync();

            _file.Append("=== ").Append(title).Append(" ===\n");
            if (calls.Count > 0)
            {
                _file.Append("calls:\n");
                foreach (var c in calls)
                    foreach (var line in c.Split('\n'))
                        _file.Append("  ").Append(line).Append('\n');
            }
            foreach (var (name, data) in dumps) _file.Append("--- dump ").Append(name).Append(" ---\n").Append(data).Append('\n');
            _file.Append(answer).Append('\n');
            foreach (var (table, id) in rows?.Invoke() ?? [])
            {
                _file.Append(await RowTextAsync(table, id));
                await AuditAsync(id);
            }
            lock (_calls) _calls.Clear();
        }

        /// <summary>The dumps written since the last call, in the order they were written (their <c>Seq</c>), removed.</summary>
        private async Task<List<(string Name, string Data)>> TakeDumpsAsync()
        {
            var rows = new List<(string Name, string Data, int Seq)>();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using (var cmd = TestSql.Command(conn, $"SELECT pb_name, pb_data FROM data.{DumpLog}"))
            await using (var rd = await cmd.ExecuteReaderAsync())
                while (await rd.ReadAsync())
                {
                    var data = (rd.IsDBNull(1) ? "" : rd.GetString(1)).Replace("\r\n", "\n");
                    var eol = data.IndexOf('\n');
                    rows.Add((rd.GetString(0), data[(eol + 1)..], int.Parse(data[..eol].Replace("Seq: ", ""), CultureInfo.InvariantCulture)));
                }
            await using (var cmd = TestSql.Command(conn, $"DELETE FROM data.{DumpLog}")) await cmd.ExecuteNonQueryAsync();
            return [.. rows.OrderBy(r => r.Seq).Select(r => (r.Name, r.Data))];
        }

        /// <summary>The row read back with the core's <c>RetrieveImageAsync</c> (not recorded), its columns by name.</summary>
        private async Task<string> RowTextAsync(string table, Guid id)
        {
            await using var scope = Services.CreateAsyncScope();
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            var record = await scope.ServiceProvider.GetRequiredService<CoreOperations>()
                .RetrieveImageAsync(new RecordReference { LogicalName = table, Id = id }, null, new DataSession(conn, null), default);
            var text = new StringBuilder("row ").Append(table).Append(' ').Append(id.ToString("D"));
            if (record is null) return text.Append(": none\n").ToString();
            text.Append(":\n");
            foreach (var (name, value) in record.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
                text.Append("  ").Append(name).Append(": ").Append(CoreCallRecorder.Value(value)).Append('\n');
            return text.ToString();
        }

        /// <summary><paramref name="text"/> with every id masked and every date masked: a key that orders rows the same way on every run.</summary>
        private static string Mask(string text) => DatePattern.Replace(GuidPattern.Replace(text, "?"), "{date}");

        /// <summary>
        /// The audit rows on <paramref name="id"/> not shown yet, ordered by action, operation and their change data with ids and dates
        /// masked: action, operation, table, users, the changed columns and the change data.
        /// </summary>
        private async Task AuditAsync(Guid id)
        {
            await using var conn = await TestProvider.OpenAsync(ConnectionString);
            await using var cmd = TestSql.Command(conn,
                "SELECT auditid, action, operation, objecttypecode, userid, callinguserid, createdon, attributemask, changedata FROM data.audit " +
                "WHERE objectid = @id");
            cmd.Parameters.AddWithValue("@id", id);
            await using var rd = await cmd.ExecuteReaderAsync();
            string Int(int i) => rd.IsDBNull(i) ? "null" : Convert.ToInt32(rd.GetValue(i), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            string Text(int i) => rd.IsDBNull(i) ? "null" : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!;
            var rows = new List<(string Key, string Text)>();
            while (await rd.ReadAsync())
            {
                if (!_audits.Add(rd.GetGuid(0))) continue;
                var text = new StringBuilder()
                    .Append("  action ").Append(Int(1)).Append(" operation ").Append(Int(2)).Append(" objecttypecode ").Append(Text(3))
                    .Append(" userid ").Append(Text(4)).Append(" callinguserid ").Append(Text(5)).Append(" createdon ")
                    .Append(rd.IsDBNull(6) ? "null" : "{date}").Append('\n')
                    .Append("    attributemask: ").Append(Text(7)).Append('\n')
                    .Append("    changedata: ").Append(rd.IsDBNull(8) ? "null" : OneLine(rd.GetString(8))).Append('\n').ToString();
                rows.Add((Int(1).PadLeft(4) + Int(2).PadLeft(4) + Mask(Text(7)) + Mask(text), text));
            }
            if (rows.Count == 0) return;
            if (rows.GroupBy(r => r.Key, StringComparer.Ordinal).Any(g => g.Select(r => r.Text).Distinct().Count() > 1))
                throw new Xunit.Sdk.XunitException("Two audit rows share an order key, so their order would be the database's.");
            _file.Append("audit on ").Append(id.ToString("D")).Append(":\n");
            foreach (var row in rows.OrderBy(r => r.Key, StringComparer.Ordinal)) _file.Append(row.Text);
        }

        /// <summary>A long text, hashed by <see cref="Normalized"/> once its ids and dates are normalised.</summary>
        public static string Later(string text) => "\u0001" + text.Replace("\u0001", "").Replace("\u0002", "") + "\u0002";

        /// <summary>
        /// The file with the known ids named, the others numbered <c>{id1}</c>... and identity tokens numbered <c>@1</c>... in first-seen order,
        /// dates from 2020 to 2099 masked (the fixed dates the scenarios write are kept), versions masked, privilege names masked, long texts
        /// hashed.
        /// </summary>
        public string Normalized()
        {
            var ids = new Dictionary<Guid, string>();
            foreach (var (id, name) in _known) ids.TryAdd(id, name);
            var numbered = 0;
            var tokens = new Dictionary<string, string>();
            var text = TokenPattern.Replace(_file.ToString(), m =>
            {
                if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
                return n;
            });
            text = GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                if (id == Guid.Empty) return "{empty}";
                if (!ids.TryGetValue(id, out var n)) ids[id] = n = "{id" + (++numbered).ToString(CultureInfo.InvariantCulture) + "}";
                return n;
            });
            text = DatePattern.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 2020 and < 2100 ? "{date}" : m.Value);
            text = FormattedDatePattern.Replace(text, "{date}");
            text = VersionPattern.Replace(text, m => m.Groups[1].Value + "{version}");
            text = PrivilegePattern.Replace(text, "{privilege}");
            return Pending.Replace(text, m => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups[1].Value)))} ({m.Groups[1].Value.Length} chars)");
        }
    }
}
