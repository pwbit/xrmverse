using System.Globalization;
using System.Net;
using System.Text;
using FluentAssertions;

namespace Xrmd.Cli.Tests;

/// <summary>
/// The twin pin (S.2h3b, Decision 10(b)) of the CLI's <c>data export</c>, <c>data import</c>, <c>data query</c> and <c>dev seed</c>
/// (<c>src/Xrmd.Cli/Commands/DataTable.cs</c>, <c>DataCommands.cs</c>, <c>DevCommands.cs</c>), written on the code before they move from
/// the Microsoft SDK types onto xrmverse's model types, into <c>tests/fixtures/cli-data-twin/commands.txt</c>: each run of the commands
/// through <c>CliApp.RunAsync</c> against a recording fake Web API that serves a table <c>t</c> with a column of every shape the code
/// branches on, an activity table <c>a</c> and a table <c>k</c> whose primary id is not plain data, with its exit code, standard output,
/// standard error, the file it writes and the requests it sends (method, path and query, <c>Prefer</c> header, body). Creates are sent in
/// parallel: the requests of a run are written in arrival order up to the first create, then the creates ordered by body. Every answer of
/// the fake is a fixed JSON text and every id a fixed one. A missing file is written once and the test fails; an existing file is never
/// rewritten. This is a twin pin of the CLI's code, not a golden of a stored or wire format.
/// </summary>
public sealed class CliDataTwinTests : IDisposable
{
    private const string Url = "http://xrmd.test:5000";
    private const string TwinDirectory = "cli-data-twin";
    private const string Api = "/api/data/v9.2/";

    // Fixed ids of the fake's rows and of the files' values.
    private const string A1 = "a0000000-0000-0000-0000-000000000001", A2 = "a0000000-0000-0000-0000-000000000002", A3 = "a0000000-0000-0000-0000-000000000003";
    private const string C1 = "c0000000-0000-0000-0000-000000000001", C2 = "c0000000-0000-0000-0000-000000000002";
    private const string Cur1 = "e0000000-0000-0000-0000-000000000001";
    private const string U1 = "b0000000-0000-0000-0000-000000000001", Team1 = "b0000000-0000-0000-0000-000000000002";
    private const string T1 = "70000000-0000-0000-0000-000000000001", T2 = "70000000-0000-0000-0000-000000000002", T3 = "70000000-0000-0000-0000-000000000003";
    private const string Created = "70000000-0000-0000-0000-0000000000ff";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-cli-datatwin", Guid.NewGuid().ToString("N"));
    private readonly List<string> _requests = [];

    public CliDataTwinTests() => Directory.CreateDirectory(_dir);

    /// <summary>Deletes the files of this run.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // ==== the corpus ================================================================================================================

    private static string Label(string text) =>
        $$$""","DisplayName":{"LocalizedLabels":[{"Label":"{{{text}}}","LanguageCode":1033}],"UserLocalizedLabel":{"Label":"{{{text}}}","LanguageCode":1033}}""";

    private static string Required(string level) => $$""","RequiredLevel":{"Value":"{{level}}","CanBeChanged":true}""";

    /// <summary>An attribute of the Web API metadata: <c>@odata.type</c> first, as the server writes it, then the logical name and type code.</summary>
    private static string Attr(string type, string name, string? attributeType, string more = "", bool create = true) =>
        $$"""{"@odata.type":"#Microsoft.Dynamics.CRM.{{type}}","LogicalName":"{{name}}"{{(attributeType is null ? "" : $$""","AttributeType":"{{attributeType}}" """.TrimEnd())}},"IsValidForCreate":{{(create ? "true" : "false")}}{{more}}}""";

    private static string Options(params int[] values) =>
        string.Join(",", values.Select(v => $$"""{"Value":{{v}}{{Label("Option " + v).Replace("DisplayName", "Label")}}}"""));

