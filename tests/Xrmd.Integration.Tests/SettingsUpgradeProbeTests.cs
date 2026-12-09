using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata;
using Xrmd.Solution;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The probe of the seven startup settings upgrades of <c>Xrmd.Solution</c>, written on the code before they move onto the model
/// (S.2g2a, Decision 3): <c>upgrades.txt</c> under <c>tests/fixtures/solution-transfer-golden/</c>. Each upgrade runs on an
/// organization database of its own, arranged in SQL in the legacy state it handles, in the order the organization's start runs
/// them; the test drops each database when it is done.
/// </summary>
[Collection("xrmd")]
public sealed class SettingsUpgradeProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "solution-transfer-golden";

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The probe's tables: a custom table owned by a user, one owned by the organization, and their many-to-many with <c>account</c>.</summary>
    private const string UserTable = "new_s2g2user", OrgTable = "new_s2g2org", Intersect = "new_s2g2user_account";

    /// <summary>A log line of an upgrade: its level and its text.</summary>
    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(logLevel + ": " + formatter(state, exception));
    }

    /// <summary>
    /// One upgrade: how it is run, what it is arranged with, the value that is not a flag and the one that replaces it, its rows, and a
    /// last case arranged after the others (its label and the components it writes).
    /// </summary>
    internal sealed record Upgrade(
        string Name,
        Func<IMetadataStore, IDbConnectionFactory, ILogger?, Task> Run,
        Func<IMetadataStore, List<(string Table, string? Column, string Reason)>> AsBefore,
        Func<CoreScenarioKit, SolutionImportProbeTests.Org, Task<List<(string Table, string? Column)>>> Arrange,
        IReadOnlyList<Func<string, Task>> NotAFlag,
        Func<string, Task>? Valid,
        Func<CoreScenarioKit, SolutionImportProbeTests.Org, Task<string>>? Rows = null,
        Func<CoreScenarioKit, SolutionImportProbeTests.Org, Task<(string Label, List<(string Table, string? Column)> Components)>>? Last = null);

    private static Microsoft.Xrm.Sdk.Label L(string text) => new(text, 1033);

    // ==== arrangement ===============================================================================================================

    /// <summary>A custom table with its primary name column <c>new_name</c> and <paramref name="columns"/>, made as the administrator.</summary>
    private static async Task TableAsync(CoreScenarioKit kit, string name, OwnershipTypes ownership, params AttributeMetadata[] columns)
    {
        await kit.Admin.ExecuteAsync(new CreateEntityRequest
        {
            Entity = new EntityMetadata
            {
                LogicalName = name, SchemaName = name, DisplayName = L(name), DisplayCollectionName = L(name + "s"), OwnershipType = ownership,
            },
            PrimaryAttribute = new StringAttributeMetadata
            {
                LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = L("Name"),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
            },
        });
        foreach (var column in columns) await kit.Admin.ExecuteAsync(new CreateAttributeRequest { EntityName = name, Attribute = column });
    }

    /// <summary>The probe's three tables: <c>new_s2g2user</c>, <c>new_s2g2org</c> and the many-to-many <c>new_s2g2user_account</c>.</summary>
    private static async Task TablesAsync(CoreScenarioKit kit)
    {
        await TableAsync(kit, UserTable, OwnershipTypes.UserOwned);
        await TableAsync(kit, OrgTable, OwnershipTypes.OrganizationOwned);
        await kit.Admin.ExecuteAsync(new CreateManyToManyRequest
        {
            IntersectEntitySchemaName = Intersect,
            ManyToManyRelationship = new ManyToManyRelationshipMetadata
            {
                SchemaName = Intersect, IntersectEntityName = Intersect, Entity1LogicalName = UserTable, Entity2LogicalName = "account",
            },
        });
    }

    /// <summary>Gives the stored definition of a table (or of one of its columns) no <paramref name="properties"/>, in SQL.</summary>
    private static async Task WithoutAsync(string cs, string table, string? column, params string[] properties)
    {
        var (sql, update, args) = column is null
            ? ("SELECT definition FROM meta.entity WHERE logical_name = @t", "UPDATE meta.entity SET definition = @d WHERE logical_name = @t",
                new (string, object?)[] { ("@t", table) })
            : ("SELECT definition FROM meta.attribute WHERE entity_logical_name = @t AND logical_name = @c",
                "UPDATE meta.attribute SET definition = @d WHERE entity_logical_name = @t AND logical_name = @c", new (string, object?)[] { ("@t", table), ("@c", column) });
        var definition = JsonNode.Parse((string)(await TestSql.ScalarAsync(cs, sql, args))!)!.AsObject();
        foreach (var property in properties) definition.Remove(property);
        await TestSql.ExecAsync(cs, update, [.. args, ("@d", definition.ToJsonString())]);
    }

    /// <summary>Sets the kept XML of a table (an <c>entity</c> element) or of one of its columns (an <c>attribute</c> element) to the given children, in SQL.</summary>
    private static Task KeptAsync(string cs, string table, string? column, params (string Name, string Value)[] children)
    {
        var xml = column is null ? $"<entity Name=\"{table}\">" : $"<attribute PhysicalName=\"{column}\">";
        xml += string.Concat(children.Select(c => $"<{c.Name}>{c.Value}</{c.Name}>")) + (column is null ? "</entity>" : "</attribute>");
        return column is null
            ? TestSql.ExecAsync(cs, "UPDATE meta.entity SET unmodelled_xml = @x WHERE logical_name = @t", ("@x", xml), ("@t", table))
            : TestSql.ExecAsync(cs, "UPDATE meta.attribute SET unmodelled_xml = @x WHERE entity_logical_name = @t AND logical_name = @c",
                ("@x", xml), ("@t", table), ("@c", column));
    }

    /// <summary>The stored definition and kept XML of each arranged table or column.</summary>
    private static async Task<string> ComponentsAsync(SolutionImportProbeTests.Org org, List<(string Table, string? Column)> components)
    {
        var text = new StringBuilder();
        foreach (var (table, column) in components)
        {
            var row = column is null
                ? (await TestSql.RowsAsync(org.ConnectionString, "SELECT definition, unmodelled_xml FROM meta.entity WHERE logical_name = @t", ("@t", table))).Single()
                : (await TestSql.RowsAsync(org.ConnectionString, "SELECT definition, unmodelled_xml FROM meta.attribute WHERE entity_logical_name = @t AND logical_name = @c",
                    ("@t", table), ("@c", column))).Single();
            text.Append("    ").Append(column is null ? "table " + table : "column " + table + "." + column).Append('\n')
                .Append("      definition ").Append(SolutionImportProbeTests.Cell(row[0])).Append('\n')
                .Append("      unmodelled_xml ").Append(SolutionImportProbeTests.Cell(row[1])).Append('\n');
        }
        return text.ToString();
    }

    internal static async Task<MetadataStore> LoadedAsync(string cs)
    {
        var store = new MetadataStore(TestProvider.Factory(cs));
        await store.LoadAsync();
        return store;
    }

    // ==== the upgrades ==============================================================================================================

    /// <summary>The seven upgrades, in the order the organization's start runs them (<c>OrganizationDatabase.PopulateAsync</c>).</summary>
    internal Upgrade[] Upgrades() =>
    [
        new("AuditSettingsUpgrade", (s, f, l) => AuditSettingsUpgrade.EnsureAsync(s, f, default, l), SettingsUpgradesAsBefore.Audit,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                var cs = kit.ConnectionString;
                // No setting: the custom table (kept 1, fixed), its name column (kept, see below), createdon (kept 1, a column that cannot
                // change), modifiedon (nothing kept), the intersect table (kept 1), account (nothing kept), account.name (kept 0). The
                // organization's table keeps its setting and a kept element.
                await WithoutAsync(cs, UserTable, null, "IsAuditEnabled");
                await KeptAsync(cs, UserTable, null, ("IsAuditEnabled", "1"), ("CanModifyAuditSettings", "0"));
                foreach (var column in new[] { "new_name", "createdon", "modifiedon" }) await WithoutAsync(cs, UserTable, column, "IsAuditEnabled");
                await KeptAsync(cs, UserTable, "createdon", ("IsAuditEnabled", "1"));
                await WithoutAsync(cs, Intersect, null, "IsAuditEnabled");
                await KeptAsync(cs, Intersect, null, ("IsAuditEnabled", "1"));
                await WithoutAsync(cs, "account", null, "IsAuditEnabled");
                await KeptAsync(cs, OrgTable, null, ("IsAuditEnabled", "1"));
                // A column of account without the setting that keeps 0.
                await WithoutAsync(cs, "account", "name", "IsAuditEnabled");
                await KeptAsync(cs, "account", "name", ("IsAuditEnabled", "0"));
                return [(UserTable, null), (UserTable, "new_name"), (UserTable, "createdon"), (UserTable, "modifiedon"), (Intersect, null), ("account", null),
                    ("account", "name"), (OrgTable, null)];
            },
            [cs => KeptAsync(cs, UserTable, "new_name", ("IsAuditEnabled", "")), cs => KeptAsync(cs, UserTable, "new_name", ("IsAuditEnabled", "maybe"))],
            cs => KeptAsync(cs, UserTable, "new_name", ("IsAuditEnabled", "true"))),

        new("AccessTeamSettingsUpgrade", (s, _, l) => AccessTeamSettingsUpgrade.EnsureAsync(s, default, l), SettingsUpgradesAsBefore.AccessTeams,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                var cs = kit.ConnectionString;
                await WithoutAsync(cs, UserTable, null, "AutoCreateAccessTeams");
                await KeptAsync(cs, UserTable, null, ("AutoCreateAccessTeams", "1"));
                await KeptAsync(cs, Intersect, null, ("AutoCreateAccessTeams", "true"));
                await KeptAsync(cs, "account", null, ("AutoCreateAccessTeams", "0"));
                await KeptAsync(cs, "contact", null, ("AutoCreateAccessTeams", ""));
                return [(UserTable, null), (OrgTable, null), (Intersect, null), ("account", null), ("contact", null)];
            },
            [cs => KeptAsync(cs, OrgTable, null, ("AutoCreateAccessTeams", "maybe"))],
            cs => KeptAsync(cs, OrgTable, null, ("AutoCreateAccessTeams", "1")),
            Last: async (kit, org) =>
            {
                // The limit: AutoCreateAccessTeams set in SQL on the stored definitions of the tables owned by a user or a team (contact
                // left out) until 100 tables have it; the seed has fewer, so tables are made first (new_s2g2limitNN, owned by a user).
                // contact keeps 1.
                var cs = kit.ConnectionString;
                async Task<List<(string Name, JsonObject Definition)>> CandidatesAsync() =>
                    (await TestSql.RowsAsync(cs, "SELECT logical_name, definition FROM meta.entity"))
                    .Select(r => (Name: (string)r[0]!, Definition: JsonNode.Parse((string)r[1]!)!.AsObject()))
                    .Where(d => d.Name != "contact" && (string?)d.Definition["OwnershipType"] is "UserOwned" or "TeamOwned" && d.Definition["IsIntersect"]?.GetValue<bool>() != true)
                    .OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
                var made = 0;
                for (var count = (await CandidatesAsync()).Count; count < AccessTeamSchema.MaxTables; count++)
                    await TableAsync(kit, "new_s2g2limit" + (++made).ToString("D2", CultureInfo.InvariantCulture), OwnershipTypes.UserOwned);
                await org.RowsAsync(); // the tables made: not part of the case
                foreach (var (name, definition) in (await CandidatesAsync()).Take(AccessTeamSchema.MaxTables))
                {
                    if (definition["AutoCreateAccessTeams"]?.GetValue<bool>() == true) continue;
                    definition["AutoCreateAccessTeams"] = true;
                    await TestSql.ExecAsync(cs, "UPDATE meta.entity SET definition = @d WHERE logical_name = @t", ("@d", definition.ToJsonString()), ("@t", name));
                }
                await KeptAsync(cs, "contact", null, ("AutoCreateAccessTeams", "1"));
                return ($"{I(AccessTeamSchema.MaxTables)} tables owned by a user or a team with access teams ({I(made)} made for the case, the setting written in SQL), contact keeps 1",
                    [("contact", null)]);
            }),

        new("ChangeTrackingSettingsUpgrade", (s, _, l) => ChangeTrackingSettingsUpgrade.EnsureAsync(s, default, l), SettingsUpgradesAsBefore.ChangeTracking,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                // A tracked table whose index is missing.
                await kit.Admin.ExecuteAsync(new CreateEntityRequest
                {
                    Entity = new EntityMetadata
                    {
                        LogicalName = "new_s2g2tracked", SchemaName = "new_s2g2tracked", DisplayName = L("new_s2g2tracked"), DisplayCollectionName = L("new_s2g2trackeds"),
                        OwnershipType = OwnershipTypes.OrganizationOwned, ChangeTrackingEnabled = true,
                    },
                    PrimaryAttribute = new StringAttributeMetadata { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = L("Name") },
                });
                var cs = kit.ConnectionString;
                await TestSql.ExecAsync(cs, TestSql.Dialect.DropIndexIfExists("data", "new_s2g2tracked", "IX_new_s2g2tracked_versionnumber"));
                await WithoutAsync(cs, UserTable, null, "ChangeTrackingEnabled");
                await KeptAsync(cs, UserTable, null, ("ChangeTrackingEnabled", "1"), ("CanChangeTrackingBeEnabled", "1"));
                await KeptAsync(cs, Intersect, null, ("ChangeTrackingEnabled", "1"));
                await KeptAsync(cs, "account", null, ("ChangeTrackingEnabled", ""), ("CanChangeTrackingBeEnabled", "1"));
                await KeptAsync(cs, "contact", null, ("ChangeTrackingEnabled", "true"));
                return [(UserTable, null), (OrgTable, null), (Intersect, null), ("account", null), ("contact", null), ("new_s2g2tracked", null)];
            },
            [cs => KeptAsync(cs, OrgTable, null, ("ChangeTrackingEnabled", "maybe"))],
            cs => KeptAsync(cs, OrgTable, null, ("ChangeTrackingEnabled", "0")),
            async (kit, org) =>
            {
                var text = new StringBuilder();
                foreach (var table in new[] { UserTable, OrgTable, Intersect, "account", "contact", "new_s2g2tracked" })
                {
                    var tracked = await TestSql.CountAsync(kit.ConnectionString, "SELECT COUNT(*) FROM meta.change_tracking_table WHERE entity_logical_name = @t", ("@t", table));
                    var index = await TestSql.IndexExistsAsync(kit.ConnectionString, "data", table, $"IX_{table}_versionnumber");
                    text.Append("    ").Append(table).Append(": meta.change_tracking_table ").Append(I(tracked)).Append(" row(s), index on versionnumber ")
                        .Append(index ? "yes" : "no").Append('\n');
                }
                return text.ToString();
            }),

        new("DuplicateDetectionSettingsUpgrade", (s, _, l) => DuplicateDetectionSettingsUpgrade.EnsureAsync(s, default, l),
            SettingsUpgradesAsBefore.DuplicateDetection,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                var cs = kit.ConnectionString;
                await WithoutAsync(cs, UserTable, null, "IsDuplicateDetectionEnabled");
                await KeptAsync(cs, UserTable, null, ("IsDuplicateCheckSupported", "1"));
                await KeptAsync(cs, Intersect, null, ("IsDuplicateCheckSupported", "true"));
                await KeptAsync(cs, "account", null, ("IsDuplicateCheckSupported", ""));
                return [(UserTable, null), (OrgTable, null), (Intersect, null), ("account", null)];
            },
            [cs => KeptAsync(cs, OrgTable, null, ("IsDuplicateCheckSupported", "maybe"))],
            cs => KeptAsync(cs, OrgTable, null, ("IsDuplicateCheckSupported", "0"))),

        new("CurrencyColumnsUpgrade", (s, f, l) => CurrencyColumnsUpgrade.EnsureAsync(s, f, default, l), SettingsUpgradesAsBefore.Currency,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                await TableAsync(kit, "new_s2g2money", OwnershipTypes.OrganizationOwned,
                    new MoneyAttributeMetadata { LogicalName = "new_s2g2amount", SchemaName = "new_s2g2amount", DisplayName = L("Amount"), PrecisionSource = 2 });
                await TableAsync(kit, "new_s2g2nav", OwnershipTypes.OrganizationOwned,
                    new MoneyAttributeMetadata { LogicalName = "new_s2g2fee", SchemaName = "new_s2g2fee", DisplayName = L("Fee"), PrecisionSource = 2 });
                var cs = kit.ConnectionString;
                // A money table made before its currency pair: no pair (columns, definitions, relationship), its _base with the old
                // metadata, two rows.
                await TestSql.ExecAsync(cs, TestSql.Dialect.DropColumns("data.new_s2g2money", [CurrencySchema.CurrencyId, CurrencySchema.ExchangeRate]));
                await TestSql.ExecAsync(cs, "DELETE FROM meta.attribute WHERE entity_logical_name = @t AND logical_name IN (@c, @r)",
                    ("@t", "new_s2g2money"), ("@c", CurrencySchema.CurrencyId), ("@r", CurrencySchema.ExchangeRate));
                await TestSql.ExecAsync(cs, "DELETE FROM meta.relationship WHERE schema_name = @n", ("@n", CurrencySchema.RelationshipName("new_s2g2money")));
                await WithoutAsync(cs, "new_s2g2money", "new_s2g2amount_base", "PrecisionSource");
                var definition = JsonNode.Parse((string)(await TestSql.ScalarAsync(cs,
                    "SELECT definition FROM meta.attribute WHERE entity_logical_name = N'new_s2g2money' AND logical_name = N'new_s2g2amount_base'"))!)!;
                definition["Precision"] = 2;
                await TestSql.ExecAsync(cs, "UPDATE meta.attribute SET definition = @d WHERE entity_logical_name = N'new_s2g2money' AND logical_name = N'new_s2g2amount_base'",
                    ("@d", definition.ToJsonString()));
                var created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (var (n, name, amount) in new (int, string, decimal?)[] { (0, "One", 10.5m), (1, "Two", null) })
                {
                    var id = org.Take("money row " + name);
                    await TestSql.ExecAsync(cs, """
                        INSERT INTO data.new_s2g2money (new_s2g2moneyid, new_name, new_s2g2amount, new_s2g2amount_base, statecode, statuscode, createdon, modifiedon)
                        VALUES (@id, @name, @amount, @amount, 0, 1, @on, @on)
                        """, ("@id", id), ("@name", name), ("@amount", (object?)amount), ("@on", created));
                }
                // A currency relationship saved with the legacy navigation property.
                var relationship = JsonNode.Parse((string)(await TestSql.ScalarAsync(cs, "SELECT definition FROM meta.relationship WHERE schema_name = @n",
                    ("@n", CurrencySchema.RelationshipName("new_s2g2nav"))))!)!;
                relationship["ReferencingEntityNavigationPropertyName"] = "TransactionCurrencyId";
                await TestSql.ExecAsync(cs, "UPDATE meta.relationship SET definition = @d WHERE schema_name = @n",
                    ("@d", relationship.ToJsonString()), ("@n", CurrencySchema.RelationshipName("new_s2g2nav")));
                var baseCurrency = (Guid)(await TestSql.ScalarAsync(cs, "SELECT basecurrencyid FROM data.organization"))!;
                org.Names.Name(baseCurrency, "base currency");
                return [("new_s2g2money", null), ("new_s2g2money", "new_s2g2amount_base"), ("new_s2g2nav", null), (OrgTable, null)];
            },
            [], null,
            async (kit, org) =>
            {
                var text = new StringBuilder();
                var columns = await TestSql.RowsAsync(kit.ConnectionString,
                    "SELECT column_name FROM information_schema.columns WHERE table_schema = 'data' AND table_name = 'new_s2g2money'");
                var names = columns.Select(r => ((string)r[0]!).ToLowerInvariant()).ToHashSet();
                text.Append("    data.new_s2g2money has ").Append(CurrencySchema.CurrencyId).Append(": ").Append(names.Contains(CurrencySchema.CurrencyId) ? "yes" : "no")
                    .Append(", ").Append(CurrencySchema.ExchangeRate).Append(": ").Append(names.Contains(CurrencySchema.ExchangeRate) ? "yes" : "no").Append('\n');
                var select = "SELECT new_s2g2moneyid, new_name, new_s2g2amount, new_s2g2amount_base"
                             + (names.Contains(CurrencySchema.CurrencyId) ? $", {CurrencySchema.CurrencyId}, {CurrencySchema.ExchangeRate}" : "")
                             + ", CAST(versionnumber AS bigint) FROM data.new_s2g2money ORDER BY new_name";
                foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, select))
                {
                    text.Append("    ").Append(org.Names.Role((Guid)r[0]!, "money row")).Append(": new_name ").Append(SolutionImportProbeTests.Cell(r[1]))
                        .Append(", new_s2g2amount ").Append(SolutionImportProbeTests.Cell(r[2])).Append(", new_s2g2amount_base ").Append(SolutionImportProbeTests.Cell(r[3]));
                    if (r.Length > 5)
                        text.Append(", ").Append(CurrencySchema.CurrencyId).Append(' ').Append(SolutionImportProbeTests.Cell(r[4]))
                            .Append(", ").Append(CurrencySchema.ExchangeRate).Append(' ').Append(SolutionImportProbeTests.Cell(r[5]));
                    var version = Convert.ToInt64(r[^1], CultureInfo.InvariantCulture);
                    text.Append(", versionnumber ").Append(_versions.TryGetValue((Guid)r[0]!, out var last) ? last == version ? "unchanged" : "changed" : "read").Append('\n');
                    _versions[(Guid)r[0]!] = version;
                }
                return text.ToString();
            }),

        new("ActivitySettingsUpgrade", (s, f, l) => ActivitySettingsUpgrade.EnsureAsync(s, f, default, l), SettingsUpgradesAsBefore.Activities,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                var cs = kit.ConnectionString;
                await WithoutAsync(cs, UserTable, null, "HasActivities", "HasNotes");
                await KeptAsync(cs, UserTable, null, ("HasRelatedActivities", "1"), ("HasRelatedNotes", "true"), ("ActivityTypeMask", "4212"));
                await KeptAsync(cs, "account", null, ("HasRelatedActivities", "0"));
                await KeptAsync(cs, "annotation", null, ("HasRelatedNotes", "1"));
                await KeptAsync(cs, Intersect, null, ("HasRelatedActivities", "1"));
                await KeptAsync(cs, "email", null, ("ActivityTypeMask", "1"));
                await KeptAsync(cs, "task", null, ("ActivityTypeMask", "99"));
                return [(UserTable, null), (OrgTable, null), ("account", null), ("annotation", null), (Intersect, null), ("email", null), ("task", null)];
            },
            [cs => KeptAsync(cs, OrgTable, null, ("HasRelatedActivities", "0"), ("HasRelatedNotes", "maybe"))],
            cs => KeptAsync(cs, OrgTable, null, ("HasRelatedActivities", "0"), ("HasRelatedNotes", ""))),

        new("QueueSettingsUpgrade", (s, f, l) => QueueSettingsUpgrade.EnsureAsync(s, f, default, l), SettingsUpgradesAsBefore.Queues,
            async (kit, org) =>
            {
                await TablesAsync(kit);
                var cs = kit.ConnectionString;
                await WithoutAsync(cs, UserTable, null, "IsValidForQueue");
                await KeptAsync(cs, UserTable, null, ("IsValidForQueue", "1"));
                await WithoutAsync(cs, OrgTable, null, "IsValidForQueue");
                await KeptAsync(cs, "email", null, ("IsValidForQueue", "0"));
                await WithoutAsync(cs, "task", null, "IsValidForQueue");
                await KeptAsync(cs, Intersect, null, ("IsValidForQueue", "1"));
                await KeptAsync(cs, "annotation", null, ("IsValidForQueue", "true"));
                await WithoutAsync(cs, "contact", null, "IsValidForQueue");
                await KeptAsync(cs, "contact", null, ("IsValidForQueue", ""));
                // Principals without a default queue: a user and an owner team; an access team, which has none.
                await WebApiRelationProbeTests.UserAsync(kit, _principals["user without a queue"] = org.Take("user without a queue"), org.Take("user without a queue object id"),
                    "s2g2 user without a queue");
                await WebApiRelationProbeTests.TeamAsync(kit, _principals["owner team without a queue"] = org.Take("owner team without a queue"), "s2g2 owner team");
                var root = await SecurityTestHelper.RootBusinessUnitAsync(cs);
                await TestSql.ExecAsync(cs, """
                    INSERT INTO data.team (teamid, name, businessunitid, teamtype, isdefault, owningbusinessunit, createdon, modifiedon, statecode, statuscode)
                    VALUES (@id, @name, @bu, 1, @isdefault, @bu, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 1)
                    """, ("@id", _principals["access team"] = org.Take("access team")), ("@name", "s2g2 access team"), ("@bu", root), ("@isdefault", false));
                kit.Cache.Invalidate();
                return [(UserTable, null), (OrgTable, null), ("email", null), ("task", null), (Intersect, null), ("annotation", null), ("contact", null)];
            },
            [cs => KeptAsync(cs, OrgTable, null, ("IsValidForQueue", "maybe"))],
            cs => KeptAsync(cs, OrgTable, null, ("IsValidForQueue", "0")),
            async (kit, org) =>
            {
                var text = new StringBuilder();
                foreach (var (table, key, label) in new[] { ("systemuser", "systemuserid", "user without a queue"), ("team", "teamid", "owner team without a queue"), ("team", "teamid", "access team") })
                {
                    var id = _principals[label];
                    var queue = await TestSql.ScalarAsync(kit.ConnectionString, $"SELECT queueid FROM data.{table} WHERE {key} = @id", ("@id", id));
                    text.Append("    ").Append(label).Append(": queueid ").Append(queue is Guid g ? org.Names.Role(g, "queue of " + label) : "null").Append('\n');
                    foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                                 "SELECT queueid, name, queueviewtype, queuetypecode, ownerid, owneridtype, owninguser, owningteam, owningbusinessunit, statecode, statuscode " +
                                 "FROM data.queue WHERE ownerid = @id ORDER BY name", ("@id", id)))
                        text.Append("      queue ").Append(org.Names.Role((Guid)r[0]!, "queue of " + label)).Append(": name ").Append(SolutionImportProbeTests.Cell(r[1]))
                            .Append(", queueviewtype ").Append(SolutionImportProbeTests.Cell(r[2])).Append(", queuetypecode ").Append(SolutionImportProbeTests.Cell(r[3]))
                            .Append(", ownerid ").Append(SolutionImportProbeTests.Cell(r[4])).Append(", owneridtype ").Append(SolutionImportProbeTests.Cell(r[5]))
                            .Append(", owninguser ").Append(SolutionImportProbeTests.Cell(r[6])).Append(", owningteam ").Append(SolutionImportProbeTests.Cell(r[7]))
                            .Append(", owningbusinessunit ").Append(SolutionImportProbeTests.Cell(r[8])).Append(", statecode ").Append(SolutionImportProbeTests.Cell(r[9]))
                            .Append(", statuscode ").Append(SolutionImportProbeTests.Cell(r[10])).Append('\n');
                    if (table == "systemuser")
                        foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                                     $"SELECT {QueueSchema.QueueIdColumn}, statecode, statuscode FROM data.{QueueSchema.QueueMembership} WHERE systemuserid = @id", ("@id", id)))
                            text.Append("      member of ").Append(SolutionImportProbeTests.Cell(r[0])).Append(", statecode ").Append(SolutionImportProbeTests.Cell(r[1]))
                                .Append(", statuscode ").Append(SolutionImportProbeTests.Cell(r[2])).Append('\n');
                }
                return text.ToString();
            }),
    ];

    private readonly Dictionary<Guid, long> _versions = [];

    private readonly Dictionary<string, Guid> _principals = new(StringComparer.Ordinal);

    // ==== Upgrades_are_todays =======================================================================================================

    /// <summary>
    /// <c>upgrades.txt</c>: first each upgrade handed a metadata store that is not the server's; then, for each upgrade in the order the
    /// organization's start runs them, on an organization database of its own: the arrangement, the stored definitions and kept XML
    /// of the arranged tables and columns, what the SDK reads of the upgrade answer for them (<see cref="SettingsUpgradesAsBefore"/>);
    /// a run with a kept value that is not a flag (its exception, nothing written); a run on the legacy state (its log lines, the
    /// metadata it wrote, the arranged definitions and kept XML after, its rows); a second run on the same store and a run on a store
    /// loaded again, which change nothing.
    /// </summary>
    [Fact]
    public async Task Upgrades_are_todays()
    {
        var clock = Stopwatch.StartNew();
        var golden = new StringBuilder();
        var upgrades = Upgrades();
        for (var i = 0; i < upgrades.Length; i++)
        {
            var upgrade = upgrades[i];
            await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
            using var client = kit.CreateClient();
            var first = 3500 + 200 * i;
            var org = new SolutionImportProbeTests.Org(fx, kit.Services, kit.ConnectionString, client, first, first + 199);
            await org.StartAsync();
            var text = new StringBuilder();
            if (i == 0)
            {
                text.Append("==== a metadata store that is not the server's ====\n");
                var recorded = MetadataWriteRecorder.Wrap(kit.Store, []);
                var factory = TestProvider.Factory(kit.ConnectionString);
                foreach (var each in upgrades)
                    text.Append("  ").Append(each.Name).Append(": ").Append(await OutcomeAsync(() => each.Run(recorded, factory, null))).Append('\n');
            }
            text.Append("==== ").Append(upgrade.Name).Append(" ====\n");
            await Section(kit, org, upgrade, text);
            golden.Append(org.Names.Normalize(text.ToString()));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{upgrade.Name}: {clock.Elapsed.TotalSeconds:F1} s"));
        }
        CoreDump.AssertGolden("upgrades.txt", golden.ToString(), Golden);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{nameof(Upgrades_are_todays)}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));
    }

    /// <summary>One upgrade's section (see <see cref="Upgrades_are_todays"/>).</summary>
    private static async Task Section(CoreScenarioKit kit, SolutionImportProbeTests.Org org, Upgrade upgrade, StringBuilder text)
    {
        var cs = kit.ConnectionString;
        var factory = TestProvider.Factory(cs);
        var components = await upgrade.Arrange(kit, org);
        await org.NoteAsync();
        await org.RowsAsync();
        text.Append("--- the legacy state\n").Append(await ComponentsAsync(org, components));
        if (upgrade.Rows is { } rows) text.Append("  rows:\n").Append(await rows(kit, org));

        var store = await LoadedAsync(cs);
        var differences = SettingsUpgradesAsBefore.ViewDifferences(store);
        differences.Should().BeEmpty("each SDK view the upgrades read lists what its model member lists, in the same order");
        var tables = components.Select(c => c.Table).ToHashSet(StringComparer.Ordinal);
        text.Append("  what the SDK reads answer for the arranged tables:\n");
        foreach (var (table, column, reason) in upgrade.AsBefore(store).Where(s => tables.Contains(s.Table)))
            text.Append("    ").Append(column is null ? table : table + "." + column).Append(": ").Append(reason).Append('\n');
        if (upgrade.Name == "AuditSettingsUpgrade")
            foreach (var (entity, attribute, value, canBeChanged) in SettingsUpgradesAsBefore.AuditSettings(store).Where(s => tables.Contains(s.Entity)))
                text.Append("    ").Append(attribute is null ? entity : entity + "." + attribute).Append(": without a kept value, ")
                    .Append(value ? "true" : "false").Append(canBeChanged ? ", can be changed" : ", fixed").Append('\n');
        if (upgrade.Name == "CurrencyColumnsUpgrade")
            text.Append("    tables to upgrade: ").Append(string.Join(", ", SettingsUpgradesAsBefore.CurrencyTables(store))).Append('\n')
                .Append("    legacy navigation properties: ").Append(string.Join(", ", SettingsUpgradesAsBefore.LegacyCurrencyNavigations(store))).Append('\n');
        if (upgrade.Name == "QueueSettingsUpgrade")
            text.Append("    the default queues read: ").Append(SettingsUpgradesAsBefore.QueueBackfill(store)).Append('\n');

        List<(string Table, string? Column)> flagged = upgrade.Name == "AuditSettingsUpgrade" ? [(UserTable, "new_name")] : [(OrgTable, null)];
        foreach (var notAFlag in upgrade.NotAFlag)
        {
            await notAFlag(cs);
            text.Append("--- a run with a kept value that is not a flag\n").Append(await ComponentsAsync(org, flagged));
            await RunAsync(upgrade, await LoadedAsync(cs), factory, org, text);
        }
        if (upgrade.Valid is { } valid)
        {
            await valid(cs);
            text.Append("--- the value replaced by a flag\n").Append(await ComponentsAsync(org, flagged));
            store = await LoadedAsync(cs);
        }

        text.Append("--- the run\n");
        await RunAsync(upgrade, store, factory, org, text);
        text.Append("  the arranged tables and columns:\n").Append(await ComponentsAsync(org, components));
        if (upgrade.Rows is { } after) text.Append("  rows:\n").Append(await after(kit, org));
        var stamp = store.VersionStamp;

        text.Append("--- a second run, on the same store\n");
        await RunAsync(upgrade, store, factory, org, text);
        text.Append("  version stamp ").Append(store.VersionStamp == stamp ? "unchanged" : "changed").Append('\n');
        if (upgrade.Rows is { } second) text.Append("  rows:\n").Append(await second(kit, org));

        text.Append("--- a run on the store loaded again\n");
        var reloaded = await LoadedAsync(cs);
        var reloadedStamp = reloaded.VersionStamp;
        await RunAsync(upgrade, reloaded, factory, org, text);
        text.Append("  version stamp ").Append(reloaded.VersionStamp == reloadedStamp ? "unchanged" : "changed").Append('\n');
        if (upgrade.Rows is { } third) text.Append("  rows:\n").Append(await third(kit, org));

        if (upgrade.Last is { } last)
        {
            var (label, lastComponents) = await last(kit, org);
            text.Append("--- ").Append(label).Append('\n').Append(await ComponentsAsync(org, lastComponents));
            var arranged = await LoadedAsync(cs);
            text.Append("  tables with access teams in the store: ").Append(I(arranged.AccessTeamTables.Count)).Append('\n');
            await RunAsync(upgrade, arranged, factory, org, text);
            text.Append("  after:\n").Append(await ComponentsAsync(org, lastComponents));
        }
    }

    /// <summary>One run: its outcome, its log lines, then the metadata written since the last dump.</summary>
    private static async Task RunAsync(Upgrade upgrade, IMetadataStore store, IDbConnectionFactory factory, SolutionImportProbeTests.Org org, StringBuilder text)
    {
        var logger = new ListLogger();
        text.Append("  ").Append(await OutcomeAsync(() => upgrade.Run(store, factory, logger))).Append('\n');
        foreach (var line in logger.Lines) text.Append("  log ").Append(line).Append('\n');
        text.Append(await org.RowsAsync());
    }

    private static async Task<string> OutcomeAsync(Func<Task> run)
    {
        try
        {
            await run();
            return "done";
        }
        catch (Exception ex)
        {
            return "! " + ex.GetType().Name + ": " + ex.Message;
        }
    }
}
