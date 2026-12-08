using System.Net;
using FluentAssertions;
using Xrmd.Cli.Apps;
using Xrmd.Cli.Http;
using Xrmd.Migration.Tests.Source;
using Xrmd.Schema;
using Xrmd.Schema.Apps;
using Xrmd.TestSupport;

namespace Xrmd.Cli.Tests;

/// <summary>The organization snapshot of an app definition (X.15b), against a scripted server.</summary>
public sealed class OrgSnapshotLoaderTests
{
    private const string Account = """
        {"LogicalName":"account","SchemaName":"Account","EntitySetName":"accounts","OwnershipType":"UserOwned","PrimaryIdAttribute":"accountid",
         "PrimaryNameAttribute":"name","IsActivity":false,"DisplayName":{"UserLocalizedLabel":{"Label":"Account"}},
         "DisplayCollectionName":{"UserLocalizedLabel":{"Label":"Accounts"}}}
        """;

    private const string Attributes = """
        {"value":[{"LogicalName":"name","SchemaName":"Name","AttributeType":"String",
                   "DisplayName":{"LocalizedLabels":[{"Label":"Nom","LanguageCode":1036},{"Label":"Account Name","LanguageCode":1033}],"UserLocalizedLabel":{"Label":"Nom","LanguageCode":1036}}},
                  {"LogicalName":"parentaccountid","SchemaName":"ParentAccountId","AttributeType":"Lookup","Targets":["account"],
                   "DisplayName":{"LocalizedLabels":[{"Label":"Parent","LanguageCode":1036}],"UserLocalizedLabel":{"Label":"Parent Account","LanguageCode":1036}}},
                  {"LogicalName":"customerid","SchemaName":"CustomerId","AttributeType":"Customer","Targets":["account","contact"]}]}
        """;

    private const string OneToMany = """
        {"value":[{"SchemaName":"account_parent_account","ReferencedEntity":"account","ReferencingEntity":"account","ReferencingAttribute":"parentaccountid"},
                  {"SchemaName":"contact_customer_accounts","ReferencedEntity":"contact","ReferencingEntity":"account","ReferencingAttribute":"customerid"},
                  {"SchemaName":"account_other_manytomany"}]}
        """;

    private static AppDefinition Definition(IEnumerable<string> tables, IEnumerable<AppReference>? references = null, string solution = "AcmeShapes")
    {
        var schema = new SchemaDocument { Publisher = "ac" };
        foreach (var t in tables) schema.Tables.Add(new SchemaTable { Name = t });
        return new AppDefinition(
            new AppSolution(solution, "Acme", "1.0.0.0", new AppPublisher("acme", "Acme", "ac", 12000)),
            schema, new Dictionary<string, AppTableUi>(), [], new AppModule("ac_app", "App", [], []),
            new HashSet<string>(StringComparer.Ordinal), references?.ToList() ?? []);
    }