    /// <summary>
    /// The columns of <c>t</c> (S.2h3b, Decision 10(b)): each type the code branches on, with and without a length, bounds, a precision and
    /// a label; the primary id; a column stored by another and one not valid for create or for read; lookups of every navigation kind,
    /// required and optional; choices with their own options, bound to a global choice and with none; states and statuses the readers
    /// read and the server's own, which they do not; image, file, entity name and managed property columns; unknown types; a column whose
    /// <c>@odata.type</c> is not first, one without a leading '#' and one without an <c>AttributeType</c>.
    /// </summary>
    private static readonly string[] TableColumns =
    [
        Attr("UniqueIdentifierAttributeMetadata", "tid", "Uniqueidentifier"),
        Attr("StringAttributeMetadata", "name", "String", ",\"MaxLength\":10" + Label("Name") + Required("ApplicationRequired")),
        Attr("StringAttributeMetadata", "s_nolen", "String"),
        Attr("StringAttributeMetadata", "s_short", "String", ",\"MaxLength\":3" + Label("Label")),
        Attr("StringAttributeMetadata", "s_tiny", "String", ",\"MaxLength\":1" + Label("Tiny")),
        Attr("MemoAttributeMetadata", "memo_len", "Memo", ",\"MaxLength\":12" + Label("Notes")),
        Attr("MemoAttributeMetadata", "memo_nolen", "Memo"),
        Attr("IntegerAttributeMetadata", "int_narrow", "Integer", ",\"MinValue\":10,\"MaxValue\":20" + Label("Narrow")),
        Attr("IntegerAttributeMetadata", "int_wide", "Integer", ",\"MinValue\":-2147483648,\"MaxValue\":2147483647"),
        Attr("IntegerAttributeMetadata", "int_none", "Integer"),
        Attr("IntegerAttributeMetadata", "int_neg", "Integer", ",\"MinValue\":-50,\"MaxValue\":-40"),
        Attr("BigIntAttributeMetadata", "big_narrow", "BigInt", ",\"MinValue\":5,\"MaxValue\":9"),
        Attr("BigIntAttributeMetadata", "big_wide", "BigInt"),
        Attr("DecimalAttributeMetadata", "dec_p", "Decimal", ",\"MinValue\":1,\"MaxValue\":2,\"Precision\":3"),
        Attr("DecimalAttributeMetadata", "dec_wide", "Decimal"),
        Attr("DoubleAttributeMetadata", "dbl_p", "Double", ",\"MinValue\":-1,\"MaxValue\":1,\"Precision\":4"),
        Attr("DoubleAttributeMetadata", "dbl_wide", "Double"),
        Attr("MoneyAttributeMetadata", "money_p", "Money", ",\"MinValue\":0,\"MaxValue\":100,\"Precision\":2"),
        Attr("MoneyAttributeMetadata", "money_huge", "Money", ",\"MinValue\":-1E+30,\"MaxValue\":1E+30,\"Precision\":4"),
        Attr("MoneyAttributeMetadata", "money_none", "Money"),
        Attr("BooleanAttributeMetadata", "flag", "Boolean"),
        Attr("DateTimeAttributeMetadata", "when", "DateTime"),
        Attr("PicklistAttributeMetadata", "color", "Picklist", $$""","OptionSet":{"IsGlobal":false,"OptionSetType":"Picklist","Options":[{{Options(1, 2, 3)}}]}"""),
        Attr("PicklistAttributeMetadata", "gcolor", "Picklist", ""","OptionSet":{"IsGlobal":true,"Name":"sd_color","OptionSetType":"Picklist","Options":[]}"""),
        Attr("PicklistAttributeMetadata", "gnone", "Picklist", ""","OptionSet":{"IsGlobal":true,"Name":"sd_none","OptionSetType":"Picklist","Options":[]}"""),
        Attr("PicklistAttributeMetadata", "noopts", "Picklist"),
        Attr("MultiSelectPicklistAttributeMetadata", "tags", "Virtual", $$""","OptionSet":{"IsGlobal":false,"OptionSetType":"Picklist","Options":[{{Options(30, 10, 20)}}]}"""),
        // The server's state and status: their options carry a '#'-prefixed @odata.type, which neither reader reads.
        Attr("StateAttributeMetadata", "statecode", "State",
            ""","OptionSet":{"OptionSetType":"State","Options":[{"@odata.type":"#Microsoft.Dynamics.CRM.StateOptionMetadata","Value":0,"DefaultStatus":1}]}"""),
        Attr("StatusAttributeMetadata", "statuscode", "Status",
            ""","OptionSet":{"OptionSetType":"Status","Options":[{"@odata.type":"#Microsoft.Dynamics.CRM.StatusOptionMetadata","Value":1,"State":0}]}"""),
        Attr("StateAttributeMetadata", "st", "State"),
        Attr("StatusAttributeMetadata", "su", "Status",
            ""","OptionSet":{"OptionSetType":"Status","Options":[{"@odata.type":"Microsoft.Dynamics.CRM.StatusOptionMetadata","Value":1,"State":0}]}"""),
        Attr("LookupAttributeMetadata", "acct", "Lookup", ""","Targets":["account"],"IsCustomAttribute":true,"SchemaName":"Acct" """.TrimEnd() + Label("Account") + Required("ApplicationRequired")),
        Attr("LookupAttributeMetadata", "opt_contact", "Lookup", ""","Targets":["contact"],"IsCustomAttribute":true,"SchemaName":"Opt_Contact" """.TrimEnd() + Required("None")),
        Attr("LookupAttributeMetadata", "sys_lookup", "Lookup", ""","Targets":["account"],"IsCustomAttribute":false,"SchemaName":"SysLookup" """.TrimEnd() + Required("SystemRequired")),
        Attr("LookupAttributeMetadata", "regarding", "Lookup", ""","Targets":["account","contact"]"""),
        Attr("LookupAttributeMetadata", "cust", "Customer", ""","Targets":["account","contact"]"""),
        Attr("LookupAttributeMetadata", "cust_norel", "Customer", ""","Targets":["account","contact"]"""),
        Attr("LookupAttributeMetadata", "currency", "Lookup", ""","Targets":["transactioncurrency"]"""),
        Attr("LookupAttributeMetadata", "req_empty", "Lookup", ""","Targets":["emptytable"]""" + Required("ApplicationRequired")),
        Attr("LookupAttributeMetadata", "notargets", "Lookup"),
        Attr("LookupAttributeMetadata", "ownerid", "Owner", ""","Targets":["systemuser","team"]""" + Required("SystemRequired")),
        Attr("StringAttributeMetadata", "acctname", "String", ""","AttributeOf":"acct" """.TrimEnd()),
        Attr("DateTimeAttributeMetadata", "created", "DateTime", create: false),
        Attr("StringAttributeMetadata", "secret", "String", ""","IsValidForRead":false"""),
        Attr("ImageAttributeMetadata", "pic", "Virtual"),
        Attr("ImageAttributeMetadata", "pic_ro", "Virtual", create: false),
        Attr("FileAttributeMetadata", "doc", "Virtual"),
        Attr("EntityNameAttributeMetadata", "typecode", "EntityName"),
        Attr("ManagedPropertyAttributeMetadata", "managed", "ManagedProperty"),
        Attr("AttributeMetadata", "calendar", "CalendarRules"),
        Attr("FancyAttributeMetadata", "mystery", "Virtual"),
        Attr("FancyAttributeMetadata", "mystery_noat", null),
        Attr("FancyAttributeMetadata", "mystery_ro", "Virtual", create: false),
        """{"LogicalName":"late","AttributeType":"Integer","IsValidForCreate":true,"MinValue":0,"MaxValue":9,"@odata.type":"#Microsoft.Dynamics.CRM.IntegerAttributeMetadata"}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.StringAttributeMetadata","LogicalName":"nohash","AttributeType":"String","IsValidForCreate":true,"MaxLength":5}""",
        Attr("StringAttributeMetadata", "noat", null, Label("No type")),
    ];

