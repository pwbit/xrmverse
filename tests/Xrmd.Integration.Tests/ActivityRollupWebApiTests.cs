using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Metadata;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>
/// X.19a task 5: the Web API action <c>POST xrmverse_RetrieveActivityRollup</c> (<c>ActivityRollupAction</c>): the JSON
/// body read as the core message's parameters, the answer written as <c>Activities</c>, <c>NextCursor</c> and <c>Coverage</c> with the
/// formatted values when the caller asks for them, the action and its complex types in <c>$metadata</c>, the refusals as 400 with the
/// core's texts, the action inside <c>$batch</c>, and a GET answered as for the other POST-only actions. The Web API tests of X.18's action
/// live in its feature class (<c>EnvironmentVariableSecretReadTests</c>), not in the probe classes, so these live in a class of their own.
/// </summary>
[Collection("xrmd")]
public sealed class ActivityRollupWebApiTests(XrmdFixture fx) : ActivityRollupWebApiTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class ActivityRollupWebApiPostgresTests(PostgresFixture fx) : ActivityRollupWebApiTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class ActivityRollupWebApiTestsBase(XrmdFixture fx) : IAsyncLifetime
{
    private const string Api = "/api/data/v9.2/";
    private const string Action = "xrmverse_RetrieveActivityRollup";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Formatted = "@OData.Community.Display.V1.FormattedValue";

    private readonly string _tag = "arw" + Guid.NewGuid().ToString("N")[..8];
    private int _names;

    private IServiceProvider Services => fx.App.Services;
    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    public Task InitializeAsync() => SetSettingAsync(null);

    public Task DisposeAsync() => SetSettingAsync(null);

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task InSessionAsync(Func<DataSession, Task> work)
    {
        await using var conn = await Services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        await work(new DataSession(conn, null));
    }

    private async Task SetSettingAsync(string? value)
    {
        await InSessionAsync(async s =>
        {
            await using var cmd = s.Command($"DELETE FROM {s.DataTable(AppModuleSchema.OrganizationSetting)} WHERE settingdefinitionid = @id");
            cmd.AddParameter("@id", DbType.Guid, AppModuleSchema.ActivityRollupProfilesId);
            await cmd.ExecuteNonQueryAsync();
        });
        if (value is null) return;
        await Admin.CreateAsync(new Entity(AppModuleSchema.OrganizationSetting)
        {
            ["uniquename"] = AppModuleSchema.ActivityRollupProfiles, ["displayname"] = AppModuleSchema.ActivityRollupProfiles, ["value"] = value,
            ["settingdefinitionid"] = new EntityReference(AppModuleSchema.SettingDefinition, AppModuleSchema.ActivityRollupProfilesId),
        });
    }

