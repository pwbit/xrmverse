using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Records;
using Xrmd.Model.Security;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6c4a, Decisions 5 and 6: the model request each builder of <c>AuditEndpoints</c> and <c>AccessActions</c> sends through the
/// organization service's model door is the model twin of the SDK request the routes built before
/// (<see cref="Xrmd.Abstractions.Sdk.SdkMessages.ToModel(Microsoft.Xrm.Sdk.OrganizationRequest)"/> of that request, written here with
/// today's SDK values): the same name, the same parameters in the same order, equal values of the same CLR types. An input with two
/// faults is refused with the text of the one today's builder reads first.
/// </summary>
public class AccessAuditDoorRequestTests
{
    private static readonly Guid Id = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c49201");
    private static readonly Guid User = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c49202");
    private static readonly Guid Team = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6c49203");

    private static EntityMetadata Table(string name, string set) =>
        ActionRecordReaderTests.Entity(name, set, null, new StringAttributeMetadata { LogicalName = "name", MaxLength = 100 });

    private static readonly FakeStore Store = new(Table("account", "accounts"), Table("systemuser", "systemusers"), Table("team", "teams"));

    private static Func<string, string?> Aliases(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static string EntityForm(string table, Guid id) => $$"""{"@odata.type":"Microsoft.Dynamics.CRM.{{table}}","{{table}}id":"{{id}}"}""";

    // ---- the requests ------------------------------------------------------------------------------------------------------------

    /// <summary>One input of one builder: the builder call, and today's request, as the route built it.</summary>
    private sealed record Case(string Label, Func<Request> Build, OrganizationRequest Today);

    /// <summary>
    /// Each <c>Target</c> form a route reads, with the text a function holds it as: <c>@odata.id</c> in single and double quotes, as
    /// a set and id or a full URL, and the entity form (<c>@odata.type</c> short, qualified, with <c>#</c>, the key first).
    /// </summary>
    private static string[] Targets(string set, string table, Guid id) =>
    [
        $"{{'@odata.id':'{set}({id})'}}",
        $"{{\"@odata.id\":\"{set}({id})\"}}",
        $"{{'@odata.id':'https://org.example.com/api/data/v9.2/{set}({id})'}}",
        $"{{\"@odata.id\":\"https://org.example.com/api/data/v9.2/{set}({id})\"}}",
        $"{{\"@odata.type\":\"Microsoft.Dynamics.CRM.{table}\",\"{table}id\":\"{id}\"}}",
        $"{{'@odata.type':'#Microsoft.Dynamics.CRM.{table}','{table}id':'{id}'}}",
        $"{{\"{table}id\":\"{id}\",\"@odata.type\":\"{table}\"}}",
    ];

    /// <summary>Each <c>PagingInfo</c> a history reads, with today's SDK paging: every property, in either order, none, the annotation.</summary>
    private static (string Json, PagingInfo Paging)[] Pagings() =>
    [
        ("""{"PageNumber":1,"Count":2,"ReturnTotalRecordCount":true}""", new PagingInfo { PageNumber = 1, Count = 2, ReturnTotalRecordCount = true }),
        ("""{"@odata.type":"Microsoft.Dynamics.CRM.PagingInfo","PageNumber":2,"Count":1,"ReturnTotalRecordCount":false,"PagingCookie":"<cookie page=\"1\" />"}""",
            new PagingInfo { PageNumber = 2, Count = 1, ReturnTotalRecordCount = false, PagingCookie = "<cookie page=\"1\" />" }),
        ("""{"PagingCookie":null,"Count":5000,"PageNumber":3}""", new PagingInfo { PagingCookie = null, Count = 5000, PageNumber = 3 }),
        ("""{}""", new PagingInfo()),
    ];

    /// <summary>Today's plain request: the parameters set in the order given.</summary>
    private static OrganizationRequest Plain(string name, params (string Name, object Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static IEnumerable<Case> AuditCases()
    {
        const string Record = "RetrieveRecordChangeHistory", Attribute = "RetrieveAttributeChangeHistory";
        var target = new EntityReference("account", Id);
        foreach (var t in Targets("accounts", "account", Id))
        {
            // The record history: the Target alone, with null paging, inline and aliased.
            yield return new($"{Record} aliased {t}",
                () => AuditEndpoints.ToFunctionRequest(Record, "Target=@t", Aliases(("@t", t)), Store), Plain(Record, ("Target", target)));
            yield return new($"{Record} inline {t}",
                () => AuditEndpoints.ToFunctionRequest(Record, $"Target={t}", Aliases(), Store), Plain(Record, ("Target", target)));
            yield return new($"{Record} null paging {t}",
                () => AuditEndpoints.ToFunctionRequest(Record, "Target=@t,PagingInfo=null", Aliases(("@t", t)), Store), Plain(Record, ("Target", target)));
            yield return new($"{Record} aliased null paging {t}",
                () => AuditEndpoints.ToFunctionRequest(Record, "PagingInfo=@p,Target=@t", Aliases(("@t", t), ("@p", "null")), Store), Plain(Record, ("Target", target)));
            foreach (var (json, paging) in Pagings())
            {
                yield return new($"{Record} {t} {json}",
                    () => AuditEndpoints.ToFunctionRequest(Record, "Target=@t,PagingInfo=@p", Aliases(("@t", t), ("@p", json)), Store),
                    Plain(Record, ("Target", target), ("PagingInfo", paging)));
                yield return new($"{Record} reversed {t} {json}",
                    () => AuditEndpoints.ToFunctionRequest(Record, $"PagingInfo={json},Target=@t", Aliases(("@t", t)), Store),
                    Plain(Record, ("PagingInfo", paging), ("Target", target)));
            }

            // The attribute history: the column single- and double-quoted, inline and aliased, the three parameters in three orders.
            foreach (var (text, column) in new[] { ("'description'", "description"), ("\"description\"", "description"), ("'it''s'", "it's") })
            {
                yield return new($"{Attribute} {t} {text}",
                    () => AuditEndpoints.ToFunctionRequest(Attribute, $"Target=@t,AttributeLogicalName={text}", Aliases(("@t", t)), Store),
                    Plain(Attribute, ("Target", target), ("AttributeLogicalName", column)));
                yield return new($"{Attribute} aliased {t} {text}",
                    () => AuditEndpoints.ToFunctionRequest(Attribute, "AttributeLogicalName=@a,PagingInfo=@p,Target=@t",
                        Aliases(("@t", t), ("@a", text), ("@p", Pagings()[1].Json)), Store),
                    Plain(Attribute, ("AttributeLogicalName", column), ("PagingInfo", Pagings()[1].Paging), ("Target", target)));
                yield return new($"{Attribute} paging first {t} {text}",
                    () => AuditEndpoints.ToFunctionRequest(Attribute, $"PagingInfo={Pagings()[0].Json},Target={t},AttributeLogicalName={text}", Aliases(), Store),
                    Plain(Attribute, ("PagingInfo", Pagings()[0].Paging), ("Target", target), ("AttributeLogicalName", column)));
            }
        }

        // DeleteRecordChangeHistory: the entity form only, instance annotations skipped; an empty body.
        const string DeleteHistory = "DeleteRecordChangeHistory", DeleteData = "DeleteAuditData";
        foreach (var body in new[]
                 {
                     $$$"""{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.account","accountid":"{{{Id}}}"}}""",
                     $$$"""{"@odata.context":"x","Target":{"accountid":"{{{Id}}}","@odata.type":"#Microsoft.Dynamics.CRM.account"}}""",
                     $$"""{"Target":{"@odata.type":"account","accountid":"{{Id.ToString().ToUpperInvariant()}}"},"@f6c4.note":1}""",
                 })
            yield return new($"{DeleteHistory} {body}", () => AuditEndpoints.ToActionRequest(DeleteHistory, Body(body), Store),
                Plain(DeleteHistory, ("Target", target)));
        yield return new($"{DeleteHistory} empty", () => AuditEndpoints.ToActionRequest(DeleteHistory, Body("{}"), Store), Plain(DeleteHistory));

        // DeleteAuditData: an EndDate with and without time, with and without an offset, an annotation; an empty body.
        foreach (var (text, utc) in new[]
                 {
                     ("2002-06-30T00:00:00Z", new DateTime(2002, 6, 30, 0, 0, 0, DateTimeKind.Utc)),
                     ("2002-12-31", new DateTime(2002, 12, 31, 0, 0, 0, DateTimeKind.Utc)),
                     ("2002-06-30T10:00:00+02:00", new DateTime(2002, 6, 30, 8, 0, 0, DateTimeKind.Utc)),
                     ("2002-06-30T10:00:00", new DateTime(2002, 6, 30, 10, 0, 0, DateTimeKind.Utc)),
                     ("2002-06-30T10:00Z", new DateTime(2002, 6, 30, 10, 0, 0, DateTimeKind.Utc)),
                     ("2002-06-30T10:00:00.1234567-05:00", new DateTime(2002, 6, 30, 15, 0, 0, DateTimeKind.Utc).AddTicks(1234567)),
                 })
        {
            yield return new($"{DeleteData} {text}", () => AuditEndpoints.ToActionRequest(DeleteData, Body($$"""{"EndDate":"{{text}}"}"""), Store),
                Plain(DeleteData, ("EndDate", utc)));
            yield return new($"{DeleteData} annotated {text}",
                () => AuditEndpoints.ToActionRequest(DeleteData, Body($$"""{"@odata.type":"x","EndDate":"{{text}}"}"""), Store),
                Plain(DeleteData, ("EndDate", utc)));
        }
        yield return new($"{DeleteData} empty", () => AuditEndpoints.ToActionRequest(DeleteData, Body("{}"), Store), Plain(DeleteData));
    }

    /// <summary>
    /// For the inputs of the audit probes that build a request (each function's parameters inline and aliased, in either order, single
    /// and double quotes, a full URL, <c>null</c>, every <c>PagingInfo</c> property; each action body with annotations, an
    /// <c>EndDate</c> with and without time and offset), <see cref="AuditEndpoints.ToFunctionRequest"/>'s and
    /// <see cref="AuditEndpoints.ToActionRequest"/>'s request is the model twin of today's plain request.
    /// </summary>
    [Fact]
    public void Audit_requests_are_the_model_twins_of_todays()
    {
        var cases = AuditCases().ToList();
        cases.Should().HaveCount(7 * (4 + 4 * 2 + 3 * 3) + 4 + 6 * 2 + 1);
        AssertTwins(cases);
    }

    private static IEnumerable<Case> AccessCases()
    {
        var target = new EntityReference("account", Id);
        var principals = new[] { ("systemusers", "systemuser", User), ("teams", "team", Team) };
        foreach (var t in Targets("accounts", "account", Id))
        {
            foreach (var (set, table, id) in principals)
            {
                var today = () => new RetrievePrincipalAccessRequest { Target = target, Principal = new EntityReference(table, id) };
                yield return new($"RetrievePrincipalAccess {set} aliased {t}",
                    () => AccessActions.ToRetrievePrincipalAccess($"{set}({id})", "Target=@t", Aliases(("@t", t)), Store), today());
                yield return new($"RetrievePrincipalAccess {set} inline {t}",
                    () => AccessActions.ToRetrievePrincipalAccess($"{set}({id})", $"Target={t}", Aliases(), Store), today());
            }
            yield return new($"RetrieveSharedPrincipalsAndAccess aliased {t}",
                () => AccessActions.ToRetrieveShared("Target=@t", Aliases(("@t", t)), Store), new RetrieveSharedPrincipalsAndAccessRequest { Target = target });
            yield return new($"RetrieveSharedPrincipalsAndAccess inline {t}",
                () => AccessActions.ToRetrieveShared($"Target={t}", Aliases(), Store), new RetrieveSharedPrincipalsAndAccessRequest { Target = target });
        }

        // The share actions: each right, a combination, all, None; a user and a team; Target as an @odata.id and in the entity form;
        // the body's parameters and properties in either order.
        var rights = new (string Text, AccessRights Rights)[]
        {
            ("ReadAccess", AccessRights.ReadAccess), ("WriteAccess", AccessRights.WriteAccess), ("AppendAccess", AccessRights.AppendAccess),
            ("AppendToAccess", AccessRights.AppendToAccess), ("CreateAccess", AccessRights.CreateAccess), ("DeleteAccess", AccessRights.DeleteAccess),
            ("ShareAccess", AccessRights.ShareAccess), ("AssignAccess", AccessRights.AssignAccess), ("None", AccessRights.None),
            ("readaccess, ShareAccess", AccessRights.ReadAccess | AccessRights.ShareAccess),
            (" DeleteAccess , AssignAccess ", AccessRights.DeleteAccess | AccessRights.AssignAccess),
            ("ReadAccess, WriteAccess, AppendAccess, AppendToAccess, CreateAccess, DeleteAccess, ShareAccess, AssignAccess",
                AccessRights.ReadAccess | AccessRights.WriteAccess | AccessRights.AppendAccess | AccessRights.AppendToAccess
                | AccessRights.CreateAccess | AccessRights.DeleteAccess | AccessRights.ShareAccess | AccessRights.AssignAccess),
        };
        var bodyTargets = new[] { $$"""{"@odata.id":"accounts({{Id}})"}""", EntityForm("account", Id) };
        foreach (var action in new[] { "GrantAccess", "ModifyAccess" })
            foreach (var (_, table, id) in principals)
                foreach (var bodyTarget in bodyTargets)
                    foreach (var (text, mask) in rights)
                    {
                        var access = new PrincipalAccess { Principal = new EntityReference(table, id), AccessMask = mask };
                        OrganizationRequest Today() => action == "GrantAccess"
                            ? new GrantAccessRequest { Target = target, PrincipalAccess = access }
                            : new ModifyAccessRequest { Target = target, PrincipalAccess = access };
                        var principal = EntityForm(table, id);
                        yield return new($"{action} {table} {bodyTarget} {text}", () => AccessActions.ToActionRequest(action,
                            Body($$$"""{"Target":{{{bodyTarget}}},"PrincipalAccess":{"AccessMask":"{{{text}}}","Principal":{{{principal}}}}}"""), Store), Today());
                        yield return new($"{action} {table} reversed {bodyTarget} {text}", () => AccessActions.ToActionRequest(action,
                            Body($$$"""{"PrincipalAccess":{"@odata.type":"Microsoft.Dynamics.CRM.PrincipalAccess","Principal":{{{principal}}},"AccessMask":"{{{text}}}"},"@odata.context":"x","Target":{{{bodyTarget}}}}"""), Store),
                            Today());
                    }
        foreach (var (set, table, id) in principals)
            foreach (var bodyTarget in bodyTargets)
                foreach (var revokee in new[] { EntityForm(table, id), $$"""{"@odata.id":"{{set}}({{id}})"}""" })
                {
                    var today = () => new RevokeAccessRequest { Target = target, Revokee = new EntityReference(table, id) };
                    yield return new($"RevokeAccess {revokee} {bodyTarget}",
                        () => AccessActions.ToActionRequest("RevokeAccess", Body($$"""{"Target":{{bodyTarget}},"Revokee":{{revokee}}}"""), Store), today());
                    yield return new($"RevokeAccess reversed {revokee} {bodyTarget}",
                        () => AccessActions.ToActionRequest("RevokeAccess", Body($$"""{"Revokee":{{revokee}},"Target":{{bodyTarget}}}"""), Store), today());
                }
    }

    /// <summary>
    /// For the inputs of the access probes (each right alone, a combination, all, <c>None</c>; a user and a team; every <c>Target</c>
    /// form; either order of the body), each builder of <see cref="AccessActions"/> answers the model twin of today's typed request.
    /// </summary>
    [Fact]
    public void Access_requests_are_the_model_twins_of_todays()
    {
        var cases = AccessCases().ToList();
        cases.Should().HaveCount(7 * (2 * 2 + 2) + 2 * 2 * 2 * 12 * 2 + 2 * 2 * 2 * 2);
        AssertTwins(cases);
    }

    /// <summary>Each case's request has today's name, then the keys of the model twin of today's request in order, equal values of the same CLR types.</summary>
    private static void AssertTwins(List<Case> cases)
    {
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

    /// <summary>
    /// A value as compared: its CLR type, then its members (a reference by name, id, keys and row version; a paging property by
    /// property; a principal access by principal and mask; a <see cref="DateTime"/> with its kind).
    /// </summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id} {r.Name ?? "-"} " + string.Join("; ", r.KeyAttributes.Select(a => $"{a.Key}={Text(a.Value)}")) + $" {r.RowVersion ?? "-"}",
        QueryPaging => $"{value.GetType().FullName} {JsonSerializer.Serialize(value, value.GetType())}",
        PrincipalAccessValue p => $"PrincipalAccessValue {Text(p.Principal)} {Text(p.AccessMask)}",
        DateTime d => $"DateTime {d.ToString("O", CultureInfo.InvariantCulture)} {d.Kind}",
        IFormattable f => $"{value.GetType().FullName} {f.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().FullName} {value}",
    };

    // ---- First_fault_is_todays ------------------------------------------------------------------------------------------------

    /// <summary>One input with two faults: the builder call, and the text of the fault today's builder raised first.</summary>
    private sealed record FirstFault(string Label, Action Build, string Text);

    private static IEnumerable<FirstFault> FirstFaults()
    {
        const string Ns = "Microsoft.Dynamics.CRM";
        var unknownSet = $"{{'@odata.id':'nothings({Id})'}}";
        var badPaging = """{"Page":1}""";
        string UnknownSet(string operation) =>
            $"The '@odata.id' 'nothings({Id})' of parameter 'Target' of operation '{operation}' names the entity set 'nothings', which does not exist.";

        // AuditEndpoints.ToFunctionRequest: the parameters in the URL's order; a missing one after every given one.
        yield return new("record history: a bad Target, then a bad PagingInfo",
            () => AuditEndpoints.ToFunctionRequest("RetrieveRecordChangeHistory", "Target=@t,PagingInfo=@p", Aliases(("@t", unknownSet), ("@p", badPaging)), Store),
            UnknownSet("RetrieveRecordChangeHistory"));
        yield return new("record history: a bad PagingInfo, then a bad Target",
            () => AuditEndpoints.ToFunctionRequest("RetrieveRecordChangeHistory", "PagingInfo=@p,Target=@t", Aliases(("@t", unknownSet), ("@p", badPaging)), Store),
            $"The property 'Page' of parameter 'PagingInfo' is not a property of {Ns}.PagingInfo.");
        yield return new("attribute history: a bad Target and no AttributeLogicalName",
            () => AuditEndpoints.ToFunctionRequest("RetrieveAttributeChangeHistory", $"Target={unknownSet}", Aliases(), Store),
            UnknownSet("RetrieveAttributeChangeHistory"));
        yield return new("attribute history: an unknown parameter, then a bad Target",
            () => AuditEndpoints.ToFunctionRequest("RetrieveAttributeChangeHistory", $"Column='name',Target={unknownSet}", Aliases(), Store),
            "The parameter 'Column' is not a valid parameter for the function 'RetrieveAttributeChangeHistory'.");

        // AuditEndpoints.ToActionRequest: the body's order.
        yield return new("delete history: a Target as an @odata.id, then an unknown parameter",
            () => AuditEndpoints.ToActionRequest("DeleteRecordChangeHistory", Body($$"""{"Target":{"@odata.id":"accounts({{Id}})"},"Extra":1}"""), Store),
            "The parameter 'Target' of operation 'DeleteRecordChangeHistory' must carry '@odata.type' naming its entity type.");
        yield return new("delete history: an unknown parameter, then a Target as an @odata.id",
            () => AuditEndpoints.ToActionRequest("DeleteRecordChangeHistory", Body($$$"""{"Extra":1,"Target":{"@odata.id":"accounts({{{Id}}})"}}"""), Store),
            "The parameter 'Extra' in the request payload is not a valid parameter for the operation 'DeleteRecordChangeHistory'.");
        yield return new("delete data: a bad EndDate, then an unknown parameter",
            () => AuditEndpoints.ToActionRequest("DeleteAuditData", Body("""{"EndDate":"soon","Until":"2002-06-30"}"""), Store),
            "The parameter 'EndDate' of operation 'DeleteAuditData' must be an Edm.DateTimeOffset.");
        yield return new("delete data: an unknown parameter, then a bad EndDate",
            () => AuditEndpoints.ToActionRequest("DeleteAuditData", Body("""{"Until":"2002-06-30","EndDate":"soon"}"""), Store),
            "The parameter 'Until' in the request payload is not a valid parameter for the operation 'DeleteAuditData'.");

        // AccessActions.ToRetrievePrincipalAccess: the bound segment before the parameters; the Target read after the whole list.
        yield return new("principal access: a key that is not a GUID and a bad Target",
            () => AccessActions.ToRetrievePrincipalAccess("systemusers(abc)", $"Target={unknownSet}", Aliases(), Store),
            "Invalid key 'abc' for entity set 'systemusers': a GUID is expected.");
        yield return new("principal access: a bad Target, then an unknown parameter",
            () => AccessActions.ToRetrievePrincipalAccess($"teams({Team})", $"Target={unknownSet},Extra=1", Aliases(), Store),
            "The parameter 'Extra' is not a valid parameter for the function 'RetrievePrincipalAccess'.");
        yield return new("shared principals: a bad Target, then an unknown parameter",
            () => AccessActions.ToRetrieveShared("Target=@t,Extra=1", Aliases(("@t", unknownSet)), Store),
            "The parameter 'Extra' is not a valid parameter for the function 'RetrieveSharedPrincipalsAndAccess'.");

        // AccessActions.ToActionRequest: Target before the second parameter, AccessMask before Principal.
        foreach (var action in new[] { "GrantAccess", "ModifyAccess" })
        {
            yield return new($"{action}: a bad AccessMask and a bad Principal",
                () => AccessActions.ToActionRequest(action, Body($$$"""{"Target":{{{EntityForm("account", Id)}}},"PrincipalAccess":{"Principal":{"@odata.id":"nothings({{{User}}})"},"AccessMask":"Bogus"}}"""), Store),
                $"The parameter 'AccessMask' of operation '{action}' must be a {Ns}.AccessRights value: member names joined by commas (None, ReadAccess, WriteAccess, AppendAccess, AppendToAccess, CreateAccess, DeleteAccess, ShareAccess, AssignAccess).");
            yield return new($"{action}: a bad Target and no PrincipalAccess",
                () => AccessActions.ToActionRequest(action, Body($$$"""{"Target":{"@odata.id":"nothings({{{Id}}})"}}"""), Store),
                $"The '@odata.id' 'nothings({Id})' of parameter 'Target' of operation '{action}' names the entity set 'nothings', which does not exist.");
        }
        yield return new("RevokeAccess: a bad Target and no Revokee",
            () => AccessActions.ToActionRequest("RevokeAccess", Body($$$"""{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.nothing","nothingid":"{{{Id}}}"}}"""), Store),
            "The parameter 'Target' of operation 'RevokeAccess' names the entity type 'nothing', which does not exist.");
        yield return new("RevokeAccess: a bad Revokee before a bad Target",
            () => AccessActions.ToActionRequest("RevokeAccess", Body($$"""{"Revokee":"x","Target":5}"""), Store),
            "The parameter 'Target' of operation 'RevokeAccess' must be an entity reference object.");
    }

    /// <summary>
    /// For an input with two faults, each builder is refused with today's text of the fault it read first: the function parameters in
    /// the URL's order (the bound segment first, and <c>Target</c> after the whole list for the access functions), the body in its order
    /// for the audit actions, <c>Target</c> before the second parameter and <c>AccessMask</c> before <c>Principal</c> for the access
    /// actions.
    /// </summary>
    [Fact]
    public void First_fault_is_todays()
    {
        var cases = FirstFaults().ToList();
        cases.Should().HaveCount(17);
        using var scope = new AssertionScope();
        foreach (var c in cases)
        {
            var fault = FluentActions.Invoking(c.Build).Should().Throw<XrmdFaultException>(c.Label).Which;
            (fault.HttpStatus, fault.Message).Should().Be((400, c.Text), c.Label);
        }
    }
}