    /// <summary>The columns of the activity table <c>a</c>: a party list, a lookup with a relationship per target and the server's state.</summary>
    private static readonly string[] ActivityColumns =
    [
        Attr("UniqueIdentifierAttributeMetadata", "activityid", "Uniqueidentifier"),
        Attr("StringAttributeMetadata", "subject", "String", ",\"MaxLength\":20" + Label("Subject")),
        Attr("LookupAttributeMetadata", "to", "PartyList", ""","Targets":["account","contact"]"""),
        Attr("LookupAttributeMetadata", "regardingobjectid", "Lookup", ""","Targets":["account","contact"]"""),
        Attr("StateAttributeMetadata", "statecode", "State",
            ""","OptionSet":{"OptionSetType":"State","Options":[{"@odata.type":"#Microsoft.Dynamics.CRM.StateOptionMetadata","Value":0,"DefaultStatus":1}]}"""),
    ];

    /// <summary>The columns of <c>k</c>: its primary id is an entity name column, not valid for create (a writable column no converter takes).</summary>
    private static readonly string[] KeyColumns =
    [
        Attr("EntityNameAttributeMetadata", "kid", "EntityName", create: false),
        Attr("StringAttributeMetadata", "kname", "String", ",\"MaxLength\":20"),
    ];

    /// <summary>Logical name → (entity set, primary id, primary name, attributes); a table without attributes is a lookup target only.</summary>
    private static readonly Dictionary<string, (string Set, string Id, string Name, string[] Columns)> Tables = new(StringComparer.Ordinal)
    {
        ["t"] = ("ts", "tid", "name", TableColumns),
        ["a"] = ("acts", "activityid", "subject", ActivityColumns),
        ["k"] = ("ks", "kid", "kname", KeyColumns),
        ["account"] = ("accounts", "accountid", "name", []),
        ["contact"] = ("contacts", "contactid", "fullname", []),
        ["transactioncurrency"] = ("transactioncurrencies", "transactioncurrencyid", "currencyname", []),
        ["emptytable"] = ("emptytables", "emptytableid", "name", []),
        ["systemuser"] = ("systemusers", "systemuserid", "fullname", []),
        ["team"] = ("teams", "teamid", "name", []),
    };

