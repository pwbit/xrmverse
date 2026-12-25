using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Admin;
using Xrmd.Core;
using Xrmd.Core.Solutions;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Model.Security;
using Xrmd.Pipeline;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Security;
using Xrmd.Security.Sdk;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.SolutionRemovalProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>The twins of the removal and its plug-in type check on the model (S.2g1).</summary>
[Collection("xrmd")]
public sealed class SolutionRemovalTwinTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Inspector_follows_the_sdk_mode()
    {
        // (S.2g1, Decision 2) The Microsoft SDK organization checks through the loader singleton, the xrmverse SDK one refuses; in
        // both, behind the native-aware inspector, which answers for native assemblies only (S.4a, Decision 9).
        fx.App.Services.GetRequiredService<IPluginAssemblyInspector>().Should().BeOfType<NativeAwareInspector>()
            .Which.SdkSide.Should().BeSameAs(fx.App.Services.GetRequiredService<PluginAssemblyLoader>());

        await using var own = fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none"));
        using var client = own.CreateClient();
        own.Services.GetRequiredService<IPluginAssemblyInspector>().Should().BeOfType<NativeAwareInspector>()
            .Which.SdkSide.Should().BeOfType<SdkFreePluginAssemblyInspector>();
    }

    // ==== the index and the helpers (S.2g1, Decision 4) ============================================================================

    /// <summary>
    /// An organization database of its own with the probe's managed files imported as <c>Uninstalls_are_todays</c> imports them
    /// (<c>s2g1base</c>, <c>s2g1managed</c> 1.0.0.0, <c>s2g1top</c>): the seeded metadata and every probe component. Fixed ids from
    /// <paramref name="first"/> to <paramref name="last"/>.
    /// </summary>
    private async Task<CoreScenarioKit> ProbeOrganizationAsync(int first, int last)
    {
        var kit = await WebApiSolutionProbeTests.StartAsync(fx);
        var w = new World(kit, first, last);
        var (baseFile, topFile, v1, _) = await new SolutionRemovalProbeTests(fx, output).ManagedFilesAsync(new Ids(w), w);
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = baseFile });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = v1 });
        await kit.Admin.ExecuteAsync(new ImportSolutionRequest { CustomizationFile = topFile });
        kit.Cache.Invalidate();
        kit.Store.GetTable(Item).Should().NotBeNull();
        return kit;
    }

    /// <summary>Each dictionary lists the same keys in the same order, and each pair of values names the same component.</summary>
    private static void Same<TKey, TModel, TSdk>(string what, IReadOnlyDictionary<TKey, TModel> model, IReadOnlyDictionary<TKey, TSdk> sdk,
        Func<TModel, string> modelName, Func<TSdk, string> sdkName)
    {
        model.Keys.Should().Equal(sdk.Keys, what + ": the same keys in the same order");
        model.Count.Should().BeGreaterThan(0, what);
        foreach (var key in sdk.Keys) modelName(model[key]).Should().Be(sdkName(sdk[key]), $"{what} {key}");
    }

    /// <summary>Null and the empty string must not look alike.</summary>
    private static string N(object? x) => x?.ToString() ?? "<null>";

    private static string Name(TableDefinition e) => $"{N(e.LogicalName)}|{N(e.SchemaName)}|{N(e.MetadataId)}|{e.GetType().Name}";

    private static string Name(EntityMetadata e) => $"{N(e.LogicalName)}|{N(e.SchemaName)}|{N(e.MetadataId)}|{SdkTwin.Model(e).GetType().Name}";

    private static string Name(ColumnDefinition a) =>
        $"{N(a.LogicalName)}|{N(a.SchemaName)}|{N(a.MetadataId)}|{a.GetType().Name}|{string.Join(",", ((a as LookupColumn)?.Targets ?? []).Select(N))}";

    private static string Name(AttributeMetadata a) =>
        $"{N(a.LogicalName)}|{N(a.SchemaName)}|{N(a.MetadataId)}|{SdkTwin.Model(a).GetType().Name}|{string.Join(",", ((a as LookupAttributeMetadata)?.Targets ?? []).Select(N))}";

    [Fact]
    public async Task Index_is_the_sdk_index()
    {
        await using var kit = await ProbeOrganizationAsync(3500, 3749);
        var store = kit.Store;
        var model = new ComponentIndex(store);
        var sdk = new SolutionRemovalAsBefore.Index(store);

        Same("Entities", model.Entities, sdk.Entities, Name, Name);
        Same("EntitiesByName", model.EntitiesByName, sdk.EntitiesByName, Name, Name);
        Same("Attributes", model.Attributes, sdk.Attributes, m => Name(m.Entity) + "/" + Name(m.Attribute), s => Name(s.Entity) + "/" + Name(s.Attribute));
        Same("OneToMany", model.OneToMany, sdk.OneToMany,
            r => $"{N(r.SchemaName)}|{N(r.MetadataId)}|{N(r.ReferencingEntity)}.{N(r.ReferencingAttribute)}>{N(r.ReferencedEntity)}|{r.GetType().Name}",
            r => $"{N(r.SchemaName)}|{N(r.MetadataId)}|{N(r.ReferencingEntity)}.{N(r.ReferencingAttribute)}>{N(r.ReferencedEntity)}|{SdkTwin.Model(r).GetType().Name}");
        Same("ManyToMany", model.ManyToMany, sdk.ManyToMany,
            m => $"{N(m.SchemaName)}|{N(m.MetadataId)}|{N(m.IntersectEntityName)}|{N(m.Entity1LogicalName)}|{N(m.Entity2LogicalName)}|{m.GetType().Name}",
            m => $"{N(m.SchemaName)}|{N(m.MetadataId)}|{N(m.IntersectEntityName)}|{N(m.Entity1LogicalName)}|{N(m.Entity2LogicalName)}|{SdkTwin.Model((RelationshipMetadataBase)m).GetType().Name}");
        Same("OptionSets", model.OptionSets, sdk.OptionSets,
            o => $"{N(o.Name)}|{N(o.MetadataId)}|{o.GetType().Name}", o => $"{N(o.Name)}|{N(o.MetadataId)}|{SdkTwin.Model(o).GetType().Name}");

        // The probe's components are in it.
        model.EntitiesByName.Keys.Should().Contain([Item, OtherTable, ItemAccount]);
        model.ManyToMany.Values.Select(m => m.SchemaName).Should().Contain(ItemAccount);
        model.OptionSets.Values.Select(o => o.Name).Should().Contain(Choice);

        foreach (var name in sdk.EntitiesByName.Keys.Append(null).Append("new_s2g1none"))
            model.TableId(name).Should().Be(sdk.TableId(name), name ?? "null");
        model.TableId(null).Should().BeNull();
        model.TableId("new_s2g1none").Should().BeNull();
    }

    [Fact]
    public async Task Removal_helpers_answer_as_the_sdk()
    {
        await using var kit = await ProbeOrganizationAsync(3750, 3999);
        var store = kit.Store;
        var model = new ComponentIndex(store);
        var sdk = new SolutionRemovalAsBefore.Index(store);
        var physicalColumns = typeof(DataLossGuard).GetMethod("PhysicalColumns", BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(TableDefinition), typeof(ColumnDefinition)])!;
        var lookups = store.GetAllTables().SelectMany(e => (e.Attributes ?? []).OfType<LookupColumn>().Select(l => (e.LogicalName!, l.LogicalName!)))
            .ToHashSet();
        lookups.Should().Contain((Item, "new_s2g1lookupid"));
        var noLookups = new HashSet<(string Entity, string Attribute)>();

        // StoredBy, OwnerDeleted and PhysicalColumns for every column of every table.
        var columns = 0;
        foreach (var e in store.GetAllTables())
        {
            var se = sdk.EntitiesByName[e.LogicalName!];
            var attributes = e.Attributes ?? [];
            var sdkAttributes = se.Attributes ?? [];
            attributes.Select(a => a.LogicalName).Should().Equal(sdkAttributes.Select(a => a.LogicalName), e.LogicalName);
            for (var i = 0; i < attributes.Count; i++)
            {
                var (a, sa) = (attributes[i], sdkAttributes[i]);
                var what = $"{e.LogicalName}.{a.LogicalName}";
                ComponentRemover.StoredBy(a).Should().Be(SolutionRemovalAsBefore.StoredBy(sa), what);
                foreach (var ownerDeleted in new[] { true, false })
                    foreach (var deletedLookups in new[] { noLookups, lookups })
                    {
                        var (modelIds, sdkIds) = (new List<Guid>(), new List<Guid>());
                        ComponentRemover.OwnerDeleted(e, a, id => { modelIds.Add(id); return ownerDeleted; }, deletedLookups)
                            .Should().Be(SolutionRemovalAsBefore.OwnerDeleted(se, sa, id => { sdkIds.Add(id); return ownerDeleted; }, deletedLookups),
                                $"{what}, owner deleted {ownerDeleted}, lookups deleted {deletedLookups.Count > 0}");
                        modelIds.Should().Equal(sdkIds, $"{what}: the owner ids looked up, owner deleted {ownerDeleted}, lookups deleted {deletedLookups.Count > 0}");
                    }
                ((List<string>)physicalColumns.Invoke(null, [e, a])!).Should().Equal(SolutionRemovalAsBefore.PhysicalColumns(se, sa), what);
                columns++;
            }
        }
        columns.Should().Be(sdk.EntitiesByName.Values.Sum(e => e.Attributes?.Length ?? 0));
        var item = store.GetTable(Item)!.Attributes!.Select(a => a.LogicalName).ToList();
        item.Should().Contain(["new_s2g1price", "new_s2g1price_base", "new_s2g1calc", "new_s2g1total", "new_s2g1total_date", "new_s2g1total_state",
            "new_s2g1total_base", "new_s2g1formula", "new_s2g1lookupid", "new_s2g1image", "new_s2g1multi"]);
        store.GetAllTables().SelectMany(t => t.Attributes ?? []).OfType<LookupColumn>().Should().Contain(l => l.Targets!.Count == 2,
            "the seeded metadata has a lookup with two targets");

        using var scope = kit.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var withTranslators = sp.GetRequiredService<ComponentRemover>();
        var withoutTranslators = new ComponentRemover(store, sp.GetRequiredService<IPipelineCore>(), sp.GetRequiredService<MetadataOperations>(),
            sp.GetRequiredService<SecurityCache>(), sp.GetRequiredService<StepRegistry>(), sp.GetRequiredService<CustomApiRegistry>());

        // DeletionOrder: a chain, a cycle, a cycle broken by the lookup of a deleted relationship, an unknown table, every table.
        var all = store.GetAllTables().Select(t => t.LogicalName!).ToList();
        var sets = new List<(string[] Tables, HashSet<(string, string)> Lookups)>
        {
            ([Item, OtherTable], noLookups),
            ([Item, OtherTable], [(Item, "new_s2g1lookupid")]),
            ([Item, OtherTable], [(OtherTable, "new_s2g1itemid")]),
            ([Item, OtherTable], lookups),
            ([ItemAccount, Item, "account"], noLookups),
            ([ItemAccount, Item, OtherTable, "account", "contact"], [(Item, "new_s2g1lookupid")]),
            (["contact", "account", "lead", "opportunity", "systemuser"], noLookups),
            ([Item, "new_s2g1none", OtherTable], noLookups),
            ([.. all], noLookups),
            ([.. all], lookups),
        };
        sets.AddRange(all.Chunk(5).Select(chunk => (chunk, noLookups)));
        foreach (var (tables, deleted) in sets)
        {
            var set = tables.ToHashSet(StringComparer.Ordinal);
            withTranslators.DeletionOrder(set, deleted).Should().Equal(SolutionRemovalAsBefore.DeletionOrder(store, set, deleted),
                string.Join(",", tables) + $" ({deleted.Count} lookups deleted)");
        }

        // ComputedFirst: the probe's columns and tables, with and without the translators.
        var computed = sp.GetService<IComputedColumns>();
        var rollups = sp.GetService<IRollupColumns>();
        computed.Should().NotBeNull();
        rollups.Should().NotBeNull();
        OneToManyRelationshipMetadata? SdkRelationship(string schemaName) =>
            store.GetRelationship(schemaName) as OneToManyRelationshipMetadata
            ?? store.GetOneToManyRelationships().FirstOrDefault(r => string.Equals(r.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase));
        List<(Guid Id, bool Listed)> Expected(IEnumerable<Guid> ids, IReadOnlySet<string> deletedTables, bool translators)
        {
            var candidates = SolutionRemovalAsBefore.ComputedCandidates(sdk, ids, deletedTables);
            if (candidates.Count < 2 || !translators) return candidates.Select(c => (c.Id, c.Listed)).ToList();
            var byKey = candidates.ToDictionary(c => (c.Entity, c.Attribute));
            return SdkComputedOrder.Order(candidates.Select(c => (c.Entity, c.Attribute)).ToList(), n => store.GetEntity(n), SdkRelationship,
                    computed, rollups, readersLast: false)
                .Select(k => (byKey[k].Id, byKey[k].Listed)).ToList();
        }
        var probeColumns = new[] { Item, OtherTable, ItemAccount, "account" }
            .SelectMany(t => store.GetTable(t)!.Attributes!.Where(a => t != "account" || a.LogicalName == Note).Select(a => a.MetadataId!.Value))
            .ToList();
        var computedIds = probeColumns.Where(id => ComputedOrder.IsComputed(model.Attributes[id].Attribute)).ToList();
        computedIds.Should().HaveCountGreaterThanOrEqualTo(3);
        var cases = new List<(IEnumerable<Guid> Columns, HashSet<string> Tables)>
        {
            (probeColumns, []),
            (Enumerable.Reverse(probeColumns), []),
            (computedIds, []),
            (Enumerable.Reverse(computedIds), []),
            ([], [Item]),
            ([], [Item, OtherTable]),
            (probeColumns, [Item]),
            (probeColumns, [OtherTable]),
            (computedIds.Take(1), [Item, OtherTable]),
            (model.Attributes.Keys, []),
        };
        foreach (var (ids, tables) in cases)
        {
            var list = ids.ToList();
            var what = $"{list.Count} columns, tables {string.Join(",", tables.Order(StringComparer.Ordinal))}";
            var expected = Expected(list, tables, translators: true);
            withTranslators.ComputedFirst(model, list, tables).Should().Equal(expected, what + ", with the translators");
            withoutTranslators.ComputedFirst(model, list, tables).Should().Equal(Expected(list, tables, translators: false), what + ", without");
        }
        // With the translators, the calculated column comes before the rollup it reads.
        var byName = Expected(computedIds, new HashSet<string>(), translators: true).Select(c => model.Attributes[c.Id].Attribute.LogicalName).ToList();
        byName.IndexOf("new_s2g1calc").Should().BeLessThan(byName.IndexOf("new_s2g1total"));
    }
    // ==== the requests the removal hands on (S.2g1, Decisions 5, 6) ================================================================

    /// <summary>The same name, request id, keys in the same order and equal values.</summary>
    private static void SameRequest(Request model, Request expected, string what)
    {
        model.Name.Should().Be(expected.Name, what);
        model.RequestId.Should().Be(expected.RequestId, what);
        model.Parameters.Keys.Should().Equal(expected.Parameters.Keys, what + ": the same keys in the same order");
        foreach (var (key, value) in expected.Parameters)
        {
            var actual = model.Parameters[key];
            if (value is RecordReference target)
            {
                var record = actual.Should().BeOfType<RecordReference>($"{what} {key}").Subject;
                record.LogicalName.Should().Be(target.LogicalName, $"{what} {key}");
                record.Id.Should().Be(target.Id, $"{what} {key}");
                record.Name.Should().Be(target.Name, $"{what} {key}");
                record.RowVersion.Should().Be(target.RowVersion, $"{what} {key}");
                record.KeyAttributes.Should().BeEquivalentTo(target.KeyAttributes, $"{what} {key}");
                continue;
            }
            actual.Should().Be(value, $"{what} {key}");
            actual?.GetType().Should().Be(value?.GetType(), $"{what} {key}");
        }
        CascadeHint.IsMarked(model).Should().Be(CascadeHint.IsMarked(expected), what);
    }

    [Fact]
    public async Task Removal_requests_are_the_sdk_requests()
    {
        await using var kit = await ProbeOrganizationAsync(4000, 4249);
        var store = kit.Store;
        var model = new ComponentIndex(store);
        var sdk = new SolutionRemovalAsBefore.Index(store);
        var build = typeof(ComponentRemover).GetMethod("MetadataRequest", BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(ComponentIndex), typeof(int), typeof(Guid)])!;
        build.ReturnType.Should().Be(typeof(Request));
        Request MetadataRequest(int type, Guid id)
        {
            try
            {
                return (Request)build.Invoke(null, [model, type, id])!;
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                throw e.InnerException;
            }
        }

        // Every metadata component of the index: the model delete request is the SDK request read in.
        var components = model.Entities.Keys.Select(id => (Type: ComponentType.Entity, Id: id))
            .Concat(model.Attributes.Keys.Select(id => (Type: ComponentType.Attribute, Id: id)))
            .Concat(model.OneToMany.Keys.Select(id => (Type: ComponentType.EntityRelationship, Id: id)))
            .Concat(model.ManyToMany.Keys.Select(id => (Type: ComponentType.EntityRelationship, Id: id)))
            .Concat(model.OptionSets.Keys.Select(id => (Type: ComponentType.OptionSet, Id: id)))
            .ToList();
        components.Should().Contain([(ComponentType.Entity, model.TableId(Item)!.Value)]);
        foreach (var (type, id) in components)
            SameRequest(MetadataRequest(type, id), MetadataOperationsSdk.ModelRequestOf(SolutionRemovalAsBefore.MetadataRequest(sdk, type, id)),
                $"{type} {id}");
        components.Select(c => MetadataRequest(c.Type, c.Id).Name).Distinct().Should()
            .BeEquivalentTo(["DeleteEntity", "DeleteAttribute", "DeleteRelationship", "DeleteOptionSet"]);

        // An unknown id of each metadata type, and a type that is not a metadata type: the same exception and text.
        var unknown = Guid.Parse("d0d0d0d0-0000-4000-8000-000052c14248");
        foreach (var (type, id) in new[] { ComponentType.Entity, ComponentType.Attribute, ComponentType.EntityRelationship, ComponentType.OptionSet }
                     .Select(t => (t, unknown)).Append((ComponentType.Role, model.Entities.Keys.First())).Append((ComponentType.WebResource, unknown)))
        {
            var expected = FluentActions.Invoking(() => SolutionRemovalAsBefore.MetadataRequest(sdk, type, id))
                .Should().Throw<InvalidOperationException>().Which.Message;
            FluentActions.Invoking(() => MetadataRequest(type, id)).Should().Throw<InvalidOperationException>().Which.Message
                .Should().Be(expected, $"{type} {id}");
        }

        // The guard's Delete request of every row kind deleted and of the solution row: the SDK request read in; the access check's
        // record and mask are the SDK ones read in.
        var tables = ComponentRemover.RowOrder.Select(t => ComponentType.TableOf(t)!).Append(SolutionDeleter.Table).ToList();
        tables.Should().Contain(["sdkmessageprocessingstepimage", "workflow", "customapi", "role", SolutionDeleter.Table]);
        var row = Guid.Parse("d0d0d0d0-0000-4000-8000-000052c14249");
        foreach (var table in tables)
        {
            SameRequest(ComponentRemover.DeleteRequestOf(table, row), new SdkMirror().In(SolutionRemovalAsBefore.DeleteRequestOf(table, row))!, table);
            var access = (RecordReference)new SdkMirror().In(new Microsoft.Xrm.Sdk.EntityReference(table, row))!;
            ((RecordReference)ComponentRemover.DeleteRequestOf(table, row)["Target"]!).Should().BeEquivalentTo(access, table);
        }
        AccessRights.DeleteAccess.ToModel().Should().Be(AccessMask.DeleteAccess);

        // The authoring's AddSolutionComponent.
        foreach (var solution in new[] { "s2g1unmanaged", "s2g1managed", "s2g1nosuch" })
            SameRequest(WorkflowSolutionComponents.AddWorkflowRequest(solution, row),
                MetadataOperationsSdk.ModelRequestOf(SolutionRemovalAsBefore.AddWorkflowRequest(solution, row)), solution);
    }
}
