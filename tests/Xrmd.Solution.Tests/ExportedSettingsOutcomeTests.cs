using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution.Tests;

/// <summary>
/// S.2e3c3b2b1, Task 1 (Decision 3): the outcome of every kept setting <see cref="ExportedSettings"/> can meet, written on the code
/// before it moves onto the model. A stub store holds one table (the <c>EntityMetadata</c> of the metadata corpus) with one column of
/// each concrete <c>AttributeMetadata</c> type of <c>tests/fixtures/metadata-golden/full/</c> (their <c>.omitted</c> instances: only
/// the identifying members set, so a shown value differs from the one without a setting); its kept XML is
/// <c>&lt;entity&gt;&lt;Name&gt;t&lt;/Name&gt;&lt;P&gt;text&lt;/P&gt;&lt;/entity&gt;</c> (or the attribute form) for each public
/// instance property <c>P</c> of the type and each text of <see cref="Texts"/> and the member names of <c>P</c>'s enum type. One line
/// per case: <c>Type.P "text" → shown &lt;json&gt;</c> (the read's value of <c>P</c>, which differs from the read's value with only
/// <c>&lt;Name&gt;t&lt;/Name&gt;</c> kept), <c>not shown</c> (the same value as with only that kept) or <c>&lt;status&gt; &lt;text&gt;</c>
/// (the fault). The golden <c>tests/fixtures/metadata-read-golden/exported-settings-outcomes.txt</c> is written once and never
/// rewritten.
/// </summary>
public sealed class ExportedSettingsOutcomeTests
{
    private const string GoldenName = "exported-settings-outcomes.txt";

    /// <summary>The texts every setting is tried with (then the member names of its enum type).</summary>
    private static readonly string[] Texts = ["1", "0", "True", "x", ""];

    [Fact]
    public void Every_kept_setting_has_todays_outcome()
    {
        var full = Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata-golden", "full");
        var entity = MetadataSerializer.Deserialize(File.ReadAllText(Path.Combine(full, "EntityMetadata.omitted.json")));
        var columns = Directory.EnumerateFiles(full, "*AttributeMetadata.omitted.json")
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Select(f => MetadataSerializer.DeserializeAttribute(File.ReadAllText(f)))
            .ToList();
        columns.Should().HaveCountGreaterThan(15, "one column of each concrete AttributeMetadata type");
        columns.Select(c => c.GetType()).Should().OnlyHaveUniqueItems();
        entity.SetAttributes([.. columns]);
        var store = new StubStore(entity);
        var table = store.GetEntity(entity.LogicalName)!;

        var file = new StringBuilder();
        Outcomes(file, store, "entity", typeof(EntityMetadata), UnmodelledXml.EntityKey(table.LogicalName),
            () => SdkExportedSettings.Entity(store, table, attributes: false));
        foreach (var column in table.Attributes)
            Outcomes(file, store, "attribute", column.GetType(), UnmodelledXml.AttributeKey(table.LogicalName, column.LogicalName),
                () => SdkExportedSettings.Attribute(store, table.LogicalName, column));

        AssertGolden(file.ToString());
    }

    /// <summary>
    /// Task 2 (Decision 3): the model body names no SDK type, also not in a fully qualified name or a <c>cref</c>. String literals are
    /// left out, as the SDK usage counter does: they hold texts the SDK reader wrote (the type name of a JSON error).
    /// </summary>
    [Fact]
    public void ExportedSettings_body_is_sdk_free()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Solution", "ExportedSettings.cs"));
        // String literals are skipped: the JSON error names Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode, wire text pinned by the golden.
        var code = Regex.Replace(text, @"""(?:[^""\\\n]|\\.)*""", "\"\"");