    private static string Rel(string referencing, string attribute, string referenced, string navigation, string? referencedNavigation = null) =>
        $$"""{"ReferencingEntity":"{{referencing}}","ReferencingAttribute":"{{attribute}}","ReferencedEntity":"{{referenced}}","ReferencingEntityNavigationPropertyName":"{{navigation}}"{{(referencedNavigation is null ? "" : $$""","ReferencedEntityNavigationPropertyName":"{{referencedNavigation}}" """.TrimEnd())}}}""";

    /// <summary>The relationships, on two pages: a navigation per target, a second row for a column (the first wins), rows of other tables.</summary>
    private static readonly string RelationshipsPage1 = $$"""
        {"value":[{{Rel("t", "acct", "account", "acct_account")}},{{Rel("t", "acct", "account", "acct_second")}},
          {{Rel("t", "regarding", "account", "regarding_account_t")}},{{Rel("t", "regarding", "contact", "regarding_contact_t")}},
          {{Rel("other", "acct", "account", "other_acct")}},{{Rel("t", "s_nolen", "account", "")}}],
         "@odata.nextLink":"{{Url}}{{Api}}RelationshipDefinitions?$skiptoken=2"}
        """;

    private static readonly string RelationshipsPage2 = $$"""
        {"value":[{{Rel("t", "cust", "account", "cust_account_t")}},{{Rel("t", "cust", "contact", "cust_contact_t")}},
          {{Rel("activityparty", "activityid", "a", "activityid_a", "a_activity_parties")}},
          {{Rel("a", "regardingobjectid", "account", "regardingobjectid_account_a")}},{{Rel("a", "regardingobjectid", "contact", "regardingobjectid_contact_a")}}]}
        """;

    private static string Annotated(string column, string id, string? table) =>
        $"\"_{column}_value\":\"{id}\"" + (table is null ? "" : $",\"_{column}_value@Microsoft.Dynamics.CRM.lookuplogicalname\":\"{table}\"");

