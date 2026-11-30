using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Migration.Planning;
using static Xrmd.Integration.Tests.MigrationTestPackage;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The dry run of a data-only package (migration scenarios spec §5.2, plan task 3): the plan of the components the target lacks for the
/// package's data, with their rows, the differences no solution can fix, and the owner's decisions kept across a refresh. Each test serves
/// a database of its own with the async worker on; invented names (<see cref="SourceSchemaFixture"/>).
/// </summary>
[Collection("xrmd")]
public sealed class MigrationPlanTests(XrmdFixture fx) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-plan-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MigrationPhaseHarness Host() => new(fx.WithOwnDatabase(b => b.UseSetting("Pipeline:AsyncWorkerEnabled", "true")), fx);

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    /// <summary>Uploads <paramref name="package"/>, runs a dry run (with <paramref name="plan"/> when given) and returns its report.</summary>
    internal static async Task<JsonObject> DryRunAsync(XrmdFixture fx, MigrationPhaseHarness h, string package, string? plan = null)
    {
        var packageId = await UploadAsync(h.App.CreateClient(), DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl), package);
        var body = new JsonObject { ["passphrase"] = Passphrase, ["packageId"] = packageId.ToString(), ["options"] = new JsonObject { ["dryRun"] = true } };
        if (plan is not null) body["plan"] = plan;
        var started = await ReadAsync(await h.SendAsync(HttpMethod.Post, "admin/migrate/runs", body.ToJsonString()), HttpStatusCode.Accepted);
        var runId = Guid.Parse(started["runId"]!.GetValue<string>());
        await MigrationRunPolling.WaitSettledAsync(async () => await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}"), HttpStatusCode.OK),
            TimeSpan.FromSeconds(180));
        return await ReadAsync(await h.SendAsync(HttpMethod.Get, $"admin/migrate/runs/{runId}/report"), HttpStatusCode.OK);
    }

    /// <summary>The target already has the choice column account.new_tier with the option 100000000 only.</summary>
    internal static async Task AddTierAsync(MigrationPhaseHarness h, XrmdFixture fx)
    {
        var admin = TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId);
        await admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account",
            Attribute = new PicklistAttributeMetadata
            {
                SchemaName = "new_tier", LogicalName = "new_tier", DisplayName = new Label("Tier", 1033),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                OptionSet = new OptionSetMetadata { IsGlobal = false, Options = { new OptionMetadata(new Label("Gold", 1033), 100000000) } },
            },
        });
    }

    private static MigrationPlan PlanOf(JsonObject report) => PlanReader.Read(report["plan"]!.GetValue<string>());

    [Fact]
    public async Task Dry_run_lists_missing_components_with_rows()
    {
        await using var h = Host();
        await AddTierAsync(h, fx);
        var report = await DryRunAsync(fx, h, SourceSchemaFixture.Package(_root));

        report["state"]!.GetValue<string>().Should().Be("completed", report.ToJsonString());
        var plan = PlanOf(report);
        plan.Components.Select(c => (c.Kind, c.Table, c.Name, c.Value, c.Rows, c.Create)).Should().BeEquivalentTo(new (PlanKind, string?, string, int?, long, bool?)[]
        {
            (PlanKind.Table, null, "new_project", null, 3, null),
            (PlanKind.Column, "new_project", "new_name", null, 3, null),
            (PlanKind.Column, "new_project", "new_accountid", null, 1, null),
            (PlanKind.Column, "account", "new_segment", null, 2, null),
            (PlanKind.Column, "account", "new_code", null, 2, null),
            (PlanKind.OptionValue, "account", "new_tier", 100000003, 1, null),
            (PlanKind.StatusReason, "account", "account", 100000002, 1, null),
            (PlanKind.StatusReason, "new_project", "new_project", 100000004, 1, null),
            (PlanKind.Relationship, null, "new_project_contact", null, 1, null),
        });
        plan.Components.Single(c => c.Name == "new_project_contact").Should().Match<PlanComponent>(c => c.Type == "ManyToMany" && c.From == "new_project" && c.To == "contact");
        plan.Publishers.Should().Equal(new PlanPublisher("contoso", "new", 10000, false));
        plan.Blocking.Should().BeEmpty();
        plan.Package.Source.Should().Be("https://contoso.example.com");
    }

    [Fact]
    public async Task Column_of_another_type_is_blocking()
    {
        await using var h = Host();
        await AddTierAsync(h, fx);
        var admin = TestServices.NewOrganizationService(h.App.Services, fx.AdminObjectId);
        await admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "account",
            Attribute = new IntegerAttributeMetadata { SchemaName = "new_code", LogicalName = "new_code", DisplayName = new Label("Code", 1033),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None) },
        });
        var plan = PlanOf(await DryRunAsync(fx, h, SourceSchemaFixture.Package(_root)));

        plan.Components.Should().NotContain(c => c.Name == "new_code");
        plan.Blocking.Should().ContainSingle().Which.Should().Match<PlanBlocking>(b => b.Kind == "column-type" && b.Table == "account" && b.Name == "new_code"
            && b.SourceShape == "String" && b.TargetShape == "Integer" && b.Rows == 2);
    }

    [Fact]
    public async Task First_party_and_standard_components_are_never_planned()
    {
        await using var h = Host();
        await AddTierAsync(h, fx);
        var plan = PlanOf(await DryRunAsync(fx, h, SourceSchemaFixture.Package(_root, more: p =>
            p.Table("quote", "quoteid", [Record(Guid.NewGuid(), ("name", new Xrmd.Migration.Records.StringValue("Q1")))]))));

        plan.Components.Should().NotContain(c => c.Name.StartsWith("msdyn_", StringComparison.Ordinal) || c.Name == "name" || c.Name == "quote" || c.Table == "quote");
    }

    [Fact]
    public async Task Refresh_keeps_decisions()
    {
        await using var h = Host();
        await AddTierAsync(h, fx);
        var package = SourceSchemaFixture.Package(_root);
        var first = PlanOf(await DryRunAsync(fx, h, package));
        var decided = first with { Components = [.. first.Components.Select(c => c.Name == "new_project" && c.Kind == PlanKind.Table ? c with { Create = true } : c)] };

        var again = PlanOf(await DryRunAsync(fx, h, package, PlanWriter.Write(decided)));

        again.Components.Single(c => c.Kind == PlanKind.Table).Create.Should().BeTrue();
        again.Components.Where(c => c.Kind != PlanKind.Table).Should().OnlyContain(c => c.Create == null);
    }

    [Fact]
    public async Task Lookup_to_a_table_neither_present_nor_planned_is_blocking()
    {
        await using var h = Host();
        await MigrationPlanTests.AddTierAsync(h, fx);
        var schema = SourceSchemaFixture.Schema();
        var lookup = schema["columns"]!.AsArray()[1]!.DeepClone().AsObject();
        lookup["column"] = "new_quoteid";
        lookup["metadata"]!["LogicalName"] = "new_quoteid";
        lookup["metadata"]!["SchemaName"] = "new_quoteid";
        lookup["metadata"]!["Targets"] = new JsonArray("quote");
        lookup["relationship"]!["SchemaName"] = "new_quote_new_project";
        lookup["relationship"]!["ReferencedEntity"] = "quote";
        lookup["relationship"]!["ReferencedAttribute"] = "quoteid";
        lookup["relationship"]!["ReferencingAttribute"] = "new_quoteid";
        schema["columns"]!.AsArray().Add(lookup);
        // A row of new_project holds a value in new_quoteid; quote is neither in the organization nor planned.
        var plan = PlanOf(await DryRunAsync(fx, h, SourceSchemaFixture.Package(_root, schema, lookupValues: true)));

        plan.Components.Should().NotContain(c => c.Name == "new_quoteid");
        plan.Blocking.Should().Contain(b => b.Kind == "lookup-target-missing" && b.Table == "new_project" && b.Name == "new_quoteid" && b.TargetShape.Contains("quote"));
    }
}
