using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using SkiaSharp;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration;
using Xrmd.Admin.Migration.Import;
using Xrmd.Core;
using Xrmd.Files;
using Xrmd.Metadata.Sdk;
using Xrmd.Migration.Records;
using Xrmd.Migration.Users;
using Xrmd.TestSupport;
using Xrmd.Workflows;
using static Xrmd.Integration.Tests.MigrationTestPackage;
using ChoiceValue = Xrmd.Model.Records.ChoiceValue;
using ChoiceValues = Xrmd.Model.Records.ChoiceValues;
using ColumnSelection = Xrmd.Model.Records.ColumnSelection;
using ModelMoney = Xrmd.Model.Records.MoneyValue;
using ModelRecord = Xrmd.Model.Records.Record;
using RecordCollection = Xrmd.Model.Records.RecordCollection;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins of the migration import's record phases, written on the code before those phases move from the Microsoft SDK types
/// onto xrmverse's model types, into <c>tests/fixtures/migration-import-twin/</c>: <c>values.txt</c> (what the value mapper gives for
/// each column type and package value), <c>records.txt</c> (the records, deferred lookups, files and post-processing phases),
/// <c>security.txt</c> (the security, N:N and sharing phases), <c>logic.txt</c> (the business logic switched off and on) and
/// <c>verification.txt</c> (the verification phase, clean and after direct changes). Each test runs the phases through
/// <see cref="MigrationPhaseHarness"/> on a database of its own, with auditing on for the tables the phases write (set back before the
/// database is dropped), and writes the rows each phase leaves (read back with the core's <c>RetrieveImageAsync</c>, each value by kind
/// with its CLR type), their audit rows and the ledger (issues, deferred lookups, chunk marks, id map). The pins' own ids are fixed and
/// named; any other id is written <c>{new}</c>, dates from 2020 to 2099 <c>{date}</c>, row versions and file timestamps masked. A
/// missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of the import, not
/// goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class MigrationImportTwinTests(XrmdFixture fx) : IDisposable
{
    private const string TwinDirectory = "migration-import-twin";

    /// <summary>The pins' own table: a column of every kind the value mapper names.</summary>
    private const string Table = "new_migtwin";

    private readonly string _root = Directory.CreateTempSubdirectory("xrmd-migtwin-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ==== fixed ids =================================================================================================================

    /// <summary>The pins' fixed ids and their names in the files, in the order they are made.</summary>
    private static readonly List<(Guid Id, string Name)> Named = [];

    /// <summary>
    /// The id numbered <c>n</c> (its first and last groups hold <c>n</c>, so the ids sort the same way in .NET, on SQL Server and on
    /// PostgreSQL), named <paramref name="name"/> in the files.
    /// </summary>
    private static Guid Fixed(string name)
    {
        var n = Named.Count + 1;
        var id = new Guid($"{n:x8}-0000-4000-8000-{n:x12}");
        Named.Add((id, "{" + name + "}"));
        return id;
    }

    private static readonly Guid SrcRoot = Fixed("srcroot"), Ada = Fixed("ada"), AdaOid = Fixed("adaoid");
    private static readonly Guid Acc1 = Fixed("acc1"), AccMissing = Fixed("accmissing"), Con1 = Fixed("con1");
    private static readonly Guid Full = Fixed("full"), Second = Fixed("second"), Third = Fixed("third"), Nulls = Fixed("nulls");
    private static readonly Guid BadCode = Fixed("badcode"), BadTable = Fixed("badtable"), Retyped = Fixed("retyped");
    private static readonly Guid Stranger = Fixed("stranger"), Call1 = Fixed("call1"), Note1 = Fixed("note1"), Resumed = Fixed("resumed");
    private static readonly Guid Invented = Fixed("invented"), Task1 = Fixed("task1"), Task2 = Fixed("task2"), AccMissing2 = Fixed("accmissing2");
    private static readonly Guid MapSource = Fixed("mapsource"), MapTarget = Fixed("maptarget"), Unmapped = Fixed("unmapped");
    private static readonly Guid BuChild = Fixed("buchild"), BuGrand = Fixed("bugrand"), SysUser = Fixed("srcsystem");
    private static readonly Guid Bruno = Fixed("bruno"), BrunoOid = Fixed("brunooid"), Carla = Fixed("carla"), Dario = Fixed("dario");
    private static readonly Guid Elena = Fixed("elena"), Franco = Fixed("franco"), FrancoOid = Fixed("francooid"), DarioOid = Fixed("dariooid");
    private static readonly Guid ElenaOid = Fixed("elenaoid"), BrunoSourceOid = Fixed("brunosourceoid");
    private static readonly Guid OwnerTeam = Fixed("ownerteam"), GroupTeam = Fixed("groupteam"), AadTeam = Fixed("aadteam"), AccessTeam = Fixed("accessteam");
    private static readonly Guid AdminRole = Fixed("srcadminrole"), BasicRole = Fixed("srcbasicrole"), InventedRole = Fixed("inventedrole");
    private static readonly Guid Profile = Fixed("profile"), ProfileMissing = Fixed("profilemissing");
    private static readonly Guid AccUser = Fixed("accuser"), AccTeam = Fixed("accteam"), Twin1 = Fixed("twin1"), Twin2 = Fixed("twin2");
    private static readonly Guid Email1 = Fixed("email1");
    private static readonly Guid[] Links = [.. Enumerable.Range(1, 24).Select(i => Fixed("link" + i.ToString(CultureInfo.InvariantCulture)))];

    /// <summary>The role template of the System Administrator role (the target finds its role by it).</summary>
    private static readonly Guid AdministratorTemplate = new("627090ff-40a3-4053-8790-584edc5be201");

    /// <summary>The bulk contacts of the records package (no names: their ids are written <c>{new}</c>), past one sub-chunk.</summary>
    private static readonly Guid[] Bulk = [.. Enumerable.Range(1, ImportChunkWriter.SubChunkSize + 1).Select(n => new Guid($"{n:x8}-0000-4000-8001-{n:x12}"))];

    private static readonly DateTime Created = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), Modified = new(2002, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private static readonly DateTime Due = new(2003, 4, 5, 6, 7, 8, 123, DateTimeKind.Utc);

    private static LookupValue Ref(string table, Guid id) => new(table, id);

    // ==== Values_are_todays =========================================================================================================

    /// <summary>The package values <c>values.txt</c> maps into every column: each kind, a null, and the values of the wrong kind.</summary>
    private static readonly (string Label, MigrationValue Value)[] PackageValues =
    [
        ("String 'Ada Example'", new StringValue("Ada Example")),
        ("Int 42", new IntValue(42)),
        ("Int 5000000000", new IntValue(5_000_000_000)),
        ("Decimal 12.345678", new DecimalValue(12.345678m)),
        ("Double 2.25", new DoubleValue(2.25)),
        ("Money 1234.5678", new Xrmd.Migration.Records.MoneyValue(1234.5678m)),
        ("Bool true", new BoolValue(true)),
        ("DateTime 2003-04-05T06:07:08.123Z", new DateTimeValue(Due)),
        ("DateOnly 2001-02-03", new DateOnlyValue(new DateOnly(2001, 2, 3))),
        ("Option 2", new OptionValue(2)),
        ("Options [3, 1]", new OptionsValue([3, 1])),
        ("Guid {mapsource}", new GuidValue(MapSource)),
        ("Guid {unmapped}", new GuidValue(Unmapped)),
        ("Lookup account {mapsource}", Ref("account", MapSource)),
        ("Lookup contact {unmapped}", Ref("contact", Unmapped)),
        ("PartyList", new PartyListValue([new Party(1, "systemuser", MapSource, null), new Party(2, null, null, "someone@example.com")])),
        ("File", new FileValue("files/new_migtwin/new_doc/x", "plan.bin", "application/octet-stream", 3)),
        ("Image", new ImageValue("files/new_migtwin/new_pic/x")),
        ("Null", NullValue.Instance),
    ];

    /// <summary>
    /// <c>values.txt</c>: <see cref="ImportValueMapper"/>'s <c>Map(column, value, idMap)</c> of every package value into a column of every
    /// type the mapper names (an entity name and a big integer of system tables; a multi-select, an image, a file and a party list
    /// too), with an id map that maps <c>{mapsource}</c> onto <c>{maptarget}</c>. The column is passed as the type of the member's first
    /// parameter, found by reflection: the SDK column or its model twin of the same table.
    /// </summary>
    [Fact]
    public async Task Values_are_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        await pin.TwinTableAsync();
        var store = pin.Store;
        var map = typeof(ImportValueMapper).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(ImportValueMapper.Map) && m.GetParameters().Length == 3);
        var columnType = map.GetParameters()[0].ParameterType;
        var idMap = new Dictionary<Guid, Guid> { [MapSource] = MapTarget };
        (string Table, string Column)[] columns =
        [
            (Table, "new_name"), (Table, "new_memo"), ("phonecall", "regardingobjecttypecode"), (Table, "new_count"), (Table, "versionnumber"), (Table, "new_amount"),
            (Table, "new_ratio"), (Table, "new_price"), (Table, "new_flag"), (Table, "new_due"), (Table, "new_day"), (Table, "new_kind"),
            (Table, "statecode"), (Table, "statuscode"), (Table, "new_tags"), (Table, "new_migtwinid"), (Table, "new_accountid"),
            (Table, "new_customerid"), (Table, "ownerid"), (Table, "new_doc"), (Table, "new_pic"), ("phonecall", "to"),
        ];
        foreach (var (table, column) in columns)
        {
            object sdk = store.GetEntity(table)!.Attributes.Single(a => a.LogicalName == column);
            object model = store.GetTable(table)!.Attributes!.Single(a => a.LogicalName == column);
            var target = columnType.IsInstanceOfType(sdk) ? sdk
                : columnType.IsInstanceOfType(model) ? model
                : throw new InvalidOperationException($"The mapper's column parameter is a {columnType.Name}.");
            pin.Line($"=== {table}.{column}: {target.GetType().GetProperty("AttributeType")!.GetValue(target)} ===");
            foreach (var (label, value) in PackageValues)
            {
                string answer;
                try
                {
                    answer = Show(map.Invoke(null, [target, value, idMap]));
                }
                catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
                {
                    answer = "throws " + inner.GetType().Name + (inner is ImportValueException v ? " code " + v.Code : "") + ": " + inner.Message;
                }
                pin.Line($"  {label} -> {answer}");
            }
        }
        AssertTwin("values.txt", pin.Normalized());
    }

    // ==== Records_are_todays ========================================================================================================

    /// <summary>The security tables of the records package: a root business unit and one user.</summary>
    private static PackageBuilder RecordsSecurity(PackageBuilder p) => p
        .Security("businessunit", "businessunitid", Record(SrcRoot, ("name", new StringValue("Contoso"))))
        .Security("systemuser", "systemuserid",
            Record(Ada, ("fullname", new StringValue("Ada Example")), ("domainname", new StringValue("ada@example.com")),
                ("businessunitid", Ref("businessunit", SrcRoot))));

    /// <summary>The image of the records package: a 20 by 20 green square.</summary>
    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(20, 20);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.Green);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The file of the records package: two blocks of the files phase.</summary>
    private static readonly byte[] Document = [.. Enumerable.Range(0, 4 * 1024 * 1024 + 10).Select(i => (byte)(i * 31 % 251))];

    private static readonly byte[] NoteBody = Encoding.UTF8.GetBytes("The body of the note, kept in the file store.");

    /// <summary>
    /// The records package: an account and a contact that reference each other (one lookup deferred), a contact per row past one
    /// sub-chunk, a record of the pins' table with a value of every kind, records whose lookups are written, deferred to a later row,
    /// deferred to a row that never comes and nulled, the two kinds of object type code and two that name nothing, a column and a
    /// table the organization lacks, a phone call and an email with a missing party and an address (refused on a phone call), a note
    /// with its body, the settings of a user,
    /// an appointment in a sub-chunk marked done before the run, a file, an image and a file of a record that failed.
    /// </summary>
    private string RecordsPackage() => Build(_root, p => RecordsSecurity(p)
        .Table("account", "accountid",
        [
            Record(Acc1, ("name", new StringValue("Fabrikam")), ("primarycontactid", Ref("contact", Con1)), ("ownerid", Ref("systemuser", Ada)),
                ("createdon", new DateTimeValue(Created)), ("modifiedon", new DateTimeValue(Modified)), ("createdby", Ref("systemuser", Ada)),
                ("modifiedby", Ref("systemuser", Ada)), ("statecode", new OptionValue(1)), ("statuscode", new OptionValue(2))),
        ])
        .Table("contact", "contactid",
        [
            Record(Con1, ("firstname", new StringValue("Ada")), ("lastname", new StringValue("Example")), ("parentcustomerid", Ref("account", Acc1)),
                ("modifiedon", new DateTimeValue(Modified)), ("modifiedby", Ref("systemuser", Ada))),
            .. Bulk.Select((id, i) => Record(id, ("lastname", new StringValue("Bulk " + i.ToString(CultureInfo.InvariantCulture))))),
        ])
        .Table(Table, "new_migtwinid",
        [
            Record(Full, ("new_name", new StringValue("Every kind")), ("new_memo", new StringValue("A long text\non two lines")),
                ("new_count", new IntValue(42)), ("new_amount", new DecimalValue(12.345678m)), ("new_ratio", new DoubleValue(2.25)),
                ("new_price", new Xrmd.Migration.Records.MoneyValue(1234.5678m)), ("new_flag", new BoolValue(true)), ("new_due", new DateTimeValue(Due)),
                ("new_day", new DateOnlyValue(new DateOnly(2001, 2, 3))), ("new_kind", new OptionValue(2)), ("new_tags", new OptionsValue([3, 1])),
                ("new_accountid", Ref("account", Acc1)), ("new_customerid", Ref("contact", Con1)), ("ownerid", Ref("systemuser", Ada)),
                ("new_strobjecttypecode", new IntValue(1)), ("new_intobjecttypecode", new StringValue("contact")),
                ("new_mignum", new StringValue("MIG-01500")), ("new_invented", new StringValue("not in the organization")),
                ("createdon", new DateTimeValue(Created)), ("modifiedon", new DateTimeValue(Modified)), ("createdby", Ref("systemuser", Ada)),
                ("modifiedby", Ref("systemuser", Ada)), ("statecode", new OptionValue(1)), ("statuscode", new OptionValue(2)),
                ("new_doc", new FileValue($"files/{Table}/new_doc/{Full}", "plan.bin", "application/octet-stream", Document.Length)),
                ("new_pic", new ImageValue($"files/{Table}/new_pic/{Full}"))),
            Record(Second, ("new_name", new StringValue("Parent deferred")), ("new_parentid", Ref(Table, Third)), ("new_mignum", new StringValue("MIG-00042")),
                ("modifiedon", new DateTimeValue(Modified)), ("modifiedby", Ref("systemuser", Ada))),
            Record(Third, ("new_name", new StringValue("Written after")), ("new_mignum", new StringValue("legacy 99999")), ("new_count", NullValue.Instance)),
            Record(Nulls, ("new_name", new StringValue("Never comes")), ("new_accountid", Ref("account", AccMissing)),
                ("new_customerid", NullValue.Instance), ("new_parentid", Ref(Table, Second))),
            Record(Retyped, ("new_name", new StringValue("Retyped")), ("new_accountid", new GuidValue(Acc1)), ("new_strobjecttypecode", new StringValue("lead")),
                ("new_intobjecttypecode", new IntValue(2))),
            Record(BadCode, ("new_name", new StringValue("Unknown code")), ("new_strobjecttypecode", new IntValue(99999)),
                ("new_doc", new FileValue($"files/{Table}/new_doc/{BadCode}", "lost.bin", "", 3))),
            Record(BadTable, ("new_name", new StringValue("Unknown table")), ("new_intobjecttypecode", new StringValue("new_nowhere"))),
        ])
        .Table("phonecall", "activityid",
        [
            Record(Call1, ("subject", new StringValue("Intro")), ("regardingobjectid", Ref("lead", Stranger)),
                ("from", new PartyListValue([new Party(1, "systemuser", Ada, null)])),
                ("to", new PartyListValue([new Party(2, "contact", Con1, null), new Party(2, "lead", Stranger, null), new Party(2, null, null, "someone@example.com")])),
                ("statecode", new OptionValue(1)), ("statuscode", new OptionValue(2))),
        ])
        .Table("email", "activityid",
        [
            Record(Email1, ("subject", new StringValue("Welcome")), ("regardingobjectid", Ref("lead", Stranger)), ("directioncode", new BoolValue(true)),
                ("from", new PartyListValue([new Party(1, "systemuser", Ada, null)])),
                ("to", new PartyListValue([new Party(2, "contact", Con1, null), new Party(2, "lead", Stranger, null), new Party(2, null, null, "someone@example.com")])),
                ("cc", new PartyListValue([new Party(3, "lead", Stranger, null)]))),
        ])
        .Table("annotation", "annotationid",
        [
            Record(Note1, ("subject", new StringValue("Contract")), ("filename", new StringValue("contract.txt")), ("mimetype", new StringValue("text/plain")),
                ("isdocument", new BoolValue(true)), ("objectid", Ref("account", Acc1))),
        ])
        .Table("usersettings", "systemuserid", [Record(Ada, ("paginglimit", new IntValue(75)))])
        .Table("appointment", "activityid", [Record(Resumed, ("subject", new StringValue("Never written: its sub-chunk is marked done")))])
        .Table("new_inventedtable", "new_inventedtableid", [Record(Invented, ("new_name", new StringValue("Nowhere")))])
        .File($"files/{Table}/new_doc/{Full}", Document)
        .File($"files/{Table}/new_pic/{Full}", Png())
        .File($"files/{Table}/new_doc/{BadCode}", [1, 2, 3])
        .File(FilesPhase.NoteBodies + Note1, NoteBody));

    /// <summary>
    /// The strict package: a task whose regarding record is outside the package (refused by the records phase) and one whose regarding
    /// account is in the package's tables but not among its rows (refused by the deferred lookups phase).
    /// </summary>
    private string StrictPackage() => Build(_root, p => p
        .Table("account", "accountid", [])
        .Table("task", "activityid",
        [
            Record(Task1, ("subject", new StringValue("Outside")), ("regardingobjectid", Ref("lead", Stranger))),
            Record(Task2, ("subject", new StringValue("Never comes")), ("regardingobjectid", Ref("account", AccMissing2))),
        ]));

    /// <summary>The rows <c>records.txt</c> shows after each phase.</summary>
    private static readonly (string Table, Guid Id)[] RecordRows =
    [
        ("account", Acc1), ("contact", Con1), ("contact", Bulk[0]), ("contact", Bulk[^1]), (Table, Full), (Table, Second), (Table, Third), (Table, Nulls),
        (Table, Retyped), (Table, BadCode), (Table, BadTable), ("phonecall", Call1), ("email", Email1), ("annotation", Note1), ("usersettings", Ada), ("appointment", Resumed),
    ];

    /// <summary>
    /// <c>records.txt</c>: the security phase (the user the records refer to), then the records, deferred lookups, files and
    /// post-processing phases on <see cref="RecordsPackage"/>, each followed by the rows, their audit rows and the ledger; then the
    /// records and deferred lookups phases with <c>strictLookups</c> on <see cref="StrictPackage"/>.
    /// </summary>
    [Fact]
    public async Task Records_are_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        await pin.TwinTableAsync();
        await pin.AuditOnAsync("account", "contact", Table, "phonecall", "email", "annotation", "usersettings", "appointment", "task", "systemuser", "businessunit");
        var package = RecordsPackage();
        await pin.PhaseAsync(package, null, new SecurityPhase(), [("systemuser", Ada)]);
        // A sub-chunk recorded as committed before the run: a resume does not write its rows.
        await pin.MarkAsync(RecordsPhase.PhaseOrder, "data/appointment/00001.jsonl.gz#0");
        await pin.PhaseAsync(package, null, new RecordsPhase(), RecordRows);
        await pin.CountAsync("contact");
        await pin.PhaseAsync(package, null, new DeferredLookupsPhase(), RecordRows);
        await pin.PhaseAsync(package, null, new FilesPhase(), [(Table, Full), ("annotation", Note1)]);
        await pin.FileAsync(Table, Full, "new_doc");
        await pin.FileAsync(Table, Full, "new_pic");
        await pin.StoredImageAsync(Table, Full, "new_pic");
        await pin.FileAsync(Table, BadCode, "new_doc");
        await pin.NoteBodyAsync(Note1);
        await pin.PhaseAsync(package, null, new PostProcessingPhase(), []);
        // A record written outside the migration scope: its audit rows show that the phases' "audit: none" is theirs.
        await pin.RowAsync(Table, await pin.AutoNumberAsync());

        var strict = new Dictionary<string, string> { ["strictLookups"] = "true" };
        var strictPackage = StrictPackage();
        await pin.PhaseAsync(strictPackage, strict, new RecordsPhase(), [("task", Task1), ("task", Task2)]);
        await pin.PhaseAsync(strictPackage, strict, new DeferredLookupsPhase(), [("task", Task1), ("task", Task2)]);
        AssertTwin("records.txt", pin.Normalized());
    }

    // ==== Security_is_todays ========================================================================================================

    private static MigrationRecord User(Guid id, string name, string? upn, Guid? oid, Guid bu, bool disabled = false) =>
        Record(id, [("fullname", new StringValue(name)), .. upn is null ? [] : new[] { ("domainname", (MigrationValue)new StringValue(upn)) },
            .. oid is { } o ? new[] { ("azureactivedirectoryobjectid", (MigrationValue)new GuidValue(o)) } : [],
            ("isdisabled", new BoolValue(disabled)), ("businessunitid", Ref("businessunit", bu))]);

    private static MigrationRecord Share(Guid id, Guid record, string table, Guid principal, string principalTable, int mask) => Record(id,
        ("objectid", new GuidValue(record)), ("objecttypecode", new StringValue(table)), ("principalid", new GuidValue(principal)),
        ("principaltypecode", new StringValue(principalTable)), ("accessrightsmask", new IntValue(mask)));

    /// <summary>
    /// The security package: business units listed child first, a user of each mapping action (and one mapped onto the administrator),
    /// teams of each type, memberships, roles and profiles (granted, unknown, skipped for the mapped user), records of a user and of a
    /// team owner, N:N pairs on two tables and on one table (written, with a missing record, unreadable, of a relationship the
    /// organization lacks), and shares of user- and team-owned records, of a row that cannot be shared and of a missing record.
    /// </summary>
    private string SecurityPackage(MigrationPhaseHarness h)
    {
        var store = h.App.Services.GetRequiredService<IMetadataStore>();
        var account = (ManyToManyRelationshipMetadata)store.GetRelationship("new_migtwin_account")!;
        var self = (ManyToManyRelationshipMetadata)store.GetRelationship("new_migtwin_self")!;
        return Build(_root, p => p
            .Security("businessunit", "businessunitid",
                Record(BuGrand, ("name", new StringValue("Contoso Sales West")), ("parentbusinessunitid", Ref("businessunit", BuChild))),
                Record(BuChild, ("name", new StringValue("Contoso Sales")), ("parentbusinessunitid", Ref("businessunit", SrcRoot))),
                Record(SrcRoot, ("name", new StringValue("Contoso"))))
            .Security("systemuser", "systemuserid",
                Record(SysUser, ("fullname", new StringValue("SYSTEM")), ("businessunitid", Ref("businessunit", SrcRoot))),
                User(Ada, "Ada Example", "ada@example.com", AdaOid, BuChild),
                User(Bruno, "Bruno Example", "bruno@example.com", BrunoSourceOid, SrcRoot),
                User(Carla, "Carla Example", "carla@example.com", null, BuGrand),
                User(Dario, "Dario Example", "dario@example.com", DarioOid, SrcRoot),
                User(Elena, "Elena Example", "elena@example.com", ElenaOid, SrcRoot),
                User(Franco, "Franco Example", "franco@example.com", FrancoOid, SrcRoot, disabled: true))
            .Security("team", "teamid",
                Record(OwnerTeam, ("name", new StringValue("Sales team")), ("teamtype", new OptionValue(0)), ("businessunitid", Ref("businessunit", BuChild)),
                    ("administratorid", Ref("systemuser", Ada))),
                Record(GroupTeam, ("name", new StringValue("Group team")), ("teamtype", new OptionValue(2)), ("businessunitid", Ref("businessunit", SrcRoot)),
                    ("administratorid", Ref("systemuser", Ada)), ("azureactivedirectoryobjectid", new GuidValue(AdaOid))),
                Record(AadTeam, ("name", new StringValue("Security group team")), ("teamtype", new OptionValue(3)), ("businessunitid", Ref("businessunit", SrcRoot)),
                    ("administratorid", Ref("systemuser", Ada))),
                Record(AccessTeam, ("name", new StringValue("Access team")), ("teamtype", new OptionValue(1)), ("businessunitid", Ref("businessunit", SrcRoot)),
                    ("administratorid", Ref("systemuser", Ada))))
            .Security("teammembership", "teammembershipid",
                Record(Links[0], ("teamid", new GuidValue(OwnerTeam)), ("systemuserid", new GuidValue(Ada))),
                Record(Links[1], ("teamid", new GuidValue(GroupTeam)), ("systemuserid", new GuidValue(Carla))),
                Record(Links[2], ("teamid", new GuidValue(AccessTeam)), ("systemuserid", new GuidValue(Dario))),
                Record(Links[3], ("teamid", new GuidValue(OwnerTeam)), ("systemuserid", new GuidValue(Elena))))
            .Security("role", "roleid",
                Record(AdminRole, ("name", new StringValue("Administrator (renamed)")), ("roletemplateid", Ref("role", AdministratorTemplate))),
                Record(BasicRole, ("name", new StringValue("basic user"))),
                Record(InventedRole, ("name", new StringValue("Invented role"))))
            .Security("systemuserroles", "systemuserroleid",
                Record(Links[4], ("systemuserid", new GuidValue(Ada)), ("roleid", new GuidValue(AdminRole))),
                Record(Links[5], ("systemuserid", new GuidValue(Carla)), ("roleid", new GuidValue(BasicRole))),
                Record(Links[6], ("systemuserid", new GuidValue(Dario)), ("roleid", new GuidValue(InventedRole))),
                Record(Links[7], ("systemuserid", new GuidValue(Elena)), ("roleid", new GuidValue(BasicRole))))
            .Security("teamroles", "teamroleid",
                Record(Links[8], ("teamid", new GuidValue(GroupTeam)), ("roleid", new GuidValue(BasicRole))))
            .Security("systemuserprofiles", "systemuserprofileid",
                Record(Links[9], ("systemuserid", new GuidValue(Ada)), ("fieldsecurityprofileid", new GuidValue(Profile))),
                Record(Links[10], ("systemuserid", new GuidValue(Carla)), ("fieldsecurityprofileid", new GuidValue(ProfileMissing))),
                Record(Links[11], ("systemuserid", new GuidValue(Elena)), ("fieldsecurityprofileid", new GuidValue(Profile))))
            .Security("teamprofiles", "teamprofileid",
                Record(Links[12], ("teamid", new GuidValue(OwnerTeam)), ("fieldsecurityprofileid", new GuidValue(Profile))))
            .Table("account", "accountid",
            [
                Record(AccUser, ("name", new StringValue("Owned by a user")), ("ownerid", Ref("systemuser", Ada))),
                Record(AccTeam, ("name", new StringValue("Owned by a team")), ("ownerid", Ref("team", OwnerTeam))),
            ])
            .Table(Table, "new_migtwinid",
            [
                Record(Twin1, ("new_name", new StringValue("Twin one")), ("ownerid", Ref("systemuser", Ada))),
                Record(Twin2, ("new_name", new StringValue("Twin two")), ("ownerid", Ref("systemuser", Carla))),
            ])
            .Relationship("new_migtwin_account",
            [
                Record(Links[13], (account.Entity1IntersectAttribute!, new GuidValue(Twin1)), (account.Entity2IntersectAttribute!, new GuidValue(AccUser))),
                Record(Links[14], (account.Entity1IntersectAttribute!, new GuidValue(Twin1)), (account.Entity2IntersectAttribute!, new GuidValue(AccMissing))),
                Record(Links[15], (account.Entity1IntersectAttribute!, new GuidValue(Twin2))),
            ])
            .Relationship("new_migtwin_self",
            [
                Record(Links[16], (self.Entity1IntersectAttribute!, new GuidValue(Twin1)), (self.Entity2IntersectAttribute!, new GuidValue(Twin2))),
            ])
            .Relationship("new_invented_nn", [])
            .Security("principalobjectaccess", "principalobjectaccessid",
                Share(Links[17], AccUser, "account", Ada, "systemuser", 3),
                Share(Links[18], AccTeam, "account", Carla, "systemuser", 0x20 | 0x1),
                Share(Links[19], Twin1, Table, OwnerTeam, "team", 0x80000 | 0x1),
                Share(Links[20], Ada, "systemuser", Carla, "systemuser", 1),
                Share(Links[21], AccMissing, "account", Ada, "systemuser", 1),
                Share(Links[22], AccUser, "account", Carla, "systemuser", 0)));
    }

    /// <summary>The users mapping of the security package's run.</summary>
    private static Dictionary<string, string> SecurityOptions(Guid admin)
    {
        var users = new JsonObject
        {
            ["users"] = new JsonArray(
                new JsonObject { ["id"] = Ada.ToString(), ["action"] = "entra" },
                new JsonObject { ["id"] = Bruno.ToString(), ["action"] = "entra-remap", ["objectid"] = BrunoOid.ToString() },
                new JsonObject { ["id"] = Carla.ToString(), ["action"] = "local", ["username"] = "carla" },
                new JsonObject { ["id"] = Dario.ToString(), ["action"] = "stub" },
                new JsonObject { ["id"] = Elena.ToString(), ["action"] = "existing", ["target"] = admin.ToString() }),
        };
        return new Dictionary<string, string> { ["users"] = UserMapping.Parse(users).ToJson().ToJsonString() };
    }

    private static readonly (string Table, Guid Id)[] SecurityRows =
    [
        ("businessunit", BuChild), ("businessunit", BuGrand), ("systemuser", Ada), ("systemuser", Bruno), ("systemuser", Carla), ("systemuser", Dario),
        ("systemuser", Elena), ("systemuser", Franco), ("team", OwnerTeam), ("team", GroupTeam), ("team", AadTeam), ("team", AccessTeam),
    ];

    /// <summary>
    /// <c>security.txt</c>: the security, records, N:N and sharing phases on <see cref="SecurityPackage"/>, each followed by the rows of
    /// the business units, users and teams, the security links (members, roles, profiles), the N:N rows, the shares, their audit rows
    /// and the ledger. The pins' table has an N:N relationship with <c>account</c> and one with itself, and the organization a field
    /// security profile with the package's id.
    /// </summary>
    [Fact]
    public async Task Security_is_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        await pin.TwinTableAsync();
        await pin.RelationshipsAsync();
        await pin.ProfileAsync();
        await pin.AuditOnAsync("account", Table, "systemuser", "businessunit", "team");
        var package = SecurityPackage(pin.H);
        var options = SecurityOptions(await pin.H.AdminIdAsync());
        await pin.PhaseAsync(package, options, new SecurityPhase(), SecurityRows);
        await pin.LinksAsync();
        await pin.PhaseAsync(package, options, new RecordsPhase(), [("account", AccUser), ("account", AccTeam), (Table, Twin1), (Table, Twin2)]);
        await pin.PhaseAsync(package, options, new RelationshipsPhase(), []);
        await pin.IntersectAsync("new_migtwin_account");
        await pin.IntersectAsync("new_migtwin_self");
        await pin.PhaseAsync(package, options, new SharingPhase(), [("team", AccessTeam)]);
        await pin.LinksAsync();
        await pin.SharesAsync();
        AssertTwin("security.txt", pin.Normalized());
    }

    // ==== Logic_is_todays ===========================================================================================================

    /// <summary>The two plug-in steps of the fixture solution: the first enabled, the second disabled in this pin's copy of the file.</summary>
    private static readonly Guid StepOn = Guid.Parse("6b1c3f4e-1a2b-4c3d-8e9f-0a1b2c3d4e21"), StepOff = Guid.Parse("6b1c3f4e-1a2b-4c3d-8e9f-0a1b2c3d4e22");

    /// <summary>The fixture solution with its second step disabled.</summary>
    private static byte[] FixtureWithDisabledStep() => SolutionFixtureZip.Build(customizations: doc =>
    {
        var step = doc.Descendants("SdkMessageProcessingStep")
            .Single(s => (string?)s.Attribute("SdkMessageProcessingStepId") == "{" + StepOff + "}");
        step.Element("StateCode")!.Value = "1";
        step.Element("StatusCode")!.Value = "2";
    });

    /// <summary>
    /// <c>logic.txt</c>: the schema phase imports the fixture solution (an enabled and a disabled step) and a solution of three
    /// processes (two activated, one draft), and switches their logic off (<c>BusinessLogicSwitch.SwitchOffAsync</c>); a solution whose
    /// import was recorded as started but not done is switched off at finalize (<c>SwitchOffPendingAsync</c>, twice); then
    /// <c>BusinessLogicActivation.ActivateAsync</c> as a dry run, on a list with an unknown id, on a list, on all with an item already
    /// on and one gone, and on all again with an item the database refuses (its transaction rolled back). Each is followed by the
    /// states of the steps and processes, their audit rows, the ledger and the results.
    /// </summary>
    [Fact]
    public async Task Logic_is_todays()
    {
        await using var pin = await Pin.StartAsync(fx);
        await pin.AuditOnAsync("sdkmessageprocessingstep", "workflow");
        var on = new TestProcess("MigTwinOn", "background-wait", StateCode: 1);
        var gone = new TestProcess("MigTwinGone", "background-wait", StateCode: 1);
        var draft = new TestProcess("MigTwinDraft", "background-wait", StateCode: 0);
        var late = new TestProcess("MigTwinLate", "background-wait", StateCode: 1);
        pin.Name(on.Id, "{processon}");
        pin.Name(gone.Id, "{processgone}");
        pin.Name(draft.Id, "{processdraft}");
        pin.Name(late.Id, "{processlate}");
        pin.Name(StepOn, "{stepon}");
        pin.Name(StepOff, "{stepoff}");
        var package = Build(_root, p => p
            .Solution(SolutionFixtureZip.FixtureName, FixtureWithDisabledStep(), order: 1)
            .Solution("xvmigtwinwf", WorkflowSolutionBuilder.Build("xvmigtwinwf", on, gone, draft), order: 2)
            .Solution("xvmigtwinlate", WorkflowSolutionBuilder.Build("xvmigtwinlate", late), order: 3));
        Guid[] items = [StepOn, StepOff, on.Id, gone.Id, draft.Id, late.Id];

        await pin.PhaseAsync(package, null, new SchemaPhase(), []);
        await pin.LogicStateAsync(items);

        // The last solution's import committed but the run stopped before its switch-off: its process is on, its done mark missing.
        await pin.ExecAsync("DELETE FROM meta.migration_chunk WHERE runid = @run AND entry = 'schema/solution/xvmigtwinlate'", ("@run", pin.H.RunId));
        await pin.ActivateProcessAsync(late.Id);
        await pin.CaseAsync("SwitchOffPendingAsync", async () =>
            "switched off: " + await BusinessLogicSwitch.SwitchOffPendingAsync(pin.Services, pin.H.RunId, default));
        await pin.LogicStateAsync(items);
        await pin.CaseAsync("SwitchOffPendingAsync again", async () =>
            "switched off: " + await BusinessLogicSwitch.SwitchOffPendingAsync(pin.Services, pin.H.RunId, default));
        await pin.DeactivatedAsync();

        var caller = await TestServices.CallerAsync(pin.Services, fx.AdminObjectId);
        Task<string> ActivateAsync(IReadOnlyCollection<Guid>? ids, bool dryRun) => Results(() =>
            BusinessLogicActivation.ActivateAsync(pin.Services, caller, pin.H.RunId, ids, dryRun, default));
        await pin.CaseAsync("ActivateAsync all, dry run", () => ActivateAsync(null, true));
        await pin.LogicStateAsync(items);
        await pin.CaseAsync("ActivateAsync a list with an unknown id", () => ActivateAsync([StepOn, Unmapped], false));
        await pin.DeactivatedAsync();
        await pin.CaseAsync("ActivateAsync a list", () => ActivateAsync([StepOn], false));
        await pin.LogicStateAsync(items);
        await pin.ExecAsync("DELETE FROM data.workflow WHERE workflowid = @id", ("@id", gone.Id));
        await pin.CaseAsync("ActivateAsync all (one already on, one gone)", () => ActivateAsync(null, false));
        await pin.LogicStateAsync(items);

        // An item the database refuses: its own transaction rolls back, the others go on.
        await pin.ExecAsync("UPDATE data.sdkmessageprocessingstep SET statecode = 1, statuscode = 2 WHERE sdkmessageprocessingstepid = @id", ("@id", StepOn));
        await pin.ExecAsync("UPDATE data.workflow SET statecode = 0, statuscode = 1 WHERE workflowid = @id", ("@id", on.Id));
        await pin.ExecAsync("UPDATE meta.migration_deactivated SET activatedon = NULL WHERE runid = @run", ("@run", pin.H.RunId));
        await pin.ExecAsync(TestProvider.IsPostgres
            ? $"""
              CREATE FUNCTION data.tr_migtwin_fail() RETURNS trigger LANGUAGE plpgsql AS $$
              BEGIN IF NEW.sdkmessageprocessingstepid = '{StepOn}' THEN RAISE EXCEPTION 'The database refused the update.'; END IF; RETURN NEW; END $$;
              CREATE TRIGGER tr_migtwin_fail AFTER UPDATE ON data.sdkmessageprocessingstep FOR EACH ROW EXECUTE FUNCTION data.tr_migtwin_fail();
              """
            : $"""
              CREATE TRIGGER data.tr_migtwin_fail ON data.sdkmessageprocessingstep AFTER UPDATE AS
              IF EXISTS (SELECT 1 FROM inserted WHERE sdkmessageprocessingstepid = '{StepOn}') THROW 50001, 'The database refused the update.', 1;
              """);
        await pin.CaseAsync("ActivateAsync all (the database refuses one)", () => ActivateAsync(null, false));
        await pin.LogicStateAsync(items);
        AssertTwin("logic.txt", pin.Normalized());
    }

    /// <summary>The results of an activation, or its exception's type and text.</summary>
    private static async Task<string> Results(Func<Task<List<ActivationResult>>> call)
    {
        try
        {
            var text = new StringBuilder("results:");
            foreach (var r in await call())
                text.Append("\n  ").Append(r.Table).Append(' ').Append(r.Id.ToString("D")).Append(' ').Append(CoreDump.Quote(r.Name)).Append(' ').Append(r.Action)
                    .Append(r.Message is null ? "" : ": " + DatabaseText(r.Message));
            return text.ToString();
        }
        catch (Exception ex) when (ex is MigrationRequestException)
        {
            return "throws " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    /// <summary>A database's refusal, written the same way on both engines (their texts frame the trigger's message differently).</summary>
    private static string DatabaseText(string message) =>
        message.Contains("The database refused the update.", StringComparison.Ordinal) ? "(the database's error) The database refused the update." : message;

    // ==== Verification_is_todays ====================================================================================================

    /// <summary>
    /// <c>verification.txt</c>: the verification phase after every phase of the records package (clean but for what the import left
    /// out), then after a direct change of one column of each value kind of a record, of its file and of a note body; then the
    /// verification phase after every phase of the security package.
    /// </summary>
    [Fact]
    public async Task Verification_is_todays()
    {
        string records;
        await using (var pin = await Pin.StartAsync(fx))
        {
            await pin.TwinTableAsync();
            var package = RecordsPackage();
            await pin.MarkAsync(RecordsPhase.PhaseOrder, "data/appointment/00001.jsonl.gz#0");
            await pin.RunQuietAsync(package, null, new SecurityPhase(), new RecordsPhase(), new RelationshipsPhase(), new DeferredLookupsPhase(),
                new SharingPhase(), new FilesPhase(), new PostProcessingPhase());
            pin.Line("##### the records package #####");
            await pin.PhaseAsync(package, null, new VerificationPhase(), []);

            var admin = TestServices.NewOrganizationService(pin.Services, fx.AdminObjectId);
            // The file of the record's file column is deleted (before the direct update, which then sets its modifiedon).
            await admin.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.DeleteFileRequest { FileId = (Guid)(await pin.H.ScalarAsync($"SELECT new_doc FROM data.{Table} WHERE new_migtwinid = @id", ("@id", Full)))! });
            await pin.ExecAsync($"""
                UPDATE data.{Table} SET new_name = 'Changed', new_memo = 'Changed memo', new_count = 43, new_amount = 1.5, new_ratio = 3.5,
                    new_price = 9.99, new_flag = @no, new_due = @due, new_day = @day, new_kind = 3, new_tags = '2', new_accountid = NULL,
                    ownerid = @admin, owninguser = @admin, new_strobjecttypecode = 'lead', new_intobjecttypecode = 1, new_mignum = 'MIG-09999',
                    modifiedon = @due
                WHERE new_migtwinid = @id
                """, ("@no", false), ("@due", new DateTime(2004, 5, 6, 7, 8, 9, DateTimeKind.Utc)), ("@day", new DateTime(2004, 5, 6, 0, 0, 0, DateTimeKind.Utc)),
                ("@admin", await pin.H.AdminIdAsync()), ("@id", Full));
            await pin.ExecAsync($"UPDATE data.{Table} SET new_customerid = NULL WHERE new_migtwinid = @id", ("@id", Full));
            await admin.ExecuteAsync(new UpdateRequest { Target = new Entity("annotation", Note1) { ["documentbody"] = Convert.ToBase64String("Another body"u8.ToArray()) } });
            await pin.ExecAsync("DELETE FROM meta.migration_chunk WHERE runid = @run AND entry LIKE 'verification/%'", ("@run", pin.H.RunId));
            pin.Line("##### the records package after direct changes #####");
            await pin.PhaseAsync(package, null, new VerificationPhase(), []);
            records = pin.Normalized();
        }

        await using (var pin = await Pin.StartAsync(fx))
        {
            await pin.TwinTableAsync();
            await pin.RelationshipsAsync();
            await pin.ProfileAsync();
            var package = SecurityPackage(pin.H);
            var options = SecurityOptions(await pin.H.AdminIdAsync());
            await pin.RunQuietAsync(package, options, new SecurityPhase(), new RecordsPhase(), new RelationshipsPhase(), new DeferredLookupsPhase(),
                new SharingPhase(), new FilesPhase(), new PostProcessingPhase());
            pin.Line("##### the security package #####");
            await pin.PhaseAsync(package, options, new VerificationPhase(), []);
            AssertTwin("verification.txt", records + pin.Normalized());
        }
    }

    // ==== Phases_name_no_sdk_type ===================================================================================================

    /// <summary>The phases of the import that are on the model; each one's source file is <c>src/Xrmd.Admin/Migration/Import/{name}.cs</c>.</summary>
    private static readonly Type[] ModelPhases =
    [
        typeof(PostProcessingPhase), typeof(RecordsPhase), typeof(BusinessLogicSwitch), typeof(BusinessLogicActivation),
        typeof(RelationshipsPhase), typeof(SharingPhase), typeof(ImportValueMapper), typeof(ImportValueException), typeof(ImportRecordBuilder),
        typeof(BuiltRecord), typeof(HeldLookup), typeof(ImportRecordWriter), typeof(DeferredLookupsPhase), typeof(SecurityPhase), typeof(FilesPhase),
        typeof(VerificationPhase),
    ];

    // The types of ModelPhases declared in a source file named after another type.
    private static readonly Dictionary<Type, string> SourceFileOf = new()
    {
        [typeof(ImportValueException)] = nameof(ImportValueMapper),
        [typeof(BuiltRecord)] = nameof(ImportRecordBuilder),
        [typeof(HeldLookup)] = nameof(ImportRecordBuilder),
    };

    /// <summary>
    /// The phases on the model: the members of each type of <see cref="ModelPhases"/> and of its nested types (compiler-generated ones,
    /// closures and state machines included; base types, interfaces, fields, properties, constructor parameters, method returns and
    /// parameters, generic arguments included) name no type of an SDK namespace, and its source file uses no SDK namespace and no <c>Xrmd.Metadata.Sdk</c>,
    /// outside comments and string literals (the rule of <c>SdkUsageTests</c>). No source file of the import other than
    /// <c>SchemaDeltaApplier.cs</c> uses an SDK namespace.
    /// </summary>
    [Fact]
    public void Phases_name_no_sdk_type()
    {
        var found = new List<string>();
        var root = Path.Combine(CoreDump.RepositoryRoot(), "src", "Xrmd.Admin", "Migration", "Import");
        foreach (var type in ModelPhases)
        {
            found.AddRange(SdkTypesNamedBy(type));
            var file = SourceFileOf.GetValueOrDefault(type, type.Name) + ".cs";
            var code = WithoutComments(System.IO.File.ReadAllText(Path.Combine(root, file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)) found.Add($"{file}: uses an SDK namespace");
            if (MetadataSdk.IsMatch(code)) found.Add($"{file}: uses Xrmd.Metadata.Sdk");
        }
        found.Should().BeEmpty();
        var counted = Directory.GetFiles(root, "*.cs")
            .Where(f => WithoutComments(System.IO.File.ReadAllText(f)) is var code && (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code)))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        counted.Should().BeSubsetOf(["SchemaDeltaApplier.cs"]);
    }

    // The SDK views of the metadata (Xrmd.Metadata.Sdk), by a using or a qualified name.
    internal static readonly Regex MetadataSdk = new(@"\bXrmd\.Metadata\.Sdk\b", RegexOptions.CultureInvariant);

    private const string SdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse)";

    // using X; global using X; using A = X...; using static X...; each optionally with global:: (the rule of SdkUsageTests).
    internal static readonly Regex SdkUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + SdkNamespace + @"\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // A fully qualified member of an SDK namespace anywhere in the code (the rule of SdkUsageTests).
    internal static readonly Regex SdkQualifiedName = new(@"\b" + SdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);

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

    /// <summary>
    /// <paramref name="text"/> with every <c>//</c> (also <c>///</c>) and <c>/* */</c> comment and every string and character literal
    /// blanked out, line breaks kept (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    internal static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();

        static void Blank(StringBuilder result, string text, int start, int end)
        {
            result.Append(' ');
            foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
        }
    }

    // ==== the printer ===============================================================================================================

    /// <summary>
    /// A value by kind with its CLR type, the same text for an SDK value and its model twin: <c>money</c>, <c>choice</c>,
    /// <c>choices</c>, <c>reference</c>, <c>records</c> and <c>record</c> for the SDK values and the model values of the same kind; the
    /// CLR type's name for the others. <paramref name="order"/>, when given: the records of a collection in the order of their text as
    /// it gives it (a collection read back from the database comes in the database's order, with ids made by the server).
    /// </summary>
    internal static string Show(object? value, Func<string, string>? order = null) => value switch
    {
        null => "null",
        _ when ReferenceEquals(value, ImportValueMapper.Skip) => "skip",
        string s => "String " + CoreDump.Quote(s),
        Guid g => "Guid " + g.ToString("D"),
        bool b => "Boolean " + (b ? "true" : "false"),
        int i => "Int32 " + i.ToString(CultureInfo.InvariantCulture),
        long l => "Int64 " + l.ToString(CultureInfo.InvariantCulture),
        decimal m => "Decimal " + m.ToString(CultureInfo.InvariantCulture),
        double x => "Double " + x.ToString("R", CultureInfo.InvariantCulture),
        DateTime d => "DateTime " + d.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture) + " (" + d.Kind + ")",
        byte[] bytes => "Byte[] " + bytes.Length.ToString(CultureInfo.InvariantCulture) + " bytes, sha256 " + Convert.ToHexString(SHA256.HashData(bytes))[..16],
        Money m => "money Decimal " + m.Value.ToString(CultureInfo.InvariantCulture),
        ModelMoney m => "money Decimal " + m.Value.ToString(CultureInfo.InvariantCulture),
        OptionSetValue o => "choice Int32 " + o.Value.ToString(CultureInfo.InvariantCulture),
        ChoiceValue c => "choice Int32 " + c.Value.ToString(CultureInfo.InvariantCulture),
        OptionSetValueCollection c => Choices(c.Select(o => (int?)o?.Value)),
        ChoiceValues c => Choices(c.Select(o => (int?)o?.Value)),
        EntityReference r => Reference(r.LogicalName, r.Id, r.Name),
        RecordReference r => Reference(r.LogicalName, r.Id, r.Name),
        EntityCollection c => Collection(c.EntityName, c.Entities.Select(e => Show(e, order)), order),
        RecordCollection c => Collection(c.EntityName, c.Records.Select(e => Show(e, order)), order),
        Entity e => RecordText(e.LogicalName, e.Id, e.Attributes.Select(a => (a.Key, (object?)a.Value)), order),
        ModelRecord r => RecordText(r.LogicalName, r.Id, r.Attributes.Select(a => (a.Key, a.Value)), order),
        Enum e => "enum " + e + " (" + Convert.ToInt64(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + ")",
        _ => value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static string Choices(IEnumerable<int?> values) =>
        "choices [" + string.Join(", ", values.Select(v => v is { } n ? "Int32 " + n.ToString(CultureInfo.InvariantCulture) : "null")) + "]";

    private static string Reference(string? table, Guid id, string? name) =>
        "reference " + (table ?? "(no table)") + " " + id.ToString("D") + (name is null ? "" : " name " + CoreDump.Quote(name));

    private static string Collection(string? table, IEnumerable<string> records, Func<string, string>? order) =>
        "records " + (table ?? "(no table)") + " [" + string.Join(", ", order is null ? records : records.OrderBy(order, StringComparer.Ordinal)) + "]";

    private static string RecordText(string? table, Guid id, IEnumerable<(string Key, object? Value)> values, Func<string, string>? order) =>
        "record " + (table ?? "(no table)") + " " + id.ToString("D") + " {" +
        string.Join(", ", values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Key + ": " + Show(v.Value, order))) + "}";

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/migration-import-twin/{name}</c>: a missing file is written once and the
    /// test fails; an existing file is never rewritten.
    /// </summary>
    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    // ==== the pin ===================================================================================================================

    /// <summary>
    /// A harness on a database of its own and the file a test writes: the pins' fixed ids and the organization's own rows named,
    /// auditing on for the tables the phases write (set back on dispose), the rows, audit rows and ledger rows each phase leaves.
    /// </summary>
    private sealed class Pin : IAsyncDisposable
    {
        private static readonly Regex GuidPattern = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        private static readonly Regex TimestampPattern = new("Timestamp=[0-9]+");
        private static readonly Regex DatePattern = new("([0-9]{4})-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})?");

        private readonly StringBuilder _file = new();
        private readonly List<(Guid Id, string Name)> _names = [.. Named, (Bulk[0], "{bulkfirst}"), (Bulk[^1], "{bulklast}")];
        private readonly HashSet<Guid> _audits = [];
        private readonly HashSet<string> _chunks = new(StringComparer.Ordinal);
        private readonly List<(string Table, bool On)> _auditBefore = [];
        private bool? _organizationAudit;
        private int _issues, _deferred;

        private Pin(MigrationPhaseHarness h, XrmdFixture fx)
        {
            H = h;
            Fx = fx;
        }

        public MigrationPhaseHarness H { get; }

        public XrmdFixture Fx { get; }

        public IServiceProvider Services => H.App.Services;

        public IMetadataStore Store => Services.GetRequiredService<IMetadataStore>();

        public OrganizationService Admin => TestServices.NewOrganizationService(Services, Fx.AdminObjectId);

        /// <summary>A harness on a database of its own, with the organization's own rows named.</summary>
        public static async Task<Pin> StartAsync(XrmdFixture fx)
        {
            var pin = new Pin(MigrationPhaseHarness.Start(fx), fx);
            var h = pin.H;
            pin.Name(await h.AdminIdAsync(), "{admin}");
            pin.Name(fx.AdminObjectId, "{adminoid}");
            pin.Name(h.RunId, "{run}");
            pin.Name((Guid)(await h.ScalarAsync("SELECT organizationid FROM data.organization"))!, "{organization}");
            pin.Name((Guid)(await h.ScalarAsync("SELECT basecurrencyid FROM data.organization"))!, "{basecurrency}");
            var root = (Guid)(await h.ScalarAsync("SELECT businessunitid FROM data.businessunit WHERE parentbusinessunitid IS NULL"))!;
            pin.Name(root, "{root}");
            if (await h.ScalarAsync($"SELECT teamid FROM data.team WHERE businessunitid = @bu AND isdefault = {TestSql.True}", ("@bu", root)) is Guid team)
                pin.Name(team, "{rootteam}");
            await using (var conn = await TestProvider.OpenAsync(h.ConnectionString))
            await using (var scope = pin.Services.CreateAsyncScope())
                pin.Name(await scope.ServiceProvider.GetRequiredService<CoreOperations>().SystemUserIdAsync(new DataSession(conn, null), default), "{system}");
            foreach (var (name, role) in new[] { ("{adminrole}", "System Administrator"), ("{basicrole}", "Basic User") })
                if (await h.ScalarAsync("SELECT roleid FROM data.role WHERE name = @name AND businessunitid = @bu", ("@name", role), ("@bu", root)) is Guid id)
                    pin.Name(id, name);
            return pin;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_organizationAudit is { } organization) await SetAuditAsync(organization, _auditBefore);
            }
            finally
            {
                await H.DisposeAsync();
            }
        }

        /// <summary>Names <paramref name="id"/> <paramref name="name"/> in the file (an id named once keeps its first name).</summary>
        public void Name(Guid id, string name) => _names.Add((id, name));

        public void Line(string text) => _file.Append(text).Append('\n');

        public Task<int> ExecAsync(string sql, params (string Name, object? Value)[] parameters) => TestSql.ExecAsync(H.ConnectionString, sql, parameters);

        // ---- the organization -----------------------------------------------------------------------------------------------------

        /// <summary>
        /// The pins' table <c>new_migtwin</c>: a text primary name, a memo, whole numbers, a decimal, a double and a money column with a
        /// precision, a yes/no column, a date and time and a date only, a choice, a multi-select, an auto-number text, a text and a
        /// whole number object type code, a file, an image, a lookup to <c>account</c>, a customer and a lookup to itself.
        /// </summary>
        public async Task TwinTableAsync()
        {
            var admin = Admin;
            await admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = TestHelpers.Entity(Table, "new_MigTwin", "Migration twin"),
                PrimaryAttribute = new StringAttributeMetadata { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = TestHelpers.Label("Name") },
            });
            Task Column(AttributeMetadata column) => admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Table, Attribute = column });
            await Column(new MemoAttributeMetadata { LogicalName = "new_memo", SchemaName = "new_Memo", MaxLength = 2000 });
            await Column(new IntegerAttributeMetadata { LogicalName = "new_count", SchemaName = "new_Count" });
            await Column(new DecimalAttributeMetadata { LogicalName = "new_amount", SchemaName = "new_Amount", Precision = 2 });
            await Column(new DoubleAttributeMetadata { LogicalName = "new_ratio", SchemaName = "new_Ratio", Precision = 2 });
            await Column(new MoneyAttributeMetadata { LogicalName = "new_price", SchemaName = "new_Price", Precision = 2, PrecisionSource = 0 });
            await Column(new BooleanAttributeMetadata
            {
                LogicalName = "new_flag", SchemaName = "new_Flag",
                OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(TestHelpers.Label("Yes"), 1), new OptionMetadata(TestHelpers.Label("No"), 0)),
            });
            await Column(new DateTimeAttributeMetadata
            {
                LogicalName = "new_due", SchemaName = "new_Due", Format = DateTimeFormat.DateAndTime, DateTimeBehavior = DateTimeBehavior.UserLocal,
            });
            await Column(new DateTimeAttributeMetadata
            {
                LogicalName = "new_day", SchemaName = "new_Day", Format = DateTimeFormat.DateOnly, DateTimeBehavior = DateTimeBehavior.DateOnly,
            });
            await Column(new PicklistAttributeMetadata
            {
                LogicalName = "new_kind", SchemaName = "new_Kind",
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("One"), 1), new OptionMetadata(TestHelpers.Label("Two"), 2),
                    new OptionMetadata(TestHelpers.Label("Three"), 3)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
            });
            await Column(new MultiSelectPicklistAttributeMetadata
            {
                LogicalName = "new_tags", SchemaName = "new_Tags",
                OptionSet = new OptionSetMetadata([new OptionMetadata(TestHelpers.Label("Red"), 1), new OptionMetadata(TestHelpers.Label("Green"), 2),
                    new OptionMetadata(TestHelpers.Label("Blue"), 3)]) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
            });
            await Column(new StringAttributeMetadata { LogicalName = "new_mignum", SchemaName = "new_MigNum", MaxLength = 100, AutoNumberFormat = "MIG-{SEQNUM:5}" });
            await Column(new StringAttributeMetadata { LogicalName = "new_strobjecttypecode", SchemaName = "new_StrObjectTypeCode", MaxLength = 100 });
            await Column(new IntegerAttributeMetadata { LogicalName = "new_intobjecttypecode", SchemaName = "new_IntObjectTypeCode" });
            await Column(new FileAttributeMetadata { LogicalName = "new_doc", SchemaName = "new_Doc", MaxSizeInKB = 32768 });
            await Column(new ImageAttributeMetadata { LogicalName = "new_pic", SchemaName = "new_Pic" });
            await admin.ExecuteAsync(new CreateOneToManyRequest
            {
                OneToManyRelationship = new OneToManyRelationshipMetadata
                {
                    SchemaName = "new_account_new_migtwin", ReferencedEntity = "account", ReferencingEntity = Table,
                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                },
                Lookup = new LookupAttributeMetadata { LogicalName = "new_accountid", SchemaName = "new_AccountId" },
            });
            await admin.ExecuteAsync(new CreateOneToManyRequest
            {
                OneToManyRelationship = new OneToManyRelationshipMetadata
                {
                    SchemaName = "new_migtwin_parent", ReferencedEntity = Table, ReferencingEntity = Table,
                    CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                },
                Lookup = new LookupAttributeMetadata { LogicalName = "new_parentid", SchemaName = "new_ParentId" },
            });
            await admin.ExecuteAsync(new CreateCustomerRelationshipsRequest
            {
                Lookup = new LookupAttributeMetadata { LogicalName = "new_customerid", SchemaName = "new_CustomerId" },
                OneToManyRelationships =
                [
                    new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_migtwin_customer_account", ReferencingEntity = Table, ReferencedEntity = "account",
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                    new OneToManyRelationshipMetadata
                    {
                        SchemaName = "new_migtwin_customer_contact", ReferencingEntity = Table, ReferencedEntity = "contact",
                        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
                    },
                ],
            });
        }

        /// <summary>The N:N relationships of the pins' table: with <c>account</c>, and with itself.</summary>
        public async Task RelationshipsAsync()
        {
            foreach (var (schema, other) in new[] { ("new_migtwin_account", "account"), ("new_migtwin_self", Table) })
                await Admin.ExecuteAsync(new CreateManyToManyRequest
                {
                    ManyToManyRelationship = new ManyToManyRelationshipMetadata { SchemaName = schema, Entity1LogicalName = Table, Entity2LogicalName = other },
                    IntersectEntitySchemaName = schema,
                });
        }

        /// <summary>A field security profile of the organization with the package's id.</summary>
        public Task ProfileAsync() => Admin.CreateAsync(new Entity("fieldsecurityprofile", Profile) { ["name"] = "Migration twin profile" });

        /// <summary>Activates the process <paramref name="id"/> as the administrator would.</summary>
        public async Task ActivateProcessAsync(Guid id)
        {
            await using var scope = Services.CreateAsyncScope();
            await using var conn = await TestProvider.OpenAsync(H.ConnectionString);
            await using var tx = await conn.BeginTransactionAsync();
            var caller = await TestServices.CallerAsync(Services, Fx.AdminObjectId);
            await scope.ServiceProvider.GetRequiredService<WorkflowActivation>().ActivateAsync(new DataSession(conn, tx), caller, id, default);
            await tx.CommitAsync();
        }

        /// <summary>Records <paramref name="entry"/> as a committed sub-chunk of the run (a run resumed after it).</summary>
        public async Task MarkAsync(int phase, string entry)
        {
            var factory = Services.GetRequiredService<IDbConnectionFactory>();
            var store = new MigrationRunStore(factory);
            if (await store.GetRunAsync(H.RunId, default) is null)
                await store.CreateRunAsync(new MigrationRunRow(H.RunId, null, "resumed", MigrationRunStates.Running, 0, "{}", null, null,
                    await H.AdminIdAsync(), DateTime.UtcNow, DateTime.UtcNow, null, null), default);
            await using var conn = await factory.OpenAsync(default);
            await store.MarkChunkAsync(H.RunId, phase, entry, 1, 0, new DataSession(conn, null), default);
        }

        // ---- auditing -------------------------------------------------------------------------------------------------------------

        /// <summary>Auditing on for the organization and <paramref name="tables"/> (set back on dispose); the file says what each reads back.</summary>
        public async Task AuditOnAsync(params string[] tables)
        {
            _organizationAudit = Convert.ToBoolean(await H.ScalarAsync("SELECT isauditenabled FROM data.organization"), CultureInfo.InvariantCulture);
            foreach (var table in tables) _auditBefore.Add((table, Store.GetTable(table)?.IsAuditEnabled?.Value ?? false));
            Line("auditing: " + await SetAuditAsync(true, tables.Select(t => (t, true))));
        }

        private async Task<string> SetAuditAsync(bool organization, IEnumerable<(string Table, bool On)> tables)
        {
            var admin = Admin;
            var id = (Guid)(await H.ScalarAsync("SELECT organizationid FROM data.organization"))!;
            await admin.UpdateAsync(new Entity("organization", id) { ["isauditenabled"] = organization });
            var text = new StringBuilder("organization ").Append(organization ? "on" : "off");
            foreach (var (table, on) in tables)
            {
                string result;
                try
                {
                    await admin.ExecuteAsync(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = table, IsAuditEnabled = new BooleanManagedProperty(on) } });
                    result = Store.GetTable(table)?.IsAuditEnabled?.Value ?? false ? "on" : "off";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = "cannot be set (" + ex.GetType().Name + ": " + ex.Message + ")";
                }
                text.Append(", ").Append(table).Append(' ').Append(result);
            }
            return text.ToString();
        }

        // ---- phases and cases -----------------------------------------------------------------------------------------------------

        /// <summary>Runs <paramref name="phases"/> and writes nothing of them.</summary>
        public async Task RunQuietAsync(string package, IReadOnlyDictionary<string, string>? options, params IMigrationPhase[] phases)
        {
            await H.RunAsync(package, options, phases);
            await LedgerAsync(write: false);
        }

        /// <summary>Runs <paramref name="phase"/> and writes its outcome, the rows of <paramref name="rows"/>, their audit rows and the ledger.</summary>
        public async Task PhaseAsync(string package, IReadOnlyDictionary<string, string>? options, IMigrationPhase phase, (string Table, Guid Id)[] rows)
        {
            Line($"=== phase {phase.Order} {phase.Name} ===");
            try
            {
                await H.RunAsync(package, options, phase);
                Line("completed");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Line("throws " + ex.GetType().Name + ": " + ex.Message);
            }
            foreach (var (table, id) in rows) await RowAsync(table, id);
            await LedgerAsync(write: true);
        }

        /// <summary>A case whose answer is written, then the ledger.</summary>
        public async Task CaseAsync(string title, Func<Task<string>> call)
        {
            Line($"=== {title} ===");
            Line(await call());
            await LedgerAsync(write: true);
        }

        // ---- rows -----------------------------------------------------------------------------------------------------------------

        /// <summary>The row read back with the core's <c>RetrieveImageAsync</c>, its columns by name, then its audit rows.</summary>
        public async Task RowAsync(string table, Guid id)
        {
            await using var scope = Services.CreateAsyncScope();
            await using var conn = await TestProvider.OpenAsync(H.ConnectionString);
            var record = await scope.ServiceProvider.GetRequiredService<CoreOperations>()
                .RetrieveImageAsync(new RecordReference { LogicalName = table, Id = id }, null, new DataSession(conn, null), default);
            if (record is null)
            {
                Line($"row {table} {id:D}: none");
                return;
            }
            Line($"row {table} {id:D}:");
            foreach (var (name, value) in record.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
                Line("  " + name + ": " + (Masked(name) ? value?.GetType().Name + " {masked}" : Show(value, Normalize)));
            await AuditAsync(id);
        }

        /// <summary>A column whose value is the time of the run: a row version, a file's or an image's timestamp.</summary>
        private static bool Masked(string column) => column == "versionnumber" || column.EndsWith("_timestamp", StringComparison.Ordinal);

        /// <summary>The number of rows of <paramref name="table"/>.</summary>
        public async Task CountAsync(string table) =>
            Line($"rows of {table}: " + Convert.ToInt64(await H.ScalarAsync($"SELECT COUNT(*) FROM data.{table}"), CultureInfo.InvariantCulture)
                .ToString(CultureInfo.InvariantCulture));

        /// <summary>The file of a file or image column, read through the file column service: its name, size, type and content.</summary>
        public async Task FileAsync(string table, Guid id, string column)
        {
            await using var scope = Services.CreateAsyncScope();
            var files = scope.ServiceProvider.GetRequiredService<FileColumnService>();
            var caller = await TestServices.CallerAsync(Services, Fx.AdminObjectId);
            await using var conn = await TestProvider.OpenAsync(H.ConnectionString);
            var s = new DataSession(conn, null);
            var text = new StringBuilder($"file {table} {id:D} {column}: ");
            try
            {
                var (token, size, name, _) = await files.InitializeDownloadAsync(caller, new RecordReference { LogicalName = table, Id = id }, column, s, default);
                using var content = new MemoryStream();
                for (long offset = 0; offset < size; offset += FileColumnService.MaxBlockSize)
                {
                    await using var block = await files.DownloadBlockAsync(caller, token, offset, Math.Min(FileColumnService.MaxBlockSize, size - offset), s, default);
                    await block.CopyToAsync(content);
                }
                await files.EndDownloadAsync(caller, token);
                text.Append(CoreDump.Quote(name)).Append(", ").Append(Show(content.ToArray()));
            }
            catch (Xrmd.Core.Errors.XrmdFaultException ex)
            {
                text.Append("fault ").Append(ex.HttpStatus.ToString(CultureInfo.InvariantCulture)).Append(" 0x").Append(ex.ErrorCode.ToString("x8", CultureInfo.InvariantCulture))
                    .Append(": ").Append(ex.Message);
            }
            Line(text.ToString());
            var rows = await TestSql.RowsAsync(H.ConnectionString,
                "SELECT filename, filesizeinbytes, mimetype, regardingfieldname, objecttypecode FROM data.fileattachment WHERE objectid = @id AND regardingfieldname = @column",
                ("@id", id), ("@column", column));
            foreach (var row in rows)
                Line("  fileattachment " + string.Join(", ", row.Select(v => v is null ? "null" : Convert.ToString(v, CultureInfo.InvariantCulture))));
        }

        /// <summary>The body of the note <paramref name="id"/>, read with the core.</summary>
        public async Task NoteBodyAsync(Guid id)
        {
            await using var scope = Services.CreateAsyncScope();
            await using var conn = await TestProvider.OpenAsync(H.ConnectionString);
            var record = await scope.ServiceProvider.GetRequiredService<CoreOperations>().RetrieveRecordAsync(new DataSession(conn, null), Caller.Internal,
                "annotation", id, new ColumnSelection { Columns = { "documentbody", "filesize", "filename", "mimetype" } }, default);
            var body = record.GetValue<string>("documentbody");
            Line($"note body {id:D}: " + (body is null ? "null" : Show(Convert.FromBase64String(body))) + ", filesize " + Show(record.Attributes.GetValueOrDefault("filesize"))
                + ", filename " + Show(record.Attributes.GetValueOrDefault("filename")));
        }

        /// <summary>The value the auto-number column gives a record created after the run (outside the migration scope); its id.</summary>
        public async Task<Guid> AutoNumberAsync()
        {
            var id = await Admin.CreateAsync(new Entity(Table) { ["new_name"] = "After the run" });
            Name(id, "{afterrun}");
            var value = await H.ScalarAsync($"SELECT new_mignum FROM data.{Table} WHERE new_migtwinid = @id", ("@id", id));
            Line("autonumber after the run: " + Show(value));
            return id;
        }

        /// <summary>The bytes an image column holds in the row (its thumbnail), read with SQL: their size and hash.</summary>
        public async Task StoredImageAsync(string table, Guid id, string column) =>
            Line($"stored image {table} {id:D} {column}: "
                + Show(await H.ScalarAsync($"SELECT {column} FROM data.{table} WHERE {table}id = @id", ("@id", id)) is byte[] bytes ? bytes : null));

        /// <summary>The <c>statecode</c> and <c>statuscode</c> of each step and process of <paramref name="items"/>, and their audit rows.</summary>
        public async Task LogicStateAsync(Guid[] items)
        {
            foreach (var id in items)
            {
                var step = await TestSql.RowsAsync(H.ConnectionString,
                    "SELECT statecode, statuscode FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id", ("@id", id));
                var process = await TestSql.RowsAsync(H.ConnectionString, "SELECT statecode, statuscode FROM data.workflow WHERE workflowid = @id", ("@id", id));
                var row = step.Concat(process).ToList();
                Line($"state {id:D}: " + (row.Count == 0 ? "none" : string.Join("; ", row.Select(r => $"statecode {Int(r[0])}, statuscode {Int(r[1])}"))));
                await AuditAsync(id);
            }
            await DeactivatedAsync();
        }

        /// <summary>The run's rows of <c>meta.migration_deactivated</c>: table, id, name, source state and status, and whether it was activated.</summary>
        public async Task DeactivatedAsync()
        {
            var lines = new List<string>();
            foreach (var row in await TestSql.RowsAsync(H.ConnectionString,
                "SELECT tablename, id, name, sourcestate, sourcestatus, activatedon FROM meta.migration_deactivated WHERE runid = @run", ("@run", H.RunId)))
                lines.Add($"  {Text(row[0])} {Text(row[1])} {CoreDump.Quote(Text(row[2]))} sourcestate {Int(row[3])} sourcestatus {Int(row[4])} activatedon "
                    + (row[5] is null ? "null" : "{date}"));
            Sorted("deactivated:", lines);
        }

        /// <summary>The security links of the run's principals: members, roles and profiles of users and teams.</summary>
        public async Task LinksAsync()
        {
            var lines = new List<string>();
            foreach (var (table, one, two) in new[]
            {
                ("teammembership", "teamid", "systemuserid"), ("systemuserroles", "systemuserid", "roleid"), ("teamroles", "teamid", "roleid"),
                ("systemuserprofiles", "systemuserid", "fieldsecurityprofileid"), ("teamprofiles", "teamid", "fieldsecurityprofileid"),
            })
                foreach (var row in await TestSql.RowsAsync(H.ConnectionString, $"SELECT {one}, {two} FROM data.{table}"))
                    lines.Add($"  {table} {one} {row[0]} {two} {row[1]}");
            Sorted("links:", lines);
        }

        /// <summary>The rows of the intersect table of <paramref name="schemaName"/>.</summary>
        public async Task IntersectAsync(string schemaName)
        {
            var r = (ManyToManyRelationshipMetadata)Store.GetRelationship(schemaName)!;
            var lines = new List<string>();
            foreach (var row in await TestSql.RowsAsync(H.ConnectionString,
                $"SELECT [{r.Entity1IntersectAttribute}], [{r.Entity2IntersectAttribute}] FROM data.[{r.IntersectEntityName}]"))
                lines.Add($"  {r.Entity1IntersectAttribute} {row[0]} {r.Entity2IntersectAttribute} {row[1]}");
            Sorted($"intersect {r.IntersectEntityName} ({r.Entity1LogicalName}, {r.Entity2LogicalName}):", lines);
        }

        /// <summary>The record shares (<c>principalobjectaccess</c>) of the organization.</summary>
        public async Task SharesAsync()
        {
            var lines = new List<string>();
            foreach (var row in await TestSql.RowsAsync(H.ConnectionString,
                "SELECT objectid, objecttypecode, principalid, principaltypecode, accessrightsmask, inheritedaccessrightsmask FROM data.principalobjectaccess"))
                lines.Add($"  object {row[0]} ({Text(row[1])}) principal {row[2]} ({Text(row[3])}) mask {Int(row[4])} inherited {Int(row[5])}");
            Sorted("shares:", lines);
        }

        private static string Int(object? value) => value is null ? "null" : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

        private static string Text(object? value) => value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

        /// <summary>
        /// The audit rows on <paramref name="id"/> not shown yet, in the order of their text with ids and dates normalised: action,
        /// operation, table, users, the changed columns and the change data.
        /// </summary>
        private async Task AuditAsync(Guid id)
        {
            var lines = new List<string>();
            await using var conn = await TestProvider.OpenAsync(H.ConnectionString);
            await using var cmd = TestSql.Command(conn,
                "SELECT auditid, action, operation, objecttypecode, userid, callinguserid, createdon, attributemask, changedata FROM data.audit WHERE objectid = @id",
                ("@id", id));
            await using var rd = await cmd.ExecuteReaderAsync();
            string Value(int i) => rd.IsDBNull(i) ? "null" : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!;
            while (await rd.ReadAsync())
            {
                if (!_audits.Add(rd.GetGuid(0))) continue;
                lines.Add($"  action {Value(1)} operation {Value(2)} objecttypecode {Value(3)} userid {Value(4)} callinguserid {Value(5)} createdon "
                    + (rd.IsDBNull(6) ? "null" : "{date}") + $"\n    attributemask: {Value(7)}\n    changedata: "
                    + (rd.IsDBNull(8) ? "null" : rd.GetString(8).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)));
            }
            Line(lines.Count == 0 ? "  audit: none" : "  audit:");
            foreach (var line in lines.Select(Normalize).Order(StringComparer.Ordinal)) Line(line);
        }

        // ---- the ledger -----------------------------------------------------------------------------------------------------------

        /// <summary>The issues and deferred lookups recorded since the last call, in their order, and the new chunk marks, by entry.</summary>
        private async Task LedgerAsync(bool write)
        {
            var issues = await H.IssuesAsync();
            var deferred = new List<DeferredLookup>();
            await foreach (var d in H.Ledger.DeferredAsync(default)) deferred.Add(d);
            var chunks = new List<string>();
            foreach (var row in await TestSql.RowsAsync(H.ConnectionString, "SELECT entry, phase, rows, failedrows FROM meta.migration_chunk WHERE runid = @run",
                ("@run", H.RunId)))
                if (_chunks.Add((string)row[0]!))
                    chunks.Add($"  chunk {row[0]} phase {Int(row[1])} rows {Int(row[2])} failed {Int(row[3])}");
            var map = (await H.Ledger.LoadMapAsync(default)).Select(m => $"  {m.Key:D} -> {m.Value:D}").ToList();
            if (write)
            {
                // The issues of the solution import itself (its warnings, the components it leaves out) are not the record phases': not written.
                var added = issues.Skip(_issues).Where(i => !SolutionImportCodes.Contains(i.Code)).ToList();
                Line("issues:" + (added.Count == 0 ? " none" : ""));
                foreach (var i in added)
                    Line($"  [{i.Phase}] {i.Severity} {i.Code} {i.Table ?? "null"} {i.RecordId?.ToString("D") ?? "null"} {i.Column ?? "null"}: {i.Message.Replace("\n", "\\n", StringComparison.Ordinal)}");
                Line("deferred:" + (deferred.Count == _deferred ? " none" : ""));
                foreach (var d in deferred.Skip(_deferred))
                    Line($"  {d.Table} {d.RecordId:D} {d.Column} -> {d.RefTable} {d.RefId:D} modifiedon {(d.ModifiedOn is { } m ? Show(m) : "null")}");
                Sorted("chunks:", chunks);
                Sorted("id map:", map);
            }
            _issues = issues.Count;
            _deferred = deferred.Count;
        }

        private static readonly HashSet<string> SolutionImportCodes = new(StringComparer.Ordinal) { "solution-warning", "component-of-missing-table" };

        /// <summary><paramref name="title"/>, then <paramref name="lines"/> normalised and in ordinal order.</summary>
        private void Sorted(string title, List<string> lines)
        {
            Line(title + (lines.Count == 0 ? " none" : ""));
            foreach (var line in lines.Select(Normalize).Order(StringComparer.Ordinal)) Line(line);
        }

        // ---- normalisation --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// <paramref name="text"/> with the named ids named, every other id <c>{new}</c> (the empty one <c>{empty}</c>) and dates from 2020
        /// to 2099 <c>{date}</c> (the fixed dates the pins write are kept). It depends on nothing but the names, so a line normalised on
        /// its own reads as it does in the file.
        /// </summary>
        private string Normalize(string text)
        {
            var names = new Dictionary<Guid, string>();
            foreach (var (id, name) in _names) names.TryAdd(id, name);
            text = GuidPattern.Replace(text, m =>
            {
                var id = Guid.Parse(m.Value);
                return id == Guid.Empty ? "{empty}" : names.TryGetValue(id, out var name) ? name : "{new}";
            });
            text = TimestampPattern.Replace(text, "Timestamp={masked}");
            return DatePattern.Replace(text, m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 2020 and < 2100 ? "{date}" : m.Value);
        }

        public string Normalized() => Normalize(_file.ToString());
    }
}