    private static (XrmdClient Client, FakeHandler Handler) Server(string? solutionRow = null, Func<HttpRequestMessage, HttpResponseMessage>? extra = null)
    {
        var handler = new FakeHandler(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (extra?.Invoke(request) is { } custom) return custom;
            if (url.Contains("EntityDefinitions(LogicalName='account')/Attributes")) return FakeHandler.Json(HttpStatusCode.OK, Attributes);
            if (url.Contains("RelationshipDefinitions?")) return FakeHandler.Json(HttpStatusCode.OK, OneToMany);
            if (url.Contains("EntityDefinitions(LogicalName='account')")) return FakeHandler.Json(HttpStatusCode.OK, Account);
            if (url.Contains("businessunits")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"businessunitid":"11111111-1111-1111-1111-111111111111"}]}""");
            if (url.Contains("roles?") && url.Contains("_businessunitid_value eq 11111111-1111-1111-1111-111111111111"))
                return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"roleid":"22222222-2222-2222-2222-222222222222","name":"Sales"}]}""");
            if (url.Contains("solutions?")) return FakeHandler.Json(HttpStatusCode.OK, solutionRow is null ? """{"value":[]}""" : $$"""{"value":[{{solutionRow}}]}""");
            if (url.EndsWith("/ExportSolution", StringComparison.Ordinal))
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"ExportSolutionFile":"{{Convert.ToBase64String(SourceLayoutFixtures.Zip("XrmSharedTest"))}}"}""");
            if (url.Contains("savedqueries")) return FakeHandler.Json(HttpStatusCode.OK, """{"value":[{"name":"Active Accounts","savedqueryid":"00000000-0000-0000-00aa-000000000001"}]}""");
            return FakeHandler.Json(HttpStatusCode.NotFound, """{"error":{"code":"0x80060888","message":"not found"}}""");
        });
        return (new XrmdClient(new HttpClient(handler), new Uri("http://xrmd.test:5000/"), _ => Task.FromResult("tok")), handler);
    }

    private static string Path(HttpRequestMessage r) => Uri.UnescapeDataString(r.RequestUri!.PathAndQuery);

    [Fact]
    public async Task Loads_only_the_named_tables()
    {
        var (client, handler) = Server();
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        snapshot.Tables.Keys.Should().BeEquivalentTo(["account"]);
        var account = snapshot.Tables["ACCOUNT"];
        account.EntitySetName.Should().Be("accounts");
        account.OwnershipType.Should().Be("UserOwned");
        account.DisplayName.Should().Be("Account");
        account.CollectionName.Should().Be("Accounts");
        account.Columns["parentaccountid"].Should().BeEquivalentTo(new OrgColumn("parentaccountid", "ParentAccountId", "Lookup", ["account"], "Parent Account"));
        // The column's display name: its 1033 label, otherwise its user label, null without one.
        account.Columns["name"].DisplayName.Should().Be("Account Name");
        account.Columns["customerid"].DisplayName.Should().BeNull();
        account.Columns["parentaccountid"].Target.Should().Be("account");
        account.Columns["name"].Targets.Should().BeEmpty();
        account.Columns["name"].Target.Should().BeNull();
        account.OneToMany.Should().ContainSingle().Which.ReferencingColumn.Should().Be("parentaccountid");
        account.Views.Should().BeEmpty();
        snapshot.Roles.Should().ContainSingle().Which.Name.Should().Be("Sales");
        handler.Requests.Select(Path).Where(p => p.Contains("EntityDefinitions")).Should().OnlyContain(p => p.Contains("'account'"));
        handler.Requests.Select(Path).Should().NotContain(p => p.Contains("savedqueries"));
    }

    [Fact]
    public async Task Missing_table_is_absent_not_an_error()
    {
        var (client, _) = Server();
        var references = new[] { new AppReference(AppReferenceKind.LookupTarget, "ac_thing", "contact", 3, 5) };
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account", "ac_thing"], references), default);

        snapshot.Tables.Keys.Should().BeEquivalentTo(["account"]);
    }

    [Fact]
    public async Task Loads_views_only_for_tables_with_view_references()
    {
        var (client, _) = Server();
        var references = new[] { new AppReference(AppReferenceKind.View, "account", "Active Accounts", 3, 5) };
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"], references), default);

        snapshot.Tables["account"].Views.Should().Equal(new OrgView("Active Accounts", Guid.Parse("00000000-0000-0000-00aa-000000000001")));
    }

    [Fact]
    public async Task Views_carry_their_saved_query_ids()
    {
        var (client, handler) = Server();
        var references = new[] { new AppReference(AppReferenceKind.View, "account", "Active Accounts", 3, 5) };
        await OrgSnapshotLoader.LoadAsync(client, Definition(["account"], references), default);

        handler.Requests.Select(Path).Single(p => p.Contains("savedqueries")).Should().Contain("$select=name,savedqueryid");
    }

    [Fact]
    public async Task Keeps_every_target_of_a_polymorphic_lookup()
    {
        var (client, _) = Server();
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        var customer = snapshot.Tables["account"].Columns["customerid"];
        customer.Targets.Should().Equal("account", "contact");
        customer.Target.Should().BeNull();
    }

    [Fact]
    public async Task Managed_solution_has_no_export()
    {
        var (client, handler) = Server("""{"uniquename":"AcmeShapes","ismanaged":true}""");
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        snapshot.Solution.Should().NotBeNull();
        snapshot.Solution!.IsManaged.Should().BeTrue();
        snapshot.Solution.Export.Should().BeNull();
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [SourceLayoutFact]
    public async Task Unmanaged_solution_is_exported()
    {
        var (client, _) = Server("""{"uniquename":"AcmeShapes","ismanaged":false}""");
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        snapshot.Solution!.IsManaged.Should().BeFalse();
        snapshot.Solution.Export.Should().NotBeNull();
    }

    [Fact]
    public async Task Solution_not_in_the_organization_is_null()
    {
        var (client, _) = Server();
        var snapshot = await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        snapshot.Solution.Should().BeNull();
    }

    [Fact]
    public async Task Makes_only_read_calls()
    {
        var (client, handler) = Server("""{"uniquename":"AcmeShapes","ismanaged":true}""");
        await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [SourceLayoutFact]
    public async Task Unmanaged_solution_only_posts_the_export()
    {
        var (client, handler) = Server("""{"uniquename":"AcmeShapes","ismanaged":false}""");
        await OrgSnapshotLoader.LoadAsync(client, Definition(["account"]), default);

        handler.Requests.Where(r => r.Method != HttpMethod.Get).Select(r => $"{r.Method} {r.RequestUri!.AbsolutePath}")
            .Should().ContainSingle().Which.Should().EndWith("/ExportSolution");
    }
}
