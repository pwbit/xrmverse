using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.15c: the optional <c>id:</c> keys of an app definition (reader, model and writers).</summary>
public class AppIdKeysTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", name)).ReplaceLineEndings("\n");

    private static OrgColumn Col(string name, string type, params string[] targets) => new(name, name, type, targets);

    private static OrgTable Table(string name, IEnumerable<OrgColumn>? columns = null, IEnumerable<OrgRelationship>? oneToMany = null, IEnumerable<string>? views = null) =>
        new(name, char.ToUpperInvariant(name[0]) + name[1..], name, name + "s", null, "UserOwned", name + "id", "name", name + "s", false,
            (columns ?? []).ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase), oneToMany?.ToList() ?? [],
            views?.Select(v => new OrgView(v, new Guid(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(v))))).ToList() ?? []);

    private static OrgSnapshot AccountExtensionOrg()
    {
        var tables = new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[]
        {
            Table("account", [Col("name", "String"), Col("telephone1", "String")]),
            Table("ot_thing"),
        }) tables[t.LogicalName] = t;
        return new OrgSnapshot(tables, [new OrgRole(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Salesperson")], null);
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // Pinned with the writers of X.15b (before any id: key existed): a definition without id: keys builds the same bytes. Re-pinned when
    // the form cell of a system column got its display name (ownerid: Owner).
    private const string ProjectTrackerZipSha256 = "a509de665feefda5b904259c2cd8ca56498010dcc8003ae6df40151a10c0d14c";
    private const string AccountExtensionZipSha256 = "f85a47b1fec45a4e4b9f6ebd06a024472a8711b062c8a36930b1e79d8fb8f07d";

    [Fact]
    public void Definitions_without_ids_build_byte_identical_to_X15b()
    {
        Sha256(AppSolutionBuilder.Zip(AppYaml.Read(Fixture("project-tracker.yaml")))).Should().Be(ProjectTrackerZipSha256);
        var resolved = AppResolver.Resolve(AppYaml.Read(Fixture("account-extension.yaml")), AccountExtensionOrg());
        Sha256(AppSolutionBuilder.Zip(resolved)).Should().Be(AccountExtensionZipSha256);
    }

    // ------------------------------------------------------------ given ids

    private const string Form = "11111111-0000-0000-0000-000000000001";
    private const string Quick = "11111111-0000-0000-0000-000000000002";
    private const string ViewOne = "11111111-0000-0000-0000-000000000003";
    private const string Role = "11111111-0000-0000-0000-000000000004";
    private const string QuickFind = "11111111-0000-0000-0000-000000000007";
    private const string Lookup = "11111111-0000-0000-0000-000000000008";
    private const string Associated = "11111111-0000-0000-0000-000000000009";

    private const string Base = """
        solution:
          name: Ids
          displayName: Ids
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        tables:
          - name: ac_project
            label: Project
            pluralLabel: Projects
            primaryName: { name: ac_name, label: Name }
            forms:
              main:
                tabs:
                  - label: General
                    sections:
                      - label: Details
                        fields: [ac_name]
              quickCreate:
                fields: [ac_name]
            views:
              - name: All
                columns: [ac_name]
        roles:
          - name: Reader
            privileges:
              ac_project: { read: organization }
        app:
          name: ac_Ids
          displayName: Ids
          roles: [Reader]
          navigation:
            - area: Work
              groups:
                - group: Projects
                  items: [ac_project]
        """;

    private static string Definition() => Base.ReplaceLineEndings("\n");

    private static string Insert(string yaml, string after, string text)
    {
        yaml.Should().Contain(after);
        return yaml.Replace(after, after + text, StringComparison.Ordinal);
    }

    private static string Given(string yaml, string role = Role, string main = Form) =>
        Insert(Insert(Insert(Insert(Insert(yaml,
            "    primaryName: { name: ac_name, label: Name }\n", $"    ids: {{ quickFind: '{QuickFind}', lookup: {Lookup}, associated: '{{{Associated}}}' }}\n"),
            "      main:\n", $"        id: {main}\n"),
            "      quickCreate:\n", $"        id: {Quick}\n"),
            "      - name: All\n", $"        id: {ViewOne}\n"),
            "  - name: Reader\n", $"    id: {role}\n");

    private static string WithIds() => Given(Definition());

    private static XDocument Entry(byte[] zip, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var stream = archive.GetEntry(name)!.Open();
        return XDocument.Load(stream);
    }

    private static AppDefinitionException Refused(string yaml) =>
        FluentActions.Invoking(() => AppYaml.Read(yaml)).Should().Throw<AppDefinitionException>().Which;

    [Fact]
    public void Given_ids_are_read_into_the_model()
    {
        var d = AppYaml.Read(WithIds());

        d.Ui["ac_project"].Main!.Id.Should().Be(Guid.Parse(Form));
        d.Ui["ac_project"].QuickCreate!.Id.Should().Be(Guid.Parse(Quick));
        d.Ui["ac_project"].Views[0].Id.Should().Be(Guid.Parse(ViewOne));
        d.Ui["ac_project"].GeneratedViewIds.Should().Be(new AppGeneratedViewIds(Guid.Parse(QuickFind), Guid.Parse(Lookup), Guid.Parse(Associated)));
        d.Roles[0].Id.Should().Be(Guid.Parse(Role));
    }

    [Fact]
    public void Given_ids_are_used_by_every_writer()
    {
        var zip = AppSolutionBuilder.Zip(AppYaml.Read(WithIds()));
        var customizations = Entry(zip, "customizations.xml").Root!;
        var solution = Entry(zip, "solution.xml").Root!;

        customizations.Descendants("systemform").Select(f => (string)f.Element("formid")!).Should()
            .BeEquivalentTo("{" + Form + "}", "{" + Quick + "}");
        var queries = customizations.Descendants("savedquery").ToDictionary(q => q.Element("LocalizedNames")!.Element("LocalizedName")!.Attribute("description")!.Value, q => (string)q.Element("savedqueryid")!);
        queries["All"].Should().Be("{" + ViewOne + "}");
        queries["Quick Find Active Projects"].Should().Be("{" + QuickFind + "}");
        queries["Projects Lookup View"].Should().Be("{" + Lookup + "}");
        queries["Projects Associated View"].Should().Be("{" + Associated + "}");
        var role = customizations.Element("Roles")!.Element("Role")!;
        ((string)role.Attribute("id")!).Should().Be("{" + Role + "}");
        // The app's role map and the solution's root component use the role's given id.
        customizations.Descendants("AppModuleRoleMaps").Single().Elements("Role").Select(r => (string)r.Attribute("id")!).Should().Contain("{" + Role + "}");
        solution.Descendants("RootComponent").Should().Contain(r => (string?)r.Attribute("type") == "20" && (string?)r.Attribute("id") == "{" + Role + "}");
        // The app module and its site map keep their unique-name identity: no id element in either.
        customizations.Descendants("AppModule").Single().Element("AppModuleId").Should().BeNull();
        customizations.Descendants("AppModuleSiteMap").Single().Element("SiteMapId").Should().BeNull();
    }

    [Fact]
    public void Layout_ids_stay_name_based()
    {
        XElement Main(string yaml) => Entry(AppSolutionBuilder.Zip(AppYaml.Read(yaml)), "customizations.xml").Root!
            .Descendants("systemform").First(f => f.Parent!.Attribute("type")!.Value == "main");

        var plain = Main(Definition());
        var given = Main(WithIds());

        ((string)plain.Element("formid")!).Should().NotBe((string)given.Element("formid")!);
        // Tabs, sections and cells keep AppIds.Of keyed by the form's key, whatever id the form carries.
        given.Descendants().Where(e => e.Name.LocalName is "tab" or "section" or "cell").Select(e => (string)e.Attribute("id")!)
            .Should().Equal(plain.Descendants().Where(e => e.Name.LocalName is "tab" or "section" or "cell").Select(e => (string)e.Attribute("id")!));
        ((string)given.Descendants("tab").Single().Attribute("id")!).Should().Be(AppIds.Of("ac", "form", "ac_project|main|tab1").ToString("B"));
    }

    [Fact]
    public void Duplicate_id_is_an_error_at_the_second_use()
    {
        var yaml = Insert(Insert(Definition(), "      main:\n", $"        id: {Form}\n"), "      - name: All\n", $"        id: {Form.ToUpperInvariant()}\n");

        var ex = Refused(yaml);

        ex.Message.Should().Contain($"id '{Form}' is already used by form:ac_project|main");
        var lines = yaml.Split('\n');
        ex.Line.Should().Be(Array.FindLastIndex(lines, l => l.Contains(Form.ToUpperInvariant())) + 1);
    }

    [Fact]
    public void Duplicate_id_between_a_form_and_a_role_names_the_first_component()
    {
        // The forms are read before the roles: the second use, the role, is the error.
        var yaml = Insert(Insert(Definition(), "      main:\n", $"        id: {Role}\n"), "  - name: Reader\n", $"    id: '{{{Role}}}'\n");

        var ex = Refused(yaml);

        ex.Message.Should().Contain($"id '{Role}' is already used by form:ac_project|main");
        var lines = yaml.Split('\n');
        ex.Line.Should().Be(Array.FindIndex(lines, l => l.Contains("id: '{" + Role + "}'", StringComparison.Ordinal)) + 1);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("''")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Malformed_id_is_an_error_with_line_and_column(string value)
    {
        var yaml = Insert(Definition(), "  - name: Reader\n", $"    id: {value}\n");

        var ex = Refused(yaml);

        var lines = yaml.Split('\n');
        var line = Array.FindIndex(lines, l => l.TrimStart().StartsWith("id: " + value, StringComparison.Ordinal));
        ex.Line.Should().Be(line + 1);
        ex.Column.Should().Be(lines[line].IndexOf(value, StringComparison.Ordinal) + 1);
        ex.Message.Should().Contain("not a valid id");
    }

    [Fact]
    public void The_id_key_is_accepted_only_where_listed()
    {
        // not on a table, a tab, a section or a subgrid; table ids take only the three generated views
        var table = "    primaryName: { name: ac_name, label: Name }\n";
        Refused(Insert(Definition(), table, $"    id: {Form}\n")).Message.Should().Contain("Unknown key 'id'");
        Refused(Insert(Definition(), table, $"    ids: {{ main: '{Form}' }}\n")).Message.Should().Contain("Unknown key 'main'");
        Refused(Insert(Definition(), "          - label: General\n", $"            id: {Form}\n")).Message.Should().Contain("Unknown key 'id'");
        Refused(Insert(Definition(), "              - label: Details\n", $"                id: {Form}\n")).Message.Should().Contain("Unknown key 'id'");
    }

    [Fact]
    public void App_id_key_is_refused_as_unknown()
    {
        var yaml = Insert(Definition(), "app:\n", "  id: 11111111-0000-0000-0000-000000000005\n");

        var ex = Refused(yaml);

        var lines = yaml.Split('\n');
        var line = Array.FindIndex(lines, l => l.StartsWith("  id: ", StringComparison.Ordinal));
        ex.Message.Should().Contain("Unknown key 'id'");
        ex.Line.Should().Be(line + 1);
        ex.Column.Should().Be(lines[line].IndexOf("id", StringComparison.Ordinal) + 1);
    }

    [Fact]
    public void Describe_and_lock_are_unknown_keys()
    {
        Refused(Definition() + "\ndescribe: true\n").Message.Should().Contain("Unknown key 'describe'");
        Refused(Definition() + "\nlock: true\n").Message.Should().Contain("Unknown key 'lock'");
    }

    [Fact]
    public void Subgrid_view_with_given_id_is_referenced_by_that_id()
    {
        var yaml = $$"""
            solution:
              name: Ids
              displayName: Ids
              version: 1.0.0.0
              publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
            tables:
              - name: ac_project
                label: Project
                pluralLabel: Projects
                primaryName: { name: ac_name, label: Name }
                forms:
                  main:
                    tabs:
                      - label: Tasks
                        sections:
                          - label: Tasks
                            subgrid: { table: ac_task, relationship: ac_task_ac_projectid_ac_project, view: Open }
                views:
                  - name: All
                    columns: [ac_name]
              - name: ac_task
                label: Task
                pluralLabel: Tasks
                primaryName: { name: ac_name, label: Name }
                columns:
                  - { name: ac_projectid, type: lookup, target: ac_project, label: Project }
                views:
                  - name: Open
                    id: {{ViewOne}}
                    columns: [ac_name]
            roles:
              - name: Reader
                privileges:
                  ac_project: { read: organization }
            app:
              name: ac_Ids
              displayName: Ids
              roles: [Reader]
              navigation:
                - area: Work
                  groups:
                    - group: Projects
                      items: [ac_project]
            """;

        var customizations = Entry(AppSolutionBuilder.Zip(AppYaml.Read(yaml)), "customizations.xml").Root!;
        var parameters = customizations.Descendants("control").Single(c => ((string?)c.Attribute("id"))!.StartsWith("subgrid_", StringComparison.Ordinal)).Element("parameters")!;

        parameters.Element("ViewId")!.Value.Should().Be("{" + ViewOne + "}");
        parameters.Element("ViewIds")!.Value.Should().Be("{" + ViewOne + "}");
    }

    [Fact]
    public void Resolve_prefers_the_given_id()
    {
        AppIds.Resolve(Guid.Parse(Form), "ac", "form", "x").Should().Be(Guid.Parse(Form));
        AppIds.Resolve(null, "ac", "form", "x").Should().Be(AppIds.Of("ac", "form", "x"));
    }
}
