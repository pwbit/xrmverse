using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Pipeline.CustomApis;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c3b, Decisions 6 and 7: the parameters <see cref="CustomApiJson"/> reads for the model request <c>CustomApiEndpoints</c> sends
/// through the organization service's model door are the model twins of the parameters the route read before
/// (<see cref="SdkMessages.ToModel(OrganizationRequest)"/> of a request holding today's SDK values, written here): the same keys in the
/// same order, equal values of the same CLR types. The response writer keeps, for every value a step can put in a record of an unknown
/// table, the text the SDK value writer gave its SDK twin. The API is the probes' <c>xt_f6c3b_all</c> (one request parameter of each
/// of the thirteen types, <c>Text</c> required); the tables are <c>account</c> and <c>contact</c>.
/// </summary>
public class CustomApiDoorRequestTests
{
    private static readonly Guid Id = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c3b401");
    private static readonly Guid Other = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c3b402");
    private static readonly Guid GuidValue = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c3b0b0");

    private static readonly EntityMetadata Account = ActionRecordReaderTests.Entity("account", "accounts", null,
        new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 });

    private static readonly EntityMetadata Contact = ActionRecordReaderTests.Entity("contact", "contacts", null,
        new StringAttributeMetadata { LogicalName = "firstname", MaxLength = 100 });

    private static readonly FakeStore Store = new(Account, Contact);

    private static readonly (string Name, CustomApiType Type)[] AllTypes =
    [
        ("Bool", CustomApiType.Boolean), ("Date", CustomApiType.DateTime), ("Dec", CustomApiType.Decimal), ("Ent", CustomApiType.Entity),
        ("Ents", CustomApiType.EntityCollection), ("Ref", CustomApiType.EntityReference), ("Flt", CustomApiType.Float),
        ("Int", CustomApiType.Integer), ("Cash", CustomApiType.Money), ("Pick", CustomApiType.Picklist), ("Text", CustomApiType.String),
        ("Texts", CustomApiType.StringArray), ("Id", CustomApiType.Guid),
    ];

    /// <summary>The probes' <c>xt_f6c3b_all</c>: one request parameter of each type, <c>Text</c> required, the others optional.</summary>
    private static CustomApiDefinition All(bool isFunction = false) => new(Guid.Empty, isFunction ? "xt_f6c3b_allget" : "xt_f6c3b_all",
        BindingType: 0, BoundEntity: null, IsFunction: isFunction, IsPrivate: false, AllowedStepType: 2, ExecutePrivilegeName: null, MainOperation: null,
        [.. AllTypes.Select(t => new CustomApiField(t.Name, t.Type, null, t.Name != "Text"))],
        [.. AllTypes.Select(t => new CustomApiField(t.Name + "Out", t.Type, null, false))]);

    /// <summary>The probes' <c>xt_f6c3b_tag</c>: it declares a parameter named <c>tag</c>.</summary>
    private static readonly CustomApiDefinition Tagged = new(Guid.Empty, "xt_f6c3b_tag", 0, null, false, false, 2, null, null,
        [new CustomApiField("tag", CustomApiType.String, null, true), new CustomApiField("Text", CustomApiType.String, null, true)],
        [new CustomApiField("tagOut", CustomApiType.String, null, false)]);

    private static IQueryCollection Query(params (string Name, string[] Values)[] values) =>
        new QueryCollection(values.ToDictionary(v => v.Name, v => new StringValues(v.Values)));

    private static ParameterBag ReadBody(string body, bool ieee754Compatible = false, CustomApiDefinition? api = null) =>
        CustomApiJson.ReadBody(api ?? All(), JsonNode.Parse(body)!.AsObject(), Store, ieee754Compatible);

    private static ParameterBag ReadFunction(string inline, IQueryCollection? aliases = null) =>
        CustomApiJson.ReadFunctionParameters(All(isFunction: true), inline, aliases ?? Query(), Store);

    // ---- today's values ------------------------------------------------------------------------------------------------------

    private static ParameterCollection Expected(params (string Name, object? Value)[] values)
    {
        var parameters = new ParameterCollection();
        foreach (var (name, value) in values) parameters[name] = value;
        return parameters;
    }

    private static Entity AccountEntity(string name) => new("account", Id) { ["accountid"] = Id, ["name"] = name };

    private static Entity ContactEntity(string firstName) => new("contact") { ["firstname"] = firstName };

    private static EntityCollection Collection(string? entityName, params Entity[] entities)
    {
        var collection = new EntityCollection(entities.ToList());
        collection.EntityName = entityName;
        return collection;
    }

    private static string AccountJson(string name, char quote = '"') =>
        $$"""{"@odata.type":"#Microsoft.Dynamics.CRM.account","accountid":"{{Id:D}}","name":"{{name}}"}""".Replace('"', quote);

    private const string ContactJson = """{"@odata.type":"#Microsoft.Dynamics.CRM.contact","firstname":"f6c3b"}""";

    /// <summary>One input: the bag the reader answers, and today's parameters.</summary>
    private sealed record Case(string Label, Func<ParameterBag> Read, ParameterCollection Today);

    private static IEnumerable<Case> BodyCases()
    {
        var everyType = $$"""{"Bool":true,"Date":"2015-07-15T07:30:00+02:00","Dec":1.50,"Ent":{{AccountJson("f6c3b ent")}},"Ents":[{{AccountJson("f6c3b ents")}},{{ContactJson}}],"Ref":{"@odata.id":"accounts({{Id:D}})"},"Flt":2.5,"Int":42,"Cash":3.50,"Pick":2,"Text":"f6c3b all","Texts":["a","b"],"Id":"{{GuidValue:D}}"}""";
        ParameterCollection EveryType() => Expected(("Bool", true), ("Date", new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc)), ("Dec", 1.50m),
            ("Ent", AccountEntity("f6c3b ent")), ("Ents", Collection(null, AccountEntity("f6c3b ents"), ContactEntity("f6c3b"))),
            ("Ref", new EntityReference("account", Id)), ("Flt", 2.5), ("Int", 42), ("Cash", new Money(3.50m)), ("Pick", new OptionSetValue(2)),
            ("Text", "f6c3b all"), ("Texts", new[] { "a", "b" }), ("Id", GuidValue));
        yield return new("each type given", () => ReadBody(everyType), EveryType());
        yield return new("each type given, with the IEEE754 flag", () => ReadBody(everyType, ieee754Compatible: true), EveryType());
        yield return new("each type given, in the reverse order",
            () => ReadBody($$"""{"Id":"{{GuidValue:D}}","Texts":["a","b"],"Text":"t","Pick":2,"Cash":3.50,"Int":42,"Flt":2.5,"Ref":{"@odata.id":"accounts({{Id:D}})"},"Ents":[],"Ent":{{AccountJson("e")}},"Dec":1.50,"Date":"2015-07-15T07:30:00Z","Bool":false}"""),
            Expected(("Id", GuidValue), ("Texts", new[] { "a", "b" }), ("Text", "t"), ("Pick", new OptionSetValue(2)), ("Cash", new Money(3.50m)),
                ("Int", 42), ("Flt", 2.5), ("Ref", new EntityReference("account", Id)), ("Ents", Collection(null)), ("Ent", AccountEntity("e")),
                ("Dec", 1.50m), ("Date", new DateTime(2015, 7, 15, 7, 30, 0, DateTimeKind.Utc)), ("Bool", false)));
        yield return new("each optional one left out", () => ReadBody("""{"Text":"t"}"""), Expected(("Text", "t")));
        yield return new("each optional one given null, left out",
            () => ReadBody("""{"Bool":null,"Date":null,"Dec":null,"Ent":null,"Ents":null,"Ref":null,"Flt":null,"Int":null,"Cash":null,"Pick":null,"Text":"t","Texts":null,"Id":null}"""),
            Expected(("Text", "t")));
        yield return new("a required one given null, kept", () => ReadBody("""{"Text":null,"Int":1}"""), Expected(("Text", null), ("Int", 1)));
        yield return new("an empty body", () => ReadBody("{}"), Expected());
        yield return new("instance annotations skipped", () => ReadBody("""{"@odata.context":"x","Text":"t","@a.b":1}"""), Expected(("Text", "t")));
        yield return new("an undeclared string and object, as their raw text",
            () => ReadBody("""{"Text":"t","extra":"x","obj":{"a":1},"num":5,"nil":null}"""),
            Expected(("Text", "t"), ("extra", "x"), ("obj", """{"a":1}"""), ("num", "5"), ("nil", null)));
        yield return new("two names that differ in case", () => ReadBody("""{"text":"u","Text":"t"}"""), Expected(("text", "u"), ("Text", "t")));
        yield return new("IEEE754 strings with the flag", () => ReadBody("""{"Dec":"1.50","Cash":"3.50","Text":"t"}""", ieee754Compatible: true),
            Expected(("Dec", 1.50m), ("Cash", new Money(3.50m)), ("Text", "t")));
        yield return new("a date only and a date without a zone", () => ReadBody("""{"Date":"2015-07-15","Text":"t"}"""),
            Expected(("Date", new DateTime(2015, 7, 15, 0, 0, 0, DateTimeKind.Utc)), ("Text", "t")));
        yield return new("a date with fractions", () => ReadBody("""{"Date":"2015-07-15T07:30:00.125-01:00","Text":"t"}"""),
            Expected(("Date", new DateTime(2015, 7, 15, 8, 30, 0, 125, DateTimeKind.Utc)), ("Text", "t")));
        yield return new("records of one table", () => ReadBody($$"""{"Ents":[{{AccountJson("a")}},{"@odata.type":"#Microsoft.Dynamics.CRM.account","name":"b"}],"Text":"t"}"""),
            Expected(("Ents", Collection("account", AccountEntity("a"), new Entity("account") { ["name"] = "b" })), ("Text", "t")));
        yield return new("a reference in the entity form",
            () => ReadBody($$"""{"Ref":{"@odata.type":"Microsoft.Dynamics.CRM.contact","contactid":"{{Other:D}}"},"Text":"t"}"""),
            Expected(("Ref", new EntityReference("contact", Other)), ("Text", "t")));
        yield return new("a reference as a full URL",
            () => ReadBody($$"""{"Ref":{"@odata.id":"https://org.example.com/api/data/v9.2/contacts({{Other:D}})"},"Text":"t"}"""),
            Expected(("Ref", new EntityReference("contact", Other)), ("Text", "t")));
        yield return new("a record without its key", () => ReadBody("""{"Ent":{"@odata.type":"#Microsoft.Dynamics.CRM.contact","firstname":"f"},"Text":"t"}"""),
            Expected(("Ent", ContactEntity("f")), ("Text", "t")));
        yield return new("empty texts, extreme numbers",
            () => ReadBody("""{"Texts":[],"Int":-2147483648,"Flt":1e300,"Dec":79228162514264337593543950335,"Pick":0,"Text":""}"""),
            Expected(("Texts", Array.Empty<string>()), ("Int", int.MinValue), ("Flt", 1e300), ("Dec", decimal.MaxValue), ("Pick", new OptionSetValue(0)), ("Text", "")));
    }

    private static IEnumerable<Case> FunctionCases()
    {
        yield return new("each type inline, bare and quoted",
            () => ReadFunction($"Bool=true,Date=2015-07-15T07:30:00Z,Dec=1.50,Ref={{'@odata.id':'accounts({Id:D})'}},Flt=2.5,Int=42,Cash=3.50,Pick=2,Text='f6c3b',Texts=['a','b'],Id={GuidValue:D}"),
            Expected(("Bool", true), ("Date", new DateTime(2015, 7, 15, 7, 30, 0, DateTimeKind.Utc)), ("Dec", 1.50m), ("Ref", new EntityReference("account", Id)),
                ("Flt", 2.5), ("Int", 42), ("Cash", new Money(3.50m)), ("Pick", new OptionSetValue(2)), ("Text", "f6c3b"), ("Texts", new[] { "a", "b" }),
                ("Id", GuidValue)));
        yield return new("each type as an alias",
            () => ReadFunction("Text=@t,Ent=@e,Ents=@es,Ref=@r,Id=@i,Date=@d,Bool=@b,Int=@n,Pick=@p,Cash=@c,Dec=@m,Flt=@f,Texts=@x",
                Query(("@t", ["'it''s'"]), ("@e", [AccountJson("f6c3b ent", '\'')]), ("@es", ["[" + AccountJson("f6c3b ents", '\'') + "]"]),
                    ("@r", [$"{{\"@odata.id\":\"accounts({Id:D})\"}}"]), ("@i", [$"'{GuidValue:D}'"]), ("@d", ["'2015-07-15'"]), ("@b", ["false"]),
                    ("@n", ["-7"]), ("@p", ["1"]), ("@c", ["0.10"]), ("@m", ["2"]), ("@f", ["3"]), ("@x", ["[\"c\"]"]))),
            Expected(("Text", "it's"), ("Ent", AccountEntity("f6c3b ent")), ("Ents", Collection("account", AccountEntity("f6c3b ents"))),
                ("Ref", new EntityReference("account", Id)), ("Id", GuidValue), ("Date", new DateTime(2015, 7, 15, 0, 0, 0, DateTimeKind.Utc)),
                ("Bool", false), ("Int", -7), ("Pick", new OptionSetValue(1)), ("Cash", new Money(0.10m)), ("Dec", 2m), ("Flt", 3.0),
                ("Texts", new[] { "c" })));
        yield return new("records of two tables as an alias",
            () => ReadFunction("Ents=@es,Text='t'", Query(("@es", ["[" + AccountJson("a", '\'') + "," + ContactJson.Replace('"', '\'') + "]"]))),
            Expected(("Ents", Collection(null, AccountEntity("a"), ContactEntity("f6c3b"))), ("Text", "t")));
        yield return new("null: an optional one left out, a required one kept", () => ReadFunction("Int=null,Text=null"), Expected(("Text", null)));
        yield return new("an alias to null", () => ReadFunction("Int=@n,Text='t'", Query(("@n", ["null"]))), Expected(("Text", "t")));
        yield return new("no parameter", () => ReadFunction(""), Expected());
        yield return new("blank parameters", () => ReadFunction("  "), Expected());
        yield return new("an undeclared one keeps its text, quotes included", () => ReadFunction("text='a',Text='b',x=5"),
            Expected(("text", "'a'"), ("Text", "b"), ("x", "5")));
        yield return new("spaces around names and values", () => ReadFunction(" Text = 'a' , Int = 3 "), Expected(("Text", "a"), ("Int", 3)));
        yield return new("an alias given twice in the query, joined", () => ReadFunction("Text=@t", Query(("@t", ["'a'", "'b'"]))),
            Expected(("Text", "a','b")));
        yield return new("a quoted GUID and a bare date", () => ReadFunction($"Id='{GuidValue:D}',Date=2015-07-15,Text='t'"),
            Expected(("Id", GuidValue), ("Date", new DateTime(2015, 7, 15, 0, 0, 0, DateTimeKind.Utc)), ("Text", "t")));
        yield return new("Decimal and Money number literals",
            () => ReadFunction("Dec=1.50,Cash=-3.5,Text='t'"), Expected(("Dec", 1.50m), ("Cash", new Money(-3.5m)), ("Text", "t")));
    }

    private static void AssertTwins(IEnumerable<Case> cases, int count)
    {
        var list = cases.ToList();
        list.Should().HaveCount(count);
        using var scope = new AssertionScope();
        foreach (var c in list)
        {
            var expected = SdkMessages.ToModel(new OrganizationRequest("xt_f6c3b_all") { Parameters = c.Today }).Parameters;
            var actual = c.Read();
            actual.Keys.Should().Equal(expected.Keys, c.Label);
            foreach (var (key, value) in expected)
                if (actual.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    /// <summary>
    /// For the inputs of the probes that build a request (each type, in either order, each optional one left out or given <c>null</c>, a
    /// required one given <c>null</c>, undeclared values, two names that differ in case, IEEE754 strings with the flag, records of one
    /// table and of two, a reference in each form), <see cref="CustomApiJson.ReadBody"/>'s bag holds the keys of the model twin of
    /// today's parameters in the same order, with equal values of the same CLR types.
    /// </summary>
    [Fact]
    public void Body_parameters_are_the_model_twins_of_todays() => AssertTwins(BodyCases(), 18);

    /// <summary>
    /// The same for <see cref="CustomApiJson.ReadFunctionParameters"/>: values inline and as aliases, quoted and bare, <c>null</c>, a
    /// reference as <c>{'@odata.id':…}</c>, records as an alias.
    /// </summary>
    [Fact]
    public void Function_parameters_are_the_model_twins_of_todays() => AssertTwins(FunctionCases(), 12);

    /// <summary>
    /// <see cref="CustomApiJson.ReadTag"/> adds <c>tag</c> as the last key of a bag read by either reader, its value the query's text;
    /// it refuses a repeated <c>tag</c> and an API declaring <c>tag</c> with today's texts, and adds nothing without one. (<c>Target</c>
    /// comes after it: the route adds it last, as the probes' <c>contexts.txt</c> pins.)
    /// </summary>
    [Fact]
    public void Tag_comes_after_the_parameters()
    {
        using var scope = new AssertionScope();
        foreach (var (label, read) in new (string, Func<ParameterBag>)[]
                 {
                     ("body", () => ReadBody("""{"Text":"t","Int":1}""")),
                     ("function", () => ReadFunction("Text='t',Int=1")),
                 })
        {
            var bag = read();
            CustomApiJson.ReadTag(All(), bag, Query(("tag", ["a b&c"])));
            bag.Keys.Should().Equal(["Text", "Int", "tag"], label);
            bag["tag"].Should().BeOfType<string>().And.Be("a b&c", label);

            var empty = read();
            CustomApiJson.ReadTag(All(), empty, Query(("tag", [""])));
            empty.Keys.Should().Equal(["Text", "Int", "tag"], label);
            empty["tag"].Should().Be("", label);

            var none = read();
            CustomApiJson.ReadTag(All(), none, Query(("other", ["x"])));
            none.Keys.Should().Equal(["Text", "Int"], label);

            var twice = read();
            FluentActions.Invoking(() => CustomApiJson.ReadTag(All(), twice, Query(("tag", ["a", "b"]))))
                .Should().Throw<XrmdFaultException>().Which.Message
                .Should().Be(XrmdFaultException.CustomApiInvalidArgument("xt_f6c3b_all", "the query string gives 'tag' more than once.").Message, label);
            twice.Keys.Should().Equal(["Text", "Int"], label);
        }

        var tagged = ReadBody("""{"Text":"t"}""", api: Tagged);
        FluentActions.Invoking(() => CustomApiJson.ReadTag(Tagged, tagged, Query(("tag", ["a"]))))
            .Should().Throw<XrmdFaultException>().Which.Message
            .Should().Be(XrmdFaultException.CustomApiInvalidArgument("xt_f6c3b_tag",
                "it declares a parameter named 'tag', so '?tag=' cannot be told apart from it: pass the parameter in the call.").Message);
        tagged.Keys.Should().Equal(["Text"]);
    }

    // ---- the response writer's texts (Decision 7) ------------------------------------------------------------------------------

    // S.2i keeps a frozen copy of the body of ODataJson.ToJsonValue in this test before that shim goes.
    private static readonly MethodInfo ToJsonValueMethod =
        typeof(ODataJson).GetMethod("ToJsonValue", BindingFlags.NonPublic | BindingFlags.Static, null, [typeof(object)], null)
        ?? throw new InvalidOperationException("ODataJson.ToJsonValue not found");

    /// <summary>Today's text of a value of a record of an unknown table: the SDK value writer on the value's SDK twin.</summary>
    private static string? TodaysText(object value)
    {
        try
        {
            return ((JsonNode?)ToJsonValueMethod.Invoke(null, [SdkRecords.ValueToSdk(value)]))?.ToJsonString();
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>The response of <c>xt_f6c3b_entity</c> (a single Entity property) holding a record of an unknown table with <paramref name="value"/>.</summary>
    private static async Task<string?> WrittenText(object value)
    {
        var api = new CustomApiDefinition(Guid.Empty, "xt_f6c3b_entity", 0, null, false, false, 2, null, null, [],
            [new CustomApiField("EntOut", CustomApiType.Entity, null, false)]);
        var response = new Response { Results = { ["EntOut"] = new Record("xt_f6c3b_unknown") { ["v"] = value } } };
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        await CustomApiJson.WriteResponse(api, response, "https://org.example.com", Store).ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var json = JsonNode.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync())!.AsObject();
        json["@odata.type"]!.GetValue<string>().Should().Be("#Microsoft.Dynamics.CRM.xt_f6c3b_unknown");
        return json["v"]?.ToJsonString();
    }

    /// <summary>
    /// The model values a step can put in a column of a record of an unknown table (the model twin of every SDK value the conversion
    /// knows, and values that are their own twin), each in its own record.
    /// </summary>
    public static TheoryData<string, object> FallbackValues()
    {
        var reference = new RecordReference { LogicalName = "account", Id = Id, Name = "n" };
        var grant = new PrivilegeGrant(Other, "prvReadAccount", Id, PrivilegeScope.Global);
        var data = new TheoryData<string, object>
        {
            // The eight whose text differs from their SDK twin's (S.2f6c3b, Decision 7).
            { "ColumnSelection", new ColumnSelection { Columns = { "name" } } },
            { "ColumnSelection all", new ColumnSelection { AllColumns = true } },
            { "RecordQuery", new RecordQuery { EntityName = "account" } },
            { "FetchQuery", new FetchQuery { Text = "<fetch/>" } },
            { "AttributeQuery", new AttributeQuery { EntityName = "account" } },
            { "RelationshipName", new RelationshipName("account_tasks", null) },
            { "RelationshipName referencing", new RelationshipName("account_tasks", RecordRole.Referencing) },
            { "RelationshipName referenced", new RelationshipName("account_tasks", RecordRole.Referenced) },
            { "ParameterBag", new ParameterBag { ["a"] = 1 } },
            { "PrincipalAccessValue", new PrincipalAccessValue(reference, AccessMask.ReadAccess) },
            { "PrivilegeGrant", grant },
            // The other model twins of the conversion whose own text differs.
            { "PrincipalAccessValue[]", new[] { new PrincipalAccessValue(reference, AccessMask.WriteAccess) } },
            { "PrivilegeGrant[]", new[] { grant } },
            { "AttributeAuditEntry", new AttributeAuditEntry() },
            { "RelationshipAuditEntry", new RelationshipAuditEntry { RelationshipName = "account_tasks" } },
            { "ShareAuditEntry", new ShareAuditEntry { Principal = reference } },
            { "RolePrivilegeAuditEntry", new RolePrivilegeAuditEntry { NewRolePrivileges = [grant] } },
            { "AuditEntryCollection", new AuditEntryCollection() },
            // The nine of RollupActions.RowValueJson.
            { "RecordReferenceCollection", new RecordReferenceCollection { reference } },
            { "AliasedColumnValue", new AliasedColumnValue("account", "name", "x") },
            { "Record[]", new[] { new Record("account", Id) } },
            { "RecordReference[]", new[] { reference } },
            { "ChoiceValue[]", new[] { new ChoiceValue(1) } },
            { "MoneyValue[]", new[] { new MoneyValue(1.5m) } },
            // The values the model writer writes as the SDK writer did.
            { "ChoiceValue", new ChoiceValue(3) },
            { "ChoiceValues", new ChoiceValues { new ChoiceValue(1), new ChoiceValue(2) } },
            { "MoneyValue", new MoneyValue(1.50m) },
            { "AccessMask", AccessMask.ReadAccess | AccessMask.WriteAccess },
            { "decimal", 2.500m },
            { "DateTime Utc", new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Utc) },
            { "DateTime Unspecified", new DateTime(2015, 7, 15, 5, 30, 0, DateTimeKind.Unspecified) },
            { "Guid", GuidValue },
            { "byte[]", new byte[] { 1, 2, 3 } },
            { "bool", true },
            { "int", 7 },
            { "long", 9000000000L },
            { "double", 2.5 },
            { "float", 1.5f },
            { "short", (short)3 },
            { "char", 'c' },
            { "object[]", new object[] { 1, "a" } },
            { "int[]", new[] { 1, 2 } },
            { "string", "s" },
        };
        return data;
    }

    /// <summary>
    /// <see cref="CustomApiJson.WriteResponse"/> writes each value a step can put in a record of an unknown table with the text the SDK
    /// value writer gave its SDK twin before the route moved to the model door (S.2f6c3b, Decision 7).
    /// </summary>
    [Theory]
    [MemberData(nameof(FallbackValues))]
    public async Task Response_values_keep_todays_text(string label, object value)
    {
        (await WrittenText(value)).Should().Be(TodaysText(value), label);
    }

    // ---- comparison ----------------------------------------------------------------------------------------------------------

    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id} {r.Name ?? "-"} [" + string.Join("; ", r.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}"))
                             + $"] {r.RowVersion ?? "-"}",
        Record e => $"Record {e.LogicalName} {e.Id} [" + string.Join("; ", e.Attributes.Select(a => $"{a.Key}={Text(a.Value)}")) + "] keys ["
                    + string.Join("; ", e.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}")) + $"] {e.RowVersion ?? "-"} {e.State?.ToString() ?? "-"}"
                    + $" formatted [{string.Join("; ", e.FormattedValues.Select(f => $"{f.Key}={f.Value}"))}] related {e.RelatedRecords.Count}",
        RecordCollection c => $"RecordCollection {c.EntityName ?? "-"} more={c.MoreRecords} cookie={c.PagingCookie ?? "-"} total={c.TotalRecordCount} "
                              + $"exceeded={c.TotalRecordCountLimitExceeded} marv={c.MinActiveRowVersion ?? "-"} less={c.RecordCountLessThanMarv} ["
                              + string.Join("; ", c.Records.Select(Text)) + "]",
        ChoiceValue o => $"ChoiceValue {o.Value}",
        MoneyValue m => $"MoneyValue {m.Value.ToString(CultureInfo.InvariantCulture)}",
        Array a => $"{value.GetType().FullName} [" + string.Join("; ", a.Cast<object?>().Select(Text)) + "]",
        DateTime d => $"DateTime {d.ToString("O", CultureInfo.InvariantCulture)} {d.Kind}",
        IFormattable f => $"{value.GetType().FullName} {f.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().FullName} {value}",
    };
}
