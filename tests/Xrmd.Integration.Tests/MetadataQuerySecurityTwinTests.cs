using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Security;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pins (S.2i1, Decision 10(a) and (b)) of the type-name texts of the metadata store and of the field security, written on the
/// code before they leave the Microsoft SDK view, into <c>tests/fixtures/metadata-query-security-twin/</c>. Each test runs on an
/// organization on a database of its own, so every published table is a seeded one or one the test creates (prefix <c>sx</c>). Every
/// answer is printed with its kind or as the exception's type and text; every list is ordered by an ordinal key; ids are masked. A
/// missing file is written once and the test fails; an existing file is never rewritten. These are twin pins of the store and of the
/// field security, not goldens of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class MetadataQuerySecurityTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "metadata-query-security-twin";
    private const string Types = "sx_types", Text = "sx_text", Secured = "sx_secured", Missing = "sx_missing";

    private static LabelSet Label(string text) => new()
    {
        LocalizedLabels = [new LocalizedText { Label = text, LanguageCode = 1033 }],
        UserLocalizedLabel = new LocalizedText { Label = text, LanguageCode = 1033 },
    };

    private static ChoiceOption Option(int value, string label) => new() { Value = value, Label = Label(label) };

    private static TableDefinition Table(string name) => new()
    {
        LogicalName = name, SchemaName = name, EntitySetName = name + "s", OwnershipType = TableOwnership.UserOwned,
        DisplayName = Label("Table " + name), DisplayCollectionName = Label("Tables " + name),
    };

    private static TextColumn PrimaryName() => new() { LogicalName = "sx_name", SchemaName = "sx_name", MaxLength = 100, DisplayName = Label("Name") };

    /// <summary>
    /// The concrete public column types of the model (S.2i1, Decision 10(a)), by reflection, in ordinal order of their names: every
    /// non-abstract public type that is or derives from <see cref="ColumnDefinition"/>.
    /// </summary>
    private static List<Type> ColumnTypes() =>
        [.. typeof(ColumnDefinition).Assembly.GetExportedTypes()
            .Where(t => !t.IsAbstract && typeof(ColumnDefinition).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)];

    /// <summary>The concrete public choice-set types of the model, by reflection, in ordinal order of their names.</summary>
    private static List<Type> ChoiceSetTypes() =>
        [.. typeof(ChoiceSetBase).Assembly.GetExportedTypes()
            .Where(t => !t.IsAbstract && typeof(ChoiceSetBase).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)];

    /// <summary>A column of <paramref name="type"/> named <paramref name="name"/>, with what a column of that type needs to be added.</summary>
    private static ColumnDefinition Sample(Type type, string name)
    {
        var column = (ColumnDefinition)Activator.CreateInstance(type)!;
        column.LogicalName = name;
        column.SchemaName = name;
        column.DisplayName = Label("Column " + name);
        switch (column)
        {
            case TextColumn text: text.MaxLength = 100; break;
            case MemoColumn memo: memo.MaxLength = 2000; break;
            case DecimalColumn number: number.Precision = 2; break;
            case MoneyColumn money: money.PrecisionSource = 2; break;
            case BooleanColumn flag: flag.OptionSet = new BooleanChoiceSet { TrueOption = Option(1, "Yes"), FalseOption = Option(0, "No") }; break;
            case ChoiceColumnBase choice: choice.OptionSet = new ChoiceSet { IsGlobal = false, Options = [Option(1, "One"), Option(2, "Two")] }; break;
            case LookupColumn lookup: lookup.Targets = ["account"]; break;
        }
        return column;
    }

    /// <summary>Only the logical name: the change of an update that sets nothing else.</summary>
    private static ColumnDefinition Change(Type type, string name)
    {
        var column = (ColumnDefinition)Activator.CreateInstance(type)!;
        column.LogicalName = name;
        return column;
    }

    // ==== (a) the type-name texts ===================================================================================================

    /// <summary>
    /// S.2i1, Decision 10(a): for every concrete model column type, a column of that type on <c>sx_types</c> where the store accepts it
    /// (else the first system column of that type, by table and column name, of a table that is neither an intersect nor an activity
    /// table, else of any table), then <see cref="IMetadataStore.UpdateAttributeAsync(DataSession, string, ColumnDefinition, CancellationToken)"/> of it to a
    /// text column, of the text column <c>sx_text</c> to that type, and of it to its own type (the control), each in a transaction rolled
    /// back; then for every concrete choice-set type, <c>CreateOptionSetAsync</c> and <c>UpdateOptionSetAsync</c> of a global choice of
    /// that kind (the paths that reach the store's check of the choice-set kind).
    /// </summary>
    [Fact]
    public async Task Type_texts_are_todays()
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var store = app.Services.GetRequiredService<IMetadataStore>();
        await store.CreateEntityAsync(Table(Types), PrimaryName());
        await store.AddAttributeAsync(Types, Sample(typeof(TextColumn), Text));

        var text = new StringBuilder();
        foreach (var type in ColumnTypes())
        {
            text.Append("=== ").Append(type.Name).Append(" ===\n");
            var name = "sx_" + type.Name.ToLowerInvariant();
            var added = await OutcomeAsync(() => store.AddAttributeAsync(Types, Sample(type, name)));
            text.Append("add ").Append(Types).Append('.').Append(name).Append(": ").Append(added).Append('\n');
            var (table, column) = added == "ok" ? (Types, name) : SystemColumn(store, type);
            if (column is null)
            {
                text.Append("no column of this type\n");
            }
            else
            {
                text.Append("column ").Append(table).Append('.').Append(column).Append('\n');
                text.Append("to TextColumn: ").Append(await RolledBackAsync(app, s =>
                    store.UpdateAttributeAsync(s, table, Change(typeof(TextColumn), column), default))).Append('\n');
                text.Append("control: ").Append(await RolledBackAsync(app, s =>
                    store.UpdateAttributeAsync(s, table, Change(type, column), default))).Append('\n');
            }
            text.Append("from TextColumn: ").Append(await RolledBackAsync(app, s =>
                store.UpdateAttributeAsync(s, Types, Change(type, Text), default))).Append('\n');
        }

        await CommittedAsync(app, s => store.CreateOptionSetAsync(s,
            new ChoiceSet { Name = "sx_choice", DisplayName = Label("Choice"), Options = [Option(1, "One")] }, default));
        foreach (var type in ChoiceSetTypes())
        {
            text.Append("=== ").Append(type.Name).Append(" ===\n");
            text.Append("create: ").Append(await RolledBackAsync(app, s =>
                store.CreateOptionSetAsync(s, ChoiceSetOf(type, "sx_" + type.Name.ToLowerInvariant()), default))).Append('\n');
            text.Append("update: ").Append(await RolledBackAsync(app, s =>
                store.UpdateOptionSetAsync(s, ChoiceSetOf(type, "sx_choice"), default))).Append('\n');
        }

        AssertTwin("type-texts.txt", text.ToString());
    }

    private static ChoiceSetBase ChoiceSetOf(Type type, string name)
    {
        var set = (ChoiceSetBase)Activator.CreateInstance(type)!;
        set.Name = name;
        set.DisplayName = Label("Choice " + name);
        switch (set)
        {
            case ChoiceSet choice: choice.Options = [Option(1, "One")]; break;
            case BooleanChoiceSet flag: flag.TrueOption = Option(1, "Yes"); flag.FalseOption = Option(0, "No"); break;
        }
        return set;
    }

    /// <summary>
    /// The first column of exactly <paramref name="type"/> of a published table that is neither an intersect nor an activity table, by
    /// table and column name; else the first of any published table.
    /// </summary>
    private static (string Table, string? Column) SystemColumn(IMetadataStore store, Type type)
    {
        var tables = store.GetAllTables().OrderBy(t => t.IsIntersect == true || t.IsActivity == true)
            .ThenBy(t => t.LogicalName, StringComparer.Ordinal);
        foreach (var table in tables)
        {
            if (table.LogicalName is not { } tableName || tableName.StartsWith("sx_", StringComparison.Ordinal)) continue;
            var column = (table.Attributes ?? []).Where(c => c.GetType() == type && c.LogicalName is not null)
                .Select(c => c.LogicalName!).Order(StringComparer.Ordinal).FirstOrDefault();
            if (column is not null) return (tableName, column);
        }
        return ("", null);
    }

    // ==== (b) the field security ====================================================================================================

    /// <summary>
    /// S.2i1, Decision 10(b): table <c>sx_secured</c> with a secured column of every type the field security can secure (with their
    /// companions), two field security profiles, a user in each, field shares on two records; <see cref="FieldSecurity.IsSecured"/>
    /// for every column of every published table (the secured ones listed) and, for <c>sx_secured</c>, column by column;
    /// <see cref="FieldSecurity.ForAsync"/> for each user and the administrator on <c>sx_secured</c> and <c>account</c>;
    /// <see cref="FieldSecurity.SharesAsync"/> for each user and the administrator on both records with every column name of
    /// <c>sx_secured</c> and an unknown name; each member on a table that does not exist; and names in upper case, before and after the
    /// table is read.
    /// </summary>
    [Fact]
    public async Task Field_security_is_todays()
    {
        await using var app = fx.WithOwnDatabase(_ => { });
        var services = app.Services;
        var store = services.GetRequiredService<IMetadataStore>();
        var fields = services.GetRequiredService<FieldSecurity>();
        var cache = services.GetRequiredService<SecurityCache>();
        var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!;
        var admin = TestServices.NewOrganizationService(services, fx.AdminObjectId);

        // The table: a secured column of every securable type, and a plain one.
        await store.CreateEntityAsync(Table(Secured), PrimaryName());
        var securable = new[]
        {
            typeof(BigIntColumn), typeof(BooleanColumn), typeof(ChoiceColumn), typeof(DateTimeColumn), typeof(DecimalColumn),
            typeof(DoubleColumn), typeof(FileColumn), typeof(ImageColumn), typeof(IntegerColumn), typeof(MemoColumn), typeof(MoneyColumn),
            typeof(MultiChoiceColumn), typeof(TextColumn),
        };
        foreach (var type in securable)
        {
            var column = Sample(type, "sx_" + type.Name.Replace("Column", "", StringComparison.Ordinal).ToLowerInvariant());
            column.IsSecured = true;
            await store.AddAttributeAsync(Secured, column);
        }
        await store.AddAttributeAsync(Secured, Sample(typeof(TextColumn), "sx_plain"));

        // Two profiles, a user in each.
        var root = await SecurityTestHelper.RootBusinessUnitAsync(connectionString);
        var oid1 = Guid.NewGuid();
        var oid2 = Guid.NewGuid();
        var user1 = await SecurityTestHelper.CreateUserAsync(connectionString, cache, root, oid1);
        var user2 = await SecurityTestHelper.CreateUserAsync(connectionString, cache, root, oid2);
        await SecurityTestHelper.AssignRoleAsync(connectionString, cache, user1, StandardRoles.BasicUser);
        await SecurityTestHelper.AssignRoleAsync(connectionString, cache, user2, StandardRoles.BasicUser);
        await ProfileAsync(admin, "sx_profile1", user1,
            ("sx_text", 4, 4, 4), ("sx_money", 4, 0, 0), ("sx_file", 4, 0, 4), ("sx_integer", 0, 4, 0), ("sx_choice", 4, 4, 0));
        await ProfileAsync(admin, "sx_profile2", user2,
            ("sx_image", 4, 0, 0), ("sx_memo", 0, 0, 4), ("sx_text", 4, 0, 0), ("sx_multichoice", 4, 4, 4));

        // Two records and their field shares.
        var record1 = await admin.CreateAsync(new Entity(Secured) { ["sx_name"] = "one" });
        var record2 = await admin.CreateAsync(new Entity(Secured) { ["sx_name"] = "two" });
        var columnIds = store.GetTable(Secured)!.Attributes!.Where(c => c.LogicalName is not null && c.MetadataId is not null)
            .ToDictionary(c => c.LogicalName!, c => c.MetadataId!.Value, StringComparer.Ordinal);
        async Task ShareAsync(Guid record, string column, Guid user, bool read, bool update) =>
            await admin.CreateAsync(new Entity(FieldSecurityTables.Share)
            {
                [FieldSecurityTables.ShareObjectId] = new EntityReference(Secured, record),
                [FieldSecurityTables.ShareAttributeId] = columnIds[column],
                [FieldSecurityTables.SharePrincipalId] = new EntityReference("systemuser", user),
                [FieldSecurityTables.ShareReadAccess] = read,
                [FieldSecurityTables.ShareUpdateAccess] = update,
            });
        await ShareAsync(record1, "sx_memo", user1, read: true, update: false);
        await ShareAsync(record1, "sx_bigint", user1, read: true, update: true);
        await ShareAsync(record1, "sx_text", user2, read: true, update: true);
        await ShareAsync(record2, "sx_money", user2, read: true, update: false);
        await ShareAsync(record2, "sx_image", user1, read: false, update: true);
        await ShareAsync(record2, "sx_file", user2, read: true, update: true);

        var records = new Dictionary<Guid, string> { [record1] = "{record 1}", [record2] = "{record 2}" };
        var callers = new (string Name, Caller Caller)[]
        {
            ("user 1", await TestServices.CallerAsync(services, oid1)),
            ("user 2", await TestServices.CallerAsync(services, oid2)),
            ("administrator", await TestServices.CallerAsync(services, fx.AdminObjectId)),
        };

        var text = new StringBuilder();

        // Names in upper case, before the table is read under this version of the cache.
        cache.Invalidate();
        text.Append("=== upper case, first read ===\n");
        UpperCase(text, fields);

        text.Append("=== IsSecured, every published table ===\n");
        foreach (var table in store.GetAllTables().OrderBy(t => t.LogicalName, StringComparer.Ordinal))
        {
            var columns = (table.Attributes ?? []).Where(c => c.LogicalName is not null).Select(c => c.LogicalName!)
                .Order(StringComparer.Ordinal).ToList();
            var secured = columns.Where(c => fields.IsSecured(table.LogicalName!, c)).ToList();
            text.Append(table.LogicalName).Append(" (").Append(columns.Count).Append(" columns): [")
                .Append(string.Join(", ", secured)).Append("]\n");
        }

        var securedColumns = store.GetTable(Secured)!.Attributes!.Where(c => c.LogicalName is not null).Select(c => c.LogicalName!)
            .Order(StringComparer.Ordinal).ToList();
        text.Append("=== IsSecured, ").Append(Secured).Append(" ===\n");
        foreach (var column in securedColumns.Append("sx_unknown"))
            text.Append(column).Append(": ").Append(Outcome(() => fields.IsSecured(Secured, column))).Append('\n');

        text.Append("=== ForAsync ===\n");
        foreach (var (name, caller) in callers)
        foreach (var table in new[] { Secured, "account", Missing })
        {
            text.Append(name).Append(' ').Append(table).Append(": ");
            try
            {
                Set(text, await fields.ForAsync(caller, table, default));
            }
            catch (Exception ex)
            {
                text.Append(Thrown(ex)).Append('\n');
            }
        }

        text.Append("=== SharesAsync ===\n");
        await using (var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync())
        {
            var session = new DataSession(conn, null);
            var asked = securedColumns.Append("sx_unknown").ToList();
            foreach (var (name, caller) in callers)
            foreach (var table in new[] { Secured, Missing })
            {
                text.Append(name).Append(' ').Append(table).Append(": ");
                try
                {
                    var grants = await fields.SharesAsync(caller, table, [record1, record2], asked, session, default);
                    Grants(text, grants, records);
                }
                catch (Exception ex)
                {
                    text.Append(Thrown(ex)).Append('\n');
                }
            }

            foreach (var (name, caller) in callers)
            {
                text.Append(name).Append(' ').Append(Secured).Append(" upper case: ");
                var grants = await fields.SharesAsync(caller, Secured, [record1, record2],
                    asked.Select(c => c.ToUpperInvariant()).ToList(), session, default);
                Grants(text, grants, records);
            }
        }

        text.Append("=== IsSecured, a table that does not exist ===\n");
        text.Append(Missing).Append(".sx_text: ").Append(Outcome(() => fields.IsSecured(Missing, "sx_text"))).Append('\n');

        text.Append("=== upper case, after the table is read ===\n");
        UpperCase(text, fields);

        AssertTwin("field-security.txt", text.ToString());
    }

    private static void UpperCase(StringBuilder text, FieldSecurity fields)
    {
        foreach (var (table, column) in new[] { (Secured, "SX_TEXT"), ("SX_SECURED", "sx_text"), ("SX_SECURED", "SX_MONEY_BASE") })
            text.Append(table).Append('.').Append(column).Append(": ").Append(Outcome(() => fields.IsSecured(table, column))).Append('\n');
    }

    /// <summary>A profile with the given rights (4 allowed, 0 not) on columns of <c>sx_secured</c>, given to <paramref name="user"/>.</summary>
    private static async Task ProfileAsync(Xrmd.Core.OrganizationService admin, string name, Guid user,
        params (string Column, int Read, int Create, int Update)[] permissions)
    {
        var profile = await admin.CreateAsync(new Entity(FieldSecurityTables.Profile) { ["name"] = name });
        foreach (var (column, read, create, update) in permissions)
            await admin.CreateAsync(new Entity(FieldSecurityTables.Permission)
            {
                [FieldSecurityTables.ProfileId] = new EntityReference(FieldSecurityTables.Profile, profile),
                [FieldSecurityTables.EntityName] = Secured,
                [FieldSecurityTables.AttributeLogicalName] = column,
                [FieldSecurityTables.CanRead] = new OptionSetValue(read),
                [FieldSecurityTables.CanCreate] = new OptionSetValue(create),
                [FieldSecurityTables.CanUpdate] = new OptionSetValue(update),
            });
        await admin.ExecuteAsync(new AssociateRequest
        {
            Target = new EntityReference("systemuser", user),
            Relationship = new Relationship(FieldSecurityTables.UserProfilesRelationship),
            RelatedEntities = [new EntityReference(FieldSecurityTables.Profile, profile)],
        });
    }

    /// <summary>A permission set: whether it is the unrestricted one, then each secured column with what it allows.</summary>
    private static void Set(StringBuilder text, FieldPermissionSet set)
    {
        text.Append(nameof(FieldPermissionSet)).Append(ReferenceEquals(set, FieldPermissionSet.Unrestricted) ? " unrestricted" : "")
            .Append(" secured ").Append(set.Secured.Count).Append('\n');
        foreach (var column in set.Secured.Order(StringComparer.Ordinal))
            text.Append("  ").Append(column).Append(" read ").Append(set.CanRead(column)).Append(" create ").Append(set.CanCreate(column))
                .Append(" update ").Append(set.CanUpdate(column)).Append(" unreadable ").Append(set.UnreadableSecured.Contains(column)).Append('\n');
    }

    /// <summary>The grants of <c>SharesAsync</c>, by masked record, with their columns in ordinal order.</summary>
    private static void Grants(StringBuilder text, IReadOnlyDictionary<Guid, FieldShareGrant> grants, Dictionary<Guid, string> records)
    {
        text.Append(grants.Count).Append(" records\n");
        foreach (var (record, grant) in grants.Select(g => (records.GetValueOrDefault(g.Key, "{new}"), g.Value))
                     .OrderBy(g => g.Item1, StringComparer.Ordinal))
            text.Append("  ").Append(record).Append(" read [").Append(string.Join(", ", grant.Read.Order(StringComparer.Ordinal)))
                .Append("] update [").Append(string.Join(", ", grant.Update.Order(StringComparer.Ordinal))).Append("]\n");
    }

    // ==== plumbing ==================================================================================================================

    private static string Outcome(Func<bool> act)
    {
        try
        {
            return "System.Boolean " + act().ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            return Thrown(ex);
        }
    }

    private static async Task<string> OutcomeAsync(Func<Task> act)
    {
        try
        {
            await act();
            return "ok";
        }
        catch (Exception ex)
        {
            return Thrown(ex);
        }
    }

    private static string Thrown(Exception ex) => ("throws " + ex.GetType().FullName + ": " + ex.Message).ReplaceLineEndings("\n");

    /// <summary>Runs <paramref name="work"/> in a transaction that is always rolled back: "ok", or the exception's type and text.</summary>
    private static async Task<string> RolledBackAsync(WebApplicationFactory<Program> app, Func<DataSession, Task> work)
    {
        await using var conn = await app.Services.GetRequiredService<IDbConnectionFactory>().OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            return await OutcomeAsync(() => work(session));
        }
        finally
        {
            await tx.RollbackAsync();
            session.RolledBack();
        }
    }

    /// <summary>Runs <paramref name="work"/> in a transaction that is committed.</summary>
    private static async Task CommittedAsync(WebApplicationFactory<Program> app, Func<DataSession, Task> work)
    {
        await using var conn = await app.Services.GetRequiredService<IDbConnectionFactory>().OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var session = new DataSession(conn, tx);
        try
        {
            await work(session);
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            session.RolledBack();
            throw;
        }
        session.Committed();
    }

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);
}
