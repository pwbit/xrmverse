using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c3a, Decision 5: the model request each builder of <c>RollupActions</c>, <c>CosmosQueryFunction</c> and
/// <c>DuplicateDetectionActions</c> sends through the organization service's model door is the model twin of the SDK request the routes
/// built before (<see cref="SdkMessages.ToModel(OrganizationRequest)"/> of that request, built here as the routes built it): the
/// same name, the same parameters in the same order, equal values of the same CLR types.
/// </summary>
public class ComputeDoorRequestTests
{
    private static readonly Guid Id = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34001");

    private static FakeStore Store()
    {
        var account = new EntityMetadata { LogicalName = "account", SchemaName = "Account", EntitySetName = "accounts" };
        account.SetAttributes([new UniqueIdentifierAttributeMetadata { LogicalName = "accountid", SchemaName = "AccountId" }]);
        return new FakeStore(account);
    }

    private static Func<string, string?> Aliases(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    /// <summary>One input of one builder: the builder call, and today's request built as the route built it.</summary>
    private sealed record Case(string Label, Func<Request> Build, OrganizationRequest Today);

    private static IEnumerable<Case> RollupCases()
    {
        var targets = new[]
        {
            $"{{'@odata.id':'accounts({Id})'}}",
            $"{{\"@odata.id\":\"accounts({Id})\"}}",
            $"{{\"@odata.id\":\"https://org.example.com/api/data/v9.2/accounts({Id})\"}}",
            $"{{'@odata.id':'https://org.example.com/api/data/v9.2/accounts({Id})'}}",
        };
        foreach (var column in new[] { "xrmv_ordertotal", "xrmv_ordercount" })
        {
            var today = () => new CalculateRollupFieldRequest { Target = new EntityReference("account", Id), FieldName = column };
            foreach (var target in targets)
            {
                yield return new($"aliased {target} {column}",
                    () => RollupActions.ParseRequest("Target=@t,FieldName=@f", Aliases(("@t", target), ("@f", $"'{column}'")), Store()), today());
                yield return new($"aliased, reversed {target} {column}",
                    () => RollupActions.ParseRequest("FieldName=@f,Target=@t", Aliases(("@t", target), ("@f", $"'{column}'")), Store()), today());
                yield return new($"inline {target} {column}",
                    () => RollupActions.ParseRequest($"Target={target},FieldName='{column}'", Aliases(), Store()), today());
                yield return new($"inline, reversed {target} {column}",
                    () => RollupActions.ParseRequest($"FieldName='{column}',Target={target}", Aliases(), Store()), today());
            }
        }
    }

    /// <summary>
    /// For the inputs of <c>RollupWebApiTests</c> (aliased and inline, single and double quotes, a full URL, either parameter first),
    /// <see cref="RollupActions.ParseRequest"/>'s request is named <c>CalculateRollupField</c> and holds the keys of the model twin of
    /// today's typed request in the same order, with a <see cref="RecordReference"/> of the same table and id and the same
    /// <see cref="string"/>.
    /// </summary>
    [Fact]
    public void Rollup_request_is_the_model_twin_of_todays()
    {
        var cases = RollupCases().ToList();
        cases.Should().HaveCount(32);

        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var expected = c.Today.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be("CalculateRollupField", c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    private const string QueryText = "SELECT c.props.new_name FROM c WHERE c.props.new_a = @sensortype";

    /// <summary>Today's request: the parameters set in the URL's order, the nested collection filled with <c>Add</c> in key order.</summary>
    private static OrganizationRequest Cosmos(params (string Name, object Value)[] parameters)
    {
        var request = new OrganizationRequest("ExecuteCosmosSqlQuery");
        foreach (var (name, value) in parameters) request[name] = value;
        return request;
    }

    private static ParameterCollection Collection(params (string Key, object Value)[] items)
    {
        var collection = new ParameterCollection();
        foreach (var (key, value) in items) collection.Add(new KeyValuePair<string, object>(key, value));
        return collection;
    }

    private static Request ToRequest(string parameters, params (string Alias, string Value)[] aliases) =>
        CosmosQueryFunction.ToRequest(parameters, a => aliases.FirstOrDefault(x => x.Alias == a).Value);

    private static IEnumerable<Case> CosmosCases()
    {
        const string Reference = "QueryText=@p1,EntityLogicalName=@p2,QueryParameters=@p3,PageSize=@p4,PartitionId=@p5";
        const string Parameters = """
            {"Keys":["@sensortype","@power"],"Values":[{"Type":"System.String","Value":"Humidity"},{"Type":"System.Int32","Value":"5"}]}
            """;
        yield return new("the reference example", () => ToRequest(Reference,
                ("@p1", $"'{QueryText}'"), ("@p2", "'new_sensor'"), ("@p3", Parameters), ("@p4", "50"), ("@p5", "'p1'")),
            Cosmos(("QueryText", QueryText), ("EntityLogicalName", "new_sensor"),
                ("QueryParameters", Collection(("@sensortype", "Humidity"), ("@power", 5))), ("PageSize", 50L), ("PartitionId", "p1")));
        yield return new("the reference example, reversed", () => ToRequest(
                "PartitionId=@p5,PageSize=@p4,QueryParameters=@p3,EntityLogicalName=@p2,QueryText=@p1",
                ("@p1", $"'{QueryText}'"), ("@p2", "'new_sensor'"), ("@p3", Parameters), ("@p4", "50"), ("@p5", "'p1'")),
            Cosmos(("PartitionId", "p1"), ("PageSize", 50L),
                ("QueryParameters", Collection(("@sensortype", "Humidity"), ("@power", 5))), ("EntityLogicalName", "new_sensor"),
                ("QueryText", QueryText)));
        yield return new("inline, doubled quotes",
            () => ToRequest("QueryText='SELECT c.props.a FROM c WHERE c.props.b = ''x, y''',EntityLogicalName='t'"),
            Cosmos(("QueryText", "SELECT c.props.a FROM c WHERE c.props.b = 'x, y'"), ("EntityLogicalName", "t")));
        yield return new("aliases, quoted and not", () => ToRequest("QueryText=@p1,EntityLogicalName=@p2", ("@p1", "'a ''b'' c'"), ("@p2", "t")),
            Cosmos(("QueryText", "a 'b' c"), ("EntityLogicalName", "t")));
        yield return new("null left out, a cookie",
            () => ToRequest("QueryText='q',EntityLogicalName='t',PagingCookie='abc',PartitionId=null,PageSize=null"),
            Cosmos(("QueryText", "q"), ("EntityLogicalName", "t"), ("PagingCookie", "abc")));
        yield return new("aliases to null left out", () => ToRequest("QueryText='q',EntityLogicalName='t',PartitionId=@p5,PagingCookie=@p6,PageSize=@p7",
                ("@p5", "null"), ("@p6", "null"), ("@p7", "null")),
            Cosmos(("QueryText", "q"), ("EntityLogicalName", "t")));
        yield return new("an unquoted alias with quotes", () => ToRequest("QueryText=@p1,EntityLogicalName='t'", ("@p1", "'a' OR 'b'")),
            Cosmos(("QueryText", "'a' OR 'b'"), ("EntityLogicalName", "t")));
        yield return new("an alias with an unescaped quote", () => ToRequest("QueryText=@p1,EntityLogicalName='t'", ("@p1", "'a'b'")),
            Cosmos(("QueryText", "'a'b'"), ("EntityLogicalName", "t")));
        yield return new("a negative page size", () => ToRequest("QueryText='q',EntityLogicalName='t',PageSize=-3"),
            Cosmos(("QueryText", "q"), ("EntityLogicalName", "t"), ("PageSize", -3L)));

        var values = new (string Type, string Json, object Value)[]
        {
            ("System.String", "\"Humidity\"", "Humidity"),
            ("System.Int32", "\"5\"", 5),
            ("System.Int32", "7", 7),
            ("System.Int64", "\"9000000000\"", 9000000000L),
            ("System.Double", "\"1.5\"", 1.5),
            ("System.Decimal", "\"2.50\"", 2.50m),
            ("System.Boolean", "\"true\"", true),
            ("System.Boolean", "false", false),
        };
        foreach (var (type, json, value) in values)
        {
            var body = $$"""{"Keys":["@v"],"Values":[{"Type":"{{type}}","Value":{{json}}}]}""";
            yield return new($"QueryParameters {type} {json}", () => ToRequest("QueryText='q',EntityLogicalName='t',QueryParameters=@p", ("@p", body)),
                Cosmos(("QueryText", "q"), ("EntityLogicalName", "t"), ("QueryParameters", Collection(("@v", value)))));
        }
        var all = """{"Keys":["@s","@i","@l","@d","@m","@b"],"Values":[{"Type":"System.String","Value":"x"},{"Type":"System.Int32","Value":1},""" +
                  """{"Type":"System.Int64","Value":"2"},{"Type":"System.Double","Value":3.5},{"Type":"System.Decimal","Value":"4.25"},""" +
                  """{"Type":"System.Boolean","Value":true}]}""";
        yield return new("QueryParameters of every type", () => ToRequest("QueryParameters=@p,QueryText='q',EntityLogicalName='t'", ("@p", all)),
            Cosmos(("QueryParameters", Collection(("@s", "x"), ("@i", 1), ("@l", 2L), ("@d", 3.5), ("@m", 4.25m), ("@b", true))),
                ("QueryText", "q"), ("EntityLogicalName", "t")));
        var cased = """{"Keys":["@a","@A","b"],"Values":[{"Type":"System.String","Value":"x"},{"Type":"System.String","Value":"y"},""" +
                    """{"Type":"System.Int32","Value":1}]}""";
        yield return new("QueryParameters keys that differ in case, a key without @",
            () => ToRequest("QueryText='q',EntityLogicalName='t',QueryParameters=@p", ("@p", cased)),
            Cosmos(("QueryText", "q"), ("EntityLogicalName", "t"), ("QueryParameters", Collection(("@a", "x"), ("@A", "y"), ("b", 1)))));
        yield return new("QueryParameters empty", () => ToRequest("QueryText='q',EntityLogicalName='t',QueryParameters=@p", ("@p", """{"Keys":[],"Values":[]}""")),
            Cosmos(("QueryText", "q"), ("EntityLogicalName", "t"), ("QueryParameters", Collection())));
    }

    /// <summary>
    /// For the inputs of <c>CosmosQueryFunctionTests</c> and each <c>QueryParameters</c> type, <see cref="CosmosQueryFunction.ToRequest"/>'s
    /// request is named <c>ExecuteCosmosSqlQuery</c> and holds the keys of the model twin of today's request in the same order, the bag's
    /// keys in the same order, and equal values of the same CLR types.
    /// </summary>
    [Fact]
    public void Cosmos_request_is_the_model_twin_of_todays()
    {
        var cases = CosmosCases().ToList();
        cases.Should().HaveCount(20);

        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var expected = c.Today.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be("ExecuteCosmosSqlQuery", c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    /// <summary>A key given twice in <c>QueryParameters</c> fails with the <see cref="ArgumentException"/> today's collection threw.</summary>
    [Fact]
    public void Cosmos_repeated_key_fails_as_today()
    {
        var json = """{"Keys":["@a","@a"],"Values":[{"Type":"System.String","Value":"x"},{"Type":"System.String","Value":"y"}]}""";
        var today = FluentActions.Invoking(() => Collection(("@a", "x"), ("@a", "y"))).Should().Throw<ArgumentException>().Which;

        FluentActions.Invoking(() => ToRequest("QueryText='q',EntityLogicalName='t',QueryParameters=@p", ("@p", json)))
            .Should().Throw<ArgumentException>().Which.Message.Should().Be(today.Message);
    }

    // ---- DuplicateDetectionActions (S.2f6c3a, Decision 5) ---------------------------------------------------------------------------

    private static readonly Guid Rule = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34002");
    private static readonly Guid Contact = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34003");
    private static readonly Guid Account = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34004");
    private static readonly Guid User1 = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34005");
    private static readonly Guid User2 = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34006");
    private static readonly Guid Template = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c34007");

    private static EntityMetadata Table(string logicalName, string setName, params AttributeMetadata[] attributes)
    {
        var e = new EntityMetadata { LogicalName = logicalName, EntitySetName = setName, OwnershipType = OwnershipTypes.UserOwned };
        e.SetAttributes(SystemAttributes.Complete(e, attributes));
        return e;
    }

    private static readonly FakeStore DuplicateStore = new(
        Table("account", "accounts", new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 }),
        Table("contact", "contacts",
            new StringAttributeMetadata { LogicalName = "firstname", MaxLength = 100 },
            new StringAttributeMetadata { LogicalName = "lastname", MaxLength = 100 },
            new IntegerAttributeMetadata { LogicalName = "numberofchildren" },
            new LookupAttributeMetadata { LogicalName = "new_accountid", Targets = ["account"] }));

    /// <summary>An internal static member of <c>Xrmd.WebApi</c>, called by reflection; a fault it throws is rethrown as it is.</summary>
    private static object? Internal(Type type, string name, Type[] signature, params object?[] arguments)
    {
        var method = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, null, signature, null)
                     ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static Request Publish(Guid rule) =>
        (Request)Internal(typeof(DuplicateDetectionActions), "ToPublishRequest", [typeof(Guid)], rule)!;

    private static Request Unpublish(Guid? rule) =>
        (Request)Internal(typeof(DuplicateDetectionActions), "ToUnpublishRequest", [typeof(Guid?)], rule)!;

    private static Request Retrieve(string parameters, params (string Alias, string Value)[] aliases) =>
        (Request)Internal(typeof(DuplicateDetectionActions), "ToRetrieveRequest", [typeof(string), typeof(Func<string, string?>), typeof(IMetadataStore)],
            parameters, (Func<string, string?>)(a => aliases.FirstOrDefault(x => x.Alias == a).Value), DuplicateStore)!;

    private static Request Bulk(string body) =>
        (Request)Internal(typeof(DuplicateDetectionActions), "ToBulkRequest", [typeof(JsonObject)], JsonNode.Parse(body)!.AsObject())!;

    /// <summary>Today's request: <paramref name="name"/> with the parameters set in the order the route set them.</summary>
    private static OrganizationRequest Sdk(string name, params (string Name, object Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static IEnumerable<Case> DuplicateCases()
    {
        // PublishDuplicateRule and UnpublishDuplicateRule.
        yield return new("publish", () => Publish(Rule), Sdk("PublishDuplicateRule", ("DuplicateRuleId", Rule)));
        yield return new("unpublish with a rule", () => Unpublish(Rule), Sdk("UnpublishDuplicateRule", ("DuplicateRuleId", Rule)));
        yield return new("unpublish without a rule", () => Unpublish(null), Sdk("UnpublishDuplicateRule"));

        // RetrieveDuplicates: the entity as the route read it (ReadEntity: the key, when given, also the entity's id).
        const string Ns = "Microsoft.Dynamics.CRM";
        var withKey = $"{{'@odata.type':'{Ns}.contact','contactid':'{Contact}','firstname':'Ann','numberofchildren':2," +
                      $"'new_accountid@odata.bind':'accounts({Account})'}}";
        Entity WithKey() => new("contact", Contact)
        {
            ["contactid"] = Contact, ["firstname"] = "Ann", ["numberofchildren"] = 2, ["new_accountid"] = new EntityReference("account", Account),
        };
        var withoutKey = $"{{'@odata.type':'#{Ns}.contact','lastname':'O''Brien','firstname':'Ann'}}";
        Entity WithoutKey() => new("contact") { ["lastname"] = "O'Brien", ["firstname"] = "Ann" };
        const string Paging = "{'PageNumber':1,'Count':50}";
        PagingInfo Page() => new() { PageNumber = 1, Count = 50 };
        var every = $"{{'@odata.type':'{Ns}.PagingInfo','PageNumber':2,'Count':10,'ReturnTotalRecordCount':true,'PagingCookie':'<cookie page=\"1\" />'}}";
        PagingInfo Every() => new() { PageNumber = 2, Count = 10, ReturnTotalRecordCount = true, PagingCookie = "<cookie page=\"1\" />" };

        yield return new("retrieve, aliased, with its key", () => Retrieve("BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p",
                ("@b", withKey), ("@m", "'contact'"), ("@p", Paging)),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact"), ("PagingInfo", Page())));
        yield return new("retrieve, inline, with its key", () => Retrieve($"BusinessEntity={withKey},MatchingEntityName='contact',PagingInfo={Paging}"),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact"), ("PagingInfo", Page())));
        yield return new("retrieve, inline, without its key", () => Retrieve($"BusinessEntity={withoutKey},MatchingEntityName='contact',PagingInfo={Paging}"),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithoutKey()), ("MatchingEntityName", "contact"), ("PagingInfo", Page())));
        yield return new("retrieve, reversed", () => Retrieve("PagingInfo=@p,MatchingEntityName=@m,BusinessEntity=@b",
                ("@b", withoutKey), ("@m", "\"contact\""), ("@p", Paging)),
            Sdk("RetrieveDuplicates", ("PagingInfo", Page()), ("MatchingEntityName", "contact"), ("BusinessEntity", WithoutKey())));
        yield return new("retrieve without PagingInfo", () => Retrieve("BusinessEntity=@b,MatchingEntityName=@m", ("@b", withKey), ("@m", "'contact'")),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact")));
        yield return new("retrieve, PagingInfo null", () => Retrieve($"BusinessEntity={withKey},PagingInfo=null,MatchingEntityName='contact'"),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact")));
        yield return new("retrieve, PagingInfo an alias to null", () => Retrieve("BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p",
                ("@b", withKey), ("@m", "'contact'"), ("@p", "null")),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact")));
        yield return new("retrieve, every PagingInfo property", () => Retrieve("BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p",
                ("@b", withKey), ("@m", "'contact'"), ("@p", every)),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact"), ("PagingInfo", Every())));
        yield return new("retrieve, PagingInfo Count 0, PageNumber 0, a null cookie",
            () => Retrieve($"BusinessEntity={withKey},MatchingEntityName='contact',PagingInfo={{'PageNumber':0,'Count':0,'PagingCookie':null}}"),
            Sdk("RetrieveDuplicates", ("BusinessEntity", WithKey()), ("MatchingEntityName", "contact"), ("PagingInfo", new PagingInfo())));

        // BulkDetectDuplicates: the body's order, a null left out, the recipients' objects read and discarded.
        var query = $$"""{"@odata.type":"{{Ns}}.QueryExpression","EntityName":"contact"}""";
        var fetch = $$"""{"@odata.type":"#{{Ns}}.FetchExpression","Query":"<fetch><entity name='contact' /></fetch>"}""";
        var party = $$"""{"@odata.type":"{{Ns}}.activityparty","partyid_systemuser@odata.bind":"systemusers({{User1}})"}""";
        yield return new("bulk, a QueryExpression", () => Bulk($$"""{"Query":{{query}},"JobName":"f6c3 job"}"""),
            Sdk("BulkDetectDuplicates", ("Query", new QueryExpression("contact")), ("JobName", "f6c3 job")));
        yield return new("bulk, a QueryExpression by its short name", () => Bulk("""{"Query":{"@odata.type":"#QueryExpression","EntityName":"account"}}"""),
            Sdk("BulkDetectDuplicates", ("Query", new QueryExpression("account"))));
        yield return new("bulk, a FetchExpression", () => Bulk($$"""{"JobName":"f6c3 fetch","Query":{{fetch}}}"""),
            Sdk("BulkDetectDuplicates", ("JobName", "f6c3 fetch"), ("Query", new FetchExpression("<fetch><entity name='contact' /></fetch>"))));
        yield return new("bulk, every parameter", () => Bulk($$"""
                {"@odata.context":"x","Query":{{query}},"JobName":"f6c3 all","SendEmailNotification":false,"TemplateId":"{{Template}}",
                 "ToRecipients":["{{User1}}","{{User2}}"],"CCRecipients":[{{party}},"{{User2}}"],"RecurrencePattern":"FREQ=DAILY;INTERVAL=1",
                 "RecurrenceStartTime":"2026-12-04T05:30:00+02:00"}
                """),
            Sdk("BulkDetectDuplicates", ("Query", new QueryExpression("contact")), ("JobName", "f6c3 all"), ("SendEmailNotification", false),
                ("TemplateId", Template), ("ToRecipients", new[] { User1, User2 }), ("CCRecipients", new[] { User2 }),
                ("RecurrencePattern", "FREQ=DAILY;INTERVAL=1"), ("RecurrenceStartTime", new DateTime(2026, 12, 4, 3, 30, 0, DateTimeKind.Utc))));
        yield return new("bulk, recipients as objects only, reversed", () => Bulk($$"""
                {"RecurrenceStartTime":"2026-12-04","CCRecipients":[],"ToRecipients":[{{party}}],"SendEmailNotification":true,"Query":{{fetch}}}
                """),
            Sdk("BulkDetectDuplicates", ("RecurrenceStartTime", new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc)), ("CCRecipients", Array.Empty<Guid>()),
                ("ToRecipients", Array.Empty<Guid>()), ("SendEmailNotification", true),
                ("Query", new FetchExpression("<fetch><entity name='contact' /></fetch>"))));
        yield return new("bulk, a null", () => Bulk($$"""{"Query":{{query}},"JobName":null,"TemplateId":null,"RecurrencePattern":"FREQ=WEEKLY"}"""),
            Sdk("BulkDetectDuplicates", ("Query", new QueryExpression("contact")), ("RecurrencePattern", "FREQ=WEEKLY")));
        yield return new("bulk, an empty body", () => Bulk("{}"), Sdk("BulkDetectDuplicates"));
    }

    /// <summary>
    /// For the inputs (S.2f6c3a, Decisions 4 and 5) that build a request (a rule id; an unpublish with and without <c>DuplicateRuleId</c>;
    /// RetrieveDuplicates with and without <c>PagingInfo</c>, with every <c>PagingInfo</c> property, a <c>BusinessEntity</c> with columns
    /// and with its key, aliased and inline values; BulkDetectDuplicates with a <c>QueryExpression</c>, a <c>FetchExpression</c>,
    /// recipients as ids and mixed with <c>activityparty</c> objects, every parameter, a <c>null</c>), the builders of
    /// <c>DuplicateDetectionActions</c> answer the model twin of today's request: the same name, the keys in the same order, equal values
    /// (records by name, id and columns; queries property by property; <c>Guid[]</c> item by item; a <see cref="DateTime"/> with its kind).
    /// </summary>
    [Fact]
    public void Duplicate_requests_are_the_model_twins_of_todays()
    {
        var cases = DuplicateCases().ToList();
        cases.Should().HaveCount(19);

        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var expected = c.Today.ToModel();
            var actual = c.Build();
            actual.Name.Should().Be(c.Today.RequestName, c.Label).And.Be(expected.Name, c.Label);
            actual.Parameters.Keys.Should().Equal(expected.Parameters.Keys, c.Label);
            foreach (var (key, value) in expected.Parameters)
                if (actual.Parameters.TryGetValue(key, out var given))
                    Text(given).Should().Be(Text(value), $"{c.Label}: {key}");
        }
    }

    // ---- AuditEndpoints.ReadQueryPaging (S.2f6c3a, Decision 6) ----------------------------------------------------------------

    private const string PagingFunction = "RetrieveDuplicates";

    private static QueryPaging ReadQueryPaging(JsonNode node) =>
        (QueryPaging)Internal(typeof(AuditEndpoints), "ReadQueryPaging", [typeof(string), typeof(JsonNode)], PagingFunction, node)!;

    private static PagingInfo ReadPagingInfo(JsonNode node) =>
        (PagingInfo)Internal(typeof(AuditEndpoints), "ReadPagingInfo", [typeof(string), typeof(JsonNode)], PagingFunction, node)!;

    /// <summary>
    /// The reading <c>AuditEndpoints.ReadPagingInfo</c> did before it became the shim of <c>ReadQueryPaging</c>, written out: each
    /// property set in the body's order, with the same refusals.
    /// </summary>
    private static PagingInfo ReadAsBefore(JsonNode node)
    {
        const string Ns = "Microsoft.Dynamics.CRM";
        if (node is not JsonObject properties)
            throw XrmdFaultException.InvalidArgument($"The parameter 'PagingInfo' of function '{PagingFunction}' must be a {Ns}.PagingInfo object.");
        var paging = new PagingInfo();
        foreach (var (name, value) in properties)
        {
            XrmdFaultException Invalid(string type) =>
                XrmdFaultException.InvalidArgument($"The property '{name}' of parameter 'PagingInfo' of function '{PagingFunction}' must be an {type}.");
            switch (name)
            {
                case "@odata.type":
                    break;
                case "PageNumber":
                    paging.PageNumber = value is JsonValue p && p.TryGetValue<int>(out var page) ? page : throw Invalid("Edm.Int32");
                    break;
                case "Count":
                    paging.Count = value is JsonValue c && c.TryGetValue<int>(out var count) ? count : throw Invalid("Edm.Int32");
                    break;
                case "ReturnTotalRecordCount":
                    paging.ReturnTotalRecordCount = value is JsonValue t && t.TryGetValue<bool>(out var total) ? total : throw Invalid("Edm.Boolean");
                    break;
                case "PagingCookie":
                    paging.PagingCookie = value is null ? null : value is JsonValue k && k.TryGetValue<string>(out var cookie) ? cookie : throw Invalid("Edm.String");
                    break;
                default:
                    throw XrmdFaultException.InvalidArgument($"The property '{name}' of parameter 'PagingInfo' is not a property of {Ns}.PagingInfo.");
            }
        }
        return paging;
    }

    /// <summary>Every <c>PagingInfo</c> JSON the probes send that is read, and others of each property and type.</summary>
    public static TheoryData<string> AcceptedPaging => new()
    {
        """{"PageNumber":1,"Count":50}""",
        """{"PageNumber":1,"Count":0}""",
        """{"PageNumber":0,"Count":50}""",
        """{"@odata.type":"Microsoft.Dynamics.CRM.PagingInfo","PageNumber":2,"Count":10,"ReturnTotalRecordCount":true,"PagingCookie":"<cookie page=\"1\" />"}""",
        """{"Count":10,"PageNumber":3,"PagingCookie":"<cookie page=\"2\" />","ReturnTotalRecordCount":false}""",
        """{"PagingCookie":null}""",
        """{"PageNumber":-1,"Count":5001}""",
        """{}""",
    };

    /// <summary>Every <c>PagingInfo</c> JSON the probes send that is refused, and a refusal of each property and type.</summary>
    public static TheoryData<string> RefusedPaging => new()
    {
        "5",
        "\"f6c3\"",
        "[1]",
        """{"PageNumber":1,"Count":50,"Extra":1}""",
        """{"pagenumber":1}""",
        """{"PageNumber":"1"}""",
        """{"PageNumber":null}""",
        """{"Count":1.5}""",
        """{"ReturnTotalRecordCount":1}""",
        """{"PagingCookie":5}""",
        """{"PageNumber":1,"Count":"x","Extra":1}""",
    };

    /// <summary>
    /// For every accepted <c>PagingInfo</c>, the SDK twin of <c>ReadQueryPaging</c>'s <see cref="QueryPaging"/> equals, property by
    /// property, the <see cref="PagingInfo"/> of <c>ReadPagingInfo</c> and of the reading it did before (<see cref="ReadAsBefore"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(AcceptedPaging))]
    public void Paging_reader_twins_agree(string json)
    {
        var model = ReadQueryPaging(JsonNode.Parse(json)!);
        var expected = Properties(ReadAsBefore(JsonNode.Parse(json)!));
        Properties(model.ToSdk()).Should().Equal(expected);
        Properties(ReadPagingInfo(JsonNode.Parse(json)!)).Should().Equal(expected);
        Text(model).Should().Be(Text(ReadAsBefore(JsonNode.Parse(json)!).ToModel()));
    }

    /// <summary>Every refused <c>PagingInfo</c> gives the same fault, code, status and text, from both readers and as before.</summary>
    [Theory]
    [MemberData(nameof(RefusedPaging))]
    public void Paging_reader_twins_refuse_alike(string json)
    {
        var before = FluentActions.Invoking(() => ReadAsBefore(JsonNode.Parse(json)!)).Should().Throw<XrmdFaultException>().Which;
        foreach (var read in new Action[] { () => ReadQueryPaging(JsonNode.Parse(json)!), () => ReadPagingInfo(JsonNode.Parse(json)!) })
        {
            var fault = FluentActions.Invoking(read).Should().Throw<XrmdFaultException>().Which;
            (fault.ErrorCode, fault.HttpStatus, fault.Message).Should().Be((before.ErrorCode, before.HttpStatus, before.Message));
        }
    }

    /// <summary>Every public property of <paramref name="paging"/> as <c>name=value</c>, in declaration order.</summary>
    private static List<string> Properties(PagingInfo paging) =>
        typeof(PagingInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Select(p => $"{p.Name}={p.GetValue(paging) ?? "null"}").ToList();

    /// <summary>
    /// A value as compared: its CLR type, then its members (a bag item by item, in order; a record by name, id, columns in order and
    /// keys; a query or paging property by property; an array item by item; a <see cref="DateTime"/> with its kind).
    /// </summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id} {r.Name ?? "-"} " + string.Join("; ", r.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}")) + $" {r.RowVersion ?? "-"}",
        Record e => $"Record {e.LogicalName} {e.Id} [" + string.Join("; ", e.Attributes.Select(a => $"{a.Key}={Text(a.Value)}")) + "] keys [" +
                    string.Join("; ", e.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}")) + $"] {e.RowVersion ?? "-"}",
        ParameterBag b => "ParameterBag {" + string.Join("; ", b.Select(p => $"{p.Key}={Text(p.Value)}")) + "}",
        QueryDefinition or QueryPaging => $"{value.GetType().FullName} {JsonSerializer.Serialize(value, value.GetType())}",
        Array a => $"{value.GetType().FullName} [" + string.Join("; ", a.Cast<object?>().Select(Text)) + "]",
        DateTime d => $"DateTime {d.ToString("O", System.Globalization.CultureInfo.InvariantCulture)} {d.Kind}",
        IFormattable f => $"{value.GetType().FullName} {f.ToString(null, System.Globalization.CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().FullName} {value}",
    };
}