    /// <summary>Publishes one profile file holding <paramref name="profiles"/> and names it in the setting.</summary>
    private async Task UseProfilesAsync(params string[] profiles)
    {
        var name = $"{_tag}_{++_names}.json";
        await Admin.CreateAsync(new Entity("webresource")
        {
            ["name"] = name, ["displayname"] = name, ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"profiles":[{{string.Join(",", profiles)}}]}""")),
        });
        await SetSettingAsync($"[\"{name}\"]");
    }

    private static string Profile(string name) =>
        $$"""{"name":"{{name}}","version":1,"rootTable":"account","allowedModes":["Direct","Related"],"paths":[[{"relationship":"contact_customer_accounts"}]]}""";

    private Task<Guid> AccountAsync() => Admin.CreateAsync(new Entity("account") { ["name"] = $"{_tag} account" });

    private Task<Guid> ContactAsync(Guid account) =>
        Admin.CreateAsync(new Entity("contact") { ["firstname"] = "Rollup", ["lastname"] = _tag, ["parentcustomerid"] = new EntityReference("account", account) });

    private Task<Guid> ActivityAsync(string table, EntityReference regarding, string subject, string? description = null)
    {
        var activity = new Entity(table) { ["subject"] = $"{_tag} {subject}", ["regardingobjectid"] = regarding };
        if (description is not null) activity["description"] = description;
        return Admin.CreateAsync(activity);
    }

    /// <summary>Sets <c>modifiedon</c> of the pointer rows (what the rollup reads and orders by).</summary>
    private Task SetModifiedOnAsync(DateTime utc, params Guid[] activities) => InSessionAsync(async s =>
    {
        foreach (var id in activities)
        {
            await using var cmd = s.Command($"UPDATE {s.DataTable("activitypointer")} SET modifiedon = @m WHERE activityid = @id");
            cmd.AddParameter("@m", DbType.DateTime2, utc);
            cmd.AddParameter("@id", DbType.Guid, id);
            await cmd.ExecuteNonQueryAsync();
        }
    });

    private HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        return request;
    }

    /// <summary>The action with <paramref name="body"/> (raw JSON), with <c>Prefer</c> when given.</summary>
    private async Task<(HttpStatusCode Status, JsonNode? Body, string Text)> PostAsync(string body, string? prefer = null)
    {
        using var request = Authorized(HttpMethod.Post, Action);
        if (prefer is not null) request.Headers.TryAddWithoutValidation("Prefer", prefer);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await fx.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    private static string Target(Guid account) => $$"""{"@odata.type":"{{Ns}}.account","accountid":"{{account}}"}""";

    private static string? ErrorMessage(JsonNode? body) => body?["error"]?["message"]?.GetValue<string>();

    private static readonly string[] ItemProperties =
        ["ActivityId", "ActivityTypeCode", "Subject", "Description", "ModifiedOn", "StateCode", "StatusCode", "OwnerId", "Regarding"];

    // ---- the answer ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Post_returns_page_and_coverage()
    {
        var root = await AccountAsync();
        var contact = await ContactAsync(root);
        var email = await ActivityAsync("email", new EntityReference("account", root), "email", "Body");
        var task = await ActivityAsync("task", new EntityReference("account", root), "task");
        var call = await ActivityAsync("phonecall", new EntityReference("contact", contact), "call");
        await SetModifiedOnAsync(new DateTime(2026, 5, 3, 10, 0, 0, DateTimeKind.Utc), email);
        await SetModifiedOnAsync(new DateTime(2026, 5, 2, 10, 0, 0, DateTimeKind.Utc), call);
        await SetModifiedOnAsync(new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), task);
        var profile = $"{_tag}_p";
        await UseProfilesAsync(Profile(profile));

        var body = $$"""{"Target":{{Target(root)}},"Profile":"{{profile}}","Mode":"Related","PageSize":2}""";
        var (status, json, text) = await PostAsync(body, "odata.include-annotations=\"*\"");

        status.Should().Be(HttpStatusCode.OK, text);
        json!["@odata.context"]!.GetValue<string>().Should().EndWith($"$metadata#{Ns}.xrmverse_RetrieveActivityRollupResponse");
        json.AsObject().Select(p => p.Key).Should().Equal("@odata.context", "Activities", "NextCursor", "Coverage");
        var activities = json["Activities"]!.AsArray();
        activities.Select(a => Guid.Parse(a!["ActivityId"]!.GetValue<string>())).Should().Equal(email, call);

        var first = activities[0]!.AsObject();
        first.Select(p => p.Key).Where(k => !k.Contains('@')).Should().Equal(ItemProperties);
        first["ActivityTypeCode"]!.GetValue<string>().Should().Be("email");
        first["Subject"]!.GetValue<string>().Should().Be($"{_tag} email");
        first["Description"]!.GetValue<string>().Should().Be("Body");
        first["ModifiedOn"]!.GetValue<string>().Should().Be("2026-05-03T10:00:00Z");
        first["StateCode"]!.GetValue<int>().Should().Be(0);
        first["StatusCode"]!.GetValue<int>().Should().BeGreaterThan(0);
        first["StatusCode" + Formatted]!.GetValue<string>().Should().NotBeNullOrEmpty();
        var owner = Guid.Parse(first["OwnerId"]!.GetValue<string>());
        owner.Should().NotBeEmpty();
        first["OwnerId" + Formatted]!.GetValue<string>().Should().Be(XrmdFixture.AdminName);
        first["Regarding"]!["LogicalName"]!.GetValue<string>().Should().Be("account");
        Guid.Parse(first["Regarding"]!["Id"]!.GetValue<string>()).Should().Be(root);
        activities[1]!["Regarding"]!["LogicalName"]!.GetValue<string>().Should().Be("contact");
        activities[1]!["Description"].Should().BeNull("an absent pointer value is written as null");
        activities[1]!.AsObject().ContainsKey("Description").Should().BeTrue();

        var cursor = json["NextCursor"]!.GetValue<string>();
        cursor.Should().NotBeNullOrEmpty();
        var coverage = json["Coverage"]!.AsObject();
        coverage.Select(p => p.Key).Should().Equal("Mode", "Profile", "ProfileHash", "RelatedRecords", "LimitReached", "HasMore");
        coverage["Mode"]!.GetValue<string>().Should().Be("Related");
        coverage["Profile"]!.GetValue<string>().Should().Be(profile);
        coverage["ProfileHash"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        coverage["RelatedRecords"]!.GetValue<int>().Should().Be(1);
        coverage["LimitReached"]!.GetValue<bool>().Should().BeFalse();
        coverage["HasMore"]!.GetValue<bool>().Should().BeTrue();

        // The next page, without the preference: no annotation; the last page has a null cursor.
        var next = $$"""{"Target":{{Target(root)}},"Profile":"{{profile}}","Mode":"Related","PageSize":2,"Cursor":"{{cursor}}"}""";
        (status, json, text) = await PostAsync(next);
        status.Should().Be(HttpStatusCode.OK, text);
        json!["Activities"]!.AsArray().Select(a => Guid.Parse(a!["ActivityId"]!.GetValue<string>())).Should().Equal(task);
        json["Activities"]![0]!.AsObject().Select(p => p.Key).Should().Equal(ItemProperties);
        json.AsObject().ContainsKey("NextCursor").Should().BeTrue();
        json["NextCursor"].Should().BeNull();
        json["Coverage"]!["HasMore"]!.GetValue<bool>().Should().BeFalse();

        // Direct without a profile: Profile and ProfileHash null; ActivityTypes and the dates are read.
        var direct = $$"""
            {"Target":{{Target(root)}},"ActivityTypes":["task","email"],"ModifiedFrom":"2026-05-01T00:00:00Z","ModifiedTo":"2026-05-03T00:00:00+00:00"}
            """;
        (status, json, text) = await PostAsync(direct);
        status.Should().Be(HttpStatusCode.OK, text);
        json!["Activities"]!.AsArray().Select(a => Guid.Parse(a!["ActivityId"]!.GetValue<string>())).Should().Equal(task);
        json["Coverage"]!["Mode"]!.GetValue<string>().Should().Be("Direct");
        json["Coverage"]!.AsObject().ContainsKey("Profile").Should().BeTrue();
        json["Coverage"]!["Profile"].Should().BeNull();
        json["Coverage"]!["ProfileHash"].Should().BeNull();
        json["Coverage"]!["RelatedRecords"]!.GetValue<int>().Should().Be(0);
    }

    // ---- $metadata -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Metadata_declares_action()
    {
        using var request = Authorized(HttpMethod.Get, "$metadata");
        using var response = await fx.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var csdl = XDocument.Parse(text);
        XNamespace edm = "http://docs.oasis-open.org/odata/ns/edm";
        var schema = csdl.Descendants(edm + "Schema").Single(s => (string?)s.Attribute("Namespace") == Ns);

        var action = schema.Elements(edm + "Action").Should().ContainSingle(a => (string?)a.Attribute("Name") == Action).Which;
        ((string?)action.Attribute("IsBound") ?? "false").Should().Be("false");
        action.Elements(edm + "Parameter").Select(p => ((string?)p.Attribute("Name"), (string?)p.Attribute("Type"), (string?)p.Attribute("Nullable")))
            .Should().Equal(
                ("Target", $"{Ns}.crmbaseentity", "false"), ("Profile", "Edm.String", null), ("Mode", "Edm.String", null),
                ("ActivityTypes", "Collection(Edm.String)", "false") /* Nullable of a collection: its items */,
                ("ModifiedFrom", "Edm.DateTimeOffset", null), ("ModifiedTo", "Edm.DateTimeOffset", null), ("PageSize", "Edm.Int32", null),
                ("Cursor", "Edm.String", null));
        action.Element(edm + "ReturnType")!.Attribute("Type")!.Value.Should().Be($"{Ns}.xrmverse_RetrieveActivityRollupResponse");

        IEnumerable<(string?, string?)> Properties(string type) =>
            schema.Elements(edm + "ComplexType").Should().ContainSingle(t => (string?)t.Attribute("Name") == type).Which
                .Elements(edm + "Property").Select(p => ((string?)p.Attribute("Name"), (string?)p.Attribute("Type")));
        Properties("xrmverse_RetrieveActivityRollupResponse").Should().Equal(
            ("Activities", $"Collection({Ns}.xrmverse_ActivityRollupItem)"), ("NextCursor", "Edm.String"),
            ("Coverage", $"{Ns}.xrmverse_ActivityRollupCoverage"));
        Properties("xrmverse_ActivityRollupItem").Should().Equal(
            ("ActivityId", "Edm.Guid"), ("ActivityTypeCode", "Edm.String"), ("Subject", "Edm.String"), ("Description", "Edm.String"),
            ("ModifiedOn", "Edm.DateTimeOffset"), ("StateCode", "Edm.Int32"), ("StatusCode", "Edm.Int32"), ("OwnerId", "Edm.Guid"),
            ("Regarding", $"{Ns}.xrmverse_ActivityRollupRegarding"));
        Properties("xrmverse_ActivityRollupRegarding").Should().Equal(("LogicalName", "Edm.String"), ("Id", "Edm.Guid"));
        Properties("xrmverse_ActivityRollupCoverage").Should().Equal(
            ("Mode", "Edm.String"), ("Profile", "Edm.String"), ("ProfileHash", "Edm.String"), ("RelatedRecords", "Edm.Int32"),
            ("LimitReached", "Edm.Boolean"), ("HasMore", "Edm.Boolean"));

        csdl.Descendants(edm + "ActionImport").Should().ContainSingle(i => (string?)i.Attribute("Name") == Action)
            .Which.Attribute("Action")!.Value.Should().Be($"{Ns}.{Action}");
    }

    // ---- refusals ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Bad_body_is_400_with_text()
    {
        var root = await AccountAsync();
        var target = Target(root);
        await UseProfilesAsync(Profile($"{_tag}_p"));

        (string Body, string Message)[] cases =
        [
            ("{}", $"Required parameter 'Target' of request '{Action}' is missing or is not a record reference."),
            ($$"""{"Target":{{target}},"Bogus":1}""", $"The parameter 'Bogus' in the request payload is not a valid parameter for the operation '{Action}'."),
            ($"{{\"Target\":{{\"@odata.type\":\"{Ns}.account\"}}}}", $"The parameter 'Target' of operation '{Action}' must carry its key 'accountid'."),
            ($$"""{"Target":{{target}},"PageSize":1.5}""", $"The parameter 'PageSize' of operation '{Action}' must be an Edm.Int32."),
            ($$"""{"Target":{{target}},"PageSize":"10"}""", $"The parameter 'PageSize' of operation '{Action}' must be an Edm.Int32."),
            ($$"""{"Target":{{target}},"PageSize":0}""", "PageSize must be between 1 and 100."),
            ($$"""{"Target":{{target}},"Mode":"Related"}""", "Mode 'Related' needs a profile."),
            ($$"""{"Target":{{target}},"Mode":"Everything","Profile":"x"}""", "Parameter 'Mode' must be 'Direct', 'Related' or 'Extended', not 'Everything'."),
            ($$"""{"Target":{{target}},"Profile":"{{_tag}}_none","Mode":"Related"}""",
                $"Profile '{_tag}_none' is not defined in the web resources of the setting xrmverse_ActivityRollupProfiles."),
            ($$"""{"Target":{{target}},"Profile":"{{_tag}}_p","Mode":"Extended"}""", $"Activity rollup profile '{_tag}_p' does not allow mode 'Extended'."),
            ($$"""{"Target":{{target}},"ActivityTypes":["account"]}""", "'account' is not an activity table."),
            ($$"""{"Target":{{target}},"ActivityTypes":"task"}""", $"The parameter 'ActivityTypes' of operation '{Action}' must be a Collection(Edm.String)."),
            ($$"""{"Target":{{target}},"ModifiedFrom":"yesterday"}""", $"The parameter 'ModifiedFrom' of operation '{Action}' must be an Edm.DateTimeOffset."),
            ($$"""{"Target":{{target}},"Cursor":"not-a-cursor"}""",
                "The cursor is not valid for this request (expired, changed request or another user); start again without a cursor."),
            ($$"""{"Target":{{target}},"Profile":5}""", $"The parameter 'Profile' of operation '{Action}' must be an Edm.String."),
        ];
        foreach (var (body, message) in cases)
        {
            var (status, json, text) = await PostAsync(body);
            status.Should().Be(HttpStatusCode.BadRequest, body + " → " + text);
            ErrorMessage(json).Should().Be(message, body);
        }
    }

    // ---- $batch --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Batch_request_works()
    {
        var root = await AccountAsync();
        var task = await ActivityAsync("task", new EntityReference("account", root), "batched");
        const string boundary = "batch_arw";
        var body = $"--{boundary}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n" +
                   $"POST {Action} HTTP/1.1\r\nContent-Type: application/json\r\n\r\n" +
                   "{\"Target\":" + Target(root) + "}" + "\r\n" + $"--{boundary}--\r\n";
        using var request = Authorized(HttpMethod.Post, "$batch");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed; boundary={boundary}");

        using var response = await fx.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        Regex.Matches(text, @"HTTP/1\.1 (\d{3})").Select(m => m.Groups[1].Value).Should().Equal("200");
        var json = JsonNode.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)])!;
        json["@odata.context"]!.GetValue<string>().Should().EndWith($"$metadata#{Ns}.xrmverse_RetrieveActivityRollupResponse");
        json["Activities"]!.AsArray().Select(a => Guid.Parse(a!["ActivityId"]!.GetValue<string>())).Should().Equal(task);
        json["Coverage"]!["Mode"]!.GetValue<string>().Should().Be("Direct");
    }

    /// <summary>X.19a final review m3: inside a change set the action is refused (400) by the change set guard, the whole batch with it.</summary>
    [Fact]
    public async Task Change_set_refuses_the_action()
    {
        var root = await AccountAsync();
        const string batch = "batch_arwcs", changeSet = "changeset_arwcs";
        var body = $"--{batch}\r\nContent-Type: multipart/mixed; boundary={changeSet}\r\n\r\n" +
                   $"--{changeSet}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" +
                   $"POST {Action} HTTP/1.1\r\nContent-Type: application/json\r\n\r\n" +
                   "{\"Target\":" + Target(root) + "}\r\n" + $"--{changeSet}--\r\n" + $"--{batch}--\r\n";
        using var request = Authorized(HttpMethod.Post, "$batch");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed; boundary={batch}");

        using var response = await fx.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        Regex.Matches(text, @"HTTP/1\.1 (\d{3})").Select(m => m.Groups[1].Value).Should().Equal("400");
        var json = JsonNode.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)])!;
        json["error"]!["code"]!.GetValue<string>().Should().Be("0x80040203");
        json["error"]!["message"]!.GetValue<string>().Should().Be(
            $"The request 'POST {Api}{Action}' cannot run in a change set: only record writes, $ref and actions can.");
    }

    // ---- GET -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_is_405_or_404_as_other_actions()
    {
        async Task<(HttpStatusCode Status, string? Code)> GetAsync(string action)
        {
            using var request = Authorized(HttpMethod.Get, action);
            using var response = await fx.Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text)?["error"]?["code"]?.GetValue<string>());
        }

        // What a POST-only action of the platform answers to a GET today (X.18's action, then a solution action).
        var secret = await GetAsync("RetrieveEnvironmentVariableSecretValue");
        var publish = await GetAsync("PublishAllXml");
        publish.Should().Be(secret);
        secret.Should().Be((HttpStatusCode.NotFound, "0x80060888"), "today the entity set route answers the name as an unknown segment");

        (await GetAsync(Action)).Should().Be(secret);
    }
}
