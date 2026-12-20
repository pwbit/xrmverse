using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline;
using Xrmd.Solution;
using ModelMetadata = Xrmd.Model.Metadata;
using ModelMessages = Xrmd.Model.Messages;

namespace Xrmd.Integration.Tests.Metadata;

/// <summary>
/// S.2e3c3b2b1, Task 1: the probes of the six metadata reads (RetrieveEntity, RetrieveAttribute, RetrieveRelationship,
/// RetrieveOptionSet, RetrieveAllOptionSets, RetrieveAllEntities) and of <see cref="ExportedSettings"/>, written on the code before
/// they move onto the model; the later tasks keep them green and unchanged. Each test runs on an organization of its own
/// (<see cref="CoreScenarioKit.StartAsync"/> with <c>ownDatabase</c>, dropped on dispose) arranged the same way
/// (<see cref="ArrangeAsync"/>): the scenario tables of <see cref="CoreScenarios"/>, a saved one-to-many relationship and the managed
/// import of <c>ManagedImportTests</c> that layers <c>account</c> and relabels <c>account.name</c>, which keeps their unmodelled XML.
/// The goldens are under <c>tests/fixtures/metadata-read-golden/</c>: written once, never rewritten (<see cref="CoreDump.AssertGolden"/>).
/// </summary>
[Collection("xrmd")]
public sealed class MetadataReadProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "metadata-read-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Tracked = "new_crgtracked";
    private const string Elastic = "new_crgelastic";
    private const string Options = "new_crgoptions";

    /// <summary>The one-to-many relationship <see cref="ArrangeAsync"/> creates with a saved row (and so a MetadataId).</summary>
    private const string SavedOneToMany = "new_crgtracked_new_tag";

    // ---- Decision 2: the round trip through the model ----------------------------------------------------------------

    /// <summary>
    /// Every published table (with its attributes and relationships, and without its attributes), column, global choice and
    /// relationship, as the reads hand them out today, dumps the same (every public property, <see cref="CoreDump.ValueText"/>) and
    /// has the same CLR type after <c>SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(copy))</c>. The failure lists every
    /// difference.
    /// </summary>
    [Fact]
    public async Task Published_metadata_round_trips_through_the_model()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var store = kit.Store;
        var differences = new List<string>();
        var compared = 0;

        // The comparison is not vacuous: one changed value is one difference, with its path.
        DumpDifferences("probe", "T", "v: T\n  P: Int32:1\n  Q: Int32:1\n", "v: T\n  P: Int32:2\n  Q: Int32:1\n")
            .Should().Equal("probe (T): v/P: SDK Int32:1 | round trip Int32:2");

        void Compare(string what, object copy, object back)
        {
            compared++;
            if (copy.GetType() != back.GetType())
                differences.Add($"{what}: CLR type {copy.GetType().Name} | round trip {back.GetType().Name}");
            differences.AddRange(DumpDifferences(what, copy.GetType().Name, CoreDump.ValueText("v", copy), CoreDump.ValueText("v", back)));
            // The one metadata value the golden-mode dump writes masked ({otc} from 10000): compared raw.
            if (copy is EntityMetadata e && back is EntityMetadata r && e.ObjectTypeCode != r.ObjectTypeCode)
                differences.Add($"{what}: ObjectTypeCode {e.ObjectTypeCode} | round trip {r.ObjectTypeCode}");
        }

        foreach (var e in store.GetAllEntities())
        {
            var whole = SdkExportedSettings.Entity(store, e);
            whole.SetRelationships(store.GetOneToManyRelationships(), store.GetManyToManyRelationships());
            Compare($"table {e.LogicalName}", whole, SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(whole)));
            var bare = SdkExportedSettings.Entity(store, e, attributes: false);
            Compare($"table {e.LogicalName} (no attributes)", bare, SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(bare)));
            foreach (var a in e.Attributes ?? [])
            {
                var column = SdkExportedSettings.Attribute(store, e.LogicalName, a);
                Compare($"column {e.LogicalName}.{a.LogicalName}", column, SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(column)));
            }
        }
        foreach (var o in store.GetAllOptionSets())
        {
            var copy = MetadataSerializer.Clone<OptionSetMetadataBase>(o);
            Compare($"choice {o.Name}", copy, SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(copy)));
        }
        foreach (var r in store.GetManyToManyRelationships().Cast<RelationshipMetadataBase>().Concat(store.GetOneToManyRelationships()))
        {
            var copy = MetadataSerializer.Clone<RelationshipMetadataBase>(r);
            Compare($"relationship {r.SchemaName}", copy, SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(copy)));
        }

        output.WriteLine($"{compared} definitions compared, {differences.Count} differences.");
        compared.Should().BeGreaterThan(100, "every published definition is compared");
        differences.Should().BeEmpty("the round trip through the model is exact ({0} definitions):\n{1}", compared,
            string.Join("\n", differences));
    }

    // ---- RetrieveAllEntities and RetrieveAllOptionSets ------------------------------------------------------------------

    /// <summary>
    /// RetrieveAllEntities through the organization service and through the core's SDK boundary, for each filter (and an
    /// <c>EntityFilters</c> sent as an <c>int</c>): the response and result types, the logical names in order and the dump of
    /// <c>new_crgtracked</c>.
    /// </summary>
    [Fact]
    public async Task Retrieve_all_entities_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var filters = new (string Label, object Value)[]
        {
            ("Entity", EntityFilters.Entity), ("Attributes", EntityFilters.Attributes), ("Relationships", EntityFilters.Relationships),
            ("All", EntityFilters.All), ("Privileges", EntityFilters.Privileges), ("int 2", 2),
        };
        var file = new StringBuilder();
        foreach (var (label, value) in filters)
        {
            OrganizationRequest Request() => value is EntityFilters f
                ? new RetrieveAllEntitiesRequest { EntityFilters = f, RetrieveAsIfPublished = true }
                : new OrganizationRequest("RetrieveAllEntities") { ["EntityFilters"] = value, ["RetrieveAsIfPublished"] = true };
            await AllSectionsAsync(kit, file, "EntityFilters " + label, Request, "EntityMetadata",
                o => ((EntityMetadata)o).LogicalName, Tracked);
        }
        CoreDump.AssertGolden("RetrieveAllEntities.txt", kit.Normalize(file.ToString()), Golden);
    }

    /// <summary>RetrieveAllOptionSets as <see cref="Retrieve_all_entities_is_todays"/>: the names in order and the dump of <c>new_crgoptions</c>.</summary>
    [Fact]
    public async Task Retrieve_all_option_sets_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var file = new StringBuilder();
        await AllSectionsAsync(kit, file, "RetrieveAllOptionSets", () => new RetrieveAllOptionSetsRequest { RetrieveAsIfPublished = true },
            "OptionSetMetadata", o => ((OptionSetMetadataBase)o).Name, Options);
        CoreDump.AssertGolden("RetrieveAllOptionSets.txt", kit.Normalize(file.ToString()), Golden);
    }

    /// <summary>The two sections of a RetrieveAll message: (a) the organization service, (b) the core's SDK boundary.</summary>
    private static async Task AllSectionsAsync(CoreScenarioKit kit, StringBuilder file, string title, Func<OrganizationRequest> request,
        string key, Func<object, string?> nameOf, string dumped)
    {
        file.Append("=== ").Append(title).Append(" (a) OrganizationService.ExecuteAsync ===\n");
        file.Append("--- request ---\n").Append(CoreDump.RequestText(request())).Append("--- response ---\n");
        file.Append(AllText(await ViaServiceAsync(kit, request()), key, nameOf, dumped));
        file.Append("=== ").Append(title).Append(" (b) CoreSdkBoundary.ExecuteNonPipelineAsync ===\n");
        file.Append("--- request ---\n").Append(CoreDump.RequestText(request())).Append("--- response ---\n");
        file.Append(AllText(await ViaBoundaryAsync(kit, request()), key, nameOf, dumped));
    }

    /// <summary>The response and result CLR types, the result's length and names in order, and the dump of the element <paramref name="dumped"/>.</summary>
    private static string AllText((OrganizationResponse? Response, Exception? Fault) outcome, string key, Func<object, string?> nameOf,
        string dumped)
    {
        if (outcome.Fault is not null) return CoreDump.Response(null, outcome.Fault);
        var response = outcome.Response!;
        var text = new StringBuilder();
        text.Append("Type: ").Append(response.GetType().FullName).Append('\n');
        text.Append("ResponseName: ").Append(response.ResponseName).Append('\n');
        text.Append("Results: ").Append(string.Join(", ", response.Results.Keys.OrderBy(k => k, StringComparer.Ordinal))).Append('\n');
        var result = response.Results[key];
        text.Append("Result type: ").Append(result?.GetType().FullName ?? "null").Append('\n');
        if (result is not Array items) return text.ToString();
        var elements = items.Cast<object>().ToList();
        text.Append("Length: ").Append(elements.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append("Names: ").Append(string.Join(",", elements.Select(nameOf))).Append('\n');
        text.Append(CoreDump.ValueText(dumped, elements.Single(e => nameOf(e) == dumped)));
        return text.ToString();
    }

    // ---- RetrieveRelationship by MetadataId ------------------------------------------------------------------------------

    /// <summary>
    /// RetrieveRelationship by the MetadataId of a saved many-to-many and of a saved one-to-many relationship finds that one; by an
    /// unknown id, the 404 fault.
    /// </summary>
    [Fact]
    public async Task Retrieve_relationship_by_id_is_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var manyToMany = kit.Store.GetRelationship(TestEntities.ProjectTag)!.MetadataId!.Value;
        var oneToMany = kit.Store.GetRelationship(SavedOneToMany)!.MetadataId!.Value;

        foreach (var (id, schemaName) in new[] { (manyToMany, TestEntities.ProjectTag), (oneToMany, SavedOneToMany) })
            foreach (var (response, fault) in new[]
                     {
                         await ViaServiceAsync(kit, new RetrieveRelationshipRequest { MetadataId = id }),
                         await ViaBoundaryAsync(kit, new RetrieveRelationshipRequest { MetadataId = id }),
                     })
            {
                fault.Should().BeNull();
                response.Should().BeOfType<RetrieveRelationshipResponse>();
                response!.ResponseName.Should().Be("RetrieveRelationship");
                ((RelationshipMetadataBase)response.Results["RelationshipMetadata"]).SchemaName.Should().Be(schemaName);
                ((RelationshipMetadataBase)response.Results["RelationshipMetadata"]).MetadataId.Should().Be(id);
            }

        foreach (var (response, fault) in new[]
                 {
                     await ViaServiceAsync(kit, new RetrieveRelationshipRequest { MetadataId = CoreScenarioKit.UnknownId }),
                     await ViaBoundaryAsync(kit, new RetrieveRelationshipRequest { MetadataId = CoreScenarioKit.UnknownId }),
                 })
        {
            response.Should().BeNull();
            var x = fault.Should().BeOfType<XrmdFaultException>().Subject;
            x.ErrorCode.Should().Be(unchecked((int)0x80040217));
            x.HttpStatus.Should().Be(404);
            x.Message.Should().Be("Could not find relationship with MetadataId '0c0e0c0e-0000-4000-8000-00000000c0de'.");
        }
    }

    // ---- Kept and computed settings ----------------------------------------------------------------------------------------

    /// <summary>
    /// The kept settings of the imported <c>account</c> and <c>account.name</c> and the computed ones of the elastic table (its
    /// NoSQL key) as RetrieveEntity, RetrieveAttribute and the Web API <c>EntityDefinitions</c> show them.
    /// </summary>
    [Fact]
    public async Task Imported_and_computed_settings_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);

        foreach (var table in new[] { "account", Elastic })
        {
            var entity = await ViaServiceAsync(kit, new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All });
            CoreDump.AssertGolden($"imported-RetrieveEntity-{table}.txt", kit.Normalize(CoreDump.Response(entity.Response, entity.Fault)), Golden);
            var column = table == "account" ? "name" : "new_name";
            var attribute = await ViaServiceAsync(kit, new RetrieveAttributeRequest { EntityLogicalName = table, LogicalName = column });
            CoreDump.AssertGolden($"imported-RetrieveAttribute-{table}-{column}.txt",
                kit.Normalize(CoreDump.Response(attribute.Response, attribute.Fault)), Golden);
        }

        using var client = kit.CreateClient();
        foreach (var (name, path) in new[]
                 {
                     ("webapi-account-attributes.json", "EntityDefinitions(LogicalName='account')?$expand=Attributes"),
                     ("webapi-elastic-keys.json", $"EntityDefinitions(LogicalName='{Elastic}')/Keys"),
                     ("webapi-account-name.json", "EntityDefinitions(LogicalName='account')/Attributes(LogicalName='name')"),
                     ("webapi-entitydefinitions.json", "EntityDefinitions?$select=LogicalName"),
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
    /// UpdateEntity of <c>account</c> and UpdateAttribute of <c>account.name</c> with the definitions RetrieveEntity and
    /// RetrieveAttribute hand out (kept settings included) pass, in a transaction rolled back afterwards.
    /// </summary>
    [Fact]
    public async Task Retrieved_definition_sent_back_unchanged_passes()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var entity = (EntityMetadata)(await kit.Admin.ExecuteAsync(new RetrieveEntityRequest { LogicalName = "account", EntityFilters = EntityFilters.Entity }))
            .Results["EntityMetadata"];
        var attribute = (AttributeMetadata)(await kit.Admin.ExecuteAsync(new RetrieveAttributeRequest { EntityLogicalName = "account", LogicalName = "name" }))
            .Results["AttributeMetadata"];

        // The metadata writes run in a caller's transaction through MetadataOperations (the core refuses them in a session: a
        // plug-in's), which checks a request against the definition as the read shows it (MetadataRequestRules).
        await using var scope = kit.Services.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<MetadataOperations>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            var act = async () =>
            {
                await operations.ExecuteAsync(new UpdateEntityRequest { Entity = entity }, kit.Caller, session, default);
                await operations.ExecuteAsync(new UpdateAttributeRequest { EntityName = "account", Attribute = attribute }, kit.Caller, session, default);
            };
            await act.Should().NotThrowAsync();
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
            kit.Cache.Invalidate();
        }
    }

    // ---- Task 3: the reads on the model (Decisions 4 and 5) -------------------------------------------------------------

    /// <summary>
    /// <see cref="MetadataReads.Execute"/> with model requests answers model results, each response named by the canonical name.
    /// </summary>
    [Fact]
    public async Task Model_reads_answer_model_results()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var store = kit.Store;
        ModelMessages.Response Read(string name, params (string Key, object? Value)[] parameters)
        {
            var request = new ModelMessages.Request { Name = name };
            foreach (var (key, value) in parameters) request.Parameters[key] = value;
            var response = MetadataReads.Execute(store, request);
            response.Name.Should().Be(name);
            return response;
        }

        MetadataReads.Messages.Should().BeEquivalentTo("RetrieveEntity", "RetrieveAttribute", "RetrieveRelationship", "RetrieveOptionSet",
            "RetrieveAllOptionSets", "RetrieveAllEntities");
        MetadataReads.Messages.Should().Contain("retrieveentity", "the names are looked up ignoring case");
        Read("RetrieveEntity", ("LogicalName", Tracked)).Name.Should().Be("RetrieveEntity");
        new Func<ModelMessages.Response>(() => MetadataReads.Execute(store, new ModelMessages.Request
        {
            Name = "retrieveentity", Parameters = { ["LogicalName"] = Tracked },
        })).Invoke().Name.Should().Be("RetrieveEntity", "the response carries the canonical name");

        var entity = Read("RetrieveEntity", ("LogicalName", Tracked)).Results["EntityMetadata"].Should().BeOfType<ModelMetadata.TableDefinition>().Subject;
        entity.LogicalName.Should().Be(Tracked);
        entity.Attributes.Should().NotBeNullOrEmpty();
        entity.ManyToOneRelationships.Should().NotBeNull().And.Contain(r => r.SchemaName == SavedOneToMany);

        var attribute = Read("RetrieveAttribute", ("EntityLogicalName", Tracked), ("LogicalName", "new_name")).Results["AttributeMetadata"];
        attribute.Should().BeOfType<ModelMetadata.TextColumn>().Which.LogicalName.Should().Be("new_name");

        Read("RetrieveRelationship", ("Name", TestEntities.ProjectTag)).Results["RelationshipMetadata"]
            .Should().BeOfType<ModelMetadata.ManyToManyRelationship>().Which.SchemaName.Should().Be(TestEntities.ProjectTag);

        Read("RetrieveOptionSet", ("Name", Options)).Results["OptionSetMetadata"]
            .Should().BeAssignableTo<ModelMetadata.ChoiceSetBase>().Which.Name.Should().Be(Options);

        var optionSets = Read("RetrieveAllOptionSets").Results["OptionSetMetadata"].Should().BeOfType<ModelMetadata.ChoiceSetBase[]>().Subject;
        optionSets.Should().Contain(o => o.Name == Options);

        var withAttributes = Read("RetrieveAllEntities", ("EntityFilters", ModelMetadata.MetadataFilters.Attributes)).Results["EntityMetadata"]
            .Should().BeOfType<ModelMetadata.TableDefinition[]>().Subject;
        var tracked = withAttributes.Single(e => e.LogicalName == Tracked);
        tracked.Attributes.Should().NotBeNullOrEmpty();
        tracked.ManyToOneRelationships.Should().BeNullOrEmpty();
        tracked.ManyToManyRelationships.Should().BeNullOrEmpty();

        var bare = Read("RetrieveAllEntities").Results["EntityMetadata"].Should().BeOfType<ModelMetadata.TableDefinition[]>().Subject;
        bare.Should().HaveCount(withAttributes.Length);
        bare.Should().OnlyContain(e => e.Attributes == null || e.Attributes.Count == 0);
    }

    /// <summary>The model reads raise today's faults, with today's codes and texts.</summary>
    [Fact]
    public async Task Model_reads_keep_todays_faults()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        var store = kit.Store;
        Action Read(string name, params (string Key, object? Value)[] parameters) => () =>
        {
            var request = new ModelMessages.Request { Name = name };
            foreach (var (key, value) in parameters) request.Parameters[key] = value;
            MetadataReads.Execute(store, request);
        };
        void Fault(Action act, int status, string message)
        {
            var x = act.Should().Throw<XrmdFaultException>().Which;
            x.HttpStatus.Should().Be(status);
            x.Message.Should().Be(message);
        }

        Fault(Read("RetrieveEntity"), 400, "Required parameter 'LogicalName' of request 'RetrieveEntity' is missing.");
        Fault(Read("RetrieveEntity", ("LogicalName", "nosuch")), 404, "Could not find an entity with name nosuch.");
        Fault(Read("RetrieveAttribute", ("EntityLogicalName", Tracked), ("LogicalName", "nosuch")), 404,
            "Could not find attribute nosuch of entity new_crgtracked.");
        Fault(Read("RetrieveOptionSet"), 400, "Request 'RetrieveOptionSet' needs a Name or a MetadataId.");
        Read("RetrieveTimestamp").Should().Throw<NotSupportedException>().WithMessage("Request 'RetrieveTimestamp' is not a metadata read.");
    }

    /// <summary>The model bodies name no SDK type, also not in a fully qualified name or a <c>cref</c> (string literals left out).</summary>
    [Fact]
    public void Metadata_reads_are_sdk_free()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Xrmd.Core", "MetadataReads.cs"));
        var code = Regex.Replace(text, @"""(?:[^""\\\n]|\\.)*""", "\"\"");

        code.Should().NotContain("Microsoft.Xrm").And.NotContain("Microsoft.Crm");
    }

    /// <summary>
    /// Decision 2 edge fix, carried by the SDK wrappers: a kept empty <c>AttributeType</c>/<c>AttributeTypeName</c> makes them null on
    /// the read's copy; RetrieveAttribute, RetrieveEntity and RetrieveAllEntities hand them out null through the SDK, as the SDK twin of
    /// <see cref="ExportedSettings"/> does (today's answer), although the bridge alone would give the SDK constructor's default.
    /// </summary>
    [Fact]
    public async Task Emptied_kept_attribute_type_stays_null_through_the_sdk_reads()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await ArrangeAsync(kit);
        await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Store.SetUnmodelledXmlAsync(s, ComponentType.Attribute,
            $"{Tracked}.new_name", "<attribute><AttributeType /><AttributeTypeName /></attribute>", default));
        kit.Cache.Invalidate();
        var store = kit.Store;

        // The model copy holds null; its mark (EmptiedSettings) carries the null through the bridge, a clone without it does not.
        var model = ExportedSettings.Attribute(store, Tracked, store.GetTable(Tracked)!.Attributes!.Single(a => a.LogicalName == "new_name"));
        model.AttributeType.Should().BeNull();
        model.AttributeTypeName.Should().BeNull();
        SdkMetadataBridge.ToSdk(model).AttributeType.Should().BeNull("the mark carries the emptied setting through the bridge");
        SdkMetadataBridge.ToSdk(ModelMetadata.MetadataJson.Clone(model)).AttributeType.Should().NotBeNull("a copy without the mark takes the constructor's default");
        // Today's answer: the SDK twin.
        var twin = SdkExportedSettings.Attribute(store, Tracked, store.GetEntity(Tracked)!.Attributes.Single(a => a.LogicalName == "new_name"));
        twin.AttributeType.Should().BeNull();
        twin.AttributeTypeName.Should().BeNull();

        void Null(AttributeMetadata attribute, string via)
        {
            attribute.LogicalName.Should().Be("new_name");
            attribute.AttributeType.Should().BeNull(via);
            attribute.AttributeTypeName.Should().BeNull(via);
        }
        foreach (var (label, outcome) in new[]
                 {
                     ("service", await ViaServiceAsync(kit, new RetrieveAttributeRequest { EntityLogicalName = Tracked, LogicalName = "new_name" })),
                     ("boundary", await ViaBoundaryAsync(kit, new RetrieveAttributeRequest { EntityLogicalName = Tracked, LogicalName = "new_name" })),
                 })
        {
            outcome.Fault.Should().BeNull();
            Null((AttributeMetadata)outcome.Response!.Results["AttributeMetadata"], "RetrieveAttribute " + label);
        }
        foreach (var (label, outcome) in new[]
                 {
                     ("service", await ViaServiceAsync(kit, new RetrieveEntityRequest { LogicalName = Tracked, EntityFilters = EntityFilters.All })),
                     ("boundary", await ViaBoundaryAsync(kit, new RetrieveEntityRequest { LogicalName = Tracked, EntityFilters = EntityFilters.All })),
                 })
        {
            outcome.Fault.Should().BeNull();
            Null(((EntityMetadata)outcome.Response!.Results["EntityMetadata"]).Attributes.Single(a => a.LogicalName == "new_name"),
                "RetrieveEntity " + label);
        }
        var all = (EntityMetadata[])(await kit.Admin.ExecuteAsync(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes }))
            .Results["EntityMetadata"];
        Null(all.Single(e => e.LogicalName == Tracked).Attributes.Single(a => a.LogicalName == "new_name"), "RetrieveAllEntities");
        // A column without the kept empty element keeps the constructor's default, as it always did.
        all.Single(e => e.LogicalName == Tracked).Attributes.Single(a => a.LogicalName == "createdon").AttributeType.Should().NotBeNull();
    }

    // ---- arrangement and calls -----------------------------------------------------------------------------------------

    /// <summary>
    /// The organization of every probe: the scenario tables of <see cref="CoreScenarios"/> (<c>new_crgtracked</c>,
    /// <c>new_crgelastic</c>, <c>new_crgoptions</c>, <c>new_crgfile</c>, <c>pb_project</c>/<c>new_tag</c> and their many-to-many
    /// relationship), the saved one-to-many relationship <see cref="SavedOneToMany"/>, and the managed file <c>xm_acct</c> of
    /// <c>ManagedImportTests</c> (account "Client" with the custom column <c>xm_rating</c>, <c>name</c> relabelled "Client name").
    /// </summary>
    internal static async Task ArrangeAsync(CoreScenarioKit kit)
    {
        await kit.EnsureTrackedTableAsync();
        await kit.EnsureElasticTableAsync();
        await kit.EnsureOptionSetAsync();
        await kit.FileRecordAsync();
        await TestEntities.EnsureProjectTagAsync(kit.Store, kit.ConnectionString);
        await kit.Admin.ExecuteAsync(new CreateOneToManyRequest
        {
            OneToManyRelationship = new OneToManyRelationshipMetadata { SchemaName = SavedOneToMany, ReferencedEntity = TestEntities.Tag, ReferencingEntity = Tracked },
            Lookup = new LookupAttributeMetadata { LogicalName = "new_tagid", SchemaName = "new_TagId", DisplayName = TestHelpers.Label("Tag") },
        });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = AccountFile(kit.Store), ImportJobId = Guid.NewGuid() });
        kit.Cache.Invalidate();

        kit.Store.GetUnmodelledXml(ComponentType.Entity, "account").Should().NotBeNull("the managed import keeps the XML of account");
        kit.Store.GetUnmodelledXml(ComponentType.Attribute, "account.name").Should().NotBeNull("and of account.name");
    }

    /// <summary>
    /// The managed file of <c>ManagedImportTests.AccountFileAsync(nameLabel: "Client name")</c>: <c>xm_acct</c> layering the seeded
    /// <c>account</c> ("Client") with the custom column <c>xm_rating</c> and its system column <c>name</c> relabelled.
    /// </summary>
    private static byte[] AccountFile(IMetadataStore store)
    {
        var account = store.GetEntity("account")!;
        var name = (StringAttributeMetadata)account.Attributes.Single(a => a.LogicalName == "name");
        var spec = new ManagedSpec("xm_acct", "1.0.0.0", true, [new TestTable("account", "Client", [new TestColumn("xm_rating", "Rating")])]);
        var (solutionXml, customizationsXml, files) = SolutionZip.Read(ManagedTestSolution.Build(spec));
        var entity = customizationsXml.Root!.Descendants("entity").Single();
        entity.Element("OwnershipTypeMask")!.Value = "UserOwned";
        entity.Element("IsAuditEnabled")!.Value = account.IsAuditEnabled?.Value == true ? "1" : "0"; // the seed's, unchanged
        var attributes = entity.Element("attributes")!;
        attributes.Elements("attribute").Single(a => (string?)a.Element("LogicalName") == "accountid").Remove();
        var column = new XElement(attributes.Elements("attribute").Single(a => (string?)a.Element("LogicalName") == "xm_rating"));
        column.SetAttributeValue("PhysicalName", "Name");
        column.Element("Name")!.Value = column.Element("LogicalName")!.Value = "name";
        column.Element("IsCustomField")!.Value = "0";
        column.Element("MaxLength")!.Value = name.MaxLength!.Value.ToString(CultureInfo.InvariantCulture);
        column.Element("Length")!.Value = (name.MaxLength!.Value * 2).ToString(CultureInfo.InvariantCulture);
        column.Element("displaynames")!.Element("displayname")!.SetAttributeValue("description", "Client name");
        attributes.Add(column);
        var kept = files.Where(f => !f.Key.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        return SolutionZip.Write(solutionXml, customizationsXml, kept);
    }

    /// <summary>The request through the organization service as the administrator; the response or the fault.</summary>
    internal static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaServiceAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        try
        {
            return (await kit.Admin.ExecuteAsync(request), null);
        }
        catch (Exception ex)
        {
            return (null, ex is AggregateException { InnerException: { } inner } ? inner : ex);
        }
    }

    /// <summary>The request through <see cref="CoreSdkBoundary.ExecuteNonPipelineAsync"/> as the administrator, in a transaction rolled back after.</summary>
    internal static async Task<(OrganizationResponse? Response, Exception? Fault)> ViaBoundaryAsync(CoreScenarioKit kit, OrganizationRequest request)
    {
        await using var scope = kit.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<IPipelineCore>();
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return (await CoreSdkBoundary.ExecuteNonPipelineAsync(core, request, kit.Caller, session), null);
        }
        catch (Exception ex)
        {
            return (null, ex is AggregateException { InnerException: { } inner } ? inner : ex);
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    // ---- dump differences ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Every entry that differs between two dumps of <see cref="CoreDump.ValueText"/> (or that only one has), by path: one line per
    /// difference, <c>{what} ({type}): {path}: SDK {line} | round trip {line}</c>.
    /// </summary>
    internal static IEnumerable<string> DumpDifferences(string what, string type, string sdk, string roundTrip)
    {
        if (sdk == roundTrip) yield break;
        var a = Paths(sdk);
        var b = Paths(roundTrip);
        foreach (var path in a.Keys.Concat(b.Keys.Where(k => !a.ContainsKey(k))))
        {
            var left = a.GetValueOrDefault(path);
            var right = b.GetValueOrDefault(path);
            if (left != right) yield return $"{what} ({type}): {path}: SDK {left ?? "<absent>"} | round trip {right ?? "<absent>"}";
        }
    }

    /// <summary>The entries of a dump by path (labels from the root, joined by <c>/</c>), each with its value text.</summary>
    private static Dictionary<string, string> Paths(string dump)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new List<string>();
        foreach (var line in dump.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.TrimStart(' ');
            var depth = (line.Length - text.Length) / 2;
            var colon = text.IndexOf(": ", StringComparison.Ordinal);
            var label = colon < 0 ? text : text[..colon];
            if (stack.Count > depth) stack.RemoveRange(depth, stack.Count - depth);
            stack.Add(label);
            var path = string.Join("/", stack);
            var value = colon < 0 ? "" : text[(colon + 2)..];
            if (!map.TryAdd(path, value)) map[path + "#" + map.Count] = value;
        }
        return map;
    }
}