    /// <summary>The first page of <c>ts</c>: a row with a value of every type, the lookups annotated with their table.</summary>
    private static readonly string RecordsPage1 = $$"""
        {"value":[{"@odata.etag":"W/\"1\"","tid":"{{T1}}","name":"Alpha","s_nolen":"free text","s_short":"abc","memo_len":"line one\nline two",
          "int_narrow":15,"int_wide":-7,"int_neg":-45,"big_narrow":7,"big_wide":9007199254740993,"dec_p":1.5,"dec_wide":-0.125,"dbl_p":0.25,
          "dbl_wide":1E+300,"money_p":12.34,"money_huge":-1234567.8912,"flag":true,"when":"2024-03-01T08:30:00Z","color":2,"gcolor":100,
          "tags":"10,20","st":0,"su":1,"late":3,"noat":"n","nohash":"h","secret":"hidden","acctname":"Account A1",
          {{Annotated("acct", A1, "account")}},{{Annotated("regarding", C1, "contact")}},{{Annotated("cust", A2, "account")}},
          {{Annotated("cust_norel", C2, "contact")}},{{Annotated("opt_contact", C1, "contact")}},{{Annotated("sys_lookup", A3, "account")}},
          {{Annotated("currency", Cur1, "transactioncurrency")}},{{Annotated("ownerid", U1, "systemuser")}}}],
         "@odata.nextLink":"{{Url}}{{Api}}ts?$skiptoken=2"}
        """;

    /// <summary>The second page: nulls, text to quote, and a single-target lookup without its table's annotation.</summary>
    private static readonly string RecordsPage2 = $$"""
        {"value":[{"tid":"{{T2}}","name":"Beta, \"quoted\"","s_nolen":null,"flag":false,"color":null,"tags":"30","when":"2025-12-31T23:59:59Z",
          {{Annotated("acct", A2, null)}},"_regarding_value":null,{{Annotated("ownerid", Team1, "team")}}}]}
        """;

    /// <summary>A page whose polymorphic lookup has no annotation: the export cannot tell its table.</summary>
    private static readonly string RecordsUnannotated = $$"""
        {"value":[{"tid":"{{T3}}","name":"Gamma",{{Annotated("regarding", C1, null)}}}]}
        """;

    /// <summary>The page of a query.</summary>
    private static readonly string QueryPage = $$"""{"value":[{"tid":"{{T1}}","name":"Alpha"},{"tid":"{{T2}}","name":"Beta"}]}""";

    private static readonly string ActivityRecords = $$"""
        {"value":[{"activityid":"{{T1}}","subject":"Call",{{Annotated("regardingobjectid", A1, "account")}}}]}
        """;

    /// <summary>The active rows of each lookup target (a row whose id is not a GUID is passed over).</summary>
    private static readonly Dictionary<string, string> ActiveRows = new(StringComparer.Ordinal)
    {
        ["accounts"] = $$"""{"value":[{"accountid":"{{A1}}"},{"accountid":"{{A2}}"},{"accountid":"not-a-guid"},{"accountid":"{{A3}}"}]}""",
        ["contacts"] = $$"""{"value":[{"contactid":"{{C1}}"},{"contactid":"{{C2}}"}]}""",
        ["transactioncurrencies"] = $$"""{"value":[{"transactioncurrencyid":"{{Cur1}}"}]}""",
        ["emptytables"] = """{"value":[]}""",
    };

    private static readonly Dictionary<string, string> GlobalChoices = new(StringComparer.Ordinal)
    {
        ["sd_color"] = """{"Name":"sd_color","Options":[{"Value":200},{"Label":null},{"Value":100}]}""",
        ["sd_none"] = """{"Name":"sd_none","Options":[]}""",
    };

    // ==== the fake Web API ==========================================================================================================