        code.Should().NotContain("Microsoft.Xrm").And.NotContain("Microsoft.Crm");
    }

    [Fact]
    public void Model_entity_shows_kept_settings()
    {
        var (store, table) = ModelStore();
        var (type, key) = UnmodelledXml.EntityKey(table.LogicalName!);
        store.Kept = (type, key, "<entity><IsReadingPaneEnabled>0</IsReadingPaneEnabled><IsMailMergeEnabled>1</IsMailMergeEnabled></entity>");
        var before = MetadataJson.Serialize(table);

        var copy = ExportedSettings.Entity(store, table, attributes: false);

        copy.IsReadingPaneEnabled.Should().BeFalse();
        copy.IsMailMergeEnabled.Should().NotBeNull();
        copy.IsMailMergeEnabled!.Value.Should().BeTrue();
        MetadataJson.Serialize(table).Should().Be(before, "the store's definition is not changed");
    }

    [Fact]
    public void Model_attribute_of_a_lookup_takes_the_lookup_defaults()
    {
        var (store, table) = ModelStore();
        store.Kept = default; // nothing kept
        var column = table.Attributes!.OfType<LookupColumn>().Single();

        var defaults = ExportedSettings.AttributeDefaults(column);

        defaults.Should().NotBeEmpty();
        defaults.Should().Equal(SdkExportedSettings.AttributeDefaults(SdkMetadataBridge.ToSdk(column)));
    }

    /// <summary>
    /// S.2e3c3b2b2, Task 2 (Decision 2): the model copy carries the properties a kept empty element made null and that stay null after
    /// the server-owned steps (<see cref="EmptiedSettings"/>); the store's definition is not marked, and the table copy holds the
    /// marked column copies.
    /// </summary>
    [Fact]
    public void Model_copy_carries_its_emptied_settings()
    {
        var (store, table) = ModelStore();
        var column = table.Attributes!.Single(c => c.GetType() == typeof(TextColumn));
        var (type, key) = UnmodelledXml.AttributeKey(table.LogicalName!, column.LogicalName!);
        store.Kept = (type, key, "<attribute><AttributeType /><AttributeTypeName /></attribute>");

        var copy = ExportedSettings.Attribute(store, table.LogicalName!, column);

        EmptiedSettings.Of(copy).Should().Equal("AttributeType", "AttributeTypeName");
        EmptiedSettings.Of(column).Should().BeEmpty("the store's column is not marked");

        var entity = ExportedSettings.Entity(store, table);
        var index = table.Attributes!.IndexOf(column);
        EmptiedSettings.Of(entity.Attributes![index]).Should().Equal("AttributeType", "AttributeTypeName");
        EmptiedSettings.Of(column).Should().BeEmpty("the store's column is not marked");

        store.Kept = (type, key, "<attribute><IsCustomAttribute /></attribute>");
        var filled = ExportedSettings.Attribute(store, table.LogicalName!, column);
        filled.IsCustomAttribute.Should().NotBeNull("a server-owned step fills it");
        EmptiedSettings.Of(filled).Should().BeEmpty();
    }

    /// <summary>S.2e3c3b2b2, Task 2 (Decision 2): the nulls travel on the model copy, so the SDK edge needs no internals of this assembly.</summary>
    [Fact]
    public void Nulls_route_needs_no_internals()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        typeof(ExportedSettings).GetMethods(all).Should().NotContain(m => m.Name == "RestoreNulls");
        typeof(ExportedSettings).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Should().NotContain(t => t.Name == "NulledSettings");
        typeof(ExportedSettings).Assembly.GetCustomAttributes<System.Runtime.CompilerServices.InternalsVisibleToAttribute>()
            .Should().NotContain(a => a.AssemblyName == "Xrmd.Core");
    }

    /// <summary>The stub store of <see cref="Every_kept_setting_has_todays_outcome"/> and its model table.</summary>
    private static (StubStore Store, TableDefinition Table) ModelStore()
    {
        var full = Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata-golden", "full");
        var entity = MetadataSerializer.Deserialize(File.ReadAllText(Path.Combine(full, "EntityMetadata.omitted.json")));
        entity.SetAttributes([.. Directory.EnumerateFiles(full, "*AttributeMetadata.omitted.json")
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Select(f => MetadataSerializer.DeserializeAttribute(File.ReadAllText(f)))]);
        var store = new StubStore(entity);
        return (store, store.GetTable(entity.LogicalName)!);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>The lines of every public instance property of <paramref name="type"/> with every text.</summary>
    private static void Outcomes(StringBuilder file, StubStore store, string root, Type type, (int Type, string Key) key, Func<object> read)
    {
        store.Kept = (key.Type, key.Key, new XElement(root, new XElement("Name", "t")).ToString(SaveOptions.DisableFormatting));
        var baseline = read();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.GetIndexParameters().Length == 0)
                     .OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var underlying = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var texts = Texts.Concat(underlying.IsEnum ? Enum.GetNames(underlying) : []).Distinct(StringComparer.Ordinal);
            foreach (var text in texts)
            {
                store.Kept = (key.Type, key.Key,
                    new XElement(root, new XElement("Name", "t"), new XElement(property.Name, text)).ToString(SaveOptions.DisableFormatting));
                file.Append(type.Name).Append('.').Append(property.Name).Append(' ').Append(Quote(text)).Append(" → ");
                object copy;
                try
                {
                    copy = read();
                }
                catch (XrmdFaultException fault)
                {
                    file.Append(fault.HttpStatus).Append(' ').Append(fault.Message).Append('\n');
                    continue;
                }
                catch (Exception ex)
                {
                    // The reader's position (" | LineNumber: … | BytePositionInLine: …") is an offset into the serialized JSON, not behaviour.
                    var message = ex.Message;
                    var position = message.IndexOf(" | LineNumber", StringComparison.Ordinal);
                    file.Append("throws ").Append(ex.GetType().Name).Append(": ").Append(position < 0 ? message : message[..position]).Append('\n');
                    continue;
                }
                var shown = Json(property, copy);
                file.Append(shown == Json(property, baseline) ? "not shown" : "shown " + shown).Append('\n');
            }
        }
    }

    /// <summary>The JSON of <paramref name="property"/> of <paramref name="value"/> (as the metadata serializer writes it).</summary>
    private static string Json(PropertyInfo property, object value)
    {
        try
        {
            return JsonSerializer.Serialize(property.GetValue(value), property.PropertyType, MetadataSerializer.Options);
        }
        catch (Exception ex)
        {
            return "<throws " + (ex.InnerException ?? ex).GetType().Name + ">";
        }
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/metadata-read-golden/exported-settings-outcomes.txt</c>: a missing file
    /// is written once and the test fails; an existing file is never rewritten (as <c>CoreDump.AssertGolden</c> of the integration tests).
    /// </summary>
    private static void AssertGolden(string text)
    {
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", "metadata-read-golden", GoldenName);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"golden file {GoldenName} written, review and commit");
        }

        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }

    /// <summary>
    /// A read-only <see cref="IMetadataStore"/> over one table (as <c>FakeStore</c> of the Web API tests), converted to the model once,
    /// whose <see cref="IMetadataStore.GetUnmodelledXml(int, string)"/> answers <see cref="Kept"/> for its key and null otherwise.
    /// </summary>
    private sealed class StubStore(EntityMetadata entity) : IMetadataStore
    {
        private readonly TableDefinition _table = SdkMetadataBridge.ToModel(entity);

        public (int Type, string Key, string Xml) Kept { get; set; }

        public string? GetUnmodelledXml(int componentType, string key) =>
            componentType == Kept.Type && key == Kept.Key ? Kept.Xml : null;

        public long VersionStamp => 1;
        public TableDefinition? GetTable(string logicalName) => logicalName == _table.LogicalName ? _table : null;
        public TableDefinition? GetTableBySetName(string entitySetName) => null;
        public TableDefinition? GetTableByObjectTypeCode(int objectTypeCode) => null;
        public IReadOnlyList<TableDefinition> GetAllTables() => [_table];
        public ChoiceSetBase? GetChoiceSet(string name) => null;
        public IReadOnlyList<ChoiceSetBase> GetAllChoiceSets() => [];
        public RelationshipDefinition? GetRelationshipDefinition(string schemaName) => null;
        public IReadOnlyList<ManyToManyRelationship> GetManyToManyDefinitions() => [];
        public IReadOnlyList<OneToManyRelationship> GetOneToManyDefinitions() => [];
        public Task LoadAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task CreateEntityAsync(TableDefinition entity, ColumnDefinition primaryName, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task AddAttributeAsync(string entityLogicalName, ColumnDefinition attribute, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task CreateEntityAsync(DataSession session, TableDefinition entity, ColumnDefinition primaryName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task AddAttributeAsync(DataSession session, string entityLogicalName, ColumnDefinition attribute, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task UpdateEntityAsync(DataSession session, TableDefinition changes, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateAttributeAsync(DataSession session, string entityLogicalName, ColumnDefinition changes, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAttributeAsync(DataSession session, string entityLogicalName, string attributeLogicalName, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteEntityAsync(DataSession session, string entityLogicalName, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateOptionSetAsync(DataSession session, ChoiceSetBase optionSet, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateOptionSetAsync(DataSession session, ChoiceSetBase changes, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteOptionSetAsync(DataSession session, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateOneToManyAsync(DataSession session, OneToManyRelationship relationship, LookupColumn lookup, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CreateCustomerRelationshipsAsync(DataSession session, LookupColumn lookup,
            IReadOnlyList<OneToManyRelationship> relationships, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateManyToManyAsync(DataSession session, ManyToManyRelationship relationship, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteRelationshipAsync(DataSession session, string schemaName, CancellationToken ct) => throw new NotSupportedException();
    }
}
