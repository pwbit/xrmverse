using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Model.Metadata;
using Xrmd.Pipeline;
using Xrmd.Solution;

namespace Xrmd.Integration.Tests.Metadata;

/// <summary>
/// S.2e3c3b2b2, Task 1: the probes of the edge of the six metadata reads (RetrieveEntity, RetrieveAttribute, RetrieveRelationship,
/// RetrieveOptionSet, RetrieveAllOptionSets, RetrieveAllEntities) at the organization service and at the core's SDK boundary (the
/// plug-in path), written on the code before the edge moves onto the model; the later tasks keep them green and unchanged. Each test
/// runs on an organization of its own arranged by <see cref="MetadataReadProbeTests.ArrangeAsync"/>. The goldens are under
/// <c>tests/fixtures/metadata-read-golden/</c> (<c>edge-*</c>, <c>webapi-emptied-*</c>): written once, never rewritten.
/// </summary>
[Collection("xrmd")]
public sealed class MetadataEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "metadata-read-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Tracked = "new_crgtracked";
    private const string FileTable = "new_crgfile";

    /// <summary>The caller of <c>OrganizationServiceBoundaryTests.Non_member_caller_is_refused_whatever_the_request_carries</c>: no member.</summary>
    private static readonly Guid Outsider = Guid.Parse("0282da32-a96b-41b8-9c5c-4f0df33119e0");

    /// <summary>The 403 of a non-member, literally as <c>Non_member_caller_is_refused_whatever_the_request_carries</c> asserts it.</summary>
    private const string NonMember =
        "0x80072560|403|The user with ObjectId = 0282da32-a96b-41b8-9c5c-4f0df33119e0 is not a member of the organization (no systemuser found).";

    /// <summary>The six reads, each with the key of its single result.</summary>
    private static IEnumerable<(string Label, string Key, Func<OrganizationRequest> Request)> SixReads() =>
    [
        ("RetrieveEntity", "EntityMetadata", () => new RetrieveEntityRequest { LogicalName = Tracked, EntityFilters = EntityFilters.Entity }),
        ("RetrieveAttribute", "AttributeMetadata", () => new RetrieveAttributeRequest { EntityLogicalName = Tracked, LogicalName = "new_name" }),
        ("RetrieveRelationship", "RelationshipMetadata", () => new RetrieveRelationshipRequest { Name = "new_crgtracked_new_tag" }),
        ("RetrieveOptionSet", "OptionSetMetadata", () => new RetrieveOptionSetRequest { Name = "new_crgoptions" }),
        ("RetrieveAllOptionSets", "OptionSetMetadata", () => new RetrieveAllOptionSetsRequest()),
        ("RetrieveAllEntities", "EntityMetadata", () => new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity }),
    ];

    // ---- the six reads at the organization service and the boundary ------------------------------------------------------

    /// <summary>
    /// The six reads through the organization service and through <c>CoreSdkBoundary.ExecuteNonPipelineAsync</c>: per request and
    /// path, the response's CLR type and <c>ResponseName</c>, each result with its CLR type, the dump of a single result (the length and
    /// the names in order for an array) and a fresh copy per call; and a lower-case <c>retrieveentity</c> through the service.
    /// </summary>
    [Fact]
    public async Task Org_service_metadata_reads_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        var file = new StringBuilder();
        foreach (var (label, key, request) in SixReads())
        {
            foreach (var (via, call) in new (string, Func<OrganizationRequest, Task<(OrganizationResponse?, Exception?)>>)[]
                     {
                         ("OrganizationService.ExecuteAsync", r => MetadataReadProbeTests.ViaServiceAsync(kit, r)),
                         ("CoreSdkBoundary.ExecuteNonPipelineAsync", r => MetadataReadProbeTests.ViaBoundaryAsync(kit, r)),
                     })
            {
                file.Append("=== ").Append(label).Append(" (").Append(via).Append(") ===\n");
                var first = await call(request());
                file.Append(OutcomeText(first));
                if (first.Item2 is not null) continue;
                var second = await call(request());
                second.Item2.Should().BeNull($"{label} through {via} answers twice");
                file.Append("fresh copy: ")
                    .Append(first.Item1!.Results.Keys.All(k => Fresh(first.Item1.Results[k], second.Item1!.Results[k])) ? "True" : "False")
                    .Append('\n');
                first.Item1.Results.Keys.Should().Contain(key);
            }
        }

        file.Append("=== retrieveentity (OrganizationService.ExecuteAsync) ===\n");
        file.Append(OutcomeText(await MetadataReadProbeTests.ViaServiceAsync(kit,
            new OrganizationRequest("retrieveentity") { ["LogicalName"] = Tracked })));

        CoreDump.AssertGolden("edge-org-service.txt", kit.Normalize(file.ToString()), Golden);
    }

    /// <summary>The response's type and name, each result with its type and dump (an array: its length and names); or the fault line.</summary>
    private static string OutcomeText((OrganizationResponse? Response, Exception? Fault) outcome)
    {
        if (outcome.Fault is not null) return "Fault: " + FaultText(outcome.Fault) + "\n";
        var response = outcome.Response!;
        var text = new StringBuilder();
        text.Append("Type: ").Append(response.GetType().FullName).Append('\n');
        text.Append("ResponseName: ").Append(response.ResponseName).Append('\n');
        foreach (var key in response.Results.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var value = response.Results[key];
            text.Append("Result ").Append(key).Append(": ").Append(value?.GetType().FullName ?? "null").Append('\n');
            if (value is Array items)
            {
                var names = items.Cast<object>().Select(NameOf).ToList();
                text.Append("Length: ").Append(names.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                text.Append("Names: ").Append(string.Join(",", names)).Append('\n');
            }
            else
            {
                text.Append(CoreDump.ValueText(key, value));
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// True when <paramref name="b"/> shares no instance with <paramref name="a"/>: not the same object, and for arrays the same
    /// length with no element pair the same instance.
    /// </summary>
    private static bool Fresh(object? a, object? b)
    {
        if (a is null || b is null || ReferenceEquals(a, b)) return false;
        if (a is not Array x || b is not Array y) return true;
        return x.Length == y.Length && x.Cast<object>().Zip(y.Cast<object>()).All(p => !ReferenceEquals(p.First, p.Second));
    }

    private static string? NameOf(object o) => o switch
    {
        EntityMetadata e => e.LogicalName,
        OptionSetMetadataBase s => s.Name,
        _ => o.ToString(),
    };

    // ---- faults and their order -----------------------------------------------------------------------------------------

    /// <summary>
    /// The faults of the reads through the organization service: the missing parameters and the unknown names as the administrator,
    /// then the missing parameters as a non-member (the 403 first, whatever the request lacks).
    /// </summary>
    [Fact]
    public async Task Org_service_metadata_read_faults_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        var missing = new (string Label, Func<OrganizationRequest> Request)[]
        {
            ("RetrieveEntity without LogicalName", () => new RetrieveEntityRequest { EntityFilters = EntityFilters.Entity }),
            ("RetrieveAttribute without EntityLogicalName", () => new RetrieveAttributeRequest { LogicalName = "new_name" }),
            ("RetrieveRelationship without Name or MetadataId", () => new RetrieveRelationshipRequest()),
            ("RetrieveOptionSet without Name or MetadataId", () => new RetrieveOptionSetRequest()),
        };
        var unknown = new (string Label, Func<OrganizationRequest> Request)[]
        {
            ("RetrieveEntity nosuch", () => new RetrieveEntityRequest { LogicalName = "nosuch", EntityFilters = EntityFilters.Entity }),
            ("RetrieveAttribute new_crgtracked.nosuch", () => new RetrieveAttributeRequest { EntityLogicalName = Tracked, LogicalName = "nosuch" }),
            ("RetrieveRelationship nosuch", () => new RetrieveRelationshipRequest { Name = "nosuch" }),
        };

        var file = new StringBuilder();
        foreach (var (label, request) in missing.Concat(unknown))
            file.Append(label).Append(": ").Append(await FaultOfAsync(kit.Admin, request())).Append('\n');

        var outsider = TestServices.NewOrganizationService(kit.Services, Outsider);
        foreach (var (label, request) in missing)
        {
            var line = await FaultOfAsync(outsider, request());
            line.Should().Be(nameof(XrmdFaultException) + "|" + NonMember, $"a non-member gets the 403 before the missing parameter ({label})");
            file.Append("non-member ").Append(label).Append(": ").Append(line).Append('\n');
        }

        CoreDump.AssertGolden("edge-org-service-faults.txt", file.ToString(), Golden);
    }

    /// <summary>The fault <paramref name="service"/> raises for <paramref name="request"/>: <c>{type}|0x{code}|{status}|{message}</c>.</summary>
    private static async Task<string> FaultOfAsync(OrganizationService service, OrganizationRequest request)
    {
        try
        {
            await service.ExecuteAsync(request);
        }
        catch (Exception ex)
        {
            return FaultText(ex is AggregateException { InnerException: { } inner } ? inner : ex);
        }
        throw new InvalidOperationException($"Request '{request.RequestName}' raised no fault.");
    }

    private static string FaultText(Exception fault)
    {
        var message = fault.Message.Replace("\r", "\\r").Replace("\n", "\\n");
        return fault is XrmdFaultException x
            ? string.Create(CultureInfo.InvariantCulture, $"{fault.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{message}")
            : $"{fault.GetType().Name}|-|-|{message}";
    }

    // ---- change sets ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// In a change set the four reads that are metadata messages are refused with today's 400; RetrieveEntity and RetrieveAttribute
    /// are not metadata messages there and answer.
    /// </summary>
    [Fact]
    public async Task Metadata_reads_in_a_change_set_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        var (service, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
        await using (changeSet)
        {
            await changeSet.BeginAsync(default);

            foreach (var request in new OrganizationRequest[]
                     {
                         new RetrieveRelationshipRequest { Name = "new_crgtracked_new_tag" }, new RetrieveOptionSetRequest { Name = "new_crgoptions" },
                         new RetrieveAllOptionSetsRequest(), new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity },
                     })
            {
                var act = () => service.ExecuteAsync(request);
                var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
                fault.HttpStatus.Should().Be(400, request.RequestName);
                fault.ErrorCode.Should().Be(unchecked((int)0x80040203), request.RequestName);
                fault.Message.Should().Be($"The {request.RequestName} message cannot run in a change set: it commits in a transaction of its own.");
            }

            var entity = await service.ExecuteAsync(new RetrieveEntityRequest { LogicalName = Tracked, EntityFilters = EntityFilters.Entity });
            entity.Should().BeOfType<RetrieveEntityResponse>().Which.EntityMetadata.LogicalName.Should().Be(Tracked);
            var attribute = await service.ExecuteAsync(new RetrieveAttributeRequest { EntityLogicalName = Tracked, LogicalName = "new_name" });
            attribute.Should().BeOfType<RetrieveAttributeResponse>().Which.AttributeMetadata.LogicalName.Should().Be("new_name");
        }
    }

    // ---- emptied kept settings ------------------------------------------------------------------------------------------

    /// <summary>
    /// Kept empty <c>AttributeType</c>/<c>AttributeTypeName</c> on <c>new_crgtracked.new_name</c> and <c>IsValidForCreate</c>/
    /// <c>IsValidForUpdate</c> on <c>new_crgfile.new_doc</c>: the four settings of each column through every SDK read of the service
    /// and of the boundary, <c>createdon</c>'s <c>AttributeType</c> (no kept element: the constructor's default) beside it, and the
    /// two columns through the Web API.
    /// </summary>
    [Fact]
    public async Task Emptied_kept_settings_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Tracked}.new_name", "<attribute><AttributeType /><AttributeTypeName /></attribute>", default));
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{FileTable}.new_doc", "<attribute><IsValidForCreate /><IsValidForUpdate /></attribute>", default));
        kit.Cache.Invalidate();

        var file = new StringBuilder();
        foreach (var (table, column) in new[] { (Tracked, "new_name"), (FileTable, "new_doc") })
        {
            file.Append("=== ").Append(table).Append('.').Append(column).Append(" ===\n");
            var all = (EntityMetadata[])(await kit.Admin.ExecuteAsync(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes }))
                .Results["EntityMetadata"];
            foreach (var (via, outcome) in new[]
                     {
                         ("service RetrieveAttribute", await MetadataReadProbeTests.ViaServiceAsync(kit,
                             new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column })),
                         ("service RetrieveEntity", await MetadataReadProbeTests.ViaServiceAsync(kit,
                             new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All })),
                         ("boundary RetrieveAttribute", await MetadataReadProbeTests.ViaBoundaryAsync(kit,
                             new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column })),
                         ("boundary RetrieveEntity", await MetadataReadProbeTests.ViaBoundaryAsync(kit,
                             new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All })),
                     })
            {
                outcome.Fault.Should().BeNull(via);
                if (outcome.Response!.Results.TryGetValue("AttributeMetadata", out var attribute))
                {
                    file.Append(SettingsText(via, (AttributeMetadata)attribute));
                }
                else
                {
                    var entity = (EntityMetadata)outcome.Response.Results["EntityMetadata"];
                    file.Append(SettingsText(via, entity.Attributes.Single(a => a.LogicalName == column)));
                    file.Append(SettingsText(via + " createdon", entity.Attributes.Single(a => a.LogicalName == "createdon")));
                }
            }
            var fromAll = all.Single(e => e.LogicalName == table);
            file.Append(SettingsText("service RetrieveAllEntities", fromAll.Attributes.Single(a => a.LogicalName == column)));
            file.Append(SettingsText("service RetrieveAllEntities createdon", fromAll.Attributes.Single(a => a.LogicalName == "createdon")));
        }
        CoreDump.AssertGolden("edge-emptied.txt", file.ToString(), Golden);

        using var client = kit.CreateClient();
        foreach (var (name, path) in new[]
                 {
                     ("webapi-emptied-name.json", $"EntityDefinitions(LogicalName='{Tracked}')/Attributes(LogicalName='new_name')"),
                     ("webapi-emptied-doc.json", $"EntityDefinitions(LogicalName='{FileTable}')/Attributes(LogicalName='new_doc')"),
                 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            CoreDump.AssertGolden(name, kit.Normalize(body), Golden);
        }
    }

    /// <summary>
    /// Task 3 (Decision 3): the emptied kept settings of <see cref="Emptied_kept_settings_are_todays"/> stay null through the mirror's
    /// metadata twins. Each SDK read is read in through a mirror (its <c>EntityFilters</c> crossing as a model value), answered by
    /// <see cref="MetadataReads.Execute"/> on the store, and its model response written out into the typed SDK response; the settings
    /// are the "service" lines of the existing golden <c>edge-emptied.txt</c>, read and compared, never written.
    /// </summary>
    [Fact]
    public async Task Emptied_kept_settings_stay_null_through_the_mirror()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Tracked}.new_name", "<attribute><AttributeType /><AttributeTypeName /></attribute>", default));
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{FileTable}.new_doc", "<attribute><IsValidForCreate /><IsValidForUpdate /></attribute>", default));
        kit.Cache.Invalidate();

        OrganizationResponse Read(OrganizationRequest request, OrganizationResponse typed)
        {
            var mirror = new SdkMirror();
            var model = mirror.In(request)!;
            var response = MetadataReads.Execute(kit.Store, model);
            typed.ResponseName = response.Name;
            mirror.Pair(response, typed);
            return mirror.Out(response)!;
        }

        var file = new StringBuilder();
        foreach (var (table, column) in new[] { (Tracked, "new_name"), (FileTable, "new_doc") })
        {
            file.Append("=== ").Append(table).Append('.').Append(column).Append(" ===\n");
            var attribute = (RetrieveAttributeResponse)Read(new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column },
                new RetrieveAttributeResponse());
            file.Append(SettingsText("service RetrieveAttribute", attribute.AttributeMetadata));
            var entity = ((RetrieveEntityResponse)Read(new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All },
                new RetrieveEntityResponse())).EntityMetadata;
            file.Append(SettingsText("service RetrieveEntity", entity.Attributes.Single(a => a.LogicalName == column)));
            file.Append(SettingsText("service RetrieveEntity createdon", entity.Attributes.Single(a => a.LogicalName == "createdon")));
            var all = ((RetrieveAllEntitiesResponse)Read(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes },
                new RetrieveAllEntitiesResponse())).EntityMetadata;
            all.Should().BeOfType<EntityMetadata[]>();
            var fromAll = all.Single(e => e.LogicalName == table);
            file.Append(SettingsText("service RetrieveAllEntities", fromAll.Attributes.Single(a => a.LogicalName == column)));
            file.Append(SettingsText("service RetrieveAllEntities createdon", fromAll.Attributes.Single(a => a.LogicalName == "createdon")));
        }

        var golden = File.ReadAllLines(Path.Combine(RepositoryRoot(), "tests", "fixtures", Golden, "edge-emptied.txt"))
            .Where(line => line.StartsWith("===", StringComparison.Ordinal) || line.StartsWith("service ", StringComparison.Ordinal));
        file.ToString().TrimEnd('\n').Split('\n').Should().Equal(golden);
    }

    // ---- the reads leave the bridge (Task 4) ----------------------------------------------------------------------------

    /// <summary>The typed SDK response of each of the six reads, by canonical name.</summary>
    private static readonly (string Name, Type Response)[] TypedReads =
    [
        ("RetrieveEntity", typeof(RetrieveEntityResponse)), ("RetrieveAttribute", typeof(RetrieveAttributeResponse)),
        ("RetrieveRelationship", typeof(RetrieveRelationshipResponse)), ("RetrieveOptionSet", typeof(RetrieveOptionSetResponse)),
        ("RetrieveAllOptionSets", typeof(RetrieveAllOptionSetsResponse)), ("RetrieveAllEntities", typeof(RetrieveAllEntitiesResponse)),
    ];

    /// <summary>
    /// Task 4 (Decision 4): the six reads are no longer bridged (the bridge kept its 20 other names; 19 since S.2e4a moved
    /// CalculateRollupField, 15 since S.2e4b moved the four duplicate messages, 13 since S.2e4c2 moved the two mail messages, 12 since S.2e4d2 moved ExecuteCosmosSqlQuery, 11 since it moved the elastic Upsert, then 6 since S.2f2 moved the five audit messages; 0 since S.2f4), and the core's SDK boundary pairs each of their model responses with today's typed SDK response, named
    /// with the canonical name.
    /// </summary>
    [Fact]
    public void Metadata_reads_left_the_bridge()
    {
        CoreSdkMessages.Bridged.Should().BeEmpty();
        CoreSdkMessages.Bridged.Should().NotContain(MetadataReads.Messages);
        MetadataReads.Messages.Should().BeEquivalentTo(TypedReads.Select(r => r.Name));
        foreach (var (name, type) in TypedReads)
        {
            var response = CoreResponses.Typed(name);
            response.Should().BeOfType(type, name);
            response.ResponseName.Should().Be(name);
        }
    }

    /// <summary>
    /// Task 4 (Decision 4): through the core's SDK boundary (the plug-in path) the six reads reach the core as model requests and are
    /// answered there: RetrieveAllEntities' <c>EntityFilters</c> arrives as a <see cref="MetadataFilters"/> of the same value, and the SDK
    /// handler seam (<see cref="CoreHandOff.HandlerRequest"/>) never fires.
    /// </summary>
    [Fact]
    public async Task Boundary_reads_answer_on_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await MetadataReadProbeTests.ArrangeAsync(kit);
        var entered = new List<Xrmd.Model.Messages.Request>();
        var handled = new List<string?>();
        CoreOperations.MessageRequest.Value = r => entered.Add(r);
        CoreHandOff.HandlerRequest.Value = r => handled.Add(r.RequestName);
        try
        {
            var all = await MetadataReadProbeTests.ViaBoundaryAsync(kit, new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes });
            all.Fault.Should().BeNull();
            all.Response.Should().BeOfType<RetrieveAllEntitiesResponse>();
            var request = entered.Should().ContainSingle().Subject;
            request.Name.Should().Be("RetrieveAllEntities");
            request.Parameters["EntityFilters"].Should().BeOfType<MetadataFilters>().Which.Should().Be(MetadataFilters.Attributes);

            foreach (var (label, _, read) in SixReads())
            {
                var outcome = await MetadataReadProbeTests.ViaBoundaryAsync(kit, read());
                outcome.Fault.Should().BeNull(label);
                outcome.Response!.ResponseName.Should().Be(label);
            }
            handled.Should().BeEmpty("the six reads never reach an SDK handler");
        }
        finally
        {
            CoreOperations.MessageRequest.Value = null;
            CoreHandOff.HandlerRequest.Value = null;
        }
    }

    // ---- the organization service and SchemaApplier cross (Task 5) -----------------------------------------------------------

    /// <summary>
    /// Task 5 (Decision 5): the SDK wrappers of the reads are gone: <see cref="CoreOperations"/> has no public <c>RetrieveEntity</c> or
    /// <c>RetrieveAttribute</c>, <see cref="MetadataOperations"/> no public static <c>Retrieve</c>; the organization service's SDK edge
    /// calls neither core wrapper, and <c>SchemaApplier</c> reads the published metadata through <see cref="MetadataReads.Execute"/>.
    /// </summary>
    [Fact]
    public void Metadata_read_wrappers_are_gone()
    {
        typeof(CoreOperations).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(m => m.Name).Should().NotContain(["RetrieveEntity", "RetrieveAttribute"]);
        typeof(MetadataOperations).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => m.Name).Should().NotContain("Retrieve");
        var root = RepositoryRoot();
        // The SDK edge still calls ops.RetrieveUserPrivilegesAsync and ops.RetrieveAppComponentsAsync: only the two metadata wrappers go.
        File.ReadAllText(Path.Combine(root, "src", "Xrmd.Core", "Sdk", "OrganizationService.Sdk.cs"))
            .Should().NotContain("ops.RetrieveEntity").And.NotContain("ops.RetrieveAttribute");
        var applier = File.ReadAllText(Path.Combine(root, "src", "Xrmd.Admin", "SchemaApplier.cs"));
        applier.Should().Contain("MetadataReads.Execute").And.NotContain("MetadataOperations.Retrieve");
    }

    /// <summary>
    /// Task 5 (Decision 5): the arrangement of <see cref="Emptied_kept_settings_are_todays"/>; the emptied kept settings stay null through
    /// the organization service (RetrieveAttribute, RetrieveEntity with all filters, RetrieveAllEntities with the attributes) and the
    /// core's SDK boundary (RetrieveAttribute) after the crossing, and <c>createdon</c> keeps the constructor's default.
    /// </summary>
    [Fact]
    public async Task Emptied_kept_settings_stay_null_through_the_crossed_edge()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeEmptiedAsync(kit);

        foreach (var (table, column) in new[] { (Tracked, "new_name"), (FileTable, "new_doc") })
        {
            var attribute = ((RetrieveAttributeResponse)await kit.Admin.ExecuteAsync(
                new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column })).AttributeMetadata;
            var entity = ((RetrieveEntityResponse)await kit.Admin.ExecuteAsync(
                new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All })).EntityMetadata;
            var all = ((RetrieveAllEntitiesResponse)await kit.Admin.ExecuteAsync(
                new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes })).EntityMetadata;
            var boundary = await MetadataReadProbeTests.ViaBoundaryAsync(kit,
                new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column });
            boundary.Fault.Should().BeNull();
            var fromAll = all.Single(e => e.LogicalName == table);
            foreach (var (via, a) in new[]
                     {
                         ("service RetrieveAttribute", attribute),
                         ("service RetrieveEntity", entity.Attributes.Single(a => a.LogicalName == column)),
                         ("service RetrieveAllEntities", fromAll.Attributes.Single(a => a.LogicalName == column)),
                         ("boundary RetrieveAttribute", (AttributeMetadata)boundary.Response!.Results["AttributeMetadata"]),
                     })
            {
                if (column == "new_name")
                {
                    a.AttributeType.Should().BeNull(via);
                    a.AttributeTypeName.Should().BeNull(via);
                }
                else
                {
                    a.IsValidForCreate.Should().BeNull(via);
                    a.IsValidForUpdate.Should().BeNull(via);
                }
            }
            entity.Attributes.Single(a => a.LogicalName == "createdon").AttributeType.Should().Be(AttributeTypeCode.DateTime);
            fromAll.Attributes.Single(a => a.LogicalName == "createdon").AttributeType.Should().Be(AttributeTypeCode.DateTime);
        }
    }

    /// <summary>
    /// Task 5 (Decision 5): with the kept empty elements of <see cref="Emptied_kept_settings_are_todays"/>, <c>SchemaApplier</c> plans
    /// its own export against the published metadata it reads through <see cref="MetadataReads.Execute"/>: no rejection, nothing applied
    /// (a dry run), and today's single change (the arranged <c>new_tag</c>'s label), none for the emptied columns, as before.
    /// </summary>
    [Fact]
    public async Task Schema_apply_reads_the_published_metadata()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeEmptiedAsync(kit);

        await using var scope = kit.Services.CreateAsyncScope();
        var callers = new CallerResolver(scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>(), new AdminUser(fx.AdminObjectId),
            scope.ServiceProvider.GetRequiredService<Xrmd.Security.SecurityCache>());
        var applier = ActivatorUtilities.CreateInstance<SchemaApplier>(scope.ServiceProvider, callers);
        var result = await applier.ApplyAsync(applier.Export("new"), dryRun: true, default);
        // new_tag is arranged straight into the store without a display name, which the export fills: its one change, the same
        // before and after the crossing; the columns whose kept elements were emptied plan no change.
        result.Changes.Should().Equal(["update table new_tag"]);
        result.Rejections.Should().BeEmpty();
        result.Applied.Should().BeFalse();
    }

    /// <summary>The kept empty elements of <see cref="Emptied_kept_settings_are_todays"/>, on the arranged organization.</summary>
    private static async Task ArrangeEmptiedAsync(CoreScenarioKit kit)
    {
        await MetadataReadProbeTests.ArrangeAsync(kit);
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Tracked}.new_name", "<attribute><AttributeType /><AttributeTypeName /></attribute>", default));
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{FileTable}.new_doc", "<attribute><IsValidForCreate /><IsValidForUpdate /></attribute>", default));
        kit.Cache.Invalidate();
    }

    /// <summary>The administrator as the current user, with no impersonation.</summary>
    private sealed record AdminUser(Guid ObjectId) : ICurrentUser
    {
        public string Name => "admin";
        public Guid? CallerId => null;
        public Guid? CallerObjectId => null;
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary><c>{via}: AttributeType={…} AttributeTypeName={…} IsValidForCreate={…} IsValidForUpdate={…}</c>, a null as <c>null</c>.</summary>
    private static string SettingsText(string via, AttributeMetadata a) => string.Create(CultureInfo.InvariantCulture,
        $"{via}: AttributeType={Text(a.AttributeType)} AttributeTypeName={Text(a.AttributeTypeName?.Value)} " +
        $"IsValidForCreate={Text(a.IsValidForCreate)} IsValidForUpdate={Text(a.IsValidForUpdate)}\n");

    private static string Text(object? value) => value?.ToString() ?? "null";
}