    private HttpResponseMessage Respond(HttpRequestMessage req)
    {
        var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
        var prefer = req.Headers.TryGetValues("Prefer", out var values) ? string.Join(", ", values) : null;
        lock (_requests)
            _requests.Add(req.Method + " " + req.RequestUri!.PathAndQuery + (prefer is null ? "" : "\n    Prefer: " + prefer) + (body is null ? "" : "\n    body: " + body));

        var path = Uri.UnescapeDataString(req.RequestUri!.AbsolutePath);
        var query = Uri.UnescapeDataString(req.RequestUri.Query);
        if (!path.StartsWith(Api, StringComparison.Ordinal)) return Error(HttpStatusCode.NotFound, "No such route.");
        path = path[Api.Length..];

        if (req.Method == HttpMethod.Post)
        {
            if (body?.Contains("refused", StringComparison.Ordinal) == true) return Error(HttpStatusCode.BadRequest, "The row was refused.");
            var created = new HttpResponseMessage(HttpStatusCode.NoContent);
            created.Headers.Add("OData-EntityId", $"{Url}{Api}{path}({Created})");
            return created;
        }

        if (path.StartsWith("EntityDefinitions(LogicalName='", StringComparison.Ordinal))
        {
            var close = path.IndexOf("')", StringComparison.Ordinal);
            var name = path["EntityDefinitions(LogicalName='".Length..close];
            if (!Tables.TryGetValue(name, out var table)) return Error(HttpStatusCode.NotFound, $"The table '{name}' does not exist.");
            return path[(close + 2)..] == "/Attributes"
                ? Ok($"{{\"value\":[{string.Join(",", table.Columns)}]}}")
                : Ok($$"""{"LogicalName":"{{name}}","EntitySetName":"{{table.Set}}","PrimaryIdAttribute":"{{table.Id}}","PrimaryNameAttribute":"{{table.Name}}"}""");
        }
        if (path == "RelationshipDefinitions") return Ok(query.Contains("$skiptoken=2", StringComparison.Ordinal) ? RelationshipsPage2 : RelationshipsPage1);
        if (path.StartsWith("GlobalOptionSetDefinitions(Name='", StringComparison.Ordinal))
            return GlobalChoices.TryGetValue(path["GlobalOptionSetDefinitions(Name='".Length..^2], out var choice) ? Ok(choice) : Error(HttpStatusCode.NotFound, "No such choice.");
        if (ActiveRows.TryGetValue(path, out var rows)) return Ok(rows);
        if (path == "ts")
            return Ok(query.Contains("fetchXml=", StringComparison.Ordinal) ? QueryPage
                : query.Contains("$skiptoken=2", StringComparison.Ordinal) ? RecordsPage2
                : query.Contains("$filter=", StringComparison.Ordinal) ? RecordsUnannotated
                : query.Contains("$orderby=", StringComparison.Ordinal) ? RecordsPage1
                : QueryPage.Replace("]}", $"],\"@odata.nextLink\":\"{Url}{Api}ts?$skiptoken=2\"}}", StringComparison.Ordinal));
        if (path == "acts") return Ok(ActivityRecords);
        return Error(HttpStatusCode.NotFound, "No such route.");
    }

    private static HttpResponseMessage Ok(string json) => FakeHandler.Json(HttpStatusCode.OK, json);

    private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        FakeHandler.Json(status, $$$"""{"error":{"code":"0x80040217","message":"{{{message}}}"}}""");

    // ==== the runs ==================================================================================================================

    /// <summary>Import files: a CSV and a JSON file with valid rows of every type and a row for each failure, and one file per refused header.</summary>
    private static readonly string[] CsvHeader =
    [
        "tid", "name", "s_nolen", "memo_len", "int_narrow", "int_wide", "big_narrow", "dec_p", "dbl_p", "money_p", "flag", "when", "color",
        "tags", "st", "su", "acct", "regarding", "cust", "cust_norel", "opt_contact", "sys_lookup", "ownerid", "currency", "notargets",
        "secret", "late", "noat", "nohash",
    ];

    private static string CsvRow(Dictionary<string, string> cells) =>
        string.Join(",", CsvHeader.Select(c => cells.TryGetValue(c, out var v) ? Quote(v) : ""));

    private static string Quote(string cell) => cell.IndexOfAny([',', '"', '\n']) < 0 ? cell : "\"" + cell.Replace("\"", "\"\"") + "\"";

