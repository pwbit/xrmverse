using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Admin;
using Xrmd.Cli;
using Xrmd.Cli.Commands;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Schema;
using Defs = Xrmd.Model.Metadata;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2h3a, Decision 12) of <c>Xrmd.Schema</c> and its two callers, the schema apply of the server and the CLI's
/// <c>table</c> commands, written on the code before they move from the Microsoft SDK types onto xrmverse's model types, into
/// <c>tests/fixtures/schema-twin/</c>: <c>column-types.txt</c> (the definition of every column type and parameter, and how every
/// published column reads back), <c>bodies.txt</c> (the Web API bodies of the <c>xrmd table</c> commands), <c>plans.txt</c> (the
/// plans of a corpus of schema documents against organization states), <c>exports.txt</c> (the exported YAML and its refusals),
/// <c>apply.txt</c> (what the Admin API answers and creates) and <c>table-describe.txt</c> (the type <c>xrmd table describe</c> prints
/// for every column). Every member whose signature changes is found by reflection by name and by the kind of its parameters (an SDK or a
/// model type), and its input is built for the kind it takes: a model definition as it is, an SDK one as the bridge's
/// <c>ToSdkResult</c> of it (what the schema apply reads today); an SDK answer is written as its model twin. Definitions are written as
/// their model JSON (<see cref="Defs.MetadataJson"/>) with their model CLR type, values with their CLR type. Ids are written
/// <c>{new}</c>, dates from 2020 to 2099 <c>{date}</c>, the object type codes of custom tables <c>{otc}</c>; every list is ordered by an
/// ordinal key. A missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of the
/// schema code, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class SchemaTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "schema-twin";

    /// <summary>The prefix of the documents of <c>column-types.txt</c> to <c>exports.txt</c> (S.2h3a, Decision 12(g)).</summary>
    private const string St = "st";

    /// <summary>The prefix of the documents of <c>apply.txt</c> and <c>table-describe.txt</c> (S.2h3a, Decision 12(g)).</summary>
    private const string Su = "su";

    /// <summary>The second prefix of the exports (S.2h3a, Decision 12(d)).</summary>
    private const string Sv = "sv";

    // ==== the corpus ================================================================================================================

    /// <summary>
    /// A document with every column type and parameter: a global and a local choice, both choice kinds bound each way, lookups to a
    /// table of the document and to a seeded one, a customer, a file and an image of each shape (one made primary), a calculated, a
    /// rollup and a formula column; an organization-owned table with an autonumbered primary name, an activity, an elastic table and a
    /// many-to-many relationship; labels and descriptions everywhere.
    /// </summary>
    private const string EverythingYaml = """
        publisher: {p}
        solution: {S}
        choices:
          - name: {p}_level
            label: Level
            description: The level of a project
            options: [{ value: 100000000, label: Low }, { value: 100000001, label: High }]
        tables:
          - name: {p}_project
            schemaName: {p}_Project
            label: Project
            pluralLabel: Projects
            description: A project
            ownership: user
            hasNotes: true
            primaryName: { name: {p}_name, schemaName: {p}_Name, label: Name, description: The name, maxLength: 200 }
            columns:
              - { name: {p}_text, schemaName: {p}_Text, type: string, maxLength: 30, label: Text, description: A text }
              - { name: {p}_plain, type: string }
              - { name: {p}_code, type: string, maxLength: 40, autoNumberFormat: "PRJ-{SEQNUM:4}", label: Code }
              - { name: {p}_memo, type: memo, maxLength: 2000, label: Memo }
              - { name: {p}_memo2, type: memo, label: Memo 2 }
              - { name: {p}_count, type: int, label: Count }
              - { name: {p}_ratio, type: decimal, precision: 3, label: Ratio }
              - { name: {p}_ratio2, type: decimal, label: Ratio 2 }
              - { name: {p}_amount, type: money, label: Amount }
              - { name: {p}_flag, type: bool, label: Flag }
              - { name: {p}_when, type: datetime, label: When }
              - { name: {p}_shared, type: choice, choice: {p}_level, label: Shared }
              - { name: {p}_own, type: choice, label: Own, options: [{ value: 2, label: B }, { value: 1, label: A }] }
              - { name: {p}_sharedmany, type: choices, choice: {p}_level, label: Shared many }
              - { name: {p}_many, type: choices, label: Many, options: [{ value: 1, label: X }, { value: 2, label: Y }] }
              - { name: {p}_parent, type: lookup, target: {p}_project, label: Parent }
              - { name: {p}_accountid, type: lookup, target: account, label: Account }
              - { name: {p}_customerid, type: customer, label: Customer, description: Who pays }
              - { name: {p}_contract, type: file, maxSizeInKB: 65536, label: Contract }
              - { name: {p}_doc, type: file, label: Doc }
              - { name: {p}_photo, type: image, label: Photo }
              - { name: {p}_logo, type: image, maxSizeInKB: 2048, canStoreFullImage: true, primary: true, label: Logo }
              - { name: {p}_fxlabel, type: string, maxLength: 4000, label: Fx label, formula: "=Upper({p}_text)" }
              - { name: {p}_fxbig, type: bool, label: Fx big, formula: "{p}_count > 10" }
            manyToMany:
              - { name: {p}_project_{p}_tag, with: {p}_tag }
          - name: {p}_tag
            label: Tag
            pluralLabel: Tags
            ownership: organization
            hasActivities: true
            isValidForQueue: true
            primaryName: { name: {p}_number, label: Number, maxLength: 20, autoNumberFormat: "TAG-{SEQNUM:3}" }
            columns:
              - { name: {p}_status, type: choice, label: Status, options: [{ value: 1, label: Open }, { value: 2, label: Done }] }
              - { name: {p}_amount, type: decimal, label: Amount }
              - { name: {p}_projectid, type: lookup, target: {p}_project, label: Project }
          - name: {p}_sms
            label: SMS
            pluralLabel: SMS messages
            isActivity: true
            primaryName: { name: subject, label: Subject }
            columns:
              - { name: {p}_number, type: string, maxLength: 20, label: Number }
          - name: {p}_sensor
            label: Sensor
            ownership: organization
            tableType: Elastic
            primaryName: { name: {p}_name, label: Name }
            columns:
              - { name: {p}_reading, type: decimal, precision: 4, label: Reading }
        """;

    /// <summary>
    /// The documented sample of the schema YAML, on the prefix: an adapted copy of <c>SchemaYamlTests.Sample</c>, which is internal to
    /// <c>Xrmd.Schema.Tests</c>. Its tables <c>xv_project</c> and <c>xv_tag</c> are renamed <c>{p}_item</c> and <c>{p}_label</c> so they
    /// do not clash with the tables of <see cref="EverythingYaml"/> on the same prefix.
    /// </summary>
    private const string SampleYaml = """
        publisher: {p}
        solution: {S}
        choices:
          - name: {p}_priority
            label: Priority
            options: [{ value: 100000000, label: Low }, { value: 100000001, label: High }]
        tables:
          - name: {p}_item
            label: Item
            pluralLabel: Items
            ownership: user
            primaryName: { name: {p}_name, label: Name, maxLength: 200 }
            columns:
              - { name: {p}_budget, type: money, label: Budget }
              - { name: {p}_priority, type: choice, choice: {p}_priority }
              - { name: {p}_parent, type: lookup, target: {p}_item, label: Parent }
            manyToMany:
              - { name: {p}_item_{p}_label, with: {p}_label }
          - name: {p}_label
            schemaName: {p}_Label
            label: Label
            pluralLabel: Labels
            description: "A label: free text"
            ownership: organization
            primaryName: { name: {p}_name, label: Name }
            columns:
              - { name: {p}_code, schemaName: {p}_Code, type: string, maxLength: 20, label: Code, description: Short code }
              - { name: {p}_notes, type: memo, maxLength: 2000, label: Notes }
              - { name: {p}_rank, type: int, label: Rank }
              - { name: {p}_weight, type: decimal, precision: 3, label: Weight }
              - { name: {p}_active, type: bool, label: Active }
              - { name: {p}_since, type: datetime, label: Since }
              - { name: {p}_color, type: choice, label: Color, options: [{ value: 1, label: Red }, { value: 2, label: Green }] }
              - { name: {p}_sizes, type: choices, label: Sizes, options: [{ value: 1, label: S }, { value: 2, label: M }] }
        """;

    /// <summary>The activity sample of the Schema tests, on the prefix.</summary>
    private const string ActivityYaml = """
        publisher: {p}
        tables:
          - name: {p}_call
            label: Call
            pluralLabel: Calls
            ownership: user
            isActivity: true
            hasNotes: true
            primaryName: { name: subject, label: Subject }
            columns:
              - { name: {p}_number, type: string, maxLength: 20, label: Number }
          - name: {p}_site
            label: Site
            ownership: user
            hasNotes: true
            hasActivities: true
            primaryName: { name: {p}_name, label: Name }
          - name: {p}_plain
            label: Plain
            ownership: user
            isActivity: false
            hasNotes: false
            hasActivities: false
            primaryName: { name: {p}_name, label: Name }
        """;

    /// <summary>A small document of the second prefix, so that an export of one prefix leaves the other's components out.</summary>
    private const string OtherYaml = """
        publisher: sv
        choices:
          - name: sv_kind
            label: Kind
            options: [{ value: 100000000, label: One }]
        tables:
          - name: sv_thing
            label: Thing
            primaryName: { name: sv_name, label: Name }
            columns:
              - { name: sv_kind, type: choice, choice: sv_kind, label: Kind }
              - { name: sv_projectid, type: lookup, target: st_project, label: Project }
        """;

    private static string Solution(string prefix) => prefix + "twin";

    private static string On(string yaml, string prefix) =>
        yaml.Replace("{p}", prefix, StringComparison.Ordinal).Replace("{S}", Solution(prefix), StringComparison.Ordinal);

    /// <summary>The calculated XAML of <c>{p}_project.{p}_total</c>: <c>{p}_amount * {p}_count</c>.</summary>
    private static string TotalXaml(string p) => CalculatedSolutionFixture.Fixture("arithmetic-money")
        .Replace("xrmv_calcorder", p + "_project", StringComparison.Ordinal)
        .Replace("xrmv_amount", p + "_amount", StringComparison.Ordinal)
        .Replace("xrmv_quantity", p + "_count", StringComparison.Ordinal)
        .Replace("xrmv_total", p + "_total", StringComparison.Ordinal)
        .ReplaceLineEndings("\n");

    /// <summary>The rollup XAML of <c>{p}_project.{p}_tagtotal</c>: the sum of the amounts of its tags whose status is 2.</summary>
    private static string TagTotalXaml(string p) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "rollup", "real", "account-xrmv_ordertotal.xaml"))
            .Replace("xrmv_calcorder_AccountId_account", $"{p}_tag_{p}_projectid_{p}_project", StringComparison.Ordinal)
            .Replace("xrmv_calcorder", p + "_tag", StringComparison.Ordinal)
            .Replace("xrmv_accountid", p + "_projectid", StringComparison.Ordinal)
            .Replace("xrmv_status", p + "_status", StringComparison.Ordinal)
            .Replace("xrmv_amount", p + "_amount", StringComparison.Ordinal)
            .Replace("EntityName=\"account\"", $"EntityName=\"{p}_project\"", StringComparison.Ordinal)
            .ReplaceLineEndings("\n");

    /// <summary><see cref="EverythingYaml"/> on <paramref name="p"/>, with its calculated and rollup columns, naming its solution or not.</summary>
    private static SchemaDocument Everything(string p, bool solution = true)
    {
        var document = SchemaYaml.Read(On(EverythingYaml, p));
        if (!solution) document.Solution = null;
        var project = document.Tables[0];
        project.Columns.Add(new SchemaColumn { Name = p + "_total", Type = SchemaColumnTypes.Money, Label = "Total", Calculated = TotalXaml(p) });
        project.Columns.Add(new SchemaColumn { Name = p + "_tagtotal", Type = SchemaColumnTypes.Decimal, Label = "Tag total", Rollup = TagTotalXaml(p) });
        return document;
    }

    private static SchemaDocument Everything(string p, Action<SchemaDocument> change)
    {
        var document = Everything(p);
        change(document);
        return document;
    }

    private static SchemaTable Table(SchemaDocument d, string name) => d.Tables.Single(t => t.Name == name);

    private static SchemaColumn Column(SchemaDocument d, string table, string column) => Table(d, table).Columns.Single(c => c.Name == column);

    // ==== Column_types_are_todays ===================================================================================================

    /// <summary>A column of the corpus of <c>column-types.txt</c> and <c>bodies.txt</c>, by title.</summary>
    private static IEnumerable<(string Title, SchemaColumn Column)> ColumnCases()
    {
        static SchemaColumn C(string type, Action<SchemaColumn>? more = null)
        {
            var c = new SchemaColumn { Name = "st_c", Type = type };
            more?.Invoke(c);
            return c;
        }
        const string Fx = "=Upper(st_code)";
        const string Xaml = "<Activity><!-- st_a * st_b --></Activity>";
        yield return ("string", C(SchemaColumnTypes.String));
        yield return ("string maxLength", C(SchemaColumnTypes.String, c => c.MaxLength = 50));
        yield return ("string autoNumberFormat", C(SchemaColumnTypes.String, c => c.AutoNumberFormat = "C-{SEQNUM:4}"));
        yield return ("string maxLength autoNumberFormat", C(SchemaColumnTypes.String, c => (c.MaxLength, c.AutoNumberFormat) = (20, "C-{RANDSTRING:4}")));
        yield return ("string schemaName", C(SchemaColumnTypes.String, c => c.SchemaName = "st_C"));
        yield return ("string label", C(SchemaColumnTypes.String, c => c.Label = "Code"));
        yield return ("string description", C(SchemaColumnTypes.String, c => c.Description = "The code"));
        yield return ("string label description schemaName", C(SchemaColumnTypes.String, c => (c.Label, c.Description, c.SchemaName) = ("Code", "The code", "st_Code")));
        yield return ("string calculated", C(SchemaColumnTypes.String, c => c.Calculated = Xaml));
        yield return ("string formula", C(SchemaColumnTypes.String, c => c.Formula = "Upper(st_code)"));
        yield return ("string formula with a leading =", C(SchemaColumnTypes.String, c => (c.Formula, c.MaxLength) = (Fx, 4000)));
        yield return ("memo", C(SchemaColumnTypes.Memo));
        yield return ("memo maxLength", C(SchemaColumnTypes.Memo, c => c.MaxLength = 4000));
        yield return ("int", C(SchemaColumnTypes.Int));
        yield return ("int calculated", C(SchemaColumnTypes.Int, c => c.Calculated = Xaml));
        yield return ("int rollup", C(SchemaColumnTypes.Int, c => c.Rollup = Xaml));
        yield return ("int formula", C(SchemaColumnTypes.Int, c => c.Formula = "=1 + 2"));
        yield return ("decimal", C(SchemaColumnTypes.Decimal));
        yield return ("decimal precision", C(SchemaColumnTypes.Decimal, c => c.Precision = 4));
        yield return ("decimal calculated", C(SchemaColumnTypes.Decimal, c => (c.Calculated, c.Precision) = (Xaml, 3)));
        yield return ("decimal rollup", C(SchemaColumnTypes.Decimal, c => c.Rollup = Xaml));
        yield return ("decimal formula", C(SchemaColumnTypes.Decimal, c => c.Formula = "st_a * 2"));
        yield return ("money", C(SchemaColumnTypes.Money, c => c.Label = "Amount"));
        yield return ("money calculated", C(SchemaColumnTypes.Money, c => c.Calculated = Xaml));
        yield return ("money rollup", C(SchemaColumnTypes.Money, c => c.Rollup = Xaml));
        yield return ("bool", C(SchemaColumnTypes.Bool));
        yield return ("bool calculated", C(SchemaColumnTypes.Bool, c => c.Calculated = Xaml));
        yield return ("bool formula", C(SchemaColumnTypes.Bool, c => c.Formula = "=IsBlank(st_a)"));
        yield return ("datetime", C(SchemaColumnTypes.DateTime));
        yield return ("datetime calculated", C(SchemaColumnTypes.DateTime, c => c.Calculated = Xaml));
        yield return ("datetime rollup", C(SchemaColumnTypes.DateTime, c => c.Rollup = Xaml));
        yield return ("datetime formula", C(SchemaColumnTypes.DateTime, c => c.Formula = "DateAdd(st_a,\n  3, TimeUnit.Days)"));
        yield return ("choice global", C(SchemaColumnTypes.Choice, c => (c.Choice, c.Label) = ("st_level", "Level")));
        yield return ("choice local", C(SchemaColumnTypes.Choice, c => c.Options = [new() { Value = 2, Label = "B" }, new() { Value = 1, Label = "A" }]));
        yield return ("choice local empty", C(SchemaColumnTypes.Choice, c => c.Options = []));
        yield return ("choice calculated", C(SchemaColumnTypes.Choice, c => { c.Options = [new() { Value = 1, Label = "A" }]; c.Calculated = Xaml; }));
        yield return ("choices global", C(SchemaColumnTypes.Choices, c => c.Choice = "st_level"));
        yield return ("choices local", C(SchemaColumnTypes.Choices, c => c.Options = [new() { Value = 100000001, Label = "Y" }, new() { Value = 100000000, Label = "X" }]));
        yield return ("lookup", C(SchemaColumnTypes.Lookup, c => (c.Target, c.Label) = ("account", "Account")));
        yield return ("customer", C(SchemaColumnTypes.Customer, c => (c.Label, c.Description) = ("Customer", "Who pays")));
        yield return ("file", C(SchemaColumnTypes.File));
        yield return ("file maxSizeInKB", C(SchemaColumnTypes.File, c => c.MaxSizeInKB = 65536));
        yield return ("image", C(SchemaColumnTypes.Image));
        yield return ("image maxSizeInKB", C(SchemaColumnTypes.Image, c => c.MaxSizeInKB = 2048));
        yield return ("image canStoreFullImage", C(SchemaColumnTypes.Image, c => c.CanStoreFullImage = true));
        yield return ("image canStoreFullImage false", C(SchemaColumnTypes.Image, c => c.CanStoreFullImage = false));
        yield return ("image primary", C(SchemaColumnTypes.Image, c => c.Primary = true));
        yield return ("image every parameter", C(SchemaColumnTypes.Image, c => (c.MaxSizeInKB, c.CanStoreFullImage, c.Primary, c.Label) = (30720, true, true, "Logo")));
    }

    /// <summary>The primary names of the corpus, by title.</summary>
    private static IEnumerable<(string Title, SchemaPrimaryName PrimaryName)> PrimaryNameCases()
    {
        yield return ("bare", new SchemaPrimaryName { Name = "st_name" });
        yield return ("schemaName", new SchemaPrimaryName { Name = "st_name", SchemaName = "st_Name" });
        yield return ("label description maxLength", new SchemaPrimaryName { Name = "st_name", Label = "Name", Description = "The name", MaxLength = 200 });
        yield return ("autoNumberFormat", new SchemaPrimaryName { Name = "st_number", Label = "Number", MaxLength = 20, AutoNumberFormat = "ORD-{SEQNUM:5}" });
        yield return ("activity subject", new SchemaPrimaryName { Name = "subject", Label = "Subject" });
    }

    /// <summary>The tables of the corpus, by title: every shape <see cref="SchemaWebApiBodies.Entity"/> and the primary column read.</summary>
    private static IEnumerable<(string Title, SchemaTable Table)> TableCases()
    {
        static SchemaTable T(Action<SchemaTable>? more = null)
        {
            var t = new SchemaTable { Name = "st_thing", Label = "Thing", PrimaryName = new SchemaPrimaryName { Name = "st_name", Label = "Name" } };
            more?.Invoke(t);
            return t;
        }
        yield return ("bare", T());
        yield return ("schemaName", T(t => t.SchemaName = "st_Thing"));
        yield return ("organization", T(t => t.Ownership = SchemaOwnership.Organization));
        yield return ("elastic", T(t => (t.TableType, t.Ownership) = (ElasticTables.TableTypeElastic, SchemaOwnership.Organization)));
        yield return ("elastic lowercase", T(t => t.TableType = "elastic"));
        yield return ("standard", T(t => t.TableType = ElasticTables.TableTypeStandard));
        yield return ("plural description", T(t => (t.PluralLabel, t.Description) = ("Things", "A thing")));
        yield return ("activity", T(t => (t.IsActivity, t.PrimaryName) = (true, new SchemaPrimaryName { Name = "subject", Label = "Subject" })));
        yield return ("activity without queues", T(t => (t.IsActivity, t.IsValidForQueue, t.PrimaryName) = (true, false, new SchemaPrimaryName { Name = "subject" })));
        yield return ("notes", T(t => t.HasNotes = true));
        yield return ("notes false", T(t => t.HasNotes = false));
        yield return ("activities", T(t => t.HasActivities = true));
        yield return ("queues", T(t => t.IsValidForQueue = true));
        yield return ("every flag", T(t => (t.HasNotes, t.HasActivities, t.IsValidForQueue) = (true, true, true)));
        yield return ("primary schemaName", T(t => t.PrimaryName = new SchemaPrimaryName { Name = "st_name", SchemaName = "st_TheName" }));
        yield return ("primary every parameter", T(t => t.PrimaryName = new SchemaPrimaryName
        {
            Name = "st_number", SchemaName = "st_Number", Label = "Number", Description = "The number", MaxLength = 30, AutoNumberFormat = "N-{SEQNUM:6}",
        }));
    }

    /// <summary>Columns that are not valid, one for each text of <see cref="SchemaColumnTypes.Validate"/>.</summary>
    private static IEnumerable<(string Title, SchemaColumn Column)> InvalidColumns()
    {
        static SchemaColumn C(string type, Action<SchemaColumn> more)
        {
            var c = new SchemaColumn { Name = "st_bad", Type = type };
            more(c);
            return c;
        }
        const string Xaml = "<Activity />";
        yield return ("unknown type", new SchemaColumn { Name = "st_bad", Type = "double" });
        yield return ("uppercase type", new SchemaColumn { Name = "st_bad", Type = "String" });
        yield return ("calculated memo", C(SchemaColumnTypes.Memo, c => c.Calculated = Xaml));
        yield return ("calculated empty", C(SchemaColumnTypes.String, c => c.Calculated = " "));
        yield return ("calculated autoNumberFormat", C(SchemaColumnTypes.String, c => (c.Calculated, c.AutoNumberFormat) = (Xaml, "A-{SEQNUM:3}")));
        yield return ("formula and calculated", C(SchemaColumnTypes.String, c => (c.Calculated, c.Formula) = (Xaml, "1")));
        yield return ("formula and rollup", C(SchemaColumnTypes.Int, c => (c.Rollup, c.Formula) = (Xaml, "1")));
        yield return ("formula money", C(SchemaColumnTypes.Money, c => c.Formula = "1"));
        yield return ("formula empty", C(SchemaColumnTypes.String, c => c.Formula = ""));
        yield return ("formula autoNumberFormat", C(SchemaColumnTypes.String, c => (c.Formula, c.AutoNumberFormat) = ("1", "A-{SEQNUM:3}")));
        yield return ("rollup and calculated", C(SchemaColumnTypes.Int, c => (c.Calculated, c.Rollup) = (Xaml, Xaml)));
        yield return ("rollup string", C(SchemaColumnTypes.String, c => c.Rollup = Xaml));
        yield return ("rollup empty", C(SchemaColumnTypes.Int, c => c.Rollup = "  "));
        yield return ("maxLength int", C(SchemaColumnTypes.Int, c => c.MaxLength = 10));
        yield return ("maxLength zero", C(SchemaColumnTypes.String, c => c.MaxLength = 0));
        yield return ("maxLength negative", C(SchemaColumnTypes.Memo, c => c.MaxLength = -1));
        yield return ("autoNumberFormat memo", C(SchemaColumnTypes.Memo, c => c.AutoNumberFormat = "A-{SEQNUM:3}"));
        yield return ("precision int", C(SchemaColumnTypes.Int, c => c.Precision = 2));
        yield return ("choice string", C(SchemaColumnTypes.String, c => c.Choice = "st_level"));
        yield return ("options string", C(SchemaColumnTypes.String, c => c.Options = [new() { Value = 1, Label = "A" }]));
        yield return ("choice neither", C(SchemaColumnTypes.Choice, _ => { }));
        yield return ("choices both", C(SchemaColumnTypes.Choices, c => { c.Choice = "st_level"; c.Options = [new() { Value = 1, Label = "A" }]; }));
        yield return ("duplicate option", C(SchemaColumnTypes.Choice, c => c.Options = [new() { Value = 1, Label = "A" }, new() { Value = 2, Label = "B" }, new() { Value = 1, Label = "C" }]));
        yield return ("target customer", C(SchemaColumnTypes.Customer, c => c.Target = "account"));
        yield return ("target string", C(SchemaColumnTypes.String, c => c.Target = "account"));
        yield return ("lookup without target", C(SchemaColumnTypes.Lookup, _ => { }));
        yield return ("lookup empty target", C(SchemaColumnTypes.Lookup, c => c.Target = ""));
        yield return ("maxSizeInKB string", C(SchemaColumnTypes.String, c => c.MaxSizeInKB = 10));
        yield return ("maxSizeInKB file zero", C(SchemaColumnTypes.File, c => c.MaxSizeInKB = 0));
        yield return ("maxSizeInKB file too large", C(SchemaColumnTypes.File, c => c.MaxSizeInKB = FileColumns.MaxFileSizeInKB + 1));
        yield return ("maxSizeInKB image too large", C(SchemaColumnTypes.Image, c => c.MaxSizeInKB = FileColumns.MaxImageSizeInKB + 1));
        yield return ("canStoreFullImage file", C(SchemaColumnTypes.File, c => c.CanStoreFullImage = true));
        yield return ("primary file", C(SchemaColumnTypes.File, c => c.Primary = true));
        yield return ("primary false", C(SchemaColumnTypes.Image, c => c.Primary = false));
    }

    /// <summary>
    /// (S.2h3a, Decision 12(a)) <c>column-types.txt</c>: the definition of every column of <see cref="ColumnCases"/>, of every primary
    /// name of <see cref="PrimaryNameCases"/> and of the primary column of every table of <see cref="TableCases"/>; the text
    /// <see cref="SchemaColumnTypes.Validate"/> gives for every column of <see cref="InvalidColumns"/> and what the definition member
    /// throws for it; then, for every column of every table an organization publishes after the apply of the corpus (its seeded tables
    /// and the corpus's), the type name, the column it reads back as and whether it is generated.
    /// </summary>
    [Fact]
    public async Task Column_types_are_todays()
    {
        var text = new StringBuilder();
        foreach (var (title, column) in ColumnCases())
            text.Append("=== column ").Append(title).Append(" ===\n").Append(Defined(ColumnMember, column)).Append('\n');
        foreach (var (title, primaryName) in PrimaryNameCases())
            text.Append("=== primary name ").Append(title).Append(" ===\n").Append(Defined(PrimaryNameMember, primaryName)).Append('\n');
        foreach (var (title, table) in TableCases())
            text.Append("=== primary column of table ").Append(title).Append(" ===\n").Append(Defined(PrimaryColumnMember, table)).Append('\n');
        foreach (var (title, column) in InvalidColumns())
        {
            text.Append("=== invalid ").Append(title).Append(" ===\n");
            text.Append("validate: ").Append(SchemaColumnTypes.Validate(column) ?? "null").Append('\n');
            text.Append("definition: ").Append(Defined(ColumnMember, column)).Append('\n');
        }
        text.Append("validate of every valid column:");
        foreach (var (title, column) in ColumnCases())
            if (SchemaColumnTypes.Validate(column) is { } problem) text.Append("\n  ").Append(title).Append(": ").Append(problem);
        text.Append('\n');

        await using var org = await TwinOrg.StartAsync(fx, Su);
        await org.ApplyCorpusAsync(Su);
        var state = org.Published();
        text.Append("=== published columns ===\n");
        foreach (var table in state.Tables.OrderBy(t => t.LogicalName, StringComparer.Ordinal))
        {
            text.Append("table ").Append(table.LogicalName).Append('\n');
            var columns = table.Attributes ?? [];
            foreach (var index in Enumerable.Range(0, columns.Count).OrderBy(i => columns[i].LogicalName, StringComparer.Ordinal))
            {
                var column = columns[index];
                text.Append("  ").Append(column.LogicalName).Append(" (").Append(column.GetType().Name).Append(")")
                    .Append(" type ").Append(Read(TypeNameMember, state, table, index) is string type ? type : "null")
                    .Append(" generated ").Append(Scalar(Read(IsGeneratedMember, state, table, index)))
                    .Append(" column ").Append(ColumnText((SchemaColumn?)Read(ToColumnMember, state, table, index))).Append('\n');
            }
        }
        AssertTwin("column-types.txt", org.Normalize(text.ToString()));
    }

    // ---- the definition members -----------------------------------------------------------------------------------------------------

    /// <summary>The definition of a column: the model member (<c>ToDefinition(SchemaColumn)</c>), else today's SDK member.</summary>
    private static MethodInfo ColumnMember => DefinitionMember(["ToDefinition"], ["ToAttribute"], typeof(SchemaColumn));

    /// <summary>The definition of a primary name: <c>ToDefinition(SchemaPrimaryName)</c>, else today's SDK member.</summary>
    private static MethodInfo PrimaryNameMember => DefinitionMember(["ToDefinition"], ["ToAttribute"], typeof(SchemaPrimaryName));

    /// <summary>The primary column of a table: <c>ToPrimaryDefinition(SchemaTable)</c>, else today's SDK member.</summary>
    private static MethodInfo PrimaryColumnMember => DefinitionMember(["ToPrimaryDefinition"], ["ToPrimaryAttribute"], typeof(SchemaTable));

    private static MethodInfo DefinitionMember(string[] model, string[] sdk, Type parameter)
    {
        var members = typeof(SchemaColumnTypes).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetParameters() is [var p] && p.ParameterType == parameter).ToList();
        return members.FirstOrDefault(m => model.Contains(m.Name) && IsModel(m.ReturnType))
               ?? members.Single(m => sdk.Contains(m.Name));
    }

    /// <summary>The definition <paramref name="member"/> gives for <paramref name="argument"/>, as its model JSON with its model CLR type, or what it throws.</summary>
    private static string Defined(MethodInfo member, object argument)
    {
        object? definition;
        try
        {
            definition = Call(member, argument);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "throws " + ex.GetType().Name + ": " + ex.Message;
        }
        // Outside the catch: the bridge lookup of ModelTwin fails the test as a reflection error, never as a pinned text.
        return Value(ModelTwin(definition));
    }

    // ---- the read members --------------------------------------------------------------------------------------------------------------

    private static MethodInfo TypeNameMember => ReadMember("TypeNameOf", 1);

    private static MethodInfo ToColumnMember => ReadMember("ToColumn", 1);

    private static MethodInfo IsGeneratedMember => ReadMember("IsGenerated", 2);

    /// <summary>The public member <paramref name="name"/> of <see cref="SchemaColumnTypes"/>: the one taking model types when there is one.</summary>
    private static MethodInfo ReadMember(string name, int arity)
    {
        var members = typeof(SchemaColumnTypes).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == name && m.GetParameters().Length == arity).ToList();
        return members.FirstOrDefault(m => m.GetParameters().All(p => IsModel(p.ParameterType))) ?? members.Single();
    }

    /// <summary>A read member on the column <paramref name="index"/> of <paramref name="table"/>: the table and the column of the kind each parameter takes.</summary>
    private static object? Read(MethodInfo member, OrgState state, Defs.TableDefinition table, int index)
    {
        var arguments = member.GetParameters().Select(p => p.ParameterType).Select(type =>
            typeof(Defs.TableDefinition).IsAssignableTo(type) ? table
            : typeof(Defs.ColumnDefinition).IsAssignableTo(type) ? table.Attributes![index]
            : type.IsInstanceOfType(state.SdkTable(table)) ? state.SdkTable(table)
            : (object)state.SdkColumn(table, index)).ToArray();
        return Call(member, arguments);
    }

    // ==== Web_api_bodies_are_todays =================================================================================================

    /// <summary>
    /// (S.2h3a, Decision 12(b)) <c>bodies.txt</c>: the JSON text of every member of <see cref="SchemaWebApiBodies"/>: the table of
    /// every shape of <see cref="TableCases"/>, the column of every case of <see cref="ColumnCases"/> (a lookup, a customer and an invalid
    /// column included), a lookup, a customer, a many-to-many relationship, a global choice and the primary image; every exception text.
    /// </summary>
    [Fact]
    public void Web_api_bodies_are_todays()
    {
        var text = new StringBuilder();
        void Body(string title, Func<JsonObject> body)
        {
            text.Append("=== ").Append(title).Append(" ===\n");
            try
            {
                text.Append(body().ToJsonString()).Append('\n');
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                text.Append("throws ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
            }
        }
        foreach (var (title, table) in TableCases()) Body("entity " + title, () => SchemaWebApiBodies.Entity(table));
        Body("entity with every column type", () =>
        {
            var table = TableCases().First().Table;
            table.Columns.AddRange(ColumnCases().Select(c => c.Column));
            return SchemaWebApiBodies.Entity(table);
        });
        foreach (var (title, column) in ColumnCases()) Body("attribute " + title, () => SchemaWebApiBodies.Attribute(column));
        foreach (var (title, column) in InvalidColumns().Take(3)) Body("attribute invalid " + title, () => SchemaWebApiBodies.Attribute(column));
        Body("primary image", () => SchemaWebApiBodies.PrimaryImage("st_logo"));

        var lookup = ColumnCases().Single(c => c.Title == "lookup").Column;
        var customer = ColumnCases().Single(c => c.Title == "customer").Column;
        Body("lookup", () => SchemaWebApiBodies.Lookup(lookup, "st_thing", "st_thing_st_c_account", "accountid"));
        Body("lookup bare", () => SchemaWebApiBodies.Lookup(new SchemaColumn { Name = "st_parentid", Type = SchemaColumnTypes.Lookup, Target = "st_thing" },
            "st_thing", "st_thing_st_parentid_st_thing", "st_thingid"));
        Body("lookup of a string", () => SchemaWebApiBodies.Lookup(ColumnCases().First().Column, "st_thing", "st_r", "accountid"));
        Body("lookup of a customer", () => SchemaWebApiBodies.Lookup(customer, "st_thing", "st_r", "accountid"));
        Body("lookup invalid", () => SchemaWebApiBodies.Lookup(new SchemaColumn { Name = "st_c", Type = SchemaColumnTypes.Lookup }, "st_thing", "st_r", "accountid"));
        text.Append("=== customer relationship name ===\n").Append(SchemaWebApiBodies.CustomerRelationshipName("st_thing", "st_c", "account")).Append('\n');
        Body("customer", () => SchemaWebApiBodies.Customer(customer, "st_thing"));
        Body("customer bare", () => SchemaWebApiBodies.Customer(new SchemaColumn { Name = "st_customerid", Type = SchemaColumnTypes.Customer }, "st_thing"));
        Body("customer of a lookup", () => SchemaWebApiBodies.Customer(lookup, "st_thing"));
        Body("customer invalid", () => SchemaWebApiBodies.Customer(new SchemaColumn { Name = "st_c", Type = SchemaColumnTypes.Customer, Target = "account" }, "st_thing"));
        Body("many-to-many", () => SchemaWebApiBodies.ManyToMany("st_thing_st_tag", "st_thing", "st_tag"));
        Body("choice", () => SchemaWebApiBodies.Choice("st_level", "Level", [new() { Value = 100000001, Label = "High" }, new() { Value = 100000000, Label = "Low" }]));
        Body("choice without options", () => SchemaWebApiBodies.Choice("st_empty", "Empty", []));
        AssertTwin("bodies.txt", Normalized(text.ToString()));
    }

    // ==== Plans_are_todays ==========================================================================================================

    /// <summary>A plan of the corpus: the document, the organization state it is planned against, its title.</summary>
    private sealed record PlanCase(string Title, SchemaDocument Document, string State);

    /// <summary>
    /// The corpus of <c>plans.txt</c>: the corpus documents against an empty organization and against the organization after their apply
    /// (<c>published</c>); one document per update and per rejection kind of <see cref="SchemaDiff"/>; extras of every kind; with and
    /// without a solution name; and synthetic states for what the server cannot create.
    /// </summary>
    private static IEnumerable<PlanCase> PlanCases()
    {
        const string P = St + "_project", T = St + "_tag", S = St + "_sms", E = St + "_sensor";
        string N(string name) => St + "_" + name;
        // New organizations, the documents as they are.
        yield return new("everything against an empty organization", Everything(St), "empty");
        yield return new("everything without a solution against an empty organization", Everything(St, solution: false), "empty");
        yield return new("sample against an empty organization", SchemaYaml.Read(On(SampleYaml, St)), "empty");
        yield return new("activity sample against an empty organization", SchemaYaml.Read(On(ActivityYaml, St)), "empty");
        yield return new("everything again", Everything(St), "published");
        yield return new("everything again without a solution", Everything(St, solution: false), "published");
        yield return new("sample against the published organization", SchemaYaml.Read(On(SampleYaml, St)), "published");

        // Updates.
        yield return new("labels and descriptions", Everything(St, d =>
        {
            Table(d, P).Label = "Project 2";
            Table(d, P).PluralLabel = "Projects 2";
            Table(d, P).Description = "A project 2";
            Table(d, T).Description = "A tag";
            Table(d, P).PrimaryName.Label = "Name 2";
            Table(d, P).PrimaryName.Description = "The name 2";
            Column(d, P, N("text")).Label = "Text 2";
            Column(d, P, N("text")).Description = "A text 2";
            Column(d, P, N("plain")).Label = "Plain";
            Column(d, P, N("customerid")).Label = "Customer 2";
            Column(d, P, N("parent")).Description = "The parent";
            Column(d, P, N("total")).Label = "Total 2";
            d.Choices[0].Label = "Level 2";
            d.Choices[0].Description = "The level 2";
        }), "published");
        yield return new("larger MaxLength", Everything(St, d =>
        {
            Column(d, P, N("text")).MaxLength = 60;
            Column(d, P, N("plain")).MaxLength = 150;
            Column(d, P, N("memo")).MaxLength = 4000;
            Column(d, P, N("memo2")).MaxLength = 3000;
            Table(d, P).PrimaryName.MaxLength = 300;
        }), "published");
        yield return new("same MaxLength stated", Everything(St, d => Column(d, P, N("plain")).MaxLength = 100), "published");
        yield return new("new autonumber formats", Everything(St, d =>
        {
            Column(d, P, N("code")).AutoNumberFormat = "P-{SEQNUM:5}";
            Column(d, P, N("plain")).AutoNumberFormat = "N-{SEQNUM:3}";
            Table(d, T).PrimaryName.AutoNumberFormat = "T-{SEQNUM:4}";
        }), "published");
        yield return new("one-way flags switched on", Everything(St, d =>
        {
            Table(d, P).HasActivities = true;
            Table(d, P).IsValidForQueue = true;
            Table(d, T).HasNotes = true;
        }), "published");
        yield return new("options relabelled and added", Everything(St, d =>
        {
            d.Choices[0].Options = [new() { Value = 100000000, Label = "Lower" }, new() { Value = 100000001, Label = "High" }, new() { Value = 100000002, Label = "Top" }];
            Column(d, P, N("own")).Options = [new() { Value = 2, Label = "Bee" }, new() { Value = 1, Label = "A" }, new() { Value = 3, Label = "C" }];
            Column(d, P, N("many")).Options = [new() { Value = 1, Label = "Ex" }, new() { Value = 2, Label = "Y" }, new() { Value = 3, Label = "Z" }];
            Column(d, T, N("status")).Options = [new() { Value = 1, Label = "Open" }, new() { Value = 2, Label = "Closed" }];
        }), "published");
        yield return new("changed formulas", Everything(St, d =>
        {
            Column(d, P, N("total")).Calculated = TotalXaml(St).Replace(N("count"), N("ratio"), StringComparison.Ordinal);
            Column(d, P, N("fxlabel")).Formula = "=Lower(st_text)";
            Column(d, P, N("fxbig")).Formula = "st_count > 10";
        }), "published");
        yield return new("formula with a leading = unchanged", Everything(St, d => Column(d, P, N("fxbig")).Formula = "=st_count > 10"), "published");
        yield return new("file and image settings", Everything(St, d =>
        {
            Column(d, P, N("contract")).MaxSizeInKB = 1024;
            Column(d, P, N("doc")).MaxSizeInKB = 32768;
            Column(d, P, N("photo")).MaxSizeInKB = 4096;
            Column(d, P, N("photo")).CanStoreFullImage = true;
            Column(d, P, N("photo")).Primary = true;
            Column(d, P, N("logo")).Primary = null;
        }), "published");
        yield return new("file and image defaults stated", Everything(St, d =>
        {
            Column(d, P, N("doc")).MaxSizeInKB = FileColumns.DefaultFileMaxSizeInKB;
            Column(d, P, N("photo")).MaxSizeInKB = FileColumns.DefaultImageMaxSizeInKB;
            Column(d, P, N("photo")).CanStoreFullImage = false;
        }), "published");
        yield return new("new components in the published organization", Everything(St, d =>
        {
            d.Choices.Add(new SchemaChoice { Name = N("size"), Label = "Size", Options = [new() { Value = 100000000, Label = "Small" }] });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("extra"), Type = SchemaColumnTypes.Int, Label = "Extra" });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("size"), Type = SchemaColumnTypes.Choice, Choice = N("size") });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("tagid"), Type = SchemaColumnTypes.Lookup, Target = T });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("payer"), Type = SchemaColumnTypes.Customer });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("cover"), Type = SchemaColumnTypes.Image, Primary = true, Label = "Cover" });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("fxnew"), Type = SchemaColumnTypes.Int, Formula = "=st_count * 2" });
            Table(d, T).ManyToMany.Add(new SchemaManyToMany { Name = N("tag_st_sms"), With = S });
            d.Tables.Add(new SchemaTable
            {
                Name = N("extra"), Label = "Extra", PrimaryName = new SchemaPrimaryName { Name = N("name") },
                Columns = [new SchemaColumn { Name = N("projectid"), Type = SchemaColumnTypes.Lookup, Target = P }],
            });
        }), "published");

        // Extras of every kind.
        yield return new("extras of every kind", Everything(St, d =>
        {
            d.Choices.Clear();
            d.Tables.Remove(Table(d, E));
            Table(d, P).ManyToMany.Clear();
            Table(d, P).Columns.RemoveAll(c => c.Name == N("memo2") || c.Name == N("parent") || c.Name == N("shared") || c.Name == N("sharedmany"));
            Column(d, P, N("own")).Options = [new() { Value = 1, Label = "A" }];
            Column(d, P, N("many")).Options = [new() { Value = 2, Label = "Y" }];
        }), "published");
        yield return new("extras of other publishers are not listed", SchemaYaml.Read("publisher: sv\ntables: []\n"), "published");

        // Rejections.
        yield return new("type change of every column", Everything(St, d =>
        {
            foreach (var table in d.Tables)
                foreach (var c in table.Columns)
                {
                    var type = c.Type == SchemaColumnTypes.String ? SchemaColumnTypes.Int : SchemaColumnTypes.String;
                    (c.Type, c.MaxLength, c.AutoNumberFormat, c.Precision, c.Choice, c.Options, c.Target, c.MaxSizeInKB, c.CanStoreFullImage, c.Primary)
                        = (type, null, null, null, null, null, null, null, null, null);
                    (c.Calculated, c.Rollup, c.Formula) = (null, null, null);
                }
        }), "published");
        yield return new("a lookup becomes a customer and a customer a lookup", Everything(St, d =>
        {
            Column(d, P, N("parent")).Type = SchemaColumnTypes.Customer;
            Column(d, P, N("parent")).Target = null;
            Column(d, P, N("customerid")).Type = SchemaColumnTypes.Lookup;
            Column(d, P, N("customerid")).Target = "account";
        }), "published");
        yield return new("smaller MaxLength", Everything(St, d =>
        {
            Column(d, P, N("text")).MaxLength = 10;
            Column(d, P, N("plain")).MaxLength = 50;
            Column(d, P, N("memo")).MaxLength = 100;
            Table(d, P).PrimaryName.MaxLength = 150;
        }), "published");
        yield return new("another precision", Everything(St, d =>
        {
            Column(d, P, N("ratio")).Precision = 4;
            Column(d, P, N("ratio2")).Precision = 5;
            Column(d, T, N("amount")).Precision = 2;
        }), "published");
        yield return new("another lookup target", Everything(St, d => Column(d, P, N("parent")).Target = T), "published");
        yield return new("another ownership", Everything(St, d =>
        {
            Table(d, P).Ownership = SchemaOwnership.Organization;
            Table(d, T).Ownership = SchemaOwnership.User;
        }), "published");
        yield return new("another table type", Everything(St, d =>
        {
            Table(d, P).TableType = ElasticTables.TableTypeElastic;
            Table(d, E).TableType = ElasticTables.TableTypeStandard;
        }), "published");
        yield return new("another schema name", Everything(St, d =>
        {
            Table(d, P).SchemaName = "st_PROJECT";
            Table(d, T).SchemaName = "st_tag";
            Column(d, P, N("text")).SchemaName = "st_TEXT";
            Column(d, P, N("plain")).SchemaName = "st_plain";
            Column(d, P, N("count")).SchemaName = "st_Count";
            Table(d, P).PrimaryName.SchemaName = "st_NAME";
        }), "published");
        yield return new("another primary name", Everything(St, d =>
        {
            Table(d, P).PrimaryName.Name = N("title");
            Table(d, S).PrimaryName = new SchemaPrimaryName { Name = N("subject"), Label = "Subject" };
        }), "published");
        yield return new("a choice bound otherwise", Everything(St, d =>
        {
            Column(d, P, N("shared")).Choice = null;
            Column(d, P, N("shared")).Options = [new() { Value = 100000000, Label = "Low" }];
            Column(d, P, N("own")).Options = null;
            Column(d, P, N("own")).Choice = N("level");
            Column(d, P, N("sharedmany")).Choice = N("other");
            d.Choices.Add(new SchemaChoice { Name = N("other"), Options = [new() { Value = 100000000, Label = "One" }] });
            Column(d, P, N("many")).Options = null;
            Column(d, P, N("many")).Choice = "ST_LEVEL";
        }), "published");
        yield return new("a global choice bound with another case", Everything(St, d => Column(d, P, N("shared")).Choice = "ST_Level"), "published");
        yield return new("a computed kind change", Everything(St, d =>
        {
            Column(d, P, N("total")).Calculated = null;
            Column(d, P, N("amount")).Formula = "1";
            Column(d, P, N("tagtotal")).Rollup = null;
            Column(d, P, N("tagtotal")).Calculated = "<Activity />";
            Column(d, P, N("fxlabel")).Formula = null;
            Column(d, P, N("count")).Rollup = "<Activity />";
        }), "published");
        yield return new("relationship names over 100 characters", Everything(St, d =>
        {
            var name = N(new string('l', 90));
            Table(d, P).Columns.Add(new SchemaColumn { Name = name, Type = SchemaColumnTypes.Lookup, Target = T });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N(new string('c', 85)), Type = SchemaColumnTypes.Customer });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N(new string('k', 82)), Type = SchemaColumnTypes.Customer });
        }), "published");
        yield return new("unknown targets and choices", Everything(St, d =>
        {
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("nowhereid"), Type = SchemaColumnTypes.Lookup, Target = N("nowhere") });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("missing"), Type = SchemaColumnTypes.Choice, Choice = N("missing") });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("missings"), Type = SchemaColumnTypes.Choices, Choice = N("missing") });
            Table(d, P).ManyToMany.Add(new SchemaManyToMany { Name = N("project_st_nowhere"), With = N("nowhere") });
        }), "published");
        yield return new("flags turned off and isActivity changed", Everything(St, d =>
        {
            Table(d, P).HasNotes = false;
            Table(d, T).HasActivities = false;
            Table(d, T).IsValidForQueue = false;
            Table(d, S).IsActivity = false;
            Table(d, S).PrimaryName = new SchemaPrimaryName { Name = "subject", Label = "Subject" };
            Table(d, E).IsActivity = true;
        }), "published");
        yield return new("an intersect table and many-to-many relationships", Everything(St, d =>
        {
            d.Tables.Add(new SchemaTable { Name = N("project_st_tag"), Label = "Intersect", PrimaryName = new SchemaPrimaryName { Name = N("name") } });
            Table(d, T).ManyToMany.Add(new SchemaManyToMany { Name = "ST_PROJECT_ST_TAG", With = P });
            Table(d, S).ManyToMany.Add(new SchemaManyToMany { Name = N("sensor"), With = P });
            Table(d, S).ManyToMany.Add(new SchemaManyToMany { Name = N("project_st_tag"), With = T });
        }), "published");
        yield return new("a boolean option set as a choice", Everything(St, d =>
        {
            d.Choices.Add(new SchemaChoice { Name = N("flagset"), Label = "Flags", Options = [new() { Value = 1, Label = "Yes" }] });
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("flagged"), Type = SchemaColumnTypes.Choice, Choice = N("flagset") });
        }), "boolean option set");
        yield return new("a boolean option set used by a column", Everything(St, d =>
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("flagged"), Type = SchemaColumnTypes.Choice, Choice = N("flagset") })), "boolean option set");
        yield return new("columns of other types", Everything(St, d =>
        {
            foreach (var name in new[] { "double", "big", "regarding", "untargeted", "typeless", "codeless", "untyped", "bare" })
                Table(d, P).Columns.Add(new SchemaColumn { Name = N(name), Type = SchemaColumnTypes.String });
        }), "columns of other types");
        yield return new("a lookup without targets", Everything(St, d =>
            Table(d, P).Columns.Add(new SchemaColumn { Name = N("untargeted"), Type = SchemaColumnTypes.Lookup, Target = T })), "columns of other types");
        yield return new("a table owned by a team", Everything(St), "team ownership");
        yield return new("a table the organization lists as an intersect table", Everything(St), "intersect table");
        yield return new("a many-to-many relationship named like an intersect table the organization lists elsewhere", Everything(St, d =>
        {
            d.Tables.Remove(Table(d, T));
            Table(d, S).ManyToMany.Add(new SchemaManyToMany { Name = T, With = P });
        }), "intersect table");
    }

    /// <summary>
    /// (S.2h3a, Decision 12(c)) <c>plans.txt</c>: for every case of <see cref="PlanCases"/>, every change as a model request (its line of
    /// the schema apply, its name, its parameters in order with their values), the extras and the rejections in full.
    /// </summary>
    [Fact]
    public async Task Plans_are_todays()
    {
        await using var org = await TwinOrg.StartAsync(fx, St);
        await org.ApplyCorpusAsync(St);
        var states = org.States();
        var text = new StringBuilder();
        foreach (var plan in PlanCases())
        {
            text.Append("=== ").Append(plan.Title).Append(" (").Append(plan.State).Append(") ===\n");
            text.Append(Planned(plan.Document, states[plan.State]));
        }
        AssertTwin("plans.txt", org.Normalize(text.ToString()));
    }

    /// <summary>The plan of <paramref name="document"/> against <paramref name="state"/>, or what the diff throws.</summary>
    private static string Planned(SchemaDocument document, OrgState state)
    {
        var text = new StringBuilder();
        object plan;
        try
        {
            plan = Call(DiffMember, OrgArguments(DiffMember, 1, state).Prepend(document).ToArray())!;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "throws " + ex.GetType().Name + ": " + ex.Message + "\n";
        }
        var changes = ((System.Collections.IEnumerable)plan.GetType().GetProperty("Changes")!.GetValue(plan)!).Cast<object>().ToList();
        text.Append("changes:").Append(changes.Count == 0 ? " none" : "").Append('\n');
        foreach (var change in changes)
        {
            text.Append("  - ").Append(Described(change)).Append('\n');
            var request = ModelRequest(change);
            text.Append("    ").Append(request.Name).Append('\n');
            foreach (var (key, value) in request.Parameters) text.Append("      ").Append(key).Append(": ").Append(Value(value)).Append('\n');
        }
        Lines(text, "extras:", ((IEnumerable<string>)plan.GetType().GetProperty("Extras")!.GetValue(plan)!).ToList());
        Lines(text, "rejections:", ((IEnumerable<string>)plan.GetType().GetProperty("Rejections")!.GetValue(plan)!).ToList());
        return text.ToString();
    }

    private static void Lines(StringBuilder text, string title, IReadOnlyList<string> lines)
    {
        text.Append(title).Append(lines.Count == 0 ? " none" : "").Append('\n');
        foreach (var line in lines) text.Append("  ").Append(line).Append('\n');
    }

    private static MethodInfo DiffMember => typeof(SchemaDiff).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "Compute");

    private static MethodInfo ExportMember => typeof(SchemaExporter).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "Export");

    /// <summary>The tables and the global choices of <paramref name="state"/> for the parameters <paramref name="first"/> and the next of <paramref name="member"/>, each of the kind it takes.</summary>
    private static object[] OrgArguments(MethodInfo member, int first, OrgState state)
    {
        var parameters = member.GetParameters();
        var tables = IsModel(parameters[first].ParameterType.GetGenericArguments()[0]) ? (object)state.Tables : state.SdkTables;
        var choices = IsModel(parameters[first + 1].ParameterType.GetGenericArguments()[0]) ? (object)state.ChoiceSets : state.SdkChoiceSets;
        return [tables, choices];
    }

    /// <summary>A change of a plan as the model request: as it is, or today's <c>MetadataOperations.ModelRequestOf</c> of an SDK request.</summary>
    private static Request ModelRequest(object change) => change as Request
        ?? (Request)Call(typeof(MetadataOperationsSdk).GetMethods(BindingFlags.NonPublic | BindingFlags.Static).Single(m => m.Name == "ModelRequestOf"), change)!;

    /// <summary>The line of the schema apply for a change (<c>SchemaApplier.Describe</c>).</summary>
    private static string Described(object change)
    {
        // The lookup stays outside the catch: a member the reflection cannot find fails the test as a reflection error.
        var describe = typeof(SchemaApplier).GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "Describe" && m.GetParameters().Length == 1);
        try
        {
            return (string)Call(describe, change)!;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "throws " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    // ==== Exports_are_todays ========================================================================================================

    /// <summary>
    /// (S.2h3a, Decision 12(d)) <c>exports.txt</c>: the YAML <see cref="SchemaExporter"/> writes for the published organization with
    /// each prefix (with and without its <c>_</c>, and another publisher's), and for every synthetic state of the plans, or the text of
    /// its refusal.
    /// </summary>
    [Fact]
    public async Task Exports_are_todays()
    {
        await using var org = await TwinOrg.StartAsync(fx, St);
        await org.ApplyCorpusAsync(St);
        var states = org.States();
        var text = new StringBuilder();
        foreach (var (state, prefix) in new[]
                 {
                     ("empty", St), ("published", St), ("published", St + "_"), ("published", Sv), ("published", "none"),
                     ("boolean option set", St), ("columns of other types", St), ("team ownership", St), ("intersect table", St),
                     ("a double column", St), ("a big integer column", St), ("a polymorphic lookup", St), ("a lookup without targets", St),
                     ("a column without a type name", St), ("a column without a type", St), ("a column of the base type with a type code", St), ("a column of the base type", St), ("no string primary name", St),
                     ("no primary name column", St), ("a table without a label", St), ("a boolean option set of another prefix", St),
                 })
        {
            text.Append("=== export of ").Append(state).Append(" with prefix ").Append(prefix).Append(" ===\n");
            try
            {
                var document = (SchemaDocument)Call(ExportMember, [.. OrgArguments(ExportMember, 0, states[state]), prefix])!;
                text.Append(SchemaYaml.Write(document));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                text.Append("throws ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
            }
        }
        AssertTwin("exports.txt", org.Normalize(text.ToString()));
    }

    // ==== Apply_is_todays ===========================================================================================================

    /// <summary>
    /// (S.2h3a, Decision 12(e)) <c>apply.txt</c>: through the Admin API, on an organization of its own: the export of the new
    /// organization; the corpus documents, each as a dry run, an apply and the same apply again, each answer in full, and after each apply
    /// what it created (tables, columns, relationships and choices as their model JSON, the components of the named solution) and the
    /// export; a document whose second change the core refuses, in both modes, with the proof that nothing of the run stays; the publisher
    /// prefix refusal, a YAML error and an export without a publisher.
    /// </summary>
    [Fact]
    public async Task Apply_is_todays()
    {
        await using var org = await TwinOrg.StartAsync(fx, Su);
        var text = new StringBuilder();
        await org.ExportAsync(text, Su);
        foreach (var (title, yaml) in new[]
                 {
                     ("everything", SchemaYaml.Write(Everything(Su))),
                     ("updates", SchemaYaml.Write(Everything(Su, d =>
                     {
                         Table(d, "su_project").Label = "Project 2";
                         Column(d, "su_project", "su_text").MaxLength = 60;
                         Column(d, "su_project", "su_code").AutoNumberFormat = "P-{SEQNUM:5}";
                         Table(d, "su_project").HasActivities = true;
                         d.Choices[0].Options = [new() { Value = 100000000, Label = "Lower" }, new() { Value = 100000001, Label = "High" }, new() { Value = 100000002, Label = "Top" }];
                         Column(d, "su_project", "su_own").Options = [new() { Value = 2, Label = "Bee" }, new() { Value = 1, Label = "A" }, new() { Value = 3, Label = "C" }];
                         Column(d, "su_project", "su_fxlabel").Formula = "=Lower(su_text)";
                         Column(d, "su_project", "su_photo").Primary = true;
                         Column(d, "su_project", "su_photo").MaxSizeInKB = 4096;
                         Column(d, "su_project", "su_logo").Primary = null;
                         Column(d, "su_project", "su_contract").MaxSizeInKB = 1024;
                         Table(d, "su_project").Columns.Add(new SchemaColumn { Name = "su_extra", Type = SchemaColumnTypes.Int, Label = "Extra" });
                     }))),
                     ("sample", On(SampleYaml, Su)),
                     ("activity sample", On(ActivityYaml, Su)),
                     ("rejections", SchemaYaml.Write(Everything(Su, d =>
                     {
                         Column(d, "su_project", "su_text").MaxLength = 10;
                         Column(d, "su_project", "su_count").Type = SchemaColumnTypes.String;
                     }))),
                 })
        {
            text.Append("=== ").Append(title).Append(" ===\n");
            await org.ApplyAsync(text, "dry run", yaml, dryRun: true);
            await org.ApplyAsync(text, "apply", yaml, dryRun: false);
            await org.CreatedAsync(text, Su);
            await org.ApplyAsync(text, "again", yaml, dryRun: false);
            await org.ExportAsync(text, Su);
        }

        text.Append("=== a refusal of the core ===\n");
        var refused = """
            publisher: su
            solution: sutwin
            tables:
              - name: su_first
                label: First
                primaryName: { name: su_name, label: Name }
                columns:
                  - { name: su_big, type: string, label: Big, maxLength: 99999999 }
            """;
        await org.ApplyAsync(text, "dry run", refused, dryRun: true);
        await org.ApplyAsync(text, "apply", refused, dryRun: false);
        org.Line(text, "after the refusal:");
        org.TableJson(text, "su_first");
        org.ColumnJson(text, "su_first", "su_big");
        await org.ComponentsAsync(text, Solution(Su), "su_first");

        text.Append("=== a publisher prefix no publisher has ===\n");
        await org.ApplyAsync(text, "dry run", "publisher: zz\ntables: []\n", dryRun: true);
        text.Append("=== a YAML error ===\n");
        await org.ApplyAsync(text, "apply", "publisher: su\ntables: [oops\n", dryRun: false);
        text.Append("=== a YAML document of another shape ===\n");
        await org.ApplyAsync(text, "apply", "publisher: su\ntables:\n  - name: su_x\n    columns: 3\n", dryRun: false);
        text.Append("=== an export without a publisher ===\n");
        await org.ExportAsync(text, null);
        AssertTwin("apply.txt", org.Normalize(text.ToString()));
    }

    // ==== Table_describe_is_todays ==================================================================================================

    /// <summary>
    /// (S.2h3a, Decision 12(f)) <c>table-describe.txt</c>: on an organization of its own after the apply of the corpus, for every
    /// attribute of every table the Web API lists, its <c>@odata.type</c>, its logical name and the type <c>xrmd table describe</c> prints for
    /// its JSON; then the output of <c>xrmd table describe</c>, as text and as JSON, for three tables of the corpus.
    /// </summary>
    [Fact]
    public async Task Table_describe_is_todays()
    {
        await using var org = await TwinOrg.StartAsync(fx, Su);
        await org.ApplyCorpusAsync(Su);
        var columnType = typeof(TableCommands).GetMethod("ColumnType", BindingFlags.NonPublic | BindingFlags.Static)!;
        var text = new StringBuilder();
        var tables = (await org.WebApiAsync("EntityDefinitions?$select=LogicalName")).Select(t => (string)t["LogicalName"]!).Order(StringComparer.Ordinal).ToList();
        foreach (var table in tables)
        {
            text.Append("table ").Append(table).Append('\n');
            var attributes = await org.WebApiAsync($"EntityDefinitions(LogicalName='{table}')/Attributes");
            foreach (var attribute in attributes.OrderBy(a => (string?)a["LogicalName"], StringComparer.Ordinal))
            {
                using var json = JsonDocument.Parse(attribute.ToJsonString());
                string printed;
                try
                {
                    printed = (string?)Call(columnType, json.RootElement.Clone()) ?? "null";
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    printed = "throws " + ex.GetType().Name + ": " + ex.Message;
                }
                text.Append("  ").Append((string?)attribute["LogicalName"] ?? "null").Append(' ').Append((string?)attribute["@odata.type"] ?? "null")
                    .Append(" AttributeType ").Append((string?)attribute["AttributeType"] ?? "null").Append(" prints ").Append(printed).Append('\n');
            }
        }

        using var cli = new TwinCli(org.App, fx);
        await cli.LoginAsync();
        foreach (var table in new[] { "su_project", "su_sms", "su_sensor" })
        {
            foreach (var args in new[] { new[] { "table", "describe", table }, ["table", "describe", table, "-o", "json"] })
            {
                var (exit, output, error) = await cli.RunAsync(args);
                text.Append("=== xrmd ").Append(string.Join(' ', args)).Append(" ===\nexit ").Append(exit.ToString(CultureInfo.InvariantCulture)).Append('\n')
                    .Append("out:\n").Append(output.ReplaceLineEndings("\n")).Append("err:\n").Append(error.ReplaceLineEndings("\n"));
            }
        }
        AssertTwin("table-describe.txt", org.Normalize(text.ToString()));
    }

    /// <summary>The CLI in process against a host, as <c>CliTableTests</c> runs it.</summary>
    private sealed class TwinCli(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, XrmdFixture fx) : IDisposable
    {
        private readonly string _configDir = Path.Combine(Path.GetTempPath(), "xrmd-cli-schematwin", Guid.NewGuid().ToString("N"));

        /// <summary>Deletes the CLI's configuration directory of this run.</summary>
        public void Dispose()
        {
            if (Directory.Exists(_configDir)) Directory.Delete(_configDir, recursive: true);
        }

        public async Task LoginAsync()
        {
            var (exit, _, error) = await RunAsync(["auth", "login", "--url", fx.BaseUrl, "--mode", "dev", "--object-id", fx.AdminObjectId.ToString()]);
            Assert.True(exit == 0, error);
        }

        public async Task<(int Exit, string Out, string Err)> RunAsync(string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var env = new CliEnvironment(output, error, new StringReader(""), false, app.Server.CreateHandler(), _configDir, new NoProcess(), TimeProvider.System)
            {
                GetEnvironmentVariable = name => name == "XRMD_DEV_SIGNING_KEY" ? DevTokenFactory.SigningKey : null,
            };
            var exit = await CliApp.RunAsync(args, env);
            return (exit, output.ToString(), error.ToString());
        }

        private sealed class NoProcess : IProcessRunner
        {
            public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No process may run.");
        }
    }

    // ==== Schema_names_no_sdk_type ==================================================================================================

    /// <summary>
    /// The types on the model (S.2h3a, Decisions 2, 3, 5, 6, 7, 8): every type of the <c>Xrmd.Schema</c> assembly (the column types, the
    /// Web API bodies, the exporter, the diff and its plan among them) and the schema apply with its result; every member of each names
    /// no SDK type.
    /// </summary>
    private static readonly Type[] ModelTypes =
    [
        .. typeof(SchemaDiff).Assembly.GetTypes().Where(t => !t.IsNested),
        typeof(SchemaApplier), typeof(SchemaApplyResult),
    ];

    /// <summary>
    /// The model members the schema apply, the exporter and the CLI's table commands call (S.2h3a, Decisions 2, 4, 5, 8): each found by its
    /// declaring type, its name and its parameter types (a missing one is reported).
    /// </summary>
    private static readonly (Type Type, string Name, Type[] Parameters)[] ModelMembers =
    [
        (typeof(SchemaColumnTypes), "ToDefinition", [typeof(SchemaColumn)]),
        (typeof(SchemaColumnTypes), "ToPrimaryDefinition", [typeof(SchemaTable)]),
        (typeof(SchemaColumnTypes), "ToDefinition", [typeof(SchemaPrimaryName)]),
        (typeof(SchemaColumnTypes), "LabelOf", [typeof(string)]),
        (typeof(SchemaColumnTypes), "Text", [typeof(Defs.LabelSet)]),
        (typeof(SchemaColumnTypes), "TypeNameOf", [typeof(Defs.ColumnDefinition)]),
        (typeof(SchemaColumnTypes), "ToColumn", [typeof(Defs.ColumnDefinition)]),
        (typeof(SchemaColumnTypes), "IsGenerated", [typeof(Defs.TableDefinition), typeof(Defs.ColumnDefinition)]),
        (typeof(SchemaColumnTypes), "Options", [typeof(Defs.ChoiceSet)]),
        (typeof(SchemaColumnTypes), "WireTypeName", [typeof(object)]),
        (typeof(SchemaDiff), "CustomColumns", [typeof(Defs.TableDefinition), typeof(string)]),
        (typeof(TableCommands), "ColumnType", [typeof(JsonElement)]),
    ];

    /// <summary>
    /// The types of <see cref="ModelTypes"/> (nested and compiler-generated types, closures, base types, interfaces, fields,
    /// properties, constructor parameters, method returns and parameters, generic arguments) and the members of
    /// <see cref="ModelMembers"/> (their signatures) name no type of an SDK namespace, and neither do the members, types and fields
    /// their method bodies refer to (and the bodies of the lambdas and local functions they refer to).
    /// </summary>
    [Fact]
    public void Schema_names_no_sdk_type()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new List<string>();
        foreach (var type in ModelTypes)
        {
            found.AddRange(SdkTypesNamedBy(type));
            foreach (var method in MethodsOf(type)) found.AddRange(SdkTypesReferredBy(method));
        }
        foreach (var (type, name, parameters) in ModelMembers)
        {
            var member = type.GetMethod(name, all, parameters);
            if (member is null)
            {
                found.Add($"{type.Name}.{name}({string.Join(", ", parameters.Select(p => p.Name))}): missing");
                continue;
            }
            var signature = new List<(string Member, Type Type)> { ($"{type.Name}.{name}", member.ReturnType) };
            signature.AddRange(member.GetParameters().Select(p => ($"{type.Name}.{name}({p.Name})", p.ParameterType)));
            found.AddRange(signature.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}"));
            found.AddRange(SdkTypesReferredBy(member));
        }
        Assert.True(found.Count == 0, string.Join("\n", found));
    }

    /// <summary>The methods and constructors of <paramref name="type"/> and of its nested types (compiler-generated included).</summary>
    private static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all)) yield return method;
        foreach (var constructor in type.GetConstructors(all)) yield return constructor;
        foreach (var nested in type.GetNestedTypes(all))
            foreach (var method in MethodsOf(nested)) yield return method;
    }

    /// <summary>The members of <paramref name="type"/> and of its nested types (compiler-generated included) that name an SDK type.</summary>
    private static List<string> SdkTypesNamedBy(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = new List<(string Member, Type Type)>();
        void Read(Type t)
        {
            var name = t.Name;
            if (t.BaseType is { } baseType) types.Add(($"{name}: base", baseType));
            types.AddRange(t.GetInterfaces().Select(i => ($"{name}: interface", i)));
            types.AddRange(t.GetFields(all).Select(f => ($"{name}.{f.Name}", f.FieldType)));
            types.AddRange(t.GetProperties(all).Select(p => ($"{name}.{p.Name}", p.PropertyType)));
            types.AddRange(t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => ($"{name}({p.Name})", p.ParameterType))));
            foreach (var method in t.GetMethods(all))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
                if (method.IsGenericMethodDefinition)
                    types.AddRange(method.GetGenericArguments().SelectMany(g => g.GetGenericParameterConstraints()).Select(c => ($"{name}.{method.Name}<>", c)));
            }
            foreach (var nested in t.GetNestedTypes(all)) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];
    }

    private static bool IsSdk(Type t) =>
        (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
        || (t.HasElementType && IsSdk(t.GetElementType()!))
        || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));

    /// <summary>The one- and two-byte IL op codes, by value.</summary>
    private static readonly Dictionary<short, System.Reflection.Emit.OpCode> OpCodesByValue =
        typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (System.Reflection.Emit.OpCode)f.GetValue(null)!)
            .ToDictionary(o => o.Value);

    /// <summary>
    /// The SDK types the IL of <paramref name="method"/> refers to: a called or loaded method (its declaring type, return and
    /// parameters), a field (its declaring type and type) or a type token; and those of the compiler-generated methods it refers
    /// to (lambdas, local functions), read the same way.
    /// </summary>
    private static List<string> SdkTypesReferredBy(MethodBase method) => SdkTypesReferredBy(method, []);

    private static List<string> SdkTypesReferredBy(MethodBase method, HashSet<MethodBase> read)
    {
        var found = new List<string>();
        if (!read.Add(method) || method.GetMethodBody()?.GetILAsByteArray() is not { } il) return found;
        var typeArguments = method.DeclaringType is { IsGenericType: true } d ? d.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var at = 0;
        while (at < il.Length)
        {
            short value = il[at] == 0xFE ? (short)(0xFE00 | il[at + 1]) : il[at];
            var opCode = OpCodesByValue[value];
            at += opCode.Size;
            int operand = opCode.OperandType switch
            {
                System.Reflection.Emit.OperandType.InlineNone => 0,
                System.Reflection.Emit.OperandType.ShortInlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineI
                    or System.Reflection.Emit.OperandType.ShortInlineVar => 1,
                System.Reflection.Emit.OperandType.InlineVar => 2,
                System.Reflection.Emit.OperandType.InlineI8 or System.Reflection.Emit.OperandType.InlineR => 8,
                System.Reflection.Emit.OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4,
            };
            if (opCode.OperandType is System.Reflection.Emit.OperandType.InlineMethod or System.Reflection.Emit.OperandType.InlineField
                or System.Reflection.Emit.OperandType.InlineType or System.Reflection.Emit.OperandType.InlineTok)
            {
                var token = BitConverter.ToInt32(il, at);
                var referred = method.Module.ResolveMember(token, typeArguments, methodArguments);
                var named = referred switch
                {
                    MethodBase m => new[] { m.DeclaringType!, (m as MethodInfo)?.ReturnType ?? typeof(void) }
                        .Concat(m.GetParameters().Select(p => p.ParameterType))
                        .Concat(m.IsGenericMethod ? m.GetGenericArguments() : []),
                    FieldInfo f => [f.DeclaringType!, f.FieldType],
                    Type t => [t],
                    _ => [],
                };
                found.AddRange(named.Where(IsSdk).Select(t => $"{method.DeclaringType?.Name}.{method.Name} refers to {referred}: {t}"));
                if (referred is MethodBase generated && generated.Module == method.Module && generated.Name.StartsWith('<'))
                    found.AddRange(SdkTypesReferredBy(generated, read));
            }
            at += operand;
        }
        return found;
    }

    // ==== the organizations =========================================================================================================

    /// <summary>The tables and the global choices of an organization state, as the model holds them and, lazily, as their SDK twins.</summary>
    private sealed class OrgState(IReadOnlyList<Defs.TableDefinition> tables, IReadOnlyList<Defs.ChoiceSetBase> choiceSets)
    {
        private object? _sdkTables, _sdkChoiceSets;
        private readonly Dictionary<Defs.TableDefinition, object> _sdkTable = new(ReferenceEqualityComparer.Instance);

        public IReadOnlyList<Defs.TableDefinition> Tables { get; } = tables;

        public IReadOnlyList<Defs.ChoiceSetBase> ChoiceSets { get; } = choiceSets;

        /// <summary>The SDK twins of the tables, as the schema apply reads them today (<see cref="SdkMetadataBridge.ToSdkResult"/>).</summary>
        public object SdkTables => _sdkTables ??= SdkMetadataBridge.ToSdkResult(Tables.ToArray())!;

        public object SdkChoiceSets => _sdkChoiceSets ??= SdkMetadataBridge.ToSdkResult(ChoiceSets.ToArray())!;

        public object SdkTable(Defs.TableDefinition table)
        {
            if (!_sdkTable.TryGetValue(table, out var sdk)) _sdkTable[table] = sdk = SdkMetadataBridge.ToSdkResult(table)!;
            return sdk;
        }

        public object SdkColumn(Defs.TableDefinition table, int index) =>
            ((System.Collections.IList)SdkTable(table).GetType().GetProperty("Attributes")!.GetValue(SdkTable(table))!)[index]!;
    }

    /// <summary>
    /// An organization on a database of its own with the publishers of the prefixes <c>st</c>, <c>su</c> and <c>sv</c> and a solution of
    /// each, reached through the Admin API and the Web API as the administrator, and the file a test writes, normalised.
    /// </summary>
    private sealed class TwinOrg : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex DatePattern = new("([0-9]{4})-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");
        private static readonly Regex CustomObjectTypeCode = new("(\"ObjectTypeCode\":)[0-9]{5,}");

        private readonly MigrationPhaseHarness _h;
        private readonly XrmdFixture _fx;
        private readonly Dictionary<Guid, string> _names = [];

        private TwinOrg(MigrationPhaseHarness h, XrmdFixture fx)
        {
            _h = h;
            _fx = fx;
        }

        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> App => _h.App;

        private IMetadataStore Store => _h.App.Services.GetRequiredService<IMetadataStore>();

        public static async Task<TwinOrg> StartAsync(XrmdFixture fx, string prefix)
        {
            var org = new TwinOrg(MigrationPhaseHarness.Start(fx), fx);
            var admin = TestServices.NewOrganizationService(org._h.App.Services, fx.AdminObjectId);
            foreach (var (p, value) in new[] { (St, 10201), (Su, 10202), (Sv, 10203) })
            {
                var publisher = await admin.CreateAsync(new Microsoft.Xrm.Sdk.Entity("publisher")
                {
                    ["uniquename"] = "twin" + p, ["friendlyname"] = "Twin " + p, ["customizationprefix"] = p, ["customizationoptionvalueprefix"] = value,
                });
                var solution = await admin.CreateAsync(new Microsoft.Xrm.Sdk.Entity("solution")
                {
                    ["uniquename"] = Solution(p), ["friendlyname"] = "Twin " + p, ["version"] = "1.0.0.0",
                    ["publisherid"] = new Microsoft.Xrm.Sdk.EntityReference("publisher", publisher),
                });
                org._names[publisher] = "{publisher " + p + "}";
                org._names[solution] = "{solution " + p + "}";
            }
            org._h.App.Services.GetRequiredService<PublisherPrefixRule>().Invalidate();
            return org;
        }

        public ValueTask DisposeAsync() => _h.DisposeAsync();

        public void Line(StringBuilder text, string line) => text.Append(line).Append('\n');

        /// <summary>Applies the corpus of the published state: <see cref="Everything"/> on <paramref name="prefix"/>, then <see cref="OtherYaml"/> when it is <c>st</c>.</summary>
        public async Task ApplyCorpusAsync(string prefix)
        {
            foreach (var yaml in prefix == St ? new[] { SchemaYaml.Write(Everything(prefix)), OtherYaml } : [SchemaYaml.Write(Everything(prefix))])
            {
                var (status, body) = await SendYamlAsync(yaml, dryRun: false);
                Assert.True(status == 200, body);
            }
        }

        private async Task<(int Status, string Body)> SendYamlAsync(string yaml, bool dryRun)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/admin/schema/apply?dryRun={(dryRun ? "true" : "false")}")
            {
                Content = new StringContent(yaml, Encoding.UTF8, "text/yaml"),
            };
            return await SendAsync(req);
        }

        private async Task<(int Status, string Body)> SendAsync(HttpRequestMessage req)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(_fx.AdminObjectId, _fx.BaseUrl));
            using var res = await _h.App.CreateClient().SendAsync(req);
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        public async Task ApplyAsync(StringBuilder text, string title, string yaml, bool dryRun)
        {
            var (status, body) = await SendYamlAsync(yaml, dryRun);
            text.Append(title).Append(": ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(body).Append('\n');
        }

        public async Task ExportAsync(StringBuilder text, string? publisher)
        {
            var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, publisher is null ? "/admin/schema" : $"/admin/schema?publisher={publisher}"));
            text.Append("export: ").Append(status.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(body.ReplaceLineEndings("\n"));
            if (!body.EndsWith('\n')) text.Append('\n');
        }

        /// <summary>The value of a Web API collection (<c>value</c>), following its next links.</summary>
        public async Task<List<JsonObject>> WebApiAsync(string path)
        {
            var items = new List<JsonObject>();
            string? next = "/api/data/v9.2/" + path;
            while (next is not null)
            {
                var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, next));
                Assert.True(status == 200, body);
                var json = JsonNode.Parse(body)!.AsObject();
                items.AddRange(json["value"]!.AsArray().OfType<JsonObject>().Select(o => o.DeepClone().AsObject()));
                next = (string?)json["@odata.nextLink"];
            }
            return items;
        }

        // ---- metadata ---------------------------------------------------------------------------------------------------------------

        /// <summary>The published metadata, as the schema apply reads it (<c>RetrieveAllEntities</c> with every filter, <c>RetrieveAllOptionSets</c>).</summary>
        public OrgState Published()
        {
            var tables = (Defs.TableDefinition[])MetadataReads.Execute(Store,
                new Request { Name = "RetrieveAllEntities", Parameters = { ["EntityFilters"] = Defs.MetadataFilters.All } })["EntityMetadata"]!;
            var choiceSets = (Defs.ChoiceSetBase[])MetadataReads.Execute(Store, new Request { Name = "RetrieveAllOptionSets" })["OptionSetMetadata"]!;
            return new OrgState(tables, choiceSets);
        }

        /// <summary>
        /// The states of the plans and exports: an empty organization, the published one, and synthetic states made from its metadata JSON
        /// for what the server cannot create.
        /// </summary>
        public Dictionary<string, OrgState> States()
        {
            var published = Published();
            var states = new Dictionary<string, OrgState>(StringComparer.Ordinal)
            {
                ["empty"] = new([], []),
                ["published"] = published,
            };
            OrgState Edited(Func<JsonObject, JsonObject?>? table = null, Func<List<JsonObject>, List<JsonObject>>? choices = null)
            {
                var tables = published.Tables.Select(t =>
                {
                    if (table is null || !t.LogicalName!.StartsWith(St + "_", StringComparison.Ordinal)) return t;
                    var json = JsonNode.Parse(Defs.MetadataJson.Serialize(t))!.AsObject();
                    return table(json) is { } edited ? Emptied(Defs.MetadataJson.DeserializeTable(edited.ToJsonString())) : t;
                }).ToList();
                var sets = published.ChoiceSets.ToList();
                if (choices is not null)
                    sets = [.. choices(sets.Select(c => JsonNode.Parse(Defs.MetadataJson.SerializeChoiceSet(c))!.AsObject()).ToList())
                        .Select(j => Defs.MetadataJson.DeserializeChoiceSet(j.ToJsonString()))];
                return new OrgState(tables, sets);
            }
            // A column type's constructor fills its type code and type name back when the JSON leaves them out, so the columns without
            // them are emptied on the model definition and marked as a kept empty setting marks them (EmptiedSettings), which the
            // bridge's ToSdkResult also makes null on the SDK twin: both forms then reach the branch their case names.
            Defs.TableDefinition Emptied(Defs.TableDefinition t)
            {
                foreach (var column in t.Attributes ?? [])
                {
                    if (column.LogicalName == St + "_typeless")
                    {
                        column.AttributeTypeName = null;
                        Defs.EmptiedSettings.Mark(column, ["AttributeTypeName"]);
                    }
                    else if (column.LogicalName == St + "_codeless")
                    {
                        column.AttributeTypeName = null;
                        column.AttributeType = null;
                        Defs.EmptiedSettings.Mark(column, ["AttributeType", "AttributeTypeName"]);
                    }
                }
                return t;
            }
            JsonObject? Project(JsonObject t, Action<JsonObject> edit)
            {
                if ((string?)t["LogicalName"] != St + "_project") return null;
                edit(t);
                return t;
            }
            JsonArray Columns(JsonObject t) => t["Attributes"]!.AsArray();
            JsonObject ColumnOf(JsonObject t, string name) => Columns(t).OfType<JsonObject>().Single(a => (string?)a["LogicalName"] == name);
            JsonObject Typed(JsonObject t, string from, string name, string wire, string type, Action<JsonObject> more)
            {
                var c = ColumnOf(t, from).DeepClone().AsObject();
                foreach (var key in c.Select(p => p.Key).ToList())
                    if (key is not ("LogicalName" or "SchemaName" or "DisplayName" or "EntityLogicalName" or "IsCustomAttribute" or "SourceType" or "IsValidForCreate" or "IsValidForRead" or "IsValidForUpdate"))
                        c.Remove(key);
                // The base type is written without a discriminator, as both serializers write it.
                var typed = wire == "AttributeMetadata" ? [] : new JsonObject { ["@odata.type"] = Defs.MetadataJson.ODataTypePrefix + wire };
                foreach (var (key, value) in c) typed[key] = value?.DeepClone();
                typed["LogicalName"] = name;
                typed["SchemaName"] = name;
                typed["AttributeType"] = type;
                typed["AttributeTypeName"] = new JsonObject { ["Value"] = type + "Type" };
                more(typed);
                return typed;
            }
            JsonObject Flags(string name) => new()
            {
                ["@odata.type"] = Defs.MetadataJson.ODataTypePrefix + "BooleanOptionSetMetadata", ["Name"] = name, ["IsGlobal"] = true, ["OptionSetType"] = "Boolean",
                ["DisplayName"] = Label("Flags"),
                ["TrueOption"] = new JsonObject { ["Value"] = 1, ["Label"] = Label("Yes") },
                ["FalseOption"] = new JsonObject { ["Value"] = 0, ["Label"] = Label("No") },
            };
            states["boolean option set"] = Edited(choices: sets => [.. sets, Flags(St + "_flagset")]);
            states["a boolean option set of another prefix"] = Edited(choices: sets => [.. sets, Flags(Sv + "_flagset")]);
            JsonObject Double(JsonObject t) => Typed(t, St + "_count", St + "_double", "DoubleAttributeMetadata", "Double", c => c["Precision"] = 2);
            JsonObject Big(JsonObject t) => Typed(t, St + "_count", St + "_big", "BigIntAttributeMetadata", "BigInt", _ => { });
            JsonObject Regarding(JsonObject t) => Typed(t, St + "_parent", St + "_regarding", "LookupAttributeMetadata", "Lookup",
                c => c["Targets"] = new JsonArray("account", "contact"));
            JsonObject Untargeted(JsonObject t) => Typed(t, St + "_parent", St + "_untargeted", "LookupAttributeMetadata", "Lookup", c => c["Targets"] = new JsonArray());
            JsonObject Typeless(JsonObject t) => Typed(t, St + "_count", St + "_typeless", "DoubleAttributeMetadata", "Double", c => c.Remove("AttributeTypeName"));
            JsonObject Codeless(JsonObject t) => Typed(t, St + "_count", St + "_codeless", "DoubleAttributeMetadata", "Double", c =>
            {
                c.Remove("AttributeTypeName");
                c.Remove("AttributeType");
            });
            // A column of the base type: with its type code only, then with neither the type code nor the type name.
            JsonObject Untyped(JsonObject t) => Typed(t, St + "_count", St + "_untyped", "AttributeMetadata", "Virtual", c => c.Remove("AttributeTypeName"));
            JsonObject Bare(JsonObject t) => Typed(t, St + "_count", St + "_bare", "AttributeMetadata", "Virtual", c =>
            {
                c.Remove("AttributeTypeName");
                c.Remove("AttributeType");
            });
            states["columns of other types"] = Edited(t => Project(t, p =>
            {
                foreach (var column in new[] { Double(p), Big(p), Regarding(p), Untargeted(p), Typeless(p), Codeless(p), Untyped(p), Bare(p) }) Columns(p).Add(column);
            }));
            states["a column of the base type with a type code"] = Edited(t => Project(t, p => Columns(p).Add(Untyped(p))));
            states["a column of the base type"] = Edited(t => Project(t, p => Columns(p).Add(Bare(p))));
            states["a double column"] = Edited(t => Project(t, p => Columns(p).Add(Double(p))));
            states["a big integer column"] = Edited(t => Project(t, p => Columns(p).Add(Big(p))));
            states["a polymorphic lookup"] = Edited(t => Project(t, p => Columns(p).Add(Regarding(p))));
            states["a lookup without targets"] = Edited(t => Project(t, p => Columns(p).Add(Untargeted(p))));
            states["a column without a type name"] = Edited(t => Project(t, p => Columns(p).Add(Typeless(p))));
            states["a column without a type"] = Edited(t => Project(t, p => Columns(p).Add(Codeless(p))));
            states["team ownership"] = Edited(t => Project(t, p => p["OwnershipType"] = "TeamOwned"));
            states["intersect table"] = Edited(t => (string?)t["LogicalName"] == St + "_tag" ? t.Let(o => o["IsIntersect"] = true) : null);
            states["no string primary name"] = Edited(t => Project(t, p => p["PrimaryNameAttribute"] = St + "_count"));
            states["no primary name column"] = Edited(t => Project(t, p => p["PrimaryNameAttribute"] = St + "_gone"));
            states["a table without a label"] = Edited(t => Project(t, p => p.Remove("DisplayName")));
            return states;
        }

        private static JsonObject Label(string text) => new()
        {
            ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = 1033 }),
            ["UserLocalizedLabel"] = new JsonObject { ["Label"] = text, ["LanguageCode"] = 1033 },
        };

        // ---- what an apply created --------------------------------------------------------------------------------------------------

        /// <summary>The tables, columns, relationships and choices with the prefix, and the components of the prefix's solution.</summary>
        public async Task CreatedAsync(StringBuilder text, string prefix)
        {
            Line(text, "created:");
            var p = prefix + "_";
            var tables = Store.GetAllTables().Where(t => t.LogicalName!.StartsWith(p, StringComparison.Ordinal)).Select(t => t.LogicalName!).Order(StringComparer.Ordinal).ToList();
            foreach (var table in tables)
            {
                TableJson(text, table);
                var t = Store.GetTable(table)!;
                foreach (var column in (t.Attributes ?? []).Select(a => a.LogicalName!)
                             .Where(n => n.StartsWith(p, StringComparison.Ordinal) || n == t.PrimaryNameAttribute).Order(StringComparer.Ordinal))
                    ColumnJson(text, table, column);
            }
            var relationships = Store.GetOneToManyDefinitions().Select(r => r.SchemaName!).Concat(Store.GetManyToManyDefinitions().Select(r => r.SchemaName!))
                .Where(n => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            foreach (var name in relationships)
            {
                var r = Store.GetRelationshipDefinition(name);
                Line(text, r is null ? $"relationship {name}: none"
                    : $"relationship {name}: {r.GetType().Name} {JsonSerializer.Serialize(r, typeof(Defs.RelationshipDefinition), Defs.MetadataJson.Options)}");
            }
            foreach (var name in Store.GetAllChoiceSets().Select(c => c.Name!).Where(n => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            {
                var c = Store.GetChoiceSet(name)!;
                Line(text, $"choice {name}: {c.GetType().Name} {JsonSerializer.Serialize(c, typeof(Defs.ChoiceSetBase), Defs.MetadataJson.Options)}");
            }
            await ComponentsAsync(text, Solution(prefix), [.. tables]);
        }

        /// <summary>A table as its model JSON without its columns and relationships (written on their own) and without its privileges list, or none.</summary>
        public void TableJson(StringBuilder text, string table)
        {
            var t = Store.GetTable(table);
            if (t is null)
            {
                Line(text, $"table {table}: none");
                return;
            }
            var json = JsonNode.Parse(JsonSerializer.Serialize(t, Defs.MetadataJson.Options))!.AsObject();
            foreach (var key in new[] { "Attributes", "ManyToManyRelationships", "ManyToOneRelationships", "OneToManyRelationships", "Privileges" }) json.Remove(key);
            Line(text, $"table {table}: {t.GetType().Name} {json.ToJsonString()}");
        }

        public void ColumnJson(StringBuilder text, string table, string column)
        {
            var c = Store.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column);
            Line(text, c is null ? $"column {table}.{column}: none"
                : $"column {table}.{column}: {c.GetType().Name} {JsonSerializer.Serialize(c, typeof(Defs.ColumnDefinition), Defs.MetadataJson.Options)}");
        }

        /// <summary>The components of the solution <paramref name="solution"/>, each named by the metadata it is (or its id), ordered.</summary>
        public async Task ComponentsAsync(StringBuilder text, string solution, params string[] tables)
        {
            var ids = new Dictionary<Guid, string>();
            foreach (var t in Store.GetAllTables())
            {
                if (t.MetadataId is { } id) ids[id] = "table " + t.LogicalName;
                foreach (var c in t.Attributes ?? [])
                    if (c.MetadataId is { } cid) ids[cid] = $"column {t.LogicalName}.{c.LogicalName}";
            }
            foreach (var r in Store.GetOneToManyDefinitions().Cast<Defs.RelationshipDefinition>().Concat(Store.GetManyToManyDefinitions()))
                if (r.MetadataId is { } rid) ids[rid] = "relationship " + r.SchemaName;
            foreach (var c in Store.GetAllChoiceSets())
                if (c.MetadataId is { } oid) ids[oid] = "choice " + c.Name;
            var lines = new List<string>();
            foreach (var row in await TestSql.RowsAsync(_h.ConnectionString,
                "SELECT c.componenttype, c.objectid, c.rootcomponentbehavior FROM data.solutioncomponent c JOIN data.solution s ON s.solutionid = c.solutionid WHERE s.uniquename = @name",
                ("@name", solution)))
                lines.Add($"  component type {Int(row[0])} {(row[1] is Guid g && ids.TryGetValue(g, out var name) ? name : Normalize(Convert.ToString(row[1], CultureInfo.InvariantCulture) ?? "null"))} behavior {Int(row[2])}");
            Line(text, $"components of {solution}:" + (lines.Count == 0 ? " none" : ""));
            foreach (var line in lines.Order(StringComparer.Ordinal)) Line(text, line);
        }

        private static string Int(object? value) => value is null or DBNull ? "null" : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

        // ---- normalisation ----------------------------------------------------------------------------------------------------------

        /// <summary><paramref name="text"/> with the named ids named, every other id <c>{new}</c>, dates from 2020 to 2099 <c>{date}</c>, custom object type codes <c>{otc}</c>.</summary>
        public string Normalize(string text)
        {
            text = GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                return id == Guid.Empty ? "{empty}" : _names.TryGetValue(id, out var name) ? name : "{new}";
            });
            text = CustomObjectTypeCode.Replace(text, m => m.Groups[1].Value + "{otc}");
            return DatePattern.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 2020 and < 2100 ? "{date}" : m.Value);
        }
    }

    // ==== the printer ===============================================================================================================

    private static string Normalized(string text) =>
        Regex.Replace(text, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
            m => Guid.Parse(m.Value) == Guid.Empty ? "{empty}" : "{new}");

    private static bool IsModel(Type type) =>
        type.Namespace is { } ns && (ns == "Xrmd.Model" || ns.StartsWith("Xrmd.Model.", StringComparison.Ordinal))
        || (type.HasElementType && IsModel(type.GetElementType()!));

    /// <summary>Invokes a static member, rethrowing what it throws.</summary>
    private static object? Call(MethodInfo member, params object?[] arguments)
    {
        try
        {
            return member.Invoke(null, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    /// <summary>A value as it is when it is not an SDK definition; an SDK definition as its model twin (the bridge's <c>ToModel</c> of its type).</summary>
    private static object? ModelTwin(object? value)
    {
        if (value is null || IsModel(value.GetType()) || value.GetType().Namespace?.StartsWith("Microsoft.", StringComparison.Ordinal) != true) return value;
        var toModel = typeof(SdkMetadataBridge).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "ToModel" && m.GetParameters() is [var p] && p.ParameterType.IsInstanceOfType(value));
        return Call(toModel, value);
    }

    /// <summary>A value with its CLR type: a definition as its model JSON, a label as its JSON, a scalar invariantly, a string as a JSON string.</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        Defs.TableDefinition t => t.GetType().Name + " " + JsonSerializer.Serialize(t, Defs.MetadataJson.Options),
        Defs.ColumnDefinition c => c.GetType().Name + " " + JsonSerializer.Serialize(c, typeof(Defs.ColumnDefinition), Defs.MetadataJson.Options),
        Defs.ChoiceSetBase s => s.GetType().Name + " " + JsonSerializer.Serialize(s, typeof(Defs.ChoiceSetBase), Defs.MetadataJson.Options),
        Defs.RelationshipDefinition r => r.GetType().Name + " " + JsonSerializer.Serialize(r, typeof(Defs.RelationshipDefinition), Defs.MetadataJson.Options),
        Defs.LabelSet l => l.GetType().Name + " " + JsonSerializer.Serialize(l, Defs.MetadataJson.Options),
        Array a => a.GetType().Name + " [" + string.Join(", ", a.Cast<object?>().Select(Value)) + "]",
        string s => "String " + JsonSerializer.Serialize(s),
        bool or int or long or decimal or double or Guid or Enum => value.GetType().Name + " " + Scalar(value),
        _ when IsModel(value.GetType()) => value.GetType().Name + " " + JsonSerializer.Serialize(value, value.GetType(), Defs.MetadataJson.Options),
        _ => value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static string Scalar(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };

    /// <summary>A schema column as a YAML-like flow mapping of its stated keys, in the order of the YAML documentation.</summary>
    private static string ColumnText(SchemaColumn? c)
    {
        if (c is null) return "null";
        var pairs = new List<string> { "name: " + Text(c.Name) };
        void Add(string key, object? value)
        {
            if (value is not null) pairs.Add(key + ": " + (value is string s ? Text(s) : Scalar(value)));
        }
        Add("schemaName", c.SchemaName);
        Add("type", c.Type);
        Add("label", c.Label);
        Add("description", c.Description);
        Add("maxLength", c.MaxLength);
        Add("autoNumberFormat", c.AutoNumberFormat);
        Add("precision", c.Precision);
        Add("choice", c.Choice);
        if (c.Options is { } options) pairs.Add("options: [" + string.Join(", ", options.Select(o => Scalar(o.Value) + " " + Text(o.Label))) + "]");
        Add("target", c.Target);
        Add("maxSizeInKB", c.MaxSizeInKB);
        Add("canStoreFullImage", c.CanStoreFullImage);
        Add("primary", c.Primary);
        Add("calculated", c.Calculated);
        Add("rollup", c.Rollup);
        Add("formula", c.Formula);
        return "{" + string.Join(", ", pairs) + "}";
    }

    private static string Text(string value) => JsonSerializer.Serialize(value);

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);
}

file static class SchemaTwinJsonExtensions
{
    /// <summary><paramref name="o"/> after <paramref name="change"/>.</summary>
    public static JsonObject Let(this JsonObject o, Action<JsonObject> change)
    {
        change(o);
        return o;
    }
}
