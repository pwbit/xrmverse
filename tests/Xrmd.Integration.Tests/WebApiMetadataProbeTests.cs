using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;
using static Xrmd.Integration.Tests.TestHelpers;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6a, Task 1: the probes of what the Web API derives from table, column and relationship definitions, written on the code before
/// its metadata reads move from the SDK view onto the model; the later tasks keep them green with the goldens unchanged. Each probe
/// sends Web API requests (or MCP tool calls) and writes, per case, the request and the answer as received (status, the headers that
/// matter, the body) to its own file under <c>tests/fixtures/webapi-meta-golden/</c> (<see cref="CoreDump.AssertGolden"/>: written once,
/// never rewritten). <see cref="Csdl_is_todays"/> runs on an organization of its own; the others on the shared organization, where
/// the probe table <c>new_f6akinds</c> is made once and kept, and every row a probe makes has a fixed id and is removed by id.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiMetadataProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "webapi-meta-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Kinds = "new_f6akinds", KindsId = "new_f6akindsid", KindsSet = "new_f6akindss";
    private const string Tracked = "new_crgtracked", TrackedId = "new_crgtrackedid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Audited = "new_f2audited", AuditedId = "new_f2auditedid", AuditedMany = "new_f2audited_account";
    private const string ApiName = "xt_F6aOne";
    private const string Echo = "Xrmd.TestPlugins.CustomApiEchoPlugin";

    private static readonly SemaphoreSlim KindsLock = new(1, 1);

    /// <summary>The fixed ids of the probes: <c>d0d0d0d0-0000-4000-8000-000000f6a{n:D3}</c>.</summary>
    private static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000000f6a{n:D3}"));

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    // ==== the probe table ==========================================================================================================

    /// <summary>
    /// <c>new_f6akinds</c>, made once if absent (name fixed, never deleted): user-owned, primary name <c>new_name</c>, one column of each
    /// kind (<c>new_memo</c>, <c>new_int</c>, <c>new_bigint</c>, <c>new_decimal</c>, <c>new_double</c>, <c>new_money</c>, <c>new_bool</c>,
    /// <c>new_date</c> date only, <c>new_when</c> user local, <c>new_choice</c> local options 1 and 2, <c>new_choices</c> multi-select,
    /// <c>new_image</c>, <c>new_file</c>), the lookup <c>new_accountid</c> to <c>account</c>, the Customer column <c>new_customerid</c>
    /// (<c>account</c>, <c>contact</c>) and the self lookup <c>new_parentid</c> with the schema name <c>new_ParentId</c>.
    /// </summary>
    internal static async Task EnsureKindsTableAsync(CoreScenarioKit kit)
    {
        await KindsLock.WaitAsync();
        try
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Kinds) is null)
            {
                var entity = Entity(Kinds, Kinds, "F6a kinds");
                entity.OwnershipType = OwnershipTypes.UserOwned;
                await admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Label("Name"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                });
            }
            bool Has(string column) => kit.Store.GetTable(Kinds)?.Attributes?.Any(a => a.LogicalName == column) == true;
            async Task ColumnAsync(AttributeMetadata column)
            {
                if (!Has(column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Kinds, Attribute = column });
            }
            static OptionSetMetadata Options() =>
                new([new OptionMetadata(Label("One"), 1), new OptionMetadata(Label("Two"), 2)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist };
            await ColumnAsync(new MemoAttributeMetadata { LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 4000, DisplayName = Label("Memo") });
            await ColumnAsync(new IntegerAttributeMetadata { LogicalName = "new_int", SchemaName = "new_Int", DisplayName = Label("Int") });
            await ColumnAsync(new BigIntAttributeMetadata { LogicalName = "new_bigint", SchemaName = "new_BigInt", DisplayName = Label("Big int") });
            await ColumnAsync(new DecimalAttributeMetadata
            {
                LogicalName = "new_decimal", SchemaName = "new_Decimal", DisplayName = Label("Decimal"), Precision = 2, MinValue = -1000000, MaxValue = 1000000,
            });
            await ColumnAsync(new DoubleAttributeMetadata
            {
                LogicalName = "new_double", SchemaName = "new_Double", DisplayName = Label("Double"), Precision = 2, MinValue = -1000000, MaxValue = 1000000,
            });
            await ColumnAsync(new MoneyAttributeMetadata
            {
                LogicalName = "new_money", SchemaName = "new_Money", DisplayName = Label("Money"), Precision = 2, PrecisionSource = 0,
            });
            await ColumnAsync(new BooleanAttributeMetadata
            {
                LogicalName = "new_bool", SchemaName = "new_Bool", DisplayName = Label("Bool"),
                OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Label("Yes"), 1), new OptionMetadata(Label("No"), 0)),
            });
            await ColumnAsync(new DateTimeAttributeMetadata
            {
                LogicalName = "new_date", SchemaName = "new_Date", DisplayName = Label("Date"), Format = DateTimeFormat.DateOnly,
                DateTimeBehavior = DateTimeBehavior.DateOnly,
            });
            await ColumnAsync(new DateTimeAttributeMetadata
            {
                LogicalName = "new_when", SchemaName = "new_When", DisplayName = Label("When"), Format = DateTimeFormat.DateAndTime,
                DateTimeBehavior = DateTimeBehavior.UserLocal,
            });
            await ColumnAsync(new PicklistAttributeMetadata { LogicalName = "new_choice", SchemaName = "new_Choice", DisplayName = Label("Choice"), OptionSet = Options() });
            await ColumnAsync(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_choices", SchemaName = "new_Choices", DisplayName = Label("Choices"), OptionSet = Options(),
            });
            await ColumnAsync(new ImageAttributeMetadata { LogicalName = "new_image", SchemaName = "new_Image", DisplayName = Label("Image") });
            await ColumnAsync(new FileAttributeMetadata { LogicalName = "new_file", SchemaName = "new_File", DisplayName = Label("File") });
            if (!Has("new_accountid"))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_account_new_f6akinds", ReferencedEntity = "account", ReferencingEntity = Kinds,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = "new_accountid", SchemaName = "new_accountid", DisplayName = Label("Account") },
                });
            if (!Has("new_customerid"))
                await admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
                {
                    Lookup = new LookupAttributeMetadata
                    {
                        LogicalName = "new_customerid", SchemaName = "new_customerid", DisplayName = Label("Customer"),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    },
                    OneToManyRelationships =
                    [
                        new OneToManyRelationshipMetadata
                        {
                            SchemaName = "new_f6akinds_customer_account", ReferencingEntity = Kinds, ReferencedEntity = "account",
                            CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                        },
                        new OneToManyRelationshipMetadata
                        {
                            SchemaName = "new_f6akinds_customer_contact", ReferencingEntity = Kinds, ReferencedEntity = "contact",
                            CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                        },
                    ],
                });
            if (!Has("new_parentid"))
                await admin.ExecuteAsync(new CreateOneToManyRequest
                {
                    OneToManyRelationship = new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_f6akinds_parent", ReferencedEntity = Kinds, ReferencingEntity = Kinds,
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    Lookup = new LookupAttributeMetadata { LogicalName = "new_parentid", SchemaName = "new_ParentId", DisplayName = Label("Parent") },
                });
        }
        finally
        {
            KindsLock.Release();
        }
    }

    // ==== the arrangement ==========================================================================================================

    /// <summary>The kit on the shared organization with <c>new_f6akinds</c> made, the base currency named and <paramref name="names"/> named.</summary>
    private async Task<CoreScenarioKit> StartAsync(params (int Id, string Name)[] names)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await EnsureKindsTableAsync(kit);
        await NameAsync(kit, names);
        return kit;
    }

    private static async Task NameAsync(CoreScenarioKit kit, (int Id, string Name)[] names)
    {
        foreach (var (id, name) in names) kit.Name(Fixed(id), name);
        if (await kit.ScalarAsync("SELECT basecurrencyid FROM data.organization") is Guid currency) kit.Name(currency, "base currency");
    }

    /// <summary>
    /// Runs every step, each in a <c>try</c>/<c>finally</c> of its own (a failing step does not stop the next one); the first failure
    /// is thrown at the end.
    /// </summary>
    private static async Task StepsAsync(params Func<Task>[] steps)
    {
        Exception? first = null;
        foreach (var step in steps)
        {
            try
            {
                await step();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }
        if (first is not null) throw first;
    }

    /// <summary>Deletes the rows of <paramref name="table"/> whose ids are in <paramref name="ids"/> through the organization service.</summary>
    private static async Task DeleteRowsAsync(CoreScenarioKit kit, string table, IEnumerable<Guid> ids, string? idColumn = null)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                     $"SELECT {idColumn ?? table + "id"} FROM data.{table} WHERE {idColumn ?? table + "id"} IN ({InList(list)})"))
            await kit.Admin.DeleteAsync(table, (Guid)row[0]!);
    }

    /// <summary>
    /// Removes what a probe made, by id: the <c>new_f6akinds</c> rows (children first: a row whose parent is one of the ids goes first),
    /// queue items (and those of the queues of <paramref name="ids"/>), emails (with their party rows), queues, contacts and accounts of
    /// <paramref name="ids"/>; each kind in a step of its own.
    /// </summary>
    private static Task ForgetAsync(CoreScenarioKit kit, IReadOnlyList<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"UPDATE data.{Kinds} SET new_parentid = NULL WHERE {KindsId} IN ({InList(ids)})"),
        () => DeleteRowsAsync(kit, Kinds, ids),
        () => DeleteRowsAsync(kit, "queueitem", ids),
        async () =>
        {
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT queueitemid FROM data.queueitem WHERE queueid IN ({InList(ids)})"))
                await kit.Admin.DeleteAsync("queueitem", (Guid)row[0]!);
        },
        () => DeleteRowsAsync(kit, "email", ids, "activityid"),
        () => DeleteRowsAsync(kit, "queue", ids),
        () => DeleteRowsAsync(kit, "contact", ids),
        () => DeleteRowsAsync(kit, "account", ids));

    private static async Task<Guid> OrganizationIdAsync(CoreScenarioKit kit) => (Guid)(await kit.ScalarAsync("SELECT organizationid FROM data.organization"))!;

    private static async Task<bool> OrganizationAuditAsync(CoreScenarioKit kit) =>
        Convert.ToBoolean(await kit.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);

    private static async Task SetOrganizationAuditAsync(CoreScenarioKit kit, bool enabled) =>
        await kit.Admin.UpdateAsync(new Entity("organization", await OrganizationIdAsync(kit)) { ["isauditenabled"] = enabled });

    /// <summary>
    /// A <c>new_f2audited</c> row <paramref name="id"/> created with <c>new_text</c> <c>t0</c> and updated to <c>t1</c> with the
    /// organization's auditing on (restored in a <c>finally</c>); its audit rows are named <c>audit create</c> and <c>audit update</c>.
    /// </summary>
    private static async Task AuditedRowAsync(CoreScenarioKit kit, Guid id)
    {
        await AuditReadProbeTests.EnsureTableAsync(kit);
        var was = await OrganizationAuditAsync(kit);
        try
        {
            if (!was) await SetOrganizationAuditAsync(kit, true);
            await kit.Admin.CreateAsync(new Entity(Audited, id) { ["new_name"] = "f6a audited", ["new_text"] = "t0" });
            await kit.Admin.UpdateAsync(new Entity(Audited, id) { ["new_text"] = "t1" });
        }
        finally
        {
            if (!was) await SetOrganizationAuditAsync(kit, false);
        }
        await kit.NameAsync("audit create", $"SELECT auditid FROM data.audit WHERE objectid = '{id}' AND operation = 1");
        await kit.NameAsync("audit update", $"SELECT auditid FROM data.audit WHERE objectid = '{id}' AND operation = 2");
    }

    /// <summary>Removes the <c>new_f2audited</c> rows of <paramref name="ids"/>, their N:N rows and every audit row of them, by id.</summary>
    private static Task ForgetAuditedAsync(CoreScenarioKit kit, IReadOnlyList<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"DELETE FROM data.{AuditedMany} WHERE {AuditedId} IN ({InList(ids)})"),
        () => DeleteRowsAsync(kit, Audited, ids),
        () => kit.ExecAsync($"DELETE FROM data.audit WHERE objectid IN ({InList(ids)})"));

    /// <summary>Removes the <c>new_crgtracked</c> rows of <paramref name="ids"/> and their entries in the deletion log.</summary>
    private static Task ForgetTrackedAsync(CoreScenarioKit kit, IReadOnlyList<Guid> ids) => StepsAsync(
        () => kit.ExecAsync($"DELETE FROM data.{Tracked} WHERE {TrackedId} IN ({InList(ids)})"),
        () => kit.ExecAsync($"DELETE FROM meta.deleted_record WHERE object_id IN ({InList(ids)})"));

    /// <summary>
    /// The <c>new_name</c> of the one probe body that cannot carry a fixed id (the id itself is the wrong-type value): a row it would
    /// make is found by this name and deleted by its id.
    /// </summary>
    private const string StrayName = "f6a stray id";

    /// <summary>Deletes, by id, the <c>new_f6akinds</c> rows named <see cref="StrayName"/>.</summary>
    private static async Task ForgetStrayAsync(CoreScenarioKit kit)
    {
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {KindsId} FROM data.{Kinds} WHERE new_name = '{StrayName}'"))
            await kit.Admin.DeleteAsync(Kinds, (Guid)row[0]!);
    }

    /// <summary>Removes the <c>new_ed2cosmos</c> rows of <paramref name="ids"/>.</summary>
    private static Task ForgetCosmosAsync(CoreScenarioKit kit, IReadOnlyList<Guid> ids) =>
        kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(ids)})");

    /// <summary>A 20 x 20 PNG, filled green (fixed bytes, so that no encoder version reaches a golden).</summary>
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABQAAAAUCAYAAACNiR0NAAAABHNCSVQICAgIfAhkiAAAACJJREFUOI1jZGhg+M9ARcBETcNGDRw1cNTAUQNHDRxKBgIA+BsBpzX4rzAAAAAASUVORK5CYII=");

    /// <summary>A <c>new_f6akinds</c> row with every column set (no image, no file): <c>new_name</c> <paramref name="name"/>.</summary>
    private static Entity FullRow(Guid id, string name, Guid? account, EntityReference? customer, Guid? parent) => new(Kinds, id)
    {
        ["new_name"] = name, ["new_memo"] = "f6a memo", ["new_int"] = 42, ["new_bigint"] = 9007199254740993L, ["new_decimal"] = 12.34m,
        ["new_double"] = 1.25, ["new_money"] = new Money(12.5m), ["new_bool"] = true,
        ["new_date"] = new DateTime(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc), ["new_when"] = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc),
        ["new_choice"] = new OptionSetValue(2), ["new_choices"] = new OptionSetValueCollection([new OptionSetValue(1), new OptionSetValue(2)]),
        ["new_accountid"] = account is { } a ? new EntityReference("account", a) : null, ["new_customerid"] = customer,
        ["new_parentid"] = parent is { } p ? new EntityReference(Kinds, p) : null,
    };

    // ==== the Web API dump ===========================================================================================================

    /// <summary>
    /// The Web API cases of one golden file: each request as sent (method, path, the headers that matter, body) and the answer as
    /// received (status, <c>OData-EntityId</c>, <c>Location</c>, <c>Preference-Applied</c> and the file headers when set, the body).
    /// </summary>
    private sealed class Dump(XrmdFixture fx, HttpClient client)
    {
        private static readonly string[] AnswerHeaders =
            ["OData-EntityId", "Location", "Preference-Applied", "x-ms-file-name", "x-ms-file-size", "mimetype"];

        public StringBuilder Text { get; } = new();

        public void Section(string name) => Text.Append("==== ").Append(name).Append(" ====\n");

        public void Line(string line) => Text.Append(line).Append('\n');

        /// <summary>One case; returns the status and the body text. <paramref name="sortMembers"/> writes a JSON object's members by name.</summary>
        public async Task<(HttpStatusCode Status, string Body)> CaseAsync(string label, HttpMethod method, string path, string? body = null,
            (string Name, string Value)[]? headers = null, byte[]? bytes = null, bool sortMembers = false, Func<string, string>? shape = null)
        {
            using var request = new HttpRequestMessage(method, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            Text.Append("--- ").Append(label).Append('\n');
            Text.Append("> ").Append(method.Method).Append(' ').Append(Api).Append(path).Append('\n');
            foreach (var (name, value) in headers ?? [])
            {
                request.Headers.TryAddWithoutValidation(name, value);
                Text.Append("> ").Append(name).Append(": ").Append(value).Append('\n');
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                Text.Append("> ").Append(body).Append('\n');
            }
            else if (bytes is not null)
            {
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                Text.Append("> {").Append(bytes.Length.ToString(CultureInfo.InvariantCulture)).Append(" bytes}\n");
            }
            using var response = await client.SendAsync(request);
            var raw = await response.Content.ReadAsByteArrayAsync();
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var text = mediaType is null || mediaType.Contains("json", StringComparison.Ordinal) || mediaType.StartsWith("text/", StringComparison.Ordinal)
                       || mediaType.Contains("xml", StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(raw)
                : raw.Length == 0 ? "" : $"{{{mediaType}, {raw.Length} bytes, sha256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raw))}}}";
            Text.Append("< ").Append(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(response.StatusCode).Append('\n');
            foreach (var name in AnswerHeaders)
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                    Text.Append("< ").Append(name).Append(": ").Append(string.Join(", ", values)).Append('\n');
            var written = shape is not null ? shape(text) : sortMembers ? SortMembers(text) : text;
            if (written.Length > 0) Text.Append("< ").Append(written).Append('\n');
            return (response.StatusCode, text);
        }

        public Task<(HttpStatusCode Status, string Body)> GetAsync(string label, string path, params (string Name, string Value)[] headers) =>
            CaseAsync(label, HttpMethod.Get, path, headers: headers);

        public Task<(HttpStatusCode Status, string Body)> PostAsync(string label, string path, string body, params (string Name, string Value)[] headers) =>
            CaseAsync(label, HttpMethod.Post, path, body, headers);

        public Task<(HttpStatusCode Status, string Body)> PatchAsync(string label, string path, string body, params (string Name, string Value)[] headers) =>
            CaseAsync(label, HttpMethod.Patch, path, body, headers);

        public Task<(HttpStatusCode Status, string Body)> DeleteAsync(string label, string path) => CaseAsync(label, HttpMethod.Delete, path);
    }

    /// <summary>A JSON object with its members written by name (ordinal); any other text as it is.</summary>
    private static string SortMembers(string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json) return text;
        var sorted = new JsonObject();
        foreach (var (key, value) in json.OrderBy(p => p.Key, StringComparer.Ordinal)) sorted[key] = value?.DeepClone();
        return sorted.ToJsonString();
    }

    private static readonly Regex IsoDate = new(@"\b(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z");
    private static readonly Regex ETag = new(@"W/(\\u0022|\\""|"")\d+(\\u0022|\\""|"")");
    private static readonly Regex VersionNumber = new(@"""versionnumber"":\d+");
    private static readonly Regex DeltaToken = new(@"(\$deltatoken=)[^&""\s]+");
    private static readonly Regex ImageValue = new(@"(""new_image"":)""[^""]{16,}""");
    private static readonly Regex ImageTimestamp = new(@"(""new_image_timestamp(@[^""]*)?"":)(""[\d,]+""|\d+)");
    private static readonly Regex UrlTimestamp = new(@"(Timestamp=)\d+");

    /// <summary>
    /// The golden text: the base URL as <c>{base}</c>, ids by role (<see cref="CoreScenarioKit.Normalize"/>, dates before
    /// <see cref="CoreDump.FixedDateYear"/> kept), a later ISO date <c>{date}</c>, an etag <c>W/"{etag}"</c>, a <c>versionnumber</c>
    /// <c>{version}</c>, a delta token <c>{token}</c>, an image's base64 <c>{image}</c> and its timestamp <c>{timestamp}</c> (also in its url).
    /// </summary>
    private string Normalize(CoreScenarioKit kit, string text)
    {
        text = text.Replace(fx.BaseUrl.TrimEnd('/'), "{base}", StringComparison.Ordinal);
        text = IsoDate.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < CoreDump.FixedDateYear ? m.Value : "{date}");
        text = ETag.Replace(text, "W/$1{etag}$2");
        text = VersionNumber.Replace(text, "\"versionnumber\":\"{version}\"");
        text = DeltaToken.Replace(text, "$1{token}");
        text = ImageValue.Replace(text, "$1\"{image}\"");
        text = ImageTimestamp.Replace(text, "$1\"{timestamp}\"");
        text = UrlTimestamp.Replace(text, "$1{timestamp}");
        return kit.Normalize(text, keepFixedDates: true);
    }

    // ==== Csdl_is_todays ===========================================================================================================

    private static readonly Regex EntityTypeElement = new(@"<EntityType\b[^>]*?(/>|>.*?</EntityType>)", RegexOptions.Singleline);
    private static readonly Regex EntitySetElement = new(@"<EntitySet\b[^>]*?(/>|>.*?</EntitySet>)", RegexOptions.Singleline);
    private static readonly Regex NameAttribute = new(@"\bName=""([^""]*)""");

    /// <summary>Every <c>EntityType</c> element, then every <c>EntitySet</c> element of <paramref name="csdl"/>, in document order, as written.</summary>
    private static List<(string Kind, string Name, string Text)> Elements(string csdl) =>
    [
        .. EntityTypeElement.Matches(csdl).Select(m => ("EntityType", NameAttribute.Match(m.Value).Groups[1].Value, m.Value)),
        .. EntitySetElement.Matches(csdl).Select(m => ("EntitySet", NameAttribute.Match(m.Value).Groups[1].Value, m.Value)),
    ];

    /// <summary>
    /// Review Focus 1 to 3, on an organization of its own: section <c>fresh</c>, every <c>EntityType</c> and <c>EntitySet</c> element of
    /// <c>$metadata</c> with <c>new_f6akinds</c> made; section <c>after-change</c>, the <c>new_f6akinds</c> elements after <c>new_late</c>
    /// and the lookup <c>new_lateaccountid</c> were added, whether any other element changed, then a POST and a GET that use them.
    /// </summary>
    [Fact]
    public async Task Csdl_is_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await EnsureKindsTableAsync(kit);
        await NameAsync(kit, [(501, "late row"), (502, "late account")]);
        using var client = kit.CreateClient();
        var file = new StringBuilder();

        async Task<string> MetadataAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + "$metadata");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return body;
        }

        var fresh = await MetadataAsync();
        output.WriteLine($"$metadata: {Encoding.UTF8.GetByteCount(fresh)} bytes");
        var before = Elements(fresh);
        file.Append("==== fresh ====\n");
        foreach (var (_, _, text) in before) file.Append(text).Append('\n');

        await kit.Admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = Kinds, Attribute = new StringAttributeMetadata { LogicalName = "new_late", SchemaName = "new_Late", MaxLength = 100, DisplayName = Label("Late") },
        });
        await kit.Admin.ExecuteAsync(new CreateOneToManyRequest
        {
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = "new_account_new_f6akinds_late", ReferencedEntity = "account", ReferencingEntity = Kinds,
                CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
            },
            Lookup = new LookupAttributeMetadata { LogicalName = "new_lateaccountid", SchemaName = "new_lateaccountid", DisplayName = Label("Late account") },
        });
        var after = Elements(await MetadataAsync());
        file.Append("==== after-change ====\n");
        foreach (var (_, _, text) in after.Where(e => e.Name is Kinds or KindsSet)) file.Append(text).Append('\n');
        var others = after.Where(e => e.Name is not (Kinds or KindsSet)).ToList();
        var othersBefore = before.Where(e => e.Name is not (Kinds or KindsSet)).ToList();
        var changed = others.Select(e => e.Kind + " " + e.Name).Except(othersBefore.Select(e => e.Kind + " " + e.Name))
            .Concat(othersBefore.Select(e => e.Kind + " " + e.Name).Except(others.Select(e => e.Kind + " " + e.Name)))
            .Concat(others.Join(othersBefore, e => e.Kind + " " + e.Name, e => e.Kind + " " + e.Name, (a, b) => (a, b))
                .Where(p => p.a.Text != p.b.Text).Select(p => p.a.Kind + " " + p.a.Name))
            .ToList();
        file.Append("other elements changed: ").Append(changed.Count == 0 ? "none" : string.Join(", ", changed)).Append(
            string.Create(CultureInfo.InvariantCulture, $" ({others.Count} other elements, same order: {others.Select(e => e.Name).SequenceEqual(othersBefore.Select(e => e.Name))})\n"));

        var dump = new Dump(fx, client);
        await kit.Admin.CreateAsync(new Entity("account", Fixed(502)) { ["name"] = "f6a late account" });
        await dump.PostAsync("POST with the new column and the new lookup", KindsSet,
            $$"""{"{{KindsId}}":"{{Fixed(501)}}","new_name":"f6a late","new_late":"late text","new_lateaccountid@odata.bind":"/accounts({{Fixed(502)}})"}""");
        await dump.GetAsync("GET with the new column and the new lookup",
            $"{KindsSet}({Fixed(501)})?$select=new_name,new_late,_new_lateaccountid_value&$expand=new_lateaccountid($select=name)",
            ("Prefer", "odata.include-annotations=\"*\""));
        file.Append(dump.Text);

        CoreDump.AssertGolden("csdl.txt", Normalize(kit, file.ToString()), Golden);
        output.WriteLine($"Csdl_is_todays: {clock.Elapsed.TotalSeconds:F1} s");
    }

    // ==== Records_are_todays =======================================================================================================

    private static readonly string[] KindColumns =
    [
        "new_name", "new_memo", "new_int", "new_bigint", "new_decimal", "new_double", "new_money", "new_bool", "new_date", "new_when",
        "new_choice", "new_choices", "new_image", "new_file", "_new_accountid_value", "_new_customerid_value", "_new_parentid_value",
    ];

    /// <summary>
    /// Review Focus 2 to 4: a <c>new_f6akinds</c> row with every column set, read whole (with and without the annotations), by
    /// <c>$select</c> of each kind and with <c>$expand</c> of each navigation; the collection with a page size of 1; an email with
    /// parties; a queue item's <c>objectidtypecode</c>.
    /// </summary>
    [Fact]
    public async Task Records_are_todays()
    {
        int[] ids = [101, 102, 103, 104, 105, 106, 107, 108];
        await using var kit = await StartAsync((101, "row a"), (102, "row parent"), (103, "row grandparent"), (104, "account"), (105, "contact"),
            (106, "email"), (107, "queue"), (108, "queueitem"));
        var all = ids.Select(Fixed).ToList();
        await ForgetAsync(kit, all);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(104)) { ["name"] = "f6a account" });
            await admin.CreateAsync(new Entity("contact", Fixed(105)) { ["lastname"] = "f6a contact" });
            await admin.CreateAsync(FullRow(Fixed(103), "f6a rec 3", null, new EntityReference("account", Fixed(104)), null));
            await admin.CreateAsync(FullRow(Fixed(102), "f6a rec 2", Fixed(104), new EntityReference("account", Fixed(104)), Fixed(103)));
            await admin.CreateAsync(FullRow(Fixed(101), "f6a rec 1", Fixed(104), new EntityReference("contact", Fixed(105)), Fixed(102)));
            dump.Section("row");
            await dump.CaseAsync("image of row a", HttpMethod.Patch, $"{KindsSet}({Fixed(101)})/new_image", bytes: Png(),
                headers: [("x-ms-file-name", "f6a.png")]);
            const string Annotations = "odata.include-annotations=\"*\"";
            await dump.CaseAsync("GET all columns (members by name)", HttpMethod.Get, $"{KindsSet}({Fixed(101)})", sortMembers: true);
            await dump.CaseAsync("GET all columns with the annotations (members by name)", HttpMethod.Get, $"{KindsSet}({Fixed(101)})",
                headers: [("Prefer", Annotations)], sortMembers: true);
            foreach (var column in KindColumns)
                await dump.GetAsync($"$select={column}", $"{KindsSet}({Fixed(101)})?$select={column}", ("Prefer", Annotations));

            dump.Section("expand");
            await dump.GetAsync("$expand of new_accountid", $"{KindsSet}({Fixed(101)})?$select=new_name&$expand=new_accountid($select=name)");
            await dump.GetAsync("$expand of new_customerid_contact (a contact)", $"{KindsSet}({Fixed(101)})?$select=new_name&$expand=new_customerid_contact($select=lastname)");
            await dump.GetAsync("$expand of new_customerid_account (row a holds a contact)", $"{KindsSet}({Fixed(101)})?$select=new_name&$expand=new_customerid_account($select=name)");
            await dump.GetAsync("$expand of new_customerid_account (an account)", $"{KindsSet}({Fixed(102)})?$select=new_name&$expand=new_customerid_account($select=name)");
            await dump.GetAsync("$expand of both Customer navigations", $"{KindsSet}({Fixed(102)})?$select=new_name&$expand=new_customerid_account($select=name),new_customerid_contact($select=lastname)");
            await dump.GetAsync("$expand of new_ParentId two levels deep",
                $"{KindsSet}({Fixed(101)})?$select=new_name&$expand=new_ParentId($select=new_name;$expand=new_ParentId($select=new_name))");
            await dump.GetAsync("$expand of new_parentid (the logical name)", $"{KindsSet}({Fixed(101)})?$select=new_name&$expand=new_parentid($select=new_name)");

            dump.Section("collection");
            var (_, page) = await dump.GetAsync("collection, odata.maxpagesize=1",
                $"{KindsSet}?$select=new_name,_new_parentid_value&$filter=startswith(new_name,'f6a rec')&$orderby=new_name", ("Prefer", "odata.maxpagesize=1"));
            if (JsonNode.Parse(page)?["@odata.nextLink"]?.GetValue<string>() is { } next)
                await dump.GetAsync("collection, the next link", next[(next.IndexOf(Api, StringComparison.Ordinal) + Api.Length)..], ("Prefer", "odata.maxpagesize=1"));

            dump.Section("activity");
            await admin.CreateAsync(new Entity("email", Fixed(106))
            {
                ["subject"] = "f6a email", ["regardingobjectid"] = new EntityReference("account", Fixed(104)),
                ["to"] = new EntityCollection([new Entity("activityparty") { ["partyid"] = new EntityReference("contact", Fixed(105)) }]),
                ["cc"] = new EntityCollection([new Entity("activityparty") { ["addressused"] = "f6a@example.com" }]),
            });
            await dump.GetAsync("email", $"emails({Fixed(106)})?$select=subject,_regardingobjectid_value", ("Prefer", Annotations));
            await dump.GetAsync("email with its parties",
                $"emails({Fixed(106)})?$select=subject&$expand=email_activity_parties($select=participationtypemask,addressused,_partyid_value)",
                ("Prefer", Annotations));
            await dump.CaseAsync("email, all columns (party list columns only)", HttpMethod.Get, $"emails({Fixed(106)})",
                shape: body => JsonNode.Parse(body) is JsonObject o
                    ? "party list columns present: " + (string.Join(", ", o.Select(p => p.Key)
                        .Where(k => k is "to" or "from" or "cc" or "bcc" or "requiredattendees" or "optionalattendees" or "organizer" or "customers" or "partners" or "resources")) is { Length: > 0 } s ? s : "none")
                    : body);
            await admin.CreateAsync(new Entity("queue", Fixed(107))
            {
                ["name"] = "f6a queue", ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1),
            });
            await admin.CreateAsync(new Entity("queueitem", Fixed(108))
            {
                ["queueid"] = new EntityReference("queue", Fixed(107)), ["objectid"] = new EntityReference("email", Fixed(106)),
            });
            await dump.GetAsync("queueitem objectidtypecode", $"queueitems({Fixed(108)})?$select=objectidtypecode,_objectid_value", ("Prefer", Annotations));
            await dump.GetAsync("queueitem $expand of objectid_email", $"queueitems({Fixed(108)})?$select=objectidtypecode&$expand=objectid_email($select=subject)");
        }
        finally
        {
            await ForgetAsync(kit, all);
        }
        CoreDump.AssertGolden("records.txt", Normalize(kit, dump.Text.ToString()), Golden);
    }

    // ==== Writes_are_todays ========================================================================================================

    /// <summary>The valid and the wrong-type value of each kind, by column.</summary>
    private static readonly (string Column, string Valid, string Wrong)[] KindValues =
    [
        ("new_name", "\"f6a text\"", "12"),
        ("new_memo", "\"f6a memo\"", "true"),
        ("new_int", "42", "\"42\""),
        ("new_bigint", "9007199254740993", "1.5"),
        ("new_decimal", "12.34", "\"12.34\""),
        ("new_double", "1.25", "\"1.25\""),
        ("new_money", "12.5", "\"12.5\""),
        ("new_bool", "true", "1"),
        ("new_date", "\"2001-02-03\"", "20010203"),
        ("new_when", "\"2001-02-03T04:05:06Z\"", "\"yesterday\""),
        ("new_choice", "2", "\"2\""),
        ("new_choices", "\"1,2\"", "[1,2]"),
        ("new_image", "\"" + Convert.ToBase64String(Png()) + "\"", "5"),
        ("new_file", "\"f6a\"", "5"),
        ("statecode", "0", "\"0\""),
        ("statuscode", "1", "\"1\""),
        (KindsId, "null", "\"not-a-guid\""),
    ];

    /// <summary>
    /// Review Focus 1 and 2: section <c>kinds</c>, per kind the valid POST (the stored value read back) and the wrong-type POST, and
    /// the EntityName column <c>activitytypecode</c> of <c>email</c>; section <c>binds</c>, each bind form and its refusals, and an email
    /// POST and PATCH with parties; section <c>elastic</c>, a deep insert, PATCH and DELETE by key and partition, and CreateMultiple.
    /// </summary>
    [Fact]
    public async Task Writes_are_todays()
    {
        var names = new List<(int, string)> { (204, "account"), (205, "contact"), (206, "parent row") };
        for (var i = 0; i < KindValues.Length; i++) names.Add((210 + i, "kind " + KindValues[i].Column));
        for (var i = 230; i < 245; i++) names.Add((i, string.Create(CultureInfo.InvariantCulture, $"bind {i}")));
        names.AddRange([(245, "email"), (246, "email type"), (247, "money base"), (248, "email type wrong"), (250, "cosmos row"), (251, "cosmos bulk 1"), (252, "cosmos bulk 2"),
            (253, "nested account")]);
        await using var kit = await StartAsync([.. names]);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var all = names.Select(n => Fixed(n.Item1)).ToList();
        await ForgetAsync(kit, all);
        await ForgetCosmosAsync(kit, all);
        await ForgetStrayAsync(kit);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(204)) { ["name"] = "f6a account" });
            await admin.CreateAsync(new Entity("contact", Fixed(205)) { ["lastname"] = "f6a contact" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(206)) { ["new_name"] = "f6a parent" });

            dump.Section("kinds");
            for (var i = 0; i < KindValues.Length; i++)
            {
                var (column, valid, wrong) = KindValues[i];
                var id = Fixed(210 + i);
                var body = column == KindsId ? $$"""{"{{KindsId}}":"{{id}}"}""" : $$"""{"{{KindsId}}":"{{id}}","{{column}}":{{valid}}}""";
                var (status, _) = await dump.PostAsync($"{column}: valid", KindsSet, body);
                if (status == HttpStatusCode.NoContent)
                {
                    var stored = await admin.RetrieveAsync(Kinds, id, new ColumnSet(column));
                    dump.Text.Append(CoreDump.ValueText("stored " + column, stored.Attributes.TryGetValue(column, out var value) ? value : "(absent)", fixedDates: true));
                }
                await dump.PostAsync($"{column}: wrong type", KindsSet, column == KindsId ? $$"""{"{{column}}":{{wrong}},"new_name":"{{StrayName}}"}""" : $$"""{"{{KindsId}}":"{{id}}","{{column}}":{{wrong}}}""");
            }
            await dump.PostAsync("activitytypecode (EntityName) of email: valid", "emails",
                $$"""{"activityid":"{{Fixed(246)}}","subject":"f6a type","activitytypecode":"email"}""");
            await dump.PostAsync("activitytypecode (EntityName) of email: wrong type", "emails", $$"""{"activityid":"{{Fixed(248)}}","subject":"f6a type","activitytypecode":4202}""");
            await dump.PostAsync("new_money_base (a column the reader writes, the service keeps)", KindsSet,
                $$"""{"{{KindsId}}":"{{Fixed(247)}}","new_money_base":1}""");

            dump.Section("binds");
            var bind = 230;
            async Task BindAsync(string label, string properties)
            {
                var id = Fixed(bind++);
                var (status, _) = await dump.PostAsync(label, KindsSet, $$"""{"{{KindsId}}":"{{id}}",{{properties.Trim()}}}""");
                if (status != HttpStatusCode.NoContent) return;
                var stored = await admin.RetrieveAsync(Kinds, id, new ColumnSet("new_accountid", "new_customerid", "new_parentid"));
                foreach (var column in new[] { "new_accountid", "new_customerid", "new_parentid" })
                    if (stored.Attributes.TryGetValue(column, out var value))
                        dump.Text.Append(CoreDump.ValueText("stored " + column, value));
            }
            await BindAsync("new_accountid@odata.bind /accounts(id)", $$""" "new_accountid@odata.bind":"/accounts({{Fixed(204)}})" """);
            await BindAsync("new_accountid@odata.bind accounts(id)", $$""" "new_accountid@odata.bind":"accounts({{Fixed(204)}})" """);
            await BindAsync("new_accountid@odata.bind full URL", $$""" "new_accountid@odata.bind":"{{fx.BaseUrl}}api/data/v9.2/accounts({{Fixed(204)}})" """);
            await BindAsync("new_customerid_account@odata.bind", $$""" "new_customerid_account@odata.bind":"/accounts({{Fixed(204)}})" """);
            await BindAsync("new_customerid_contact@odata.bind", $$""" "new_customerid_contact@odata.bind":"/contacts({{Fixed(205)}})" """);
            await BindAsync("new_customerid@odata.bind (the column's name)", $$""" "new_customerid@odata.bind":"/accounts({{Fixed(204)}})" """);
            await BindAsync("new_customerid_account@odata.bind to a contact (wrong target set)", $$""" "new_customerid_account@odata.bind":"/contacts({{Fixed(205)}})" """);
            await BindAsync("both Customer navigations", $$""" "new_customerid_account@odata.bind":"/accounts({{Fixed(204)}})","new_customerid_contact@odata.bind":"/contacts({{Fixed(205)}})" """);
            await BindAsync("new_accountid@odata.bind to a contact", $$""" "new_accountid@odata.bind":"/contacts({{Fixed(205)}})" """);
            await BindAsync("new_ParentId@odata.bind", $$""" "new_ParentId@odata.bind":"/{{KindsSet}}({{Fixed(206)}})" """);
            await BindAsync("new_parentid@odata.bind (the logical name)", $$""" "new_parentid@odata.bind":"/{{KindsSet}}({{Fixed(206)}})" """);
            await BindAsync("_new_accountid_value in the body", $$""" "_new_accountid_value":"{{Fixed(204)}}" """);
            await BindAsync("new_accountid without a bind", $$""" "new_accountid":"{{Fixed(204)}}" """);
            await BindAsync("an unknown property", "\"new_nosuch\":1");
            await BindAsync("a bind to an unknown entity set", $$""" "new_accountid@odata.bind":"/nosuchsets({{Fixed(204)}})" """);

            await dump.PostAsync("email POST with parties", "emails", $$"""
                {"activityid":"{{Fixed(245)}}","subject":"f6a email","regardingobjectid_account_email@odata.bind":"/accounts({{Fixed(204)}})","email_activity_parties":[{"participationtypemask":2,"partyid_contact@odata.bind":"/contacts({{Fixed(205)}})"},{"participationtypemask":3,"addressused":"f6a@example.com"}]}
                """.Trim());
            await dump.GetAsync("email after POST", $"emails({Fixed(245)})?$select=subject,_regardingobjectid_value&$expand=email_activity_parties($select=participationtypemask,addressused,_partyid_value)",
                ("Prefer", "odata.include-annotations=\"*\""));
            await dump.PatchAsync("email PATCH with parties", $"emails({Fixed(245)})", $$"""
                {"email_activity_parties":[{"participationtypemask":2,"partyid_account@odata.bind":"/accounts({{Fixed(204)}})"}]}
                """.Trim());
            await dump.GetAsync("email after PATCH", $"emails({Fixed(245)})?$select=subject&$expand=email_activity_parties($select=participationtypemask,addressused,_partyid_value)",
                ("Prefer", "odata.include-annotations=\"*\""));
            await dump.PatchAsync("email PATCH with a party list column", $"emails({Fixed(245)})", """{"to":[]}""");

            dump.Section("elastic");
            var set = kit.Store.GetTable(Cosmos)!.EntitySetName!;
            var key = $"({CosmosId}={Fixed(250)},partitionid='p')";
            await dump.PostAsync("POST with a nested collection (deep insert)", set,
                $$"""{"{{CosmosId}}":"{{Fixed(250)}}","pb_name":"f6a deep","partitionid":"p","new_ed2cosmos_children":[{"pb_name":"f6a child"}]}""");
            await dump.PostAsync("POST with a nested record under the lookup's name", set,
                $$"""{"{{CosmosId}}":"{{Fixed(250)}}","pb_name":"f6a deep","partitionid":"p","new_accountid":{"accountid":"{{Fixed(253)}}","name":"f6a nested"} }""");
            await dump.PostAsync("POST", set, $$"""{"{{CosmosId}}":"{{Fixed(250)}}","pb_name":"f6a cosmos","partitionid":"p","new_accountid@odata.bind":"/accounts({{Fixed(204)}})"}""");
            await dump.PatchAsync("PATCH by key and partition", set + key, """{"pb_name":"f6a cosmos patched","new_whole":7}""");
            await dump.GetAsync("GET by key and partition", set + key + "?$select=pb_name,new_whole,_new_accountid_value");
            await dump.DeleteAsync("DELETE by key and partition", set + key);
            await dump.PostAsync("CreateMultiple with typed Targets", $"{set}/{Ns}.CreateMultiple", $$"""
                {"Targets":[{"@odata.type":"{{Ns}}.{{Cosmos}}","{{CosmosId}}":"{{Fixed(251)}}","pb_name":"f6a bulk 1","partitionid":"p","new_accountid@odata.bind":"/accounts({{Fixed(204)}})"},{"@odata.type":"{{Ns}}.{{Cosmos}}","{{CosmosId}}":"{{Fixed(252)}}","pb_name":"f6a bulk 2","partitionid":"p","new_choice":100000001}]}
                """.Trim());
            await dump.GetAsync("GET a CreateMultiple row", $"{set}({CosmosId}={Fixed(251)},partitionid='p')?$select=pb_name,_new_accountid_value");
        }
        finally
        {
            await StepsAsync(() => ForgetCosmosAsync(kit, all), () => ForgetAsync(kit, all), () => ForgetStrayAsync(kit));
        }
        CoreDump.AssertGolden("writes.txt", Normalize(kit, dump.Text.ToString()), Golden);
    }

    // ==== Queries_are_todays =======================================================================================================

    /// <summary>
    /// Review Focus 2 and 4: <c>$select</c>, <c>$filter</c>, <c>$orderby</c>, <c>$apply</c>, <c>$expand</c> and <c>fetchXml</c> on
    /// <c>new_f6akinds</c>; section <c>hidden</c>: <c>audit.changedata</c> and the party list columns of <c>email</c> on every query path,
    /// and an all-columns GET of an <c>audit</c> row.
    /// </summary>
    [Fact]
    public async Task Queries_are_todays()
    {
        await using var kit = await StartAsync((301, "row q1"), (302, "row q2"), (303, "row q3"), (304, "account"), (305, "account 2"), (310, "audited row"));
        var all = new[] { 301, 302, 303, 304, 305 }.Select(Fixed).ToList();
        var audited = new[] { Fixed(310) };
        await ForgetAsync(kit, all);
        await AuditReadProbeTests.EnsureTableAsync(kit);
        await ForgetAuditedAsync(kit, audited);
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(304)) { ["name"] = "f6a query account" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(301)) { ["new_name"] = "f6a q1", ["new_choice"] = new OptionSetValue(1), ["new_money"] = new Money(10m), ["new_accountid"] = new EntityReference("account", Fixed(304)) });
            // Every row has an account: SQL Server and PostgreSQL order a null differently, so no ordered lookup here is null.
            await admin.CreateAsync(new Entity("account", Fixed(305)) { ["name"] = "f6a query account 2" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(302)) { ["new_name"] = "f6a q2", ["new_choice"] = new OptionSetValue(2), ["new_money"] = new Money(20m), ["new_accountid"] = new EntityReference("account", Fixed(305)) });
            await admin.CreateAsync(new Entity(Kinds, Fixed(303)) { ["new_name"] = "f6a q3", ["new_choice"] = new OptionSetValue(1), ["new_money"] = new Money(5m), ["new_accountid"] = new EntityReference("account", Fixed(304)) });
            const string Mine = "$filter=startswith(new_name,'f6a q')";

            dump.Section("odata");
            await dump.GetAsync("$select of a lookup by _x_value", $"{KindsSet}?$select=_new_accountid_value&{Mine}&$orderby=new_name");
            await dump.GetAsync("$select of a lookup by name", $"{KindsSet}?$select=new_accountid&{Mine}&$orderby=new_name");
            await dump.GetAsync("$filter on a lookup value", $"{KindsSet}?$select=new_name&$filter=_new_accountid_value eq {Fixed(304)}&$orderby=new_name");
            await dump.GetAsync("$filter on a choice", $"{KindsSet}?$select=new_name,new_choice&$filter=startswith(new_name,'f6a q') and new_choice eq 1&$orderby=new_name");
            await dump.GetAsync("$orderby of money", $"{KindsSet}?$select=new_name,new_money&{Mine}&$orderby=new_money desc");
            await dump.GetAsync("$orderby of a lookup", $"{KindsSet}?$select=new_name&{Mine}&$orderby=_new_accountid_value,new_name");
            await dump.GetAsync("$apply groupby a choice, sum of new_money",
                $"{KindsSet}?$apply=filter(startswith(new_name,'f6a q'))/groupby((new_choice),aggregate(new_money with sum as total))");
            await dump.GetAsync("$expand with a nested $select", $"{KindsSet}?$select=new_name&{Mine}&$orderby=new_name&$expand=new_accountid($select=name)");
            await dump.GetAsync("$expand with an unsupported option", $"{KindsSet}?$select=new_name&{Mine}&$expand=new_accountid($top=1)");
            await dump.GetAsync("$expand of a name that is no navigation property", $"{KindsSet}?$select=new_name&{Mine}&$expand=new_name");
            await dump.GetAsync("$expand of a collection-valued navigation", $"accounts({Fixed(304)})?$select=name&$expand=new_account_new_f6akinds($select=new_name)");
            var fetch = $"<fetch><entity name='{Kinds}'><attribute name='new_name'/><attribute name='new_accountid'/><filter><condition attribute='new_name' operator='like' value='f6a q%'/></filter>"
                        + "<order attribute='new_name'/><link-entity name='account' from='accountid' to='new_accountid' alias='acc' link-type='outer'><attribute name='name'/></link-entity></entity></fetch>";
            await dump.GetAsync("fetchXml with a link", $"{KindsSet}?fetchXml={Uri.EscapeDataString(fetch)}", ("Prefer", "odata.include-annotations=\"*\""));

            dump.Section("hidden");
            await AuditedRowAsync(kit, Fixed(310));
            await dump.GetAsync("$select=changedata on audits", "audits?$select=changedata&$top=1");
            static string AuditFetch(string inner) => $"<fetch top='1'><entity name='audit'>{inner}</entity></fetch>";
            await dump.GetAsync("fetchXml: changedata as a column", "audits?fetchXml=" + Uri.EscapeDataString(AuditFetch("<attribute name='changedata'/>")));
            await dump.GetAsync("fetchXml: changedata in a condition",
                "audits?fetchXml=" + Uri.EscapeDataString(AuditFetch("<attribute name='auditid'/><filter><condition attribute='changedata' operator='not-null'/></filter>")));
            await dump.GetAsync("fetchXml: changedata in an order", "audits?fetchXml=" + Uri.EscapeDataString(AuditFetch("<attribute name='auditid'/><order attribute='changedata'/>")));
            await dump.GetAsync("fetchXml: changedata as a link's from",
                $"{KindsSet}?fetchXml=" + Uri.EscapeDataString($"<fetch top='1'><entity name='{Kinds}'><attribute name='new_name'/><link-entity name='audit' from='changedata' to='new_name'/></entity></fetch>"));
            await dump.GetAsync("fetchXml: changedata as a link's to",
                "audits?fetchXml=" + Uri.EscapeDataString(AuditFetch($"<attribute name='auditid'/><link-entity name='{Kinds}' from='new_name' to='changedata'/>")));
            await dump.GetAsync("$select of a party list column", "emails?$select=to&$top=1");
            await dump.GetAsync("fetchXml: a party list column", "emails?fetchXml=" + Uri.EscapeDataString("<fetch top='1'><entity name='email'><attribute name='to'/></entity></fetch>"));
            var auditId = (Guid)(await kit.ScalarAsync($"SELECT auditid FROM data.audit WHERE objectid = '{Fixed(310)}' AND operation = 2"))!;
            await dump.CaseAsync("GET an audit row, all columns (members by name)", HttpMethod.Get, $"audits({auditId})", sortMembers: true);
        }
        finally
        {
            await StepsAsync(() => ForgetAuditedAsync(kit, audited), () => ForgetAsync(kit, all));
        }
        CoreDump.AssertGolden("queries.txt", Normalize(kit, dump.Text.ToString()), Golden);
    }

    // ==== Routes_are_todays ========================================================================================================

    /// <summary>
    /// <c>$ref</c> on a one-to-many and a many-to-many relationship and on a navigation that is no relationship; the file and image
    /// routes of <c>new_f6akinds</c>; delta on <c>new_crgtracked</c>; the cosmos table by key; an unknown entity set.
    /// </summary>
    [Fact]
    public async Task Routes_are_todays()
    {
        await using var kit = await StartAsync((401, "row ref"), (402, "row files"), (404, "account"), (410, "audited row"),
            (420, "tracked a"), (421, "tracked b"), (422, "tracked c"), (430, "cosmos row"), (499, "unknown row"));
        await kit.EnsureTrackedTableAsync();
        await AuditReadProbeTests.EnsureTableAsync(kit);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var all = new[] { 401, 402, 404 }.Select(Fixed).ToList();
        var audited = new[] { Fixed(410) };
        var tracked = new[] { 420, 421, 422 }.Select(Fixed).ToList();
        var cosmos = new[] { Fixed(430) };
        Task CleanAsync() => StepsAsync(() => ForgetAuditedAsync(kit, audited), () => ForgetTrackedAsync(kit, tracked),
            () => ForgetCosmosAsync(kit, cosmos), () => ForgetAsync(kit, all));
        await CleanAsync();
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(404)) { ["name"] = "f6a route account" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(401)) { ["new_name"] = "f6a ref" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(402)) { ["new_name"] = "f6a files" });
            await admin.CreateAsync(new Entity(Audited, Fixed(410)) { ["new_name"] = "f6a ref audited" });
            var auditedSet = kit.Store.GetTable(Audited)!.EntitySetName!;

            dump.Section("ref");
            await dump.PostAsync("POST $ref one-to-many", $"accounts({Fixed(404)})/new_account_new_f6akinds/$ref", $$"""{"@odata.id":"{{KindsSet}}({{Fixed(401)}})"}""");
            await dump.GetAsync("the row after", $"{KindsSet}({Fixed(401)})?$select=_new_accountid_value");
            await dump.DeleteAsync("DELETE $ref one-to-many", $"accounts({Fixed(404)})/new_account_new_f6akinds({Fixed(401)})/$ref");
            await dump.GetAsync("the row after", $"{KindsSet}({Fixed(401)})?$select=_new_accountid_value");
            await dump.PostAsync("POST $ref many-to-many", $"{auditedSet}({Fixed(410)})/{AuditedMany}/$ref", $$"""{"@odata.id":"accounts({{Fixed(404)}})"}""");
            await dump.DeleteAsync("DELETE $ref many-to-many", $"{auditedSet}({Fixed(410)})/{AuditedMany}({Fixed(404)})/$ref");
            await dump.PostAsync("POST $ref on a navigation that is no relationship", $"{KindsSet}({Fixed(401)})/new_accountid/$ref", $$"""{"@odata.id":"accounts({{Fixed(404)}})"}""");
            await dump.DeleteAsync("DELETE $ref on a navigation that is no relationship", $"{KindsSet}({Fixed(401)})/new_ParentId/$ref");

            dump.Section("files");
            var row = $"{KindsSet}({Fixed(402)})";
            await dump.CaseAsync("PATCH new_image", HttpMethod.Patch, row + "/new_image", bytes: Png(), headers: [("x-ms-file-name", "f6a.png")]);
            await dump.GetAsync("GET new_image/$value", row + "/new_image/$value");
            await dump.CaseAsync("PATCH new_file", HttpMethod.Patch, row + "/new_file", bytes: "f6a file content"u8.ToArray(), headers: [("x-ms-file-name", "f6a.txt")]);
            await dump.GetAsync("GET new_file/$value", row + "/new_file/$value");
            await dump.GetAsync("GET new_file", row + "/new_file");
            await dump.GetAsync("GET a navigation property on the file route", row + "/new_accountid");
            await dump.GetAsync("GET a navigation property /$value", row + "/new_ParentId/$value");
            await dump.CaseAsync("PATCH a navigation property on the file route", HttpMethod.Patch, row + "/new_accountid", bytes: [1, 2, 3], headers: [("x-ms-file-name", "f6a.bin")]);
            await dump.GetAsync("GET a column that is no file", row + "/new_name");
            await dump.DeleteAsync("DELETE new_file", row + "/new_file");

            dump.Section("delta");
            var trackedSet = kit.Store.GetTable(Tracked)!.EntitySetName!;
            await admin.CreateAsync(new Entity(Tracked, Fixed(420)) { ["new_name"] = "f6a tracked a" });
            await admin.CreateAsync(new Entity(Tracked, Fixed(421)) { ["new_name"] = "f6a tracked b" });
            var mine = tracked.Select(t => t.ToString("D")).ToHashSet(StringComparer.Ordinal);
            var (_, initial) = await dump.CaseAsync("track-changes (the probe's rows only)", HttpMethod.Get, $"{trackedSet}?$select=new_name",
                headers: [("Prefer", "odata.track-changes")],
                shape: body => JsonNode.Parse(body) is JsonObject o && o["value"] is JsonArray values
                    ? new JsonObject
                    {
                        ["@odata.context"] = o["@odata.context"]?.DeepClone(), ["@odata.deltaLink"] = o["@odata.deltaLink"]?.DeepClone(),
                        ["value"] = new JsonArray([.. values.Where(v => mine.Contains(v?[TrackedId]?.GetValue<string>() ?? ""))
                            .OrderBy(v => v![TrackedId]!.GetValue<string>(), StringComparer.Ordinal).Select(v => v!.DeepClone())]),
                    }.ToJsonString()
                    : body);
            var link = JsonNode.Parse(initial)!["@odata.deltaLink"]!.GetValue<string>();
            var token = Uri.UnescapeDataString(new Uri(link).Query.TrimStart('?').Split('&').Single(p => p.StartsWith("$deltatoken=", StringComparison.Ordinal))["$deltatoken=".Length..]);
            await admin.UpdateAsync(new Entity(Tracked, Fixed(420)) { ["new_name"] = "f6a tracked a2" });
            await admin.DeleteAsync(Tracked, Fixed(421));
            await admin.CreateAsync(new Entity(Tracked, Fixed(422)) { ["new_name"] = "f6a tracked c" });
            await dump.GetAsync("$count with the token", $"{trackedSet}/$count?$deltatoken={Uri.EscapeDataString(token)}");
            await dump.GetAsync("the delta link", link[(link.IndexOf(Api, StringComparison.Ordinal) + Api.Length)..]);

            dump.Section("cosmos");
            var cosmosSet = kit.Store.GetTable(Cosmos)!.EntitySetName!;
            await admin.CreateAsync(new Entity(Cosmos, Fixed(430)) { ["pb_name"] = "f6a cosmos", ["partitionid"] = "p" });
            await dump.GetAsync("GET by key and partition", $"{cosmosSet}({CosmosId}={Fixed(430)},partitionid='p')?$select=pb_name,partitionid");
            await dump.GetAsync("GET by key without partition", $"{cosmosSet}({Fixed(430)})?$select=pb_name,partitionid");
            await dump.GetAsync("GET by key with partitionId", $"{cosmosSet}({Fixed(430)})?partitionId=p&$select=pb_name,partitionid");

            dump.Section("unknown entity set");
            await dump.GetAsync("GET", "nosuchsets");
            await dump.GetAsync("GET by key", $"nosuchsets({Fixed(499)})");
            await dump.PatchAsync("PATCH", $"nosuchsets({Fixed(499)})", """{"name":"x"}""");
            await dump.DeleteAsync("DELETE", $"nosuchsets({Fixed(499)})");
            await dump.GetAsync("$count", "nosuchsets/$count");
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("routes.txt", Normalize(kit, dump.Text.ToString()), Golden);
    }

    // ==== Operations_are_todays ====================================================================================================

    /// <summary>
    /// Review Focus 5: operations that resolve a table by name (entity reference and entity parameters, a custom API output
    /// <c>Entity</c>, InitializeFrom, AddToQueue, AddUserToRecordTeam, CalculateRollupField, RetrieveDuplicates), RetrieveRecordChangeHistory
    /// of a <c>new_f2audited</c> row, and one bound action per <c>*Actions</c> file on an unknown entity set.
    /// </summary>
    [Fact]
    public async Task Operations_are_todays()
    {
        await using var kit = await StartAsync((601, "email"), (602, "row init"), (604, "account"), (605, "queue"), (610, "cosmos bulk"),
            (611, "api record"), (614, "unknown target"), (620, "audited row"), (699, "unknown row"));
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var all = new[] { 601, 602, 604, 605, 611, 612 }.Select(Fixed).ToList();
        var cosmos = new[] { Fixed(610), Fixed(613), Fixed(614) };
        var audited = new[] { Fixed(620) };
        var publisherExisted = await PublisherIdAsync(kit) is not null;
        await AuditReadProbeTests.EnsureTableAsync(kit);
        Task CleanAsync() => StepsAsync(() => RemoveApiAsync(kit, publisherExisted), () => ForgetAuditedAsync(kit, audited),
            () => ForgetCosmosAsync(kit, cosmos), () => ForgetAsync(kit, all));
        await CleanAsync();
        publisherExisted = await PublisherIdAsync(kit) is not null;
        using var client = kit.CreateClient();
        var dump = new Dump(fx, client);
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(604)) { ["name"] = "f6a op account" });
            await admin.CreateAsync(new Entity("email", Fixed(601)) { ["subject"] = "f6a op email" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(602))
            {
                ["new_name"] = "f6a init", ["new_accountid"] = new EntityReference("account", Fixed(604)),
                ["new_customerid"] = new EntityReference("account", Fixed(604)), ["new_choice"] = new OptionSetValue(1),
            });
            await admin.CreateAsync(new Entity("queue", Fixed(605))
            {
                ["name"] = "f6a op queue", ["queueviewtype"] = new OptionSetValue(0), ["queuetypecode"] = new OptionSetValue(1),
            });
            static string Q(string json) => Uri.EscapeDataString(json);

            dump.Section("entity reference parameter");
            foreach (var (label, target) in new[]
                     {
                         ("email by activityid", $$"""{"@odata.type":"{{Ns}}.email","activityid":"{{Fixed(601)}}"}"""),
                         ("an unknown table", $$"""{"@odata.type":"{{Ns}}.new_nosuch","new_nosuchid":"{{Fixed(699)}}"}"""),
                         ("an extra property", $$"""{"@odata.type":"{{Ns}}.email","activityid":"{{Fixed(601)}}","subject":"x"}"""),
                         ("email by emailid", $$"""{"@odata.type":"{{Ns}}.email","emailid":"{{Fixed(601)}}"}"""),
                     })
                await dump.PostAsync("InitializeFileBlocksDownload, Target " + label, "InitializeFileBlocksDownload",
                    $$"""{"Target":{{target}},"FileAttributeName":"new_file"}""");

            dump.Section("entity parameter of CreateMultiple on the elastic table");
            var cosmosSet = kit.Store.GetTable(Cosmos)!.EntitySetName!;
            await dump.PostAsync("typed Targets", $"{cosmosSet}/{Ns}.CreateMultiple",
                $$"""{"Targets":[{"@odata.type":"{{Ns}}.{{Cosmos}}","{{CosmosId}}":"{{Fixed(610)}}","pb_name":"f6a op bulk","partitionid":"p"}]}""");
            await dump.PostAsync("a Target of another table", $"{cosmosSet}/{Ns}.CreateMultiple",
                $$"""{"Targets":[{"@odata.type":"{{Ns}}.{{Kinds}}","{{KindsId}}":"{{Fixed(612)}}","new_name":"f6a op wrong"}]}""");
            await dump.PostAsync("a Target of an unknown table", $"{cosmosSet}/{Ns}.CreateMultiple",
                $$"""{"Targets":[{"@odata.type":"{{Ns}}.new_nosuch","{{CosmosId}}":"{{Fixed(614)}}","new_name":"f6a op unknown"}]}""");
            await dump.PostAsync("a Target without @odata.type", $"{cosmosSet}/{Ns}.CreateMultiple", $$"""{"Targets":[{"{{CosmosId}}":"{{Fixed(613)}}","pb_name":"f6a op untyped","partitionid":"p"}]}""");

            dump.Section("custom API output Entity");
            await CustomApiTestSolution.CreateAsync(admin, new TestApi(ApiName, PluginTypeName: Echo,
                Requests: [("Ent", 3, true, null)], Responses: [("EntOut", 3)]));
            await dump.PostAsync("a record of a known table", ApiName,
                $$"""{"Ent":{"@odata.type":"{{Ns}}.{{Kinds}}","{{KindsId}}":"{{Fixed(611)}}","new_name":"f6a api","new_choice":2,"new_accountid@odata.bind":"/accounts({{Fixed(604)}})","new_customerid_account@odata.bind":"/accounts({{Fixed(604)}})"} }""");
            await dump.PostAsync("a record of an unknown table", ApiName, $$"""{"Ent":{"@odata.type":"{{Ns}}.new_nosuch","new_nosuchid":"{{Fixed(699)}}"} }""");

            dump.Section("InitializeFrom");
            await dump.GetAsync("from an account to new_f6akinds",
                $"InitializeFrom(EntityMoniker=@tid,TargetEntityName=@tn,TargetFieldType=@tt)?@tid={Q($$"""{"@odata.id":"accounts({{Fixed(604)}})"}""")}&@tn='{Kinds}'&@tt=Microsoft.Dynamics.CRM.TargetFieldType'All'");
            await dump.GetAsync("from new_f6akinds to new_f6akinds",
                $"InitializeFrom(EntityMoniker=@tid,TargetEntityName=@tn,TargetFieldType=@tt)?@tid={Q($$"""{"@odata.id":"{{KindsSet}}({{Fixed(602)}})"}""")}&@tn='{Kinds}'&@tt=Microsoft.Dynamics.CRM.TargetFieldType'All'");
            await dump.GetAsync("to an unknown table",
                $"InitializeFrom(EntityMoniker=@tid,TargetEntityName=@tn,TargetFieldType=@tt)?@tid={Q($$"""{"@odata.id":"accounts({{Fixed(604)}})"}""")}&@tn='new_nosuch'&@tt=Microsoft.Dynamics.CRM.TargetFieldType'All'");

            dump.Section("operations with an unknown table");
            await dump.PostAsync("AddToQueue", $"queues({Fixed(605)})/{Ns}.AddToQueue",
                $$"""{"Target":{"@odata.type":"{{Ns}}.new_nosuch","new_nosuchid":"{{Fixed(699)}}"} }""");
            await dump.PostAsync("AddToQueue, an email", $"queues({Fixed(605)})/{Ns}.AddToQueue",
                $$"""{"Target":{"@odata.type":"{{Ns}}.email","activityid":"{{Fixed(601)}}"} }""",
                ("Prefer", "return=representation"));
            await dump.PostAsync("AddUserToRecordTeam", $"systemusers({kit.Caller.UserId})/{Ns}.AddUserToRecordTeam",
                $$"""{"Record":{"@odata.type":"{{Ns}}.new_nosuch","new_nosuchid":"{{Fixed(699)}}"},"TeamTemplate":{"teamtemplateid":"{{Fixed(698)}}"} }""");
            await dump.GetAsync("CalculateRollupField",
                $"CalculateRollupField(Target=@t,FieldName=@f)?@t={Q($$"""{"@odata.id":"new_nosuchs({{Fixed(699)}})"}""")}&@f='new_total'");
            const string Paging = """{"PageNumber":1,"Count":5}""";
            await dump.GetAsync("RetrieveDuplicates, MatchingEntityName an unknown table",
                $"RetrieveDuplicates(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)?@b={Q($$"""{"@odata.type":"{{Ns}}.{{Kinds}}","new_name":"f6a dup"}""")}&@m='new_nosuch'&@p={Q(Paging)}");
            await dump.GetAsync("RetrieveDuplicates, MatchingEntityName new_f6akinds",
                $"RetrieveDuplicates(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)?@b={Q($$"""{"@odata.type":"{{Ns}}.{{Kinds}}","new_name":"f6a dup"}""")}&@m='{Kinds}'&@p={Q(Paging)}");
            await dump.GetAsync("RetrieveDuplicates, BusinessEntity of an unknown table",
                $"RetrieveDuplicates(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)?@b={Q($$"""{"@odata.type":"{{Ns}}.new_nosuch","new_name":"f6a dup"}""")}&@m='{Kinds}'&@p={Q(Paging)}");

            dump.Section("RetrieveRecordChangeHistory");
            await AuditedRowAsync(kit, Fixed(620));
            var auditedSet = kit.Store.GetTable(Audited)!.EntitySetName!;
            await dump.GetAsync("of a new_f2audited row", $"RetrieveRecordChangeHistory(Target=@t)?@t={Q($$"""{"@odata.id":"{{auditedSet}}({{Fixed(620)}})"}""")}");
            await dump.GetAsync("of an unknown table", $"RetrieveRecordChangeHistory(Target=@t)?@t={Q($$"""{"@odata.id":"new_nosuchs({{Fixed(699)}})"}""")}");

            dump.Section("bound actions on an unknown entity set");
            var unknown = $"new_nosuchs({Fixed(699)})";
            await dump.GetAsync("AccessActions: RetrievePrincipalAccess",
                $"{unknown}/{Ns}.RetrievePrincipalAccess(Target=@t)?@t={Q($$"""{"@odata.id":"accounts({{Fixed(604)}})"}""")}");
            await dump.PostAsync("DuplicateDetectionActions: PublishDuplicateRule", $"{unknown}/{Ns}.PublishDuplicateRule", "{}");
            await dump.PostAsync("EmailActions: SendEmail", $"{unknown}/{Ns}.SendEmail", """{"IssueSend":false}""");
            await dump.PostAsync("QueueActions: AddToQueue", $"{unknown}/{Ns}.AddToQueue", $$"""{"Target":{"@odata.type":"{{Ns}}.email","activityid":"{{Fixed(601)}}"} }""");
            await dump.PostAsync("RecordTeamActions: AddUserToRecordTeam", $"{unknown}/{Ns}.AddUserToRecordTeam",
                $$"""{"Record":{"@odata.type":"{{Ns}}.account","accountid":"{{Fixed(604)}}"},"TeamTemplate":{"teamtemplateid":"{{Fixed(698)}}"} }""");
            await dump.PostAsync("RolePrivilegeActions: AddPrivilegesRole", $"{unknown}/{Ns}.AddPrivilegesRole", """{"Privileges":[]}""");
            await dump.PostAsync("ElasticEndpoints: CreateMultiple", $"new_nosuchs/{Ns}.CreateMultiple", """{"Targets":[]}""");
            await dump.PostAsync("ExecuteWorkflow", $"{unknown}/{Ns}.ExecuteWorkflow", $$"""{"EntityId":"{{Fixed(699)}}"}""");
            await dump.PostAsync("a custom API", $"{unknown}/{Ns}.{ApiName}", "{}");
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("operations.txt", Normalize(kit, dump.Text.ToString()), Golden);
    }

    /// <summary>
    /// Removes only what <see cref="CustomApiTestSolution.CreateAsync"/> wrote for <see cref="ApiName"/>: the <c>customapi</c> row
    /// through the organization service (its parameters and properties go with it), and the publisher when this test made it; then
    /// the custom API registry is invalidated. The plug-in type stays for the kit's dispose.
    /// </summary>
    private static async Task RemoveApiAsync(CoreScenarioKit kit, bool publisherExisted)
    {
        var admin = kit.Admin;
        await StepsAsync(
            async () =>
            {
                var query = new QueryExpression("customapi") { ColumnSet = new ColumnSet(false) };
                query.Criteria.AddCondition("uniquename", ConditionOperator.Equal, ApiName);
                foreach (var api in (await admin.RetrieveMultipleAsync(query)).Entities) await admin.DeleteAsync("customapi", api.Id);
            },
            async () =>
            {
                if (!publisherExisted && await PublisherIdAsync(kit) is { } publisher) await admin.DeleteAsync("publisher", publisher);
            },
            () =>
            {
                kit.Services.GetRequiredService<Xrmd.Pipeline.CustomApis.CustomApiRegistry>().Invalidate();
                return Task.CompletedTask;
            });
    }

    private static async Task<Guid?> PublisherIdAsync(CoreScenarioKit kit)
    {
        var query = new QueryExpression("publisher") { ColumnSet = new ColumnSet(false) };
        query.Criteria.AddCondition("uniquename", ConditionOperator.Equal, CustomApiTestSolution.PublisherName);
        return (await kit.Admin.RetrieveMultipleAsync(query)).Entities.Select(e => (Guid?)e.Id).FirstOrDefault();
    }

    // ==== Mcp_answers_are_todays ===================================================================================================

    /// <summary>Review Focus 4 through MCP: <c>query</c> with <c>odata</c> and with <c>fetchXml</c> naming <c>changedata</c>, and <c>create_record</c>.</summary>
    [Fact]
    public async Task Mcp_answers_are_todays()
    {
        await using var kit = await StartAsync((701, "row m1"), (702, "row m2"), (704, "account"), (710, "created row"), (711, "wrong-type row"),
            (720, "audited row"));
        var all = new[] { 701, 702, 704, 710, 711 }.Select(Fixed).ToList();
        var audited = new[] { Fixed(720) };
        await AuditReadProbeTests.EnsureTableAsync(kit);
        Task CleanAsync() => StepsAsync(() => ForgetAuditedAsync(kit, audited), () => ForgetAsync(kit, all));
        await CleanAsync();
        var text = new StringBuilder();
        try
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("account", Fixed(704)) { ["name"] = "f6a mcp account" });
            await admin.CreateAsync(new Entity(Kinds, Fixed(701)) { ["new_name"] = "f6a m1", ["new_choice"] = new OptionSetValue(2), ["new_accountid"] = new EntityReference("account", Fixed(704)) });
            await admin.CreateAsync(new Entity(Kinds, Fixed(702)) { ["new_name"] = "f6a m2", ["new_money"] = new Money(3m) });
            await using var client = await McpTests.ConnectAsync(fx.App, fx.BaseUrl, fx.AdminObjectId);

            async Task CallAsync(string label, string tool, Dictionary<string, object?> args)
            {
                text.Append("--- ").Append(label).Append('\n');
                text.Append("> ").Append(tool).Append(' ').Append(System.Text.Json.JsonSerializer.Serialize(args)).Append('\n');
                var result = await client.CallToolAsync(tool, args);
                text.Append("< isError: ").Append(result.IsError == true ? "true" : "false").Append('\n');
                text.Append("< ").Append(McpTests.Text(result)).Append('\n');
            }

            await CallAsync("query odata with $select and $expand", "query", new()
            {
                ["odata"] = $"{KindsSet}?$select=new_name,new_choice,new_money,_new_accountid_value&$filter=startswith(new_name,'f6a m')&$orderby=new_name&$expand=new_accountid($select=name)",
            });
            await CallAsync("query odata selecting a party list column", "query", new() { ["odata"] = "emails?$select=to&$top=1" });
            await CallAsync("query odata selecting changedata", "query", new() { ["odata"] = "audits?$select=changedata&$top=1" });
            await AuditedRowAsync(kit, Fixed(720));
            await CallAsync("query fetchXml naming changedata (the audit rows of a new_f2audited row)", "query", new()
            {
                ["fetchXml"] = $"<fetch><entity name='audit'><attribute name='auditid'/><attribute name='changedata'/><filter><condition attribute='objectid' operator='eq' value='{Fixed(720)}'/></filter><order attribute='operation'/></entity></fetch>",
            });
            await CallAsync("create_record with a bind", "create_record", new()
            {
                ["table"] = Kinds,
                ["data"] = new Dictionary<string, object?>
                {
                    [KindsId] = Fixed(710).ToString(), ["new_name"] = "f6a mcp created", ["new_choice"] = 1,
                    ["new_accountid@odata.bind"] = $"/accounts({Fixed(704)})", ["new_customerid_account@odata.bind"] = $"/accounts({Fixed(704)})",
                },
            });
            var stored = await admin.RetrieveAsync(Kinds, Fixed(710), new ColumnSet("new_name", "new_choice", "new_accountid", "new_customerid"));
            text.Append(CoreDump.ValueText("stored", stored.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal).ToDictionary(a => a.Key, a => a.Value)));
            await CallAsync("create_record with a wrong-type value", "create_record", new()
            {
                ["table"] = Kinds, ["data"] = new Dictionary<string, object?> { [KindsId] = Fixed(711).ToString(), ["new_int"] = "x" },
            });
            await CallAsync("create_record on an unknown table", "create_record", new()
            {
                ["table"] = "new_nosuch", ["data"] = new Dictionary<string, object?> { ["new_name"] = "x" },
            });
        }
        finally
        {
            await CleanAsync();
        }
        CoreDump.AssertGolden("mcp.txt", Normalize(kit, text.ToString()), Golden);
    }

    // ==== Metadata_helpers_answer_alike ============================================================================================

    /// <summary>Decision 2's pairs of an SDK view class and a model class: an instance is of the one exactly when its twin is of the other.</summary>
    private static readonly (Type Sdk, Type Model)[] ClassPairs =
    [
        (typeof(StringAttributeMetadata), typeof(TextColumn)), (typeof(MemoAttributeMetadata), typeof(MemoColumn)),
        (typeof(IntegerAttributeMetadata), typeof(IntegerColumn)), (typeof(BigIntAttributeMetadata), typeof(BigIntColumn)),
        (typeof(DecimalAttributeMetadata), typeof(DecimalColumn)), (typeof(DoubleAttributeMetadata), typeof(DoubleColumn)),
        (typeof(MoneyAttributeMetadata), typeof(MoneyColumn)), (typeof(BooleanAttributeMetadata), typeof(BooleanColumn)),
        (typeof(DateTimeAttributeMetadata), typeof(DateTimeColumn)), (typeof(UniqueIdentifierAttributeMetadata), typeof(UniqueIdentifierColumn)),
        (typeof(ImageAttributeMetadata), typeof(ImageColumn)), (typeof(FileAttributeMetadata), typeof(FileColumn)),
        (typeof(LookupAttributeMetadata), typeof(LookupColumn)), (typeof(EnumAttributeMetadata), typeof(ChoiceColumnBase)),
        (typeof(PicklistAttributeMetadata), typeof(ChoiceColumn)), (typeof(StateAttributeMetadata), typeof(StateColumn)),
        (typeof(StatusAttributeMetadata), typeof(StatusColumn)), (typeof(MultiSelectPicklistAttributeMetadata), typeof(MultiChoiceColumn)),
        (typeof(EntityNameAttributeMetadata), typeof(EntityNameColumn)), (typeof(ManagedPropertyAttributeMetadata), typeof(ManagedPropertyColumn)),
    ];

    /// <summary>
    /// For every table and column of the live store, the SDK view's class and the model column's class are a pair of Decision 2 (and
    /// a column of no listed class is a base <c>AttributeMetadata</c> and a base <c>ColumnDefinition</c>), the <c>AttributeType</c> names
    /// are equal, and each metadata helper the Web API calls answers alike on the SDK view and on the model.
    /// </summary>
    [Fact]
    public async Task Metadata_helpers_answer_alike()
    {
        await using var kit = await StartAsync();
        var store = kit.Store;
        var sdkRelationships = store.GetOneToManyRelationships();
        var modelRelationships = store.GetOneToManyDefinitions();
        var failures = new List<string>();
        var columns = 0;
        foreach (var table in store.GetAllTables())
        {
            var view = table.SdkView();
            if (view.GetType() != typeof(EntityMetadata)) failures.Add($"{table.LogicalName}: view class {view.GetType().Name}");
            if (SdkSystemAttributes.PrimaryIdName(view) != SystemAttributes.PrimaryIdName(table)) failures.Add($"{table.LogicalName}: PrimaryIdName");
            if (SdkElasticTables.IsElastic(view) != ElasticTables.IsElastic(table)) failures.Add($"{table.LogicalName}: IsElastic");
            if (!ReferenceEquals(view.ToModel(), table)) failures.Add($"{table.LogicalName}: ToModel is not the store's instance");
            var modelColumns = table.Attributes ?? [];
            var sdkColumns = modelColumns.Select(c => table.SdkView(c)).ToList();
            foreach (var (column, sdk) in modelColumns.Zip(sdkColumns))
            {
                columns++;
                var at = $"{table.LogicalName}.{column.LogicalName}";
                foreach (var (sdkType, modelType) in ClassPairs)
                    if (sdkType.IsInstanceOfType(sdk) != modelType.IsInstanceOfType(column))
                        failures.Add($"{at}: {sdk.GetType().Name} is {(sdkType.IsInstanceOfType(sdk) ? "" : "not ")}{sdkType.Name}, {column.GetType().Name} is {(modelType.IsInstanceOfType(column) ? "" : "not ")}{modelType.Name}");
                if (!ClassPairs.Any(p => p.Sdk == sdk.GetType()) && (sdk.GetType() != typeof(AttributeMetadata) || column.GetType() != typeof(ColumnDefinition)))
                    failures.Add($"{at}: unpaired classes {sdk.GetType().Name} / {column.GetType().Name}");
                if ((sdk.AttributeType?.ToString() ?? "") != (column.AttributeType?.ToString() ?? ""))
                    failures.Add($"{at}: AttributeType {sdk.AttributeType} / {column.AttributeType}");
                void Same(string helper, bool viaSdk, bool viaModel)
                {
                    if (viaSdk != viaModel) failures.Add($"{at}: {helper} {viaSdk} / {viaModel}");
                }
                Same("IsPartyList", SdkActivitySchema.IsPartyList(sdk), ActivitySchema.IsPartyList(column));
                Same("IsManagedLookup", SdkActivitySchema.IsManagedLookup(sdk), ActivitySchema.IsManagedLookup(column));
                Same("IsCustomer", SdkCustomerColumns.IsCustomer(sdk), CustomerColumns.IsCustomer(column));
                Same("IsStoredCompanion", SdkFileColumns.IsStoredCompanion(sdk), FileColumns.IsStoredCompanion(column));
                Same("IsStoredCompanion(siblings)", SdkFileColumns.IsStoredCompanion(sdk, sdkColumns), FileColumns.IsStoredCompanion(column, modelColumns));
                Same("IsUrlCompanion", SdkFileColumns.IsUrlCompanion(sdk), FileColumns.IsUrlCompanion(column));
                Same("IsAttachmentObjectId", SdkFileColumns.IsAttachmentObjectId(sdk), FileColumns.IsAttachmentObjectId(column));
                Same("IsPolymorphicLookup", SdkTypeMapping.IsPolymorphicLookup(sdk), TypeMapping.IsPolymorphicLookup(column));
                if (sdk is LookupAttributeMetadata sdkLookup && column is LookupColumn lookup)
                {
                    if (!(sdkLookup.Targets ?? []).SequenceEqual(lookup.Targets ?? [])) failures.Add($"{at}: Targets");
                    foreach (var (form, sdkForm, modelForm) in new (string, IEnumerable<OneToManyRelationshipMetadata>?, IEnumerable<OneToManyRelationship>?)[]
                             {
                                 ("the store's relationships", sdkRelationships, modelRelationships), ("no relationships", null, null),
                             })
                    {
                        var viaSdk = SdkEntityMetadataExtensions.ReferencingNavigationName(view, sdkLookup, sdkForm);
                        var viaModel = EntityMetadataExtensions.ReferencingNavigationName(table, lookup, modelForm);
                        if (viaSdk != viaModel) failures.Add($"{at}: ReferencingNavigationName with {form} {viaSdk} / {viaModel}");
                        var sdkNames = string.Join(",", SdkEntityMetadataExtensions.CustomerNavigations(view, sdkLookup, sdkForm).Select(n => n.Name + ">" + n.Target));
                        var modelNames = string.Join(",", EntityMetadataExtensions.CustomerNavigations(table, lookup, modelForm).Select(n => n.Name + ">" + n.Target));
                        if (sdkNames != modelNames) failures.Add($"{at}: CustomerNavigations with {form} {sdkNames} / {modelNames}");
                    }
                }
            }
        }
        output.WriteLine($"{store.GetAllTables().Count} tables, {columns} columns, {sdkRelationships.Count} one-to-many relationships");
        failures.Should().BeEmpty();
    }

    // ==== Odata_layer_names_no_sdk_metadata_type ===================================================================================

    /// <summary>The types of S.2f6a Task 2 whose members take, return or hold table, column and relationship definitions.</summary>
    private static readonly Type[] ModelLayerTypes =
        new[]
        {
            "ODataEdmModelBuilder", "ODataExpand", "WebApiHiddenAttributes", "ODataQueryParser", "ODataJson", "EntityCollectionJson",
            "EntitySetController", "DeltaQuery", "ElasticEndpoints", "RefController", "FileEndpoints",
        }.Select(name => typeof(Xrmd.WebApi.ODataJson).Assembly.GetType("Xrmd.WebApi." + name, throwOnError: true)!).ToArray();

    /// <summary>
    /// No parameter, return, field or property type of a member (public or not, of the type or of a type nested in it) of the OData
    /// layer and the entity-set routes is, or is built of (array, generic argument, tuple element), a type of
    /// <c>Microsoft.Xrm.Sdk.Metadata</c>.
    /// </summary>
    [Fact]
    public void Odata_layer_names_no_sdk_metadata_type()
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        static bool IsSdkMetadata(Type type)
        {
            if (type.HasElementType) return IsSdkMetadata(type.GetElementType()!);
            if (type.Namespace == "Microsoft.Xrm.Sdk.Metadata") return true;
            return type.IsGenericType && !type.IsGenericTypeDefinition && type.GetGenericArguments().Any(IsSdkMetadata);
        }
        static IEnumerable<Type> WithNested(Type type) => type.GetNestedTypes(All).SelectMany(WithNested).Prepend(type);

        var failures = new List<string>();
        foreach (var type in ModelLayerTypes.SelectMany(WithNested))
        {
            foreach (var member in type.GetMembers(All))
            {
                var at = $"{type.FullName}.{member.Name}";
                IEnumerable<Type> types = member switch
                {
                    MethodInfo method => method.GetParameters().Select(p => p.ParameterType).Append(method.ReturnType),
                    ConstructorInfo constructor => constructor.GetParameters().Select(p => p.ParameterType),
                    FieldInfo field => [field.FieldType],
                    PropertyInfo property => property.GetIndexParameters().Select(p => p.ParameterType).Append(property.PropertyType),
                    _ => [],
                };
                failures.AddRange(types.Where(IsSdkMetadata).Select(t => $"{at}: {t}"));
            }
        }
        failures.Distinct().Should().BeEmpty();
    }
}