    private static string ImportCsv()
    {
        var valid = new Dictionary<string, string>
        {
            ["tid"] = T1, ["name"] = "Alpha, A", ["s_nolen"] = "free", ["memo_len"] = "two\nlines", ["int_narrow"] = "15", ["int_wide"] = "-7",
            ["big_narrow"] = "+8", ["dec_p"] = "1.5", ["dbl_p"] = "-2.5E-1", ["money_p"] = "1e1", ["flag"] = "True",
            ["when"] = "2024-03-01T10:30:00+02:00", ["color"] = "2", ["tags"] = "10,20", ["st"] = "0", ["su"] = "1",
            ["acct"] = "account:" + A1, ["regarding"] = "contact:" + C1, ["cust"] = "account:" + A2, ["cust_norel"] = "contact:" + C2,
            ["opt_contact"] = "contact:" + C1, ["sys_lookup"] = "account:" + A3, ["ownerid"] = "team:" + Team1,
            ["currency"] = "transactioncurrency:" + Cur1, ["secret"] = "s", ["late"] = "4", ["noat"] = "n", ["nohash"] = "h",
        };
        var lines = new List<string>
        {
            string.Join(",", CsvHeader),
            CsvRow(valid),
            CsvRow(new() { ["name"] = "Sparse" }),
            CsvRow(new() { ["name"] = "Bad int", ["int_narrow"] = "abc" }),
            CsvRow(new() { ["name"] = "Bad big", ["big_narrow"] = "12345678901234567890" }),
            CsvRow(new() { ["name"] = "Bad dec", ["dec_p"] = "x" }),
            CsvRow(new() { ["name"] = "Bad dbl", ["dbl_p"] = "1e999" }),
            CsvRow(new() { ["name"] = "Bad money", ["money_p"] = "ten" }),
            CsvRow(new() { ["name"] = "Bad flag", ["flag"] = "maybe" }),
            CsvRow(new() { ["name"] = "Bad when", ["when"] = "notadate" }),
            CsvRow(new() { ["name"] = "Bad id", ["tid"] = "nope" }),
            CsvRow(new() { ["name"] = "Bad state", ["st"] = "open" }),
            CsvRow(new() { ["name"] = "No colon", ["acct"] = "nocolon" }),
            CsvRow(new() { ["name"] = "Wrong target", ["acct"] = "contact:" + C1 }),
            CsvRow(new() { ["name"] = "Bad lookup id", ["acct"] = "account:notaguid" }),
            CsvRow(new() { ["name"] = "Empty table", ["acct"] = ":" + A1 }),
            CsvRow(new() { ["name"] = "No targets", ["notargets"] = "account:" + A1 }),
            "short,row",
            CsvRow(new() { ["name"] = "refused" }),
        };
        return string.Join("\n", lines) + "\n";
    }

    private static string ImportJson() => $$"""
        [
          {"tid":"{{T2}}","name":"Json","s_nolen":null,"memo_len":"memo","int_narrow":12,"int_wide":"-3","big_narrow":8,"dec_p":1.25,
           "dbl_p":5E-1,"money_p":3.5,"flag":false,"when":"2024-05-01T00:00:00Z","color":3,"tags":10,"st":1,"su":2,
           "acct":"account:{{A1}}","regarding":"contact:{{C1}}","cust":"contact:{{C2}}","cust_norel":"account:{{A2}}",
           "opt_contact":"contact:{{C1}}","sys_lookup":"account:{{A3}}","ownerid":"systemuser:{{U1}}",
           "currency":"transactioncurrency:{{Cur1}}","secret":"s","late":4,"noat":"n","nohash":"h"},
          {"name":"Strings","int_narrow":"13","dec_p":"1.75","dbl_p":"0.75","money_p":"2","flag":"true","tags":"10,30","color":"1"},
          {"name":5},
          {"name":"Memo flag","memo_len":true},
          {"name":"Fraction","int_narrow":1.5},
          {"name":"Bad dec","dec_p":"abc"},
          {"name":"Not finite","dbl_p":"NaN"},
          {"name":"Number date","when":20240101},
          {"name":"Number id","tid":12},
          {"name":"Number lookup","acct":5},
          {"name":"Bad flag","flag":1},
          {"name":"Bad choice","color":"two"},
          {"name":"Flag tags","tags":true},
          5,
          {"name":"refused"}
        ]
        """;

    [Fact]
    public async Task Data_commands_are_todays()
    {
        using var cli = new TestCli(Respond);
        (await cli.LoginDevAsync(Url)).Should().Be(0, cli.Err.ToString());
        var text = new StringBuilder();

        async Task Run(string? output, params string[] args)
        {
            lock (_requests) _requests.Clear();
            var exit = await cli.RunAsync(args);
            text.Append("=== xrmd ").Append(Masked(string.Join(' ', args))).Append(" ===\n");
            text.Append("exit ").Append(exit.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("out:\n").Append(Masked(cli.Out.ToString().ReplaceLineEndings("\n")));
            text.Append("err:\n").Append(Masked(cli.Err.ToString().ReplaceLineEndings("\n")));
            if (output is not null)
                text.Append("file:\n").Append(File.Exists(output) ? (await File.ReadAllTextAsync(output)).ReplaceLineEndings("\n") + "\n" : "(none)\n");
            text.Append("requests:\n");
            List<string> requests;
            lock (_requests) requests = [.. _requests];
            var first = requests.FindIndex(r => r.StartsWith("POST ", StringComparison.Ordinal));
            var ordered = first < 0 ? requests : [.. requests.Take(first), .. requests.Skip(first).Order(StringComparer.Ordinal)];
            foreach (var request in ordered) text.Append("  ").Append(request.ReplaceLineEndings("\n")).Append('\n');
        }

        string Input(string name, string content)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllText(path, content);
            text.Append("=== file ").Append(name).Append(" ===\n").Append(content).Append(content.EndsWith('\n') ? "" : "\n");
            return path;
        }

        // data export: CSV and JSON over two pages, a polymorphic lookup without its table (refused), an activity (the party list skipped).
        await Run(Path.Combine(_dir, "t.csv"), "data", "export", "t", "--out", Path.Combine(_dir, "t.csv"), "--format", "csv");
        await Run(Path.Combine(_dir, "t.json"), "data", "export", "t", "--out", Path.Combine(_dir, "t.json"), "--format", "json");
        await Run(Path.Combine(_dir, "unannotated.csv"), "data", "export", "t", "--out", Path.Combine(_dir, "unannotated.csv"), "--format", "csv",
            "--filter", "name eq 'Gamma'");
        await Run(Path.Combine(_dir, "a.json"), "data", "export", "a", "--out", Path.Combine(_dir, "a.json"), "--format", "json");

        // data import: valid rows of every type and a row of each failure, as CSV and as JSON.
        var csv = Input("import.csv", ImportCsv());
        await Run(null, "data", "import", "t", "--file", csv, "--format", "csv");
        var json = Input("import.json", ImportJson());
        await Run(null, "data", "import", "t", "--file", json, "--format", "json", "-o", "json");

        // data import: headers refused before any row (exit 2), in the order of the checks.
        foreach (var (name, header) in new[]
                 {
                     ("unsupported.csv", "name,pic"), ("missing.csv", "name,nosuch"), ("notcreate.csv", "name,created"),
                     ("storedelsewhere.csv", "name,acctname"), ("twice.csv", "acct,name,name"),
                 })
            await Run(null, "data", "import", "t", "--file", Input(name, header + "\nx,y" + (header.Count(c => c == ',') == 2 ? ",z" : "") + "\n"), "--format", "csv");

        // data import: a primary id no converter takes.
        await Run(null, "data", "import", "k", "--file", Input("k.csv", "kid,kname\nvalue,Key\n"), "--format", "csv");

        // dev seed: twice with the same seed (the same bodies), and an activity.
        await Run(null, "dev", "seed", "t", "--count", "5", "--seed", "7");
        await Run(null, "dev", "seed", "t", "--count", "5", "--seed", "7");
        await Run(null, "dev", "seed", "a", "--count", "2", "--seed", "7");

        // data query: OData and FetchXML, one page each.
        await Run(null, "data", "query", "--odata", "ts?$select=name");
        await Run(null, "data", "query", "--fetch", "<fetch><entity name='t'><attribute name='name'/></entity></fetch>");

        AssertTwin("commands.txt", text.ToString());
    }

    private string Masked(string text) => text.Replace(_dir, "{dir}", StringComparison.Ordinal);

    // ==== the pin file ==============================================================================================================

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/cli-data-twin/{name}</c>: a missing file is written once and the test fails;
    /// an existing file is never rewritten (the rule of <c>CoreDump.AssertGolden</c>).
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin pin {name} written, review and commit");
        }

        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
