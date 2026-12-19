using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Core.Errors;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Planning;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Solution;
namespace Xrmd.Admin.Migration.Import;

/// <summary>
/// The custom data schema of the source that no solution carries (<c>schema/delta.json</c>, spec decision 12; plan M4b task 2),
/// applied after the solutions, item by item through the core's metadata messages, each in a transaction of its own: tables, columns
/// (a lookup with its relationship), N:N relationships, then option values. An item that already exists is skipped (info
/// <c>schema-exists</c>); one that fails is a warning <c>schema-item-failed</c> with its error code, and fails the phase with the
/// option <c>strict</c>. Each item is marked in the ledger (<c>schema/delta/&lt;kind&gt;/&lt;name&gt;</c>) once handled. The
/// metadata is the Web API JSON of the source: its annotations are dropped and the <c>@odata.type</c> the serializer needs is set
/// from the item when a cast GET left it out.
/// <para>
/// With maps (migration table mapping spec §8.3, R7): the items of a source table mapped to another table are applied to the target
/// table. Its custom columns are created there when absent (one that exists is kept: the map check has refused one of another type),
/// unless the map lists them (they are written to their listed column) or the entry says <c>customColumns: drop</c> (warning
/// <c>column-dropped</c> per column); a lookup or N:N to a mapped table points to the target table (R5); an N:N the map names is the
/// target's own and is not created; the table itself is never created, and its local option and status values are left to the value
/// and state translation (R3, R4).
/// </para>
/// </summary>
public sealed class SchemaDeltaApplier(MigrationPhaseContext context, IServiceProvider services, bool strict)
{
    public const string DeltaPath = "schema/delta.json", UnsupportedPath = "schema/unsupported.json";

    private const int Phase = SchemaPhase.PhaseOrder;

    private readonly MetadataOperations _metadata = services.GetRequiredService<MetadataOperations>();

    /// <summary>
    /// Reports <c>schema/unsupported.json</c> (optional) and, with the option <c>strict</c>, fails before anything is imported when it
    /// lists an item. Each item is reported once, however often the phase runs. An item of a mapped table is reported under its
    /// target table (<paramref name="maps"/>).
    /// </summary>
    public async Task ReportUnsupportedAsync(MapSet maps, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(maps);
        var package = context.Package;
        if (package.Manifest.Entries.Any(e => e.Path == UnsupportedPath) && await ReadAsync(package, UnsupportedPath, ct) is JsonArray unsupported)
        {
            var names = new List<string>();
            foreach (var item in unsupported.OfType<JsonObject>())
            {
                var kind = (string?)item["kind"] ?? "item";
                var name = (string?)item["name"] ?? "";
                var dot = name.IndexOf('.');
                names.Add(name);
                var table = dot > 0 ? name[..dot] : name;
                await context.Ledger.IssueAsync(new MigrationIssue(Phase, MigrationIssue.Warning, "unsupported", maps.TargetOf(table) ?? table, null,
                    dot > 0 ? name[(dot + 1)..] : null, $"The {kind} {name} is not imported: {(string?)item["reason"]}."), ct);
            }
            if (strict && names.Count > 0)
                throw new MigrationPhaseException($"The package has items xrmverse cannot import (option strict): {string.Join(", ", names)}.");
        }
    }

    /// <summary>
    /// The tables <see cref="ApplyAsync"/> would create from <c>schema/delta.json</c> (optional): those of its <c>tables</c> that no
    /// entry of <paramref name="maps"/> sends to another table. For the dry run (table mapping spec §8.6), which creates nothing.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DeltaTablesAsync(PackageReader package, MapSet maps, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(maps);
        if (!package.Manifest.Entries.Any(e => e.Path == DeltaPath) || await ReadAsync(package, DeltaPath, ct) is not JsonObject delta) return [];
        return [.. Items(delta, "tables").Select(i => (string?)i["table"]).OfType<string>().Where(t => maps.TargetOf(t) is null)];
    }

    /// <summary>The (source table, column) pairs of the <c>columns</c> of <c>schema/delta.json</c> (optional), for the map check (R9).</summary>
    public static async Task<IReadOnlySet<(string Table, string Column)>> DeltaColumnsAsync(PackageReader package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!package.Manifest.Entries.Any(e => e.Path == DeltaPath) || await ReadAsync(package, DeltaPath, ct) is not JsonObject delta)
            return new HashSet<(string, string)>();
        return Items(delta, "columns").Select(i => ((string?)i["table"], (string?)i["column"]))
            .Where(c => c.Item1 is not null && c.Item2 is not null).Select(c => (c.Item1!, c.Item2!)).ToHashSet();
    }

    /// <summary>Applies <c>schema/delta.json</c> (optional), after the solutions, under the target names of <paramref name="maps"/>.</summary>
    public async Task ApplyAsync(MapSet maps, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(maps);
        var package = context.Package;
        if (!package.Manifest.Entries.Any(e => e.Path == DeltaPath) || await ReadAsync(package, DeltaPath, ct) is not JsonObject delta) return;
        string TableOf(string table) => maps.TargetOf(table) ?? table;

        var columns = Items(delta, "columns");
        // The (source table, column) pairs a renamed table carries to its target (R7).
        var carried = new HashSet<(string Table, string Column)>();
        foreach (var item in Items(delta, "tables"))
        {
            var table = (string)item["table"]!;
            // A table mapped to another table lands in that one: it is not created (its columns go to the target below).
            if (maps.TargetOf(table) is not null) continue;
            await ApplyAsync("table", table, table, null, () =>
            {
                var entity = SourceMetadataConverter.Table(item["metadata"]!);
                var primaryName = entity.PrimaryNameAttribute ?? "";
                var primary = columns.FirstOrDefault(c => (string?)c["table"] == table && (string?)c["column"] == primaryName) is { } p
                    ? Column(p) as TextColumn : null;
                primary ??= new TextColumn { LogicalName = primaryName, SchemaName = primaryName, MaxLength = 100,
                    RequiredLevel = new RequiredLevelSetting { Value = RequirementLevel.ApplicationRequired } };
                // The table settings of the source (IsValidForQueue too, plan 4.1a) travel on the entity; the store applies their rules.
                return CreateEntity(entity, primary, entity.HasActivities ?? false, entity.HasNotes ?? false);
            }, ct);
        }

        foreach (var item in columns)
        {
            var source = (string)item["table"]!;
            var column = (string)item["column"]!;
            var type = (string?)item["type"];
            var table = TableOf(source);
            if (maps.BySource(source) is { IsRenamed: true } entry)
            {
                // A listed column is written to its target column (R3): nothing to create.
                if (entry.Columns.ContainsKey(column)) continue;
                if (!entry.CarryCustomColumns)
                {
                    await DroppedAsync(source, table, column, ct);
                    continue;
                }
                carried.Add((source, column));
            }
            if (type is "Customer")
            {
                await FailedAsync("column", $"{table}.{column}", table, column, "0x80040203",
                    "a Customer column is created with its two relationships: create it in a solution, the delta has only one", ct);
                continue;
            }
            if (type is "Lookup")
            {
                if (item["relationship"] is not JsonObject relationship)
                {
                    await FailedAsync("column", $"{table}.{column}", table, column, "0x80040203", "the lookup has no relationship in the package", ct);
                    continue;
                }
                await ApplyAsync("column", $"{table}.{column}", table, column, () =>
                {
                    var lookup = LookupOf(Column(item, table));
                    var oneToMany = SourceMetadataConverter.OneToManyOf(relationship);
                    // R5: both ends under their target names; a referenced table that is mapped is referenced by its own key.
                    oneToMany.ReferencingEntity = table;
                    if (oneToMany.ReferencedEntity is { } referenced && maps.TargetOf(referenced) is { } target)
                    {
                        oneToMany.ReferencedEntity = target;
                        oneToMany.ReferencedAttribute = services.GetRequiredService<IMetadataStore>().GetTable(target)?.PrimaryIdAttribute
                            ?? throw new InvalidOperationException($"The target table '{target}' of '{referenced}' does not exist.");
                    }
                    if (lookup.Targets is { } targets) lookup.Targets = [.. targets.Select(TableOf)];
                    return CreateOneToMany(lookup, oneToMany);
                }, ct);
            }
            else await ApplyAsync("column", $"{table}.{column}", table, column, () => CreateAttribute(table, Column(item, table)), ct);

            // R7 "with its options": a carried choice the target already had gets the source's options it lacks.
            if (carried.Contains((source, column)) && type is "Picklist" or "MultiSelectPicklist") await AddMissingOptionsAsync(item, table, column, ct);
        }

        foreach (var item in Items(delta, "relationships"))
        {
            var name = (string)item["schemaName"]!;
            // An N:N the map names goes into the target's own relationship (checked by the map check): nothing to create.
            if (maps.RelationshipTargetOf(name) is not null) continue;
            var first = (string?)item["metadata"]?["Entity1LogicalName"];
            await ApplyAsync("relationship", name, first is null ? null : TableOf(first), null, () =>
            {
                var relationship = SourceMetadataConverter.ManyToManyOf(item["metadata"]!);
                // R5: an end that is mapped is the target table (the intersect columns are the server's).
                if (relationship.Entity1LogicalName is { } one) relationship.Entity1LogicalName = TableOf(one);
                if (relationship.Entity2LogicalName is { } two) relationship.Entity2LogicalName = TableOf(two);
                return CreateManyToMany(relationship, relationship.IntersectEntityName ?? name);
            }, ct);
        }

        foreach (var item in Items(delta, "optionValues"))
        {
            var table = (string?)item["table"];
            var column = (string?)item["column"];
            var set = (string?)item["optionSet"];
            var value = (int)item["value"]!;
            // A local value of a mapped table's column that is not carried is left to the value translation (R3): the column is not
            // on the target. A carried column's value goes to the target's column; a global option set's value is the set's.
            var isCarried = table is not null && column is not null && carried.Contains((table, column));
            if (table is not null && maps.TargetOf(table) is not null && !isCarried
                && (set is null || services.GetRequiredService<IMetadataStore>().GetChoiceSet(set) is null)) continue;
            var option = item["metadata"] as JsonObject;
            await ApplyAsync("option", $"{set ?? $"{table}.{column}"}:{value}", table is null ? null : TableOf(table), column, () =>
            {
                // The label as given, not cleaned (S.2h2b2, Decision 5).
                var label = option?["Label"] is JsonObject given
                    ? SourceMetadataConverter.Read<LabelSet>(given.ToJsonString())
                    : SourceMetadataConverter.LabelOf(null, value.ToString(CultureInfo.CurrentCulture));
                // The Web API can name a local option set too (M6 run): only a global set the organization has is one.
                return set is not null && (table is null || column is null || services.GetRequiredService<IMetadataStore>().GetChoiceSet(set) is not null)
                    ? InsertOptionValue(value, label, set)
                    : InsertOptionValue(value, label, table is null ? null : TableOf(table), column);
            }, ct);
        }

        // xrmverse has no InsertStatusValue: a status value the delta needs is reported, as the unsupported items are.
        foreach (var item in Items(delta, "statusValues"))
        {
            var table = (string?)item["table"];
            // The status of a mapped table goes through the state translation (R4).
            if (table is not null && maps.TargetOf(table) is not null) continue;
            var column = (string?)item["column"];
            var name = $"{table}.{column}:{(int?)item["value"]}";
            await context.Ledger.IssueAsync(new MigrationIssue(Phase, MigrationIssue.Warning, "unsupported", table, null, column,
                $"The status value {name} (state {(int?)item["state"]}) is not imported: xrmverse cannot add a status value outside a solution."), ct);
            if (strict) throw new MigrationPhaseException($"The status value {name} cannot be imported (option strict).");
        }
    }

    /// <summary>Builds the item's request with <paramref name="build"/> and runs it; a request that cannot be built fails the item, not the run.</summary>
    private async Task ApplyAsync(string kind, string name, string? table, string? column, Func<Request> build, CancellationToken ct)
    {
        var key = $"schema/delta/{kind}/{name}";
        if (await context.Store.IsChunkDoneAsync(context.RunId, key, ct)) return;
        try
        {
            var request = build();
            // Checked first: the create's own checks (a custom name's publisher prefix) would fail an item that exists.
            if (Exists(request)) throw new XrmdFaultException(ErrorCodes.DuplicateRecord, "exists", 412);
            // The model door of the metadata messages, in a transaction of its own (S.2h2b2, Decision 5).
            await _metadata.ExecuteAsync(request, context.Caller, null, ct);
        }
        catch (XrmdFaultException ex) when (ex.ErrorCode == ErrorCodes.DuplicateRecord)
        {
            await context.Ledger.IssueAsync(new MigrationIssue(Phase, MigrationIssue.Info, "schema-exists", table, null, column,
                $"The {kind} {name} already exists in the organization: it is kept as it is."), ct);
        }
        catch (Exception ex) when (ex is XrmdFaultException or ArgumentException or InvalidOperationException or NotSupportedException or JsonException
            or InvalidCastException or FormatException or NullReferenceException)
        {
            await FailedAsync(kind, name, table, column, ex is XrmdFaultException f ? $"0x{f.ErrorCode:x8}" : "0x80040203", ex.Message, ct);
            return;
        }
        await MarkAsync(key, ct);
    }

    /// <summary>
    /// Whether the published metadata already has what <paramref name="request"/> creates, read on the model instances the SDK views
    /// were conversions of (S.2h2b2, Decision 5).
    /// </summary>
    private bool Exists(Request request)
    {
        var store = services.GetRequiredService<IMetadataStore>();
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        T Get<T>(string name) => (T)request.Parameters[name]!;
        string? Text(string name) => request.Parameters.GetValueOrDefault(name) as string;
        switch (request.Name)
        {
            case "CreateEntity":
                var entity = Get<TableDefinition>("Entity");
                return store.GetTable(entity.LogicalName ?? entity.SchemaName?.ToLowerInvariant() ?? "") is not null;
            case "CreateAttribute":
                var attribute = Get<ColumnDefinition>("Attribute");
                return store.GetTable(Text("EntityName")!)?.Attributes?.Any(a => Same(a.LogicalName, attribute.LogicalName ?? attribute.SchemaName)) == true;
            case "CreateOneToMany":
                var oneToMany = Get<OneToManyRelationship>("OneToManyRelationship");
                var lookup = Get<LookupColumn>("Lookup");
                return store.GetRelationshipDefinition(oneToMany.SchemaName!) is not null
                    || store.GetTable(oneToMany.ReferencingEntity!)?.Attributes?.Any(a => Same(a.LogicalName, lookup.LogicalName ?? lookup.SchemaName)) == true;
            case "CreateManyToMany":
                return store.GetRelationshipDefinition(Get<ManyToManyRelationship>("ManyToManyRelationship").SchemaName!) is not null;
            case "InsertOptionValue":
                var value = (int?)request.Parameters["Value"];
                return Text("OptionSetName") is null
                    ? store.GetTable(Text("EntityLogicalName")!)?.Attributes?.FirstOrDefault(a => Same(a.LogicalName, Text("AttributeLogicalName"))) is ChoiceColumnBase e
                        && e.OptionSet?.Options?.Any(o => o.Value == value) == true
                    : store.GetChoiceSet(Text("OptionSetName")!) is ChoiceSet set && set.Options?.Any(o => o.Value == value) == true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Adds to <paramref name="table"/>.<paramref name="column"/> each option of the source column (<paramref name="item"/>'s metadata)
    /// it lacks, each one an item of its own. Nothing happens for a column the delta has just created (it has them all).
    /// </summary>
    private async Task AddMissingOptionsAsync(JsonObject item, string table, string column, CancellationToken ct)
    {
        var store = services.GetRequiredService<IMetadataStore>();
        // The model column (S.2h2b2, Decision 5).
        if (store.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column) is not ChoiceColumnBase existing) return;
        var have = existing.OptionSet?.Options?.Select(o => o.Value).ToHashSet() ?? [];
        var global = existing.OptionSet is { IsGlobal: true, Name: { } name } ? name : null;
        var options = (item["metadata"]?["OptionSet"] as JsonObject ?? item["metadata"]?["GlobalOptionSet"] as JsonObject)?["Options"] as JsonArray;
        foreach (var option in options?.OfType<JsonObject>() ?? [])
        {
            if ((int?)option["Value"] is not int value || have.Contains(value)) continue;
            await ApplyAsync("option", $"{table}.{column}:{value}", table, column, () => InsertOptionValue(value,
                SourceMetadataConverter.LabelOf(option, value.ToString(CultureInfo.CurrentCulture)), global, global is null ? table : null,
                global is null ? column : null), ct);
        }
    }

    /// <summary>A custom column of a mapped table the map drops (<c>customColumns: drop</c>): reported once, not created.</summary>
    private async Task DroppedAsync(string source, string table, string column, CancellationToken ct)
    {
        var key = $"schema/delta/column/{table}.{column}";
        if (await context.Store.IsChunkDoneAsync(context.RunId, key, ct)) return;
        // Information: the census of phase 1 counts the rows whose value is dropped (warning).
        await context.Ledger.IssueAsync(new MigrationIssue(Phase, MigrationIssue.Info, "column-dropped", table, null, column,
            $"The custom column {source}.{column} is not created on {table} (customColumns: drop)."), ct);
        await MarkAsync(key, ct);
    }

    private async Task FailedAsync(string kind, string name, string? table, string? column, string code, string reason, CancellationToken ct)
    {
        await context.Ledger.IssueAsync(new MigrationIssue(Phase, MigrationIssue.Warning, "schema-item-failed", table, null, column,
            $"The {kind} {name} could not be created ({code}): {reason}"), ct);
        if (strict) throw new MigrationPhaseException($"The {kind} {name} could not be created ({code}, option strict): {reason}");
        await MarkAsync($"schema/delta/{kind}/{name}", ct);
    }

    private async Task MarkAsync(string key, CancellationToken ct)
    {
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        await using var tx = conn.BeginTransaction();
        await context.Store.MarkChunkAsync(context.RunId, Phase, key, 1, 0, new DataSession(conn, tx), ct);
        await tx.CommitAsync(ct);
    }

    // The requests of the delta, with the parameters, in the order, that the metadata door made of the SDK requests built here before
    // (S.2h2b2, Decision 5).

    /// <remarks><c>HasFeedback</c> is false, as the SDK request carried it.</remarks>
    private static Request CreateEntity(TableDefinition entity, TextColumn primary, bool hasActivities, bool hasNotes) => new()
    {
        Name = "CreateEntity",
        Parameters =
        {
            ["Entity"] = entity, ["HasActivities"] = hasActivities, ["HasNotes"] = hasNotes, ["HasFeedback"] = false, ["PrimaryAttribute"] = primary,
        },
    };

    private static Request CreateAttribute(string table, ColumnDefinition attribute) => new()
    {
        Name = "CreateAttribute",
        Parameters = { ["Attribute"] = attribute, ["EntityName"] = table },
    };

    private static Request CreateOneToMany(LookupColumn lookup, OneToManyRelationship relationship) => new()
    {
        Name = "CreateOneToMany",
        Parameters = { ["Lookup"] = lookup, ["OneToManyRelationship"] = relationship },
    };

    private static Request CreateManyToMany(ManyToManyRelationship relationship, string intersect) => new()
    {
        Name = "CreateManyToMany",
        Parameters = { ["IntersectEntitySchemaName"] = intersect, ["ManyToManyRelationship"] = relationship },
    };

    /// <summary>The InsertOptionValue of a value of the global choice <paramref name="optionSet"/>.</summary>
    private static Request InsertOptionValue(int value, LabelSet label, string optionSet) => new()
    {
        Name = "InsertOptionValue",
        Parameters = { ["Label"] = label, ["Value"] = value, ["OptionSetName"] = optionSet },
    };

    /// <summary>The InsertOptionValue of a value of the local choice <paramref name="table"/>.<paramref name="column"/>.</summary>
    private static Request InsertOptionValue(int value, LabelSet label, string? table, string? column) => new()
    {
        Name = "InsertOptionValue",
        Parameters = { ["Label"] = label, ["Value"] = value, ["EntityLogicalName"] = table, ["AttributeLogicalName"] = column },
    };

    /// <summary>The InsertOptionValue of a carried choice's option: every name given, the unused ones null.</summary>
    private static Request InsertOptionValue(int value, LabelSet label, string? optionSet, string? table, string? column) => new()
    {
        Name = "InsertOptionValue",
        Parameters =
        {
            ["Label"] = label, ["Value"] = value, ["OptionSetName"] = optionSet, ["EntityLogicalName"] = table, ["AttributeLogicalName"] = column,
        },
    };

    /// <summary>
    /// <paramref name="column"/> as a lookup, or today's <see cref="InvalidCastException"/> with the SDK type names today's cast printed
    /// (S.2h2b2, Decision 6).
    /// </summary>
    private static LookupColumn LookupOf(ColumnDefinition column) => column as LookupColumn ?? throw new InvalidCastException(
        $"Unable to cast object of type '{SourceMetadataConverter.SdkText(column.GetType().ToString())}' to type 'Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata'.");

    private static ColumnDefinition Column(JsonObject item, string? table = null) => SourceMetadataConverter.Column(item, table);

    internal static string? Clean(JsonNode? metadata, string? defaultType) => SourceMetadataConverter.Clean(metadata, defaultType);

    private static List<JsonObject> Items(JsonObject delta, string name) => delta[name] is JsonArray a ? [.. a.OfType<JsonObject>()] : [];

    private static async Task<JsonNode?> ReadAsync(PackageReader package, string path, CancellationToken ct)
    {
        await using var s = package.OpenEntry(path);
        return await JsonNode.ParseAsync(s, cancellationToken: ct);
    }
}

/// <summary>
/// The requests of the archive tables (<see cref="Mapping.ArchiveSchema"/>, GAP-27): their metadata (CreateEntity, CreateAttribute,
/// CreateOneToMany, CreateCustomerRelationships) and their publisher, solution, form and view rows, as model requests
/// (<see cref="Request"/>) with the names, parameters and values, in the same order, that the metadata door made of the SDK requests
/// built here before (S.2h2b2, Decision 4). The archive decides what to create, this class only spells it as requests.
/// </summary>
internal static class ArchiveSchemaRequests
{
    /// <summary>The language of the labels the archive writes: the organization's base language (xrmverse labels in 1033).</summary>
    private const int Language = Mapping.MetadataMapTarget.BaseLanguage;

    private const string SolutionName = Mapping.ArchiveSchema.SolutionName;

    /// <summary>The archive table, with its primary name column: <paramref name="primary"/> (a copied text column of the source) when
    /// given, <c>subject</c> for an activity, else a text column <paramref name="primaryName"/> of its own.</summary>
    /// <remarks><c>HasFeedback</c> is false, as the SDK request carried it (S.2h2b2, Decision 4).</remarks>
    public static Request CreateEntity(string table, string displayName, SourceCatalogTable source, ArchiveColumn? primary,
        string primaryName, SourceCatalog catalog)
    {
        var activity = source.IsActivity;
        var entity = new TableDefinition
        {
            LogicalName = table,
            SchemaName = table,
            DisplayName = Label(displayName),
            DisplayCollectionName = Label(displayName),
            OwnershipType = source.Ownership == "organization" ? TableOwnership.OrganizationOwned : TableOwnership.UserOwned,
        };
        if (activity) entity.IsActivity = true;
        TextColumn primaryAttribute;
        if (activity)
        {
            var subject = source.Columns.FirstOrDefault(c => c.LogicalName == "subject");
            primaryAttribute = new TextColumn
            {
                LogicalName = "subject", SchemaName = "Subject", MaxLength = Length(subject?.MaxLength, 200, 4000), DisplayName = Label(subject?.DisplayName ?? "subject"),
            };
        }
        else if (primary is { } column) primaryAttribute = (TextColumn)Attribute(source, column, catalog);
        else primaryAttribute = new TextColumn { LogicalName = primaryName, SchemaName = primaryName, MaxLength = 100, DisplayName = Label("Name") };
        primaryAttribute.RequiredLevel = NotRequired();
        // Notes and activities of other tables can then regard an archived row (R5 points them here).
        return new Request
        {
            Name = "CreateEntity",
            Parameters =
            {
                ["Entity"] = entity, ["HasActivities"] = !activity, ["HasNotes"] = true, ["HasFeedback"] = false,
                ["PrimaryAttribute"] = primaryAttribute, ["SolutionUniqueName"] = SolutionName,
            },
        };
    }

    /// <summary>The archive column of a copied source column, or the text column of a lookup the archive does not keep.</summary>
    public static Request CreateAttribute(string table, SourceCatalogTable source, ArchiveColumn column, SourceCatalog catalog) => new()
    {
        Name = "CreateAttribute",
        Parameters = { ["Attribute"] = Attribute(source, column, catalog), ["EntityName"] = table, ["SolutionUniqueName"] = SolutionName },
    };

    /// <summary>A lookup the archive keeps: to <paramref name="referenced"/> of each of its source's targets, by that table's key.</summary>
    public static Request Lookup(string table, SourceCatalogTable source, ArchiveColumn column, Func<string, string> referenced,
        Func<string, string> keyOf)
    {
        var c = column.Source;
        var lookup = Named(new LookupColumn(), column.Target!, c.DisplayName ?? c.LogicalName);
        OneToManyRelationship Relationship(string target, string name) => new()
        {
            SchemaName = name, ReferencedEntity = referenced(target), ReferencedAttribute = keyOf(target), ReferencingEntity = table,
        };
        if (c.AttributeType == "Customer")
            return new Request
            {
                Name = "CreateCustomerRelationships",
                Parameters =
                {
                    ["Lookup"] = lookup,
                    ["OneToManyRelationships"] = ArchiveColumns.CustomerTargets
                        .Select(t => Relationship(t, ArchiveNames.Relationship(source.LogicalName, c.LogicalName + "_" + t))).ToArray(),
                    ["SolutionUniqueName"] = SolutionName,
                },
            };
        return new Request
        {
            Name = "CreateOneToMany",
            Parameters =
            {
                ["Lookup"] = lookup,
                ["OneToManyRelationship"] = Relationship(c.Targets[0], ArchiveNames.Relationship(source.LogicalName, c.LogicalName)),
                ["SolutionUniqueName"] = SolutionName,
            },
        };
    }

    public static Request CreatePublisher(Guid id, string uniqueName, string friendlyName, string prefix, int optionValuePrefix) => new()
    {
        Name = "Create",
        Parameters =
        {
            ["Target"] = new Record("publisher", id)
            {
                ["uniquename"] = uniqueName, ["friendlyname"] = friendlyName, ["customizationprefix"] = prefix,
                ["customizationoptionvalueprefix"] = optionValuePrefix,
            },
        },
    };

    public static Request CreateSolution(string uniqueName, string friendlyName, string version, Guid publisherId, string description) => new()
    {
        Name = "Create",
        Parameters =
        {
            ["Target"] = new Record("solution")
            {
                ["uniquename"] = uniqueName, ["friendlyname"] = friendlyName, ["version"] = version,
                ["publisherid"] = new RecordReference { LogicalName = "publisher", Id = publisherId },
                ["description"] = description,
            },
        },
    };

    /// <summary>The default main form (type 2, active) of <paramref name="table"/>, in the archive solution.</summary>
    public static Request CreateMainForm(Guid formId, string name, string table, string formXml) => new()
    {
        Name = "Create",
        Parameters =
        {
            ["Target"] = new Record("systemform", formId)
            {
                ["name"] = name, ["objecttypecode"] = table, ["type"] = new ChoiceValue(2), ["isdefault"] = true,
                ["formactivationstate"] = new ChoiceValue(1), ["formxml"] = formXml,
            },
            ["SolutionUniqueName"] = SolutionName,
        },
    };

    /// <summary>The default public view (query type 0, a whole number as the SDK request held it) of <paramref name="table"/>, in the
    /// archive solution (S.2h2b2, Decision 4).</summary>
    public static Request CreateView(string name, string table, string fetchXml, string layoutXml) => new()
    {
        Name = "Create",
        Parameters =
        {
            ["Target"] = new Record("savedquery")
            {
                ["name"] = name, ["returnedtypecode"] = table, ["querytype"] = 0, ["isdefault"] = true,
                ["fetchxml"] = fetchXml, ["layoutxml"] = layoutXml,
            },
            ["SolutionUniqueName"] = SolutionName,
        },
    };

    public static Request UpdateFormXml(Guid formId, string formXml) => new()
    {
        Name = "Update",
        Parameters = { ["Target"] = new Record("systemform", formId) { ["formxml"] = formXml } },
    };

    private static ColumnDefinition Attribute(SourceCatalogTable source, ArchiveColumn column, SourceCatalog catalog)
    {
        var c = column.Source;
        if (column.Kind == ArchiveColumnKind.LookupAsText)
            return Named(new TextColumn { MaxLength = 4000 }, column.TextTarget!, (c.DisplayName ?? c.LogicalName) + " (name)");
        ColumnDefinition attribute = c.AttributeType switch
        {
            "String" => new TextColumn { MaxLength = Length(c.MaxLength, 100, 4000), Format = Enum<TextDisplayFormat>(c.Format, StringFormats) },
            "Memo" => new MemoColumn { MaxLength = Length(c.MaxLength, 2000, 1_048_576) },
            "Integer" => new IntegerColumn
            {
                MinValue = Whole(c.MinValue), MaxValue = Whole(c.MaxValue), Format = Enum<IntegerDisplayFormat>(c.Format, IntegerFormats),
            },
            "BigInt" => new BigIntColumn(),
            "Decimal" => new DecimalColumn
            {
                Precision = c.Precision, MinValue = c.MinValue is double min ? (decimal)min : null, MaxValue = c.MaxValue is double max ? (decimal)max : null,
            },
            "Double" => new DoubleColumn { Precision = c.Precision, MinValue = c.MinValue, MaxValue = c.MaxValue },
            "Money" => new MoneyColumn { Precision = c.Precision, MinValue = c.MinValue, MaxValue = c.MaxValue },
            "Boolean" => new BooleanColumn
            {
                OptionSet = new BooleanChoiceSet
                {
                    TrueOption = Option(Label(OptionLabel(catalog, source, c, 1) ?? "Yes"), 1),
                    FalseOption = Option(Label(OptionLabel(catalog, source, c, 0) ?? "No"), 0),
                },
            },
            "DateTime" => new DateTimeColumn
            {
                Format = c.Format == "DateOnly" || c.DateBehavior == "DateOnly" ? DateTimeDisplayFormat.DateOnly : DateTimeDisplayFormat.DateAndTime,
                DateTimeBehavior = new DateTimeBehaviorName
                {
                    Value = c.DateBehavior switch
                    {
                        "DateOnly" => "DateOnly",
                        "TimeZoneIndependent" => "TimeZoneIndependent",
                        _ => "UserLocal",
                    },
                },
            },
            "Picklist" or "State" or "Status" => new ChoiceColumn { OptionSet = Options(catalog, source, c) },
            "Virtual" when column.IsMultiSelect => new MultiChoiceColumn { OptionSet = Options(catalog, source, c) },
            _ => throw new NotSupportedException($"The column '{source.LogicalName}.{c.LogicalName}' of type {c.AttributeType} has no archive column."),
        };
        return Named(attribute, column.Target!, c.DisplayName ?? c.LogicalName);
    }

    private static T Named<T>(T attribute, string name, string label) where T : ColumnDefinition
    {
        attribute.LogicalName = name;
        attribute.SchemaName = name;
        attribute.DisplayName = Label(label);
        attribute.RequiredLevel = NotRequired();
        return attribute;
    }

    /// <summary>The required level <c>None</c>, changeable, as the SDK managed property of that value read (S.2h2b2, Decision 4).</summary>
    private static RequiredLevelSetting NotRequired() => new() { Value = RequirementLevel.None };

    private static readonly string[] StringFormats = ["Text", "TextArea", "Email", "Url", "Phone", "TickerSymbol"];
    private static readonly string[] IntegerFormats = ["None", "Duration", "TimeZone", "Language", "Locale"];

    /// <summary>A format the archive can take (the source's name of it, the model enum's name, which is the SDK enum's); null (the
    /// default) for another or none (S.2h2b2, Decision 4).</summary>
    private static T? Enum<T>(string? name, string[] allowed) where T : struct, Enum =>
        name is not null && allowed.Contains(name, StringComparer.OrdinalIgnoreCase) && System.Enum.TryParse<T>(name, true, out var value) ? value : null;

    private static int Length(int? given, int fallback, int max) => Math.Clamp(given is > 0 ? given.Value : fallback, 1, max);

    private static int? Whole(double? value) => value is double v ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : null;

    private static ChoiceSet Options(SourceCatalog catalog, SourceCatalogTable table, SourceCatalogColumn column) => new()
    {
        Options = [.. catalog.Options
            .Where(o => o.Table == table.LogicalName && o.Column == column.LogicalName)
            .DistinctBy(o => o.Value).OrderBy(o => o.Value)
            .Select(o => Option(Label(string.IsNullOrWhiteSpace(o.Label) ? o.Value.ToString(CultureInfo.InvariantCulture) : o.Label!), o.Value))],
        IsGlobal = false,
        OptionSetType = ChoiceSetKind.Picklist,
    };

    private static string? OptionLabel(SourceCatalog catalog, SourceCatalogTable table, SourceCatalogColumn column, int value) =>
        catalog.Options.FirstOrDefault(o => o.Table == table.LogicalName && o.Column == column.LogicalName && o.Value == value)?.Label is { Length: > 0 } label
            ? label : null;

    /// <summary>An option of <paramref name="value"/> with <paramref name="label"/>, as an SDK <c>new OptionMetadata(label, value)</c>.</summary>
    private static ChoiceOption Option(LabelSet label, int value) => new() { Label = label, Value = value };

    /// <summary>A label in <see cref="Language"/> with no user label, as an SDK <c>new Label(text, language)</c> (S.2h2b2, Decision 4).</summary>
    private static LabelSet Label(string text) => new() { LocalizedLabels = [new LocalizedText { Label = text, LanguageCode = Language }] };
}

/// <summary>
/// Turns the Web API metadata of a source Dataverse environment (as <c>schema/source.json</c> and <c>schema/delta.json</c> hold it) into
/// model definitions (S.2h2b2, Decision 2): OData annotations and the source server's own properties left out, <c>@odata.type</c>
/// first.
/// </summary>
public static class SourceMetadataConverter
{
    /// <summary>The Web API properties the source's server owns: never sent back to a create.</summary>
    internal static readonly HashSet<string> ServerOwned = new(StringComparer.Ordinal)
    {
        "MetadataId", "IsManaged", "HasChanged", "ColumnNumber", "CreatedOn", "ModifiedOn", "IntroducedVersion", "IsCustomAttribute",
        "IsCustomEntity", "IsCustomRelationship", "ObjectTypeCode", "AttributeOf", "LinkedAttributeId", "InheritsFrom",
    };

    internal static readonly Dictionary<string, string> AttributeTypes = new(StringComparer.Ordinal)
    {
        ["String"] = "StringAttributeMetadata", ["Memo"] = "MemoAttributeMetadata", ["Integer"] = "IntegerAttributeMetadata",
        ["BigInt"] = "BigIntAttributeMetadata", ["Decimal"] = "DecimalAttributeMetadata", ["Double"] = "DoubleAttributeMetadata",
        ["Money"] = "MoneyAttributeMetadata", ["Boolean"] = "BooleanAttributeMetadata", ["DateTime"] = "DateTimeAttributeMetadata",
        ["Picklist"] = "PicklistAttributeMetadata", ["MultiSelectPicklist"] = "MultiSelectPicklistAttributeMetadata",
        ["Lookup"] = "LookupAttributeMetadata", ["Customer"] = "LookupAttributeMetadata", ["Status"] = "StatusAttributeMetadata",
        ["State"] = "StateAttributeMetadata", ["Uniqueidentifier"] = "UniqueIdentifierAttributeMetadata",
    };

    /// <summary>
    /// The metadata JSON without its OData annotations and the source server's own properties (at every depth), with
    /// <c>@odata.type</c> first (as the serializer requires), taken from the JSON or else from <paramref name="defaultType"/>.
    /// </summary>
    public static string? Clean(JsonNode? metadata, string? defaultType)
    {
        if (metadata is not JsonObject source) return null;
        var type = ((string?)source[MetadataJson.ODataTypeProperty])?.TrimStart('#');
        if (type is not null && type.StartsWith(MetadataJson.ODataTypePrefix, StringComparison.Ordinal)) type = type[MetadataJson.ODataTypePrefix.Length..];
        type ??= defaultType;
        var clean = new JsonObject();
        if (type is not null) clean[MetadataJson.ODataTypeProperty] = MetadataJson.ODataTypePrefix + type;
        foreach (var (key, value) in source)
            if (!key.Contains("@odata.", StringComparison.Ordinal) && !key.StartsWith('@') && !ServerOwned.Contains(key))
                clean[key] = Strip(value);
        return clean.ToJsonString();
    }

    private static JsonNode? Strip(JsonNode? node) => node switch
    {
        JsonObject o when o[MetadataJson.ODataTypeProperty] is not null => JsonNode.Parse(Clean(o, null)!),
        JsonObject o => new JsonObject(o.Where(p => !p.Key.Contains("@odata.", StringComparison.Ordinal) && !ServerOwned.Contains(p.Key))
            .Select(p => KeyValuePair.Create(p.Key, Strip(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Strip)]),
        _ => node?.DeepClone(),
    };

    // The model members (S.2h2b2, Decision 2): the cleaned JSON read with the model reader (MetadataJson), which writes for it what
    // the SDK reader wrote; the SDK members are gone with their last caller (S.2h2b2, Decision 10). Each failure keeps today's
    // exception and text (S.2h2b2, Decision 6): a JsonException names the types today's reader named (SdkTypeTexts), and a
    // relationship of the other kind is today's InvalidCastException.

    /// <summary>The column of <paramref name="item"/>, on <paramref name="table"/> (the target table of a mapped one).</summary>
    public static ColumnDefinition Column(JsonObject item, string? table = null)
    {
        var type = (string?)item["type"];
        var json = Clean(item["metadata"], type is not null ? AttributeTypes.GetValueOrDefault(type) : null)!;
        if (table is not null && JsonNode.Parse(json) is JsonObject metadata && metadata.ContainsKey("EntityLogicalName"))
        {
            metadata["EntityLogicalName"] = table;
            json = metadata.ToJsonString();
        }
        return Read<ColumnDefinition>(json);
    }

    /// <summary>The table of the Web API metadata <paramref name="metadata"/>.</summary>
    public static TableDefinition Table(JsonNode metadata) => Read<TableDefinition>(Clean(metadata, null)!);

    /// <summary>The one-to-many relationship of the Web API metadata <paramref name="metadata"/>.</summary>
    /// <exception cref="InvalidCastException">The metadata is of a many-to-many relationship (today's text).</exception>
    public static OneToManyRelationship OneToManyOf(JsonNode metadata) =>
        Read<RelationshipDefinition>(Clean(metadata, "OneToManyRelationshipMetadata")!) switch
        {
            null => null!,
            OneToManyRelationship oneToMany => oneToMany,
            var other => throw new InvalidCastException(CastText(other, "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata")),
        };

    /// <summary>The many-to-many relationship of the Web API metadata <paramref name="metadata"/>.</summary>
    /// <exception cref="InvalidCastException">The metadata is of a one-to-many relationship (today's text).</exception>
    public static ManyToManyRelationship ManyToManyOf(JsonNode metadata) =>
        Read<RelationshipDefinition>(Clean(metadata, "ManyToManyRelationshipMetadata")!) switch
        {
            null => null!,
            ManyToManyRelationship manyToMany => manyToMany,
            var other => throw new InvalidCastException(CastText(other, "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata")),
        };

    /// <summary>
    /// The label of an option's Web API metadata; <paramref name="fallback"/> in English when it has none (one localized label and no
    /// user label, as today's <c>new Label(fallback, 1033)</c> reads through its JSON).
    /// </summary>
    public static LabelSet LabelOf(JsonObject? option, string fallback) =>
        option?["Label"] is JsonObject label
            ? Read<LabelSet>(Clean(label, null)!)
            : new LabelSet { LocalizedLabels = [new LocalizedText { Label = fallback, LanguageCode = 1033 }] };

    /// <summary>
    /// <paramref name="json"/> read as <typeparamref name="T"/> with the model reader, from the string as today (a null string is
    /// today's <see cref="ArgumentNullException"/>); a <see cref="JsonException"/> is thrown again with the SDK type texts.
    /// </summary>
    internal static T Read<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, MetadataJson.Options)!;
        }
        catch (JsonException ex)
        {
            throw new JsonException(SdkText(ex.Message), ex.Path, ex.LineNumber, ex.BytePositionInLine, ex);
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException(SdkText(ex.Message), ex);
        }
    }

    /// <summary>The text of the cast of a relationship of the other kind, with the SDK type names today's cast printed.</summary>
    private static string CastText(RelationshipDefinition relationship, string to)
    {
        var from = relationship is OneToManyRelationship
            ? "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata"
            : "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata";
        return $"Unable to cast object of type '{from}' to type '{to}'.";
    }

    /// <summary><paramref name="message"/> with each model type text replaced by the SDK type text today's reader printed, longest key first.</summary>
    internal static string SdkText(string message)
    {
        foreach (var model in ModelTypeTexts)
            if (message.Contains(model, StringComparison.Ordinal)) message = message.Replace(model, SdkTypeTexts[model], StringComparison.Ordinal);
        return message;
    }

    /// <summary>
    /// The <see cref="Type.ToString"/> of each model type the reader can name in a fault, where it differs from the SDK type at the same
    /// place, mapped to the SDK type's text: the type names today's reader printed (S.2h2b2, Decision 6). Our own string literals, the
    /// same table as the Web API's metadata reader (S.2f6d2): every model type reachable from a column, a table, a relationship, a
    /// choice and a label, nullable and list forms included.
    /// (S.2h2b2, Decision 6) A copy of MetadataBodies' table; SdkTypeTextTablesTests.TheTwoTablesHoldTheSameEntries keeps them equal.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> SdkTypeTexts = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["System.Collections.Generic.Dictionary`2[System.String,System.Text.Json.JsonElement]"] = "Microsoft.Xrm.Sdk.KeyAttributeCollection",
        ["System.Collections.Generic.KeyValuePair`2[System.String,System.Text.Json.JsonElement]"] = "System.Collections.Generic.KeyValuePair`2[System.String,System.Object]",
        ["System.Collections.Generic.List`1[System.Int32]"] = "System.Int32[]",
        ["System.Collections.Generic.List`1[System.String]"] = "System.String[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ChoiceOption]"] = "Microsoft.Xrm.Sdk.Metadata.OptionMetadataCollection",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ColumnDefinition]"] = "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.LocalizedText]"] = "Microsoft.Xrm.Sdk.LocalizedLabelCollection",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.ManyToManyRelationship]"] = "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.OneToManyRelationship]"] = "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.RelationshipColumnPair]"] = "System.Collections.ObjectModel.Collection`1[Microsoft.Xrm.Sdk.Metadata.RelationshipAttribute]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TableKey]"] = "Microsoft.Xrm.Sdk.Metadata.EntityKeyMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TablePrivilege]"] = "Microsoft.Xrm.Sdk.Metadata.SecurityPrivilegeMetadata[]",
        ["System.Collections.Generic.List`1[Xrmd.Model.Metadata.TableSetting]"] = "Microsoft.Xrm.Sdk.EntitySetting[]",
        ["System.Nullable`1[System.Text.Json.JsonElement]"] = "Microsoft.Xrm.Sdk.Entity",
        ["System.Nullable`1[Xrmd.Model.Metadata.CascadeAction]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.CascadeType]",
        ["System.Nullable`1[Xrmd.Model.Metadata.ChoiceSetKind]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.OptionSetType]",
        ["System.Nullable`1[Xrmd.Model.Metadata.ColumnTypeCode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.DateTimeDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.DateTimeFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.InputMethodMode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.ImeMode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.IntegerDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.IntegerFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.LookupDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.LookupFormat]",
        ["System.Nullable`1[Xrmd.Model.Metadata.MenuBehavior]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AssociatedMenuBehavior]",
        ["System.Nullable`1[Xrmd.Model.Metadata.MenuGroup]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.AssociatedMenuGroup]",
        ["System.Nullable`1[Xrmd.Model.Metadata.SecurityBehaviors]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.SecurityTypes]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TableClusterMode]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.EntityClusterMode]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TableOwnership]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.OwnershipTypes]",
        ["System.Nullable`1[Xrmd.Model.Metadata.TextDisplayFormat]"] = "System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.StringFormat]",
        ["System.Text.Json.JsonElement"] = "Microsoft.Xrm.Sdk.Entity",
        ["Xrmd.Model.Metadata.BigIntColumn"] = "Microsoft.Xrm.Sdk.Metadata.BigIntAttributeMetadata",
        ["Xrmd.Model.Metadata.BooleanChoiceSet"] = "Microsoft.Xrm.Sdk.Metadata.BooleanOptionSetMetadata",
        ["Xrmd.Model.Metadata.BooleanColumn"] = "Microsoft.Xrm.Sdk.Metadata.BooleanAttributeMetadata",
        ["Xrmd.Model.Metadata.CascadeAction"] = "Microsoft.Xrm.Sdk.Metadata.CascadeType",
        ["Xrmd.Model.Metadata.CascadeSettings"] = "Microsoft.Xrm.Sdk.Metadata.CascadeConfiguration",
        ["Xrmd.Model.Metadata.ChoiceColumn"] = "Microsoft.Xrm.Sdk.Metadata.PicklistAttributeMetadata",
        ["Xrmd.Model.Metadata.ChoiceColumnBase"] = "Microsoft.Xrm.Sdk.Metadata.EnumAttributeMetadata",
        ["Xrmd.Model.Metadata.ChoiceOption"] = "Microsoft.Xrm.Sdk.Metadata.OptionMetadata",
        ["Xrmd.Model.Metadata.ChoiceSet"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadata",
        ["Xrmd.Model.Metadata.ChoiceSetBase"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase",
        ["Xrmd.Model.Metadata.ChoiceSetKind"] = "Microsoft.Xrm.Sdk.Metadata.OptionSetType",
        ["Xrmd.Model.Metadata.ColumnDefinition"] = "Microsoft.Xrm.Sdk.Metadata.AttributeMetadata",
        ["Xrmd.Model.Metadata.ColumnTypeCode"] = "Microsoft.Xrm.Sdk.Metadata.AttributeTypeCode",
        ["Xrmd.Model.Metadata.ColumnTypeName"] = "Microsoft.Xrm.Sdk.Metadata.AttributeTypeDisplayName",
        ["Xrmd.Model.Metadata.DateTimeBehaviorName"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeBehavior",
        ["Xrmd.Model.Metadata.DateTimeColumn"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeAttributeMetadata",
        ["Xrmd.Model.Metadata.DateTimeDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.DateTimeFormat",
        ["Xrmd.Model.Metadata.DecimalColumn"] = "Microsoft.Xrm.Sdk.Metadata.DecimalAttributeMetadata",
        ["Xrmd.Model.Metadata.DoubleColumn"] = "Microsoft.Xrm.Sdk.Metadata.DoubleAttributeMetadata",
        ["Xrmd.Model.Metadata.EntityNameColumn"] = "Microsoft.Xrm.Sdk.Metadata.EntityNameAttributeMetadata",
        ["Xrmd.Model.Metadata.FileColumn"] = "Microsoft.Xrm.Sdk.Metadata.FileAttributeMetadata",
        ["Xrmd.Model.Metadata.ImageColumn"] = "Microsoft.Xrm.Sdk.Metadata.ImageAttributeMetadata",
        ["Xrmd.Model.Metadata.InputMethodMode"] = "Microsoft.Xrm.Sdk.Metadata.ImeMode",
        ["Xrmd.Model.Metadata.IntegerColumn"] = "Microsoft.Xrm.Sdk.Metadata.IntegerAttributeMetadata",
        ["Xrmd.Model.Metadata.IntegerDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.IntegerFormat",
        ["Xrmd.Model.Metadata.KeyIndexState"] = "Microsoft.Xrm.Sdk.EntityKeyIndexStatus",
        ["Xrmd.Model.Metadata.LabelSet"] = "Microsoft.Xrm.Sdk.Label",
        ["Xrmd.Model.Metadata.LocalizedText"] = "Microsoft.Xrm.Sdk.LocalizedLabel",
        ["Xrmd.Model.Metadata.LookupColumn"] = "Microsoft.Xrm.Sdk.Metadata.LookupAttributeMetadata",
        ["Xrmd.Model.Metadata.LookupDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.LookupFormat",
        ["Xrmd.Model.Metadata.ManagedFlag"] = "Microsoft.Xrm.Sdk.BooleanManagedProperty",
        ["Xrmd.Model.Metadata.ManagedPropertyColumn"] = "Microsoft.Xrm.Sdk.Metadata.ManagedPropertyAttributeMetadata",
        ["Xrmd.Model.Metadata.ManyToManyRelationship"] = "Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata",
        ["Xrmd.Model.Metadata.MemoColumn"] = "Microsoft.Xrm.Sdk.Metadata.MemoAttributeMetadata",
        ["Xrmd.Model.Metadata.MemoFormatId"] = "Microsoft.Xrm.Sdk.Metadata.MemoFormatName",
        ["Xrmd.Model.Metadata.MenuBehavior"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuBehavior",
        ["Xrmd.Model.Metadata.MenuGroup"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuGroup",
        ["Xrmd.Model.Metadata.MenuSettings"] = "Microsoft.Xrm.Sdk.Metadata.AssociatedMenuConfiguration",
        ["Xrmd.Model.Metadata.MoneyColumn"] = "Microsoft.Xrm.Sdk.Metadata.MoneyAttributeMetadata",
        ["Xrmd.Model.Metadata.MultiChoiceColumn"] = "Microsoft.Xrm.Sdk.Metadata.MultiSelectPicklistAttributeMetadata",
        ["Xrmd.Model.Metadata.OneToManyRelationship"] = "Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata",
        ["Xrmd.Model.Metadata.PrivilegeKind"] = "Microsoft.Xrm.Sdk.Metadata.PrivilegeType",
        ["Xrmd.Model.Metadata.RecordPointer"] = "Microsoft.Xrm.Sdk.EntityReference",
        ["Xrmd.Model.Metadata.RelationshipColumnPair"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipAttribute",
        ["Xrmd.Model.Metadata.RelationshipDefinition"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipMetadataBase",
        ["Xrmd.Model.Metadata.RelationshipKind"] = "Microsoft.Xrm.Sdk.Metadata.RelationshipType",
        ["Xrmd.Model.Metadata.RequiredLevelSetting"] = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty",
        ["Xrmd.Model.Metadata.RequirementLevel"] = "Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel",
        ["Xrmd.Model.Metadata.SecurityBehaviors"] = "Microsoft.Xrm.Sdk.Metadata.SecurityTypes",
        ["Xrmd.Model.Metadata.StateColumn"] = "Microsoft.Xrm.Sdk.Metadata.StateAttributeMetadata",
        ["Xrmd.Model.Metadata.StateOption"] = "Microsoft.Xrm.Sdk.Metadata.StateOptionMetadata",
        ["Xrmd.Model.Metadata.StatusColumn"] = "Microsoft.Xrm.Sdk.Metadata.StatusAttributeMetadata",
        ["Xrmd.Model.Metadata.StatusOption"] = "Microsoft.Xrm.Sdk.Metadata.StatusOptionMetadata",
        ["Xrmd.Model.Metadata.TableClusterMode"] = "Microsoft.Xrm.Sdk.Metadata.EntityClusterMode",
        ["Xrmd.Model.Metadata.TableDefinition"] = "Microsoft.Xrm.Sdk.Metadata.EntityMetadata",
        ["Xrmd.Model.Metadata.TableKey"] = "Microsoft.Xrm.Sdk.Metadata.EntityKeyMetadata",
        ["Xrmd.Model.Metadata.TableOwnership"] = "Microsoft.Xrm.Sdk.Metadata.OwnershipTypes",
        ["Xrmd.Model.Metadata.TablePrivilege"] = "Microsoft.Xrm.Sdk.Metadata.SecurityPrivilegeMetadata",
        ["Xrmd.Model.Metadata.TableSetting"] = "Microsoft.Xrm.Sdk.EntitySetting",
        ["Xrmd.Model.Metadata.TextColumn"] = "Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata",
        ["Xrmd.Model.Metadata.TextDisplayFormat"] = "Microsoft.Xrm.Sdk.Metadata.StringFormat",
        ["Xrmd.Model.Metadata.TextFormatId"] = "Microsoft.Xrm.Sdk.Metadata.StringFormatName",
        ["Xrmd.Model.Metadata.UniqueIdentifierColumn"] = "Microsoft.Xrm.Sdk.Metadata.UniqueIdentifierAttributeMetadata",
    };

    private static readonly string[] ModelTypeTexts =
        [.. SdkTypeTexts.Keys.OrderByDescending(k => k.Length).ThenBy(k => k, StringComparer.Ordinal)];
}

/// <summary>A plan the diff solutions cannot be built from as it stands (a component whose table is neither present nor decided yes).</summary>
public sealed class DiffSolutionException(string message) : Exception(message);

/// <summary>A diff solution: an unmanaged solution file of one publisher (migration scenarios spec §5.3).</summary>
public sealed record DiffSolution(string UniqueName, string Version, string FileName, byte[] Zip);

/// <summary>
/// Builds the diff solutions of a plan (migration scenarios spec §5.3): for each publisher, an unmanaged solution with the components the
/// plan decides yes and the organization still lacks, from the package's source schema. A new table comes with its primary key, its
/// primary name and its planned columns; a table the organization has comes as a shell (its own settings, as the organization has them)
/// with only the new columns, the choice columns that gain options and the status column that gains status reasons. Importing it only
/// adds: what the organization has is never in it.
/// </summary>
public static class DiffSolutionBuilder
{
    public const string NameSuffix = "MigrationDiff";

    /// <param name="catalog">The package's source catalog (<c>map/source.json</c>): needed when the plan decides archive tables yes.</param>
    public static IReadOnlyList<DiffSolution> Build(SourceSchema schema, MigrationPlan plan, MapSet maps, IMetadataStore target, SourceCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(maps);
        ArgumentNullException.ThrowIfNull(target);
        var yes = plan.Effective().Components.Where(c => c.Create == true && c.Kind != PlanKind.Archive && !Present(c, target)).ToList();
        var newTables = yes.Where(c => c.Kind == PlanKind.Table).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var c in yes.Where(c => c.Table is { } t && c.Kind != PlanKind.Table && target.GetTable(t) is null && !newTables.Contains(t)))
            throw new DiffSolutionException($"{PlanReader.KindName(c.Kind)} {c.Table}.{c.Name} is decided yes, but its table {c.Table} is neither in the organization nor decided yes: decide the table first.");
        var version = Version(plan.Target.CheckedOn);
        var result = new List<DiffSolution>();
        // A solution that creates tables comes before those that add to them (another publisher's columns on a new table).
        var groups = yes.GroupBy(c => PublisherOf(c, schema, plan)?.Prefix ?? "")
            .OrderBy(g => g.Any(c => c.Kind == PlanKind.Table) ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var publisher = PublisherOf(group.First(), schema, plan)
                ?? throw new InvalidOperationException($"No publisher of the source schema has the prefix of '{group.First().Name}'.");
            var uniqueName = publisher.UniqueName + NameSuffix;
            var package = Package(schema, maps, target, group.ToList(), publisher, uniqueName, version);
            var (solutionXml, customizations) = CustomizationsWriter.Write(package);
            var zip = SolutionZip.Write(solutionXml, customizations, CustomizationsWriter.Files(package));
            result.Add(new DiffSolution(uniqueName, version, $"{uniqueName}_{version.Replace('.', '_')}.zip", zip));
        }

        // Archive tables (table mapping spec §8.7) in the archive publisher's own solution, after the others (a lookup may point to their tables).
        var archives = plan.Effective().Components.Where(c => c.Kind == PlanKind.Archive && c.Create == true && target.GetTable(c.Target!) is null).ToList();
        if (archives.Count > 0)
        {
            if (catalog is null) throw new InvalidOperationException("The plan has archive tables but the package has no source catalog (map/source.json).");
            var entries = archives.Select(a => new MapTable(a.Source!, a.Target!, new Dictionary<string, MapColumn>(), new Dictionary<string, MapDerived>(), [],
                new Dictionary<int, (int State, int Status)>(), CarryCustomColumns: true, Archive: true)).ToList();
            var archiveMaps = WithArchives(maps, entries);
            var planned = yes.Where(c => c.Kind == PlanKind.Table).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var builds = ArchiveSchema.Plans(archiveMaps, catalog, target, planned, entries);
            var package = ArchiveDiff.Package(builds, archiveMaps, catalog, target, planned, version);
            var (solutionXml, customizations) = CustomizationsWriter.Write(package);
            var zip = SolutionZip.Write(solutionXml, customizations, CustomizationsWriter.Files(package));
            result.Add(new DiffSolution(ArchiveSchema.SolutionName, version, $"{ArchiveSchema.SolutionName}_{version.Replace('.', '_')}.zip", zip));
        }
        return result;
    }

    /// <summary><paramref name="maps"/> with the plan's archive tables as map entries (<c>archive: true</c>), as a map file of their own.</summary>
    public static MapSet WithArchives(MapSet maps, IReadOnlyList<MapTable> archives) =>
        archives.Count == 0 ? maps : MapSet.Combine([.. maps.Files, new MapFile("plan", 1, [], archives, [])]);

    /// <summary><c>1.yyyyMMdd.HHmm.0</c> of <paramref name="checkedOn"/> in UTC: a later plan gives a higher version.</summary>
    public static string Version(DateTimeOffset checkedOn)
    {
        var utc = checkedOn.ToUniversalTime();
        return string.Create(CultureInfo.InvariantCulture, $"1.{utc:yyyyMMdd}.{utc:HHmm}.0");
    }

    // The components are built as model definitions (S.2h2b2, Decision 3), in the order and with the values the SDK objects of earlier
    // versions had: their model twins, which the package was handed. A property the SDK set by reflection is the model's own setter.
    private static SolutionPackage Package(SourceSchema schema, MapSet maps, IMetadataStore target, List<PlanComponent> components,
        Xrmd.Migration.Source.SourcePublisher publisher, string uniqueName, string version)
    {
        var entities = new Dictionary<string, TableDefinition>(StringComparer.Ordinal);
        var newTables = new HashSet<string>(StringComparer.Ordinal);
        var lookups = new List<LookupColumn>();
        var optionSets = new Dictionary<string, ChoiceSetBase>(StringComparer.OrdinalIgnoreCase);

        // A column bound to a global choice the organization lacks brings the choice; the file names it from the column.
        void AddGlobal(ColumnDefinition attribute)
        {
            if (attribute is not ChoiceColumnBase { OptionSet: { IsGlobal: true, Name: { } name } set } || optionSets.ContainsKey(name)
                || target.GetChoiceSet(name) is not null) return;
            optionSets[name] = MetadataJson.Clone<ChoiceSetBase>(set);
        }
        var relationships = new List<RelationshipDefinition>();
        var roots = new List<(int Type, string SchemaNameOrId, int Behavior)>();

        TableDefinition EntityOf(string table)
        {
            if (entities.TryGetValue(table, out var e)) return e;
            TableDefinition shell;
            if (target.GetTable(table) is { } existing) shell = MetadataJson.Clone(existing);
            // A table another diff solution of the plan creates (imported first): its source metadata as the shell.
            else if (schema.Tables.FirstOrDefault(x => x.Table == table) is { } planned) shell = SourceMetadataConverter.Table(planned.Metadata);
            else throw new DiffSolutionException($"The table '{table}' is neither in the organization nor in the package's source schema.");
            shell.Attributes = [];
            roots.Add((ComponentType.Entity, table, 2));
            return entities[table] = shell;
        }

        void AddAttribute(string table, ColumnDefinition attribute)
        {
            var entity = EntityOf(table);
            entity.Attributes = [.. (entity.Attributes ?? []).Where(a => a.LogicalName != attribute.LogicalName).Append(attribute)];
        }

        foreach (var t in components.Where(c => c.Kind == PlanKind.Table))
        {
            var source = schema.Tables.First(x => x.Table == t.Name);
            var entity = SourceMetadataConverter.Table(source.Metadata);
            var primaryId = (string?)source.Metadata["PrimaryIdAttribute"] ?? t.Name + "id";
            var primaryName = (string?)source.Metadata["PrimaryNameAttribute"];
            var attributes = new List<ColumnDefinition>
            {
                SourceMetadataConverter.Column(new JsonObject
                {
                    ["type"] = "Uniqueidentifier",
                    ["metadata"] = new JsonObject { ["LogicalName"] = primaryId, ["SchemaName"] = primaryId, ["AttributeType"] = "Uniqueidentifier", ["IsPrimaryId"] = true },
                }, t.Name),
            };
            // The primary name always comes with its table, whatever the plan says of the column.
            if (primaryName is not null && schema.Columns.FirstOrDefault(c => c.Table == t.Name && c.Column == primaryName) is { } name)
            {
                var attribute = Attribute(name, t.Name);
                attribute.IsPrimaryName = true;
                attributes.Add(attribute);
            }
            entity.Attributes = attributes;
            entities[t.Name] = entity;
            newTables.Add(t.Name);
            roots.Add((ComponentType.Entity, t.Name, 0));
        }

        foreach (var c in components.Where(c => c.Kind == PlanKind.Column))
        {
            var source = SourceColumn(schema, maps, c);
            if (newTables.Contains(c.Table!) && entities[c.Table!].Attributes!.Any(a => a.LogicalName == c.Name)) continue;
            var attribute = Attribute(source, c.Table!, c.Name);
            if (attribute is LookupColumn lookup)
            {
                EntityOf(c.Table!);
                lookups.Add(lookup);
                if (source.Relationship is { } r)
                {
                    var oneToMany = SourceMetadataConverter.OneToManyOf(r);
                    oneToMany.ReferencingEntity = c.Table;
                    oneToMany.ReferencingAttribute = c.Name;
                    if (oneToMany.ReferencedEntity is { } referenced && maps.TargetOf(referenced) is { } mapped)
                    {
                        oneToMany.ReferencedEntity = mapped;
                        oneToMany.ReferencedAttribute = target.GetTable(mapped)?.PrimaryIdAttribute ?? mapped + "id";
                    }
                    oneToMany.IsCustomRelationship = true;
                    relationships.Add(oneToMany);
                    roots.Add((ComponentType.EntityRelationship, oneToMany.SchemaName!, 0));
                }
            }
            else
            {
                AddGlobal(attribute);
                AddAttribute(c.Table!, attribute);
            }
        }

        foreach (var group in components.Where(c => c.Kind == PlanKind.OptionValue).GroupBy(c => (c.Table!, c.Column!)))
        {
            var (table, column) = group.Key;
            var existing = target.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column) as ChoiceColumnBase
                ?? throw new InvalidOperationException($"The choice column '{table}.{column}' is not in the organization.");
            if (existing.OptionSet is { IsGlobal: true, Name: { } globalName })
            {
                // A global choice gains its values as the choice itself (the column only names it).
                var global = optionSets.TryGetValue(globalName, out var known) ? (ChoiceSet)known
                    : (ChoiceSet)MetadataJson.Clone<ChoiceSetBase>(target.GetChoiceSet(globalName) ?? existing.OptionSet);
                foreach (var v in group.Where(v => global.Options!.All(o => o.Value != v.Value)))
                {
                    var source = schema.OptionValues.FirstOrDefault(o => o.Value == v.Value && o.Column == column);
                    global.Options!.Add(Option(SourceMetadataConverter.LabelOf(source?.Metadata, v.Label ?? v.Value!.Value.ToString(CultureInfo.InvariantCulture)), v.Value));
                }
                optionSets[globalName] = global;
                continue;
            }
            var choice = (ChoiceColumnBase)MetadataJson.Clone<ColumnDefinition>(existing);
            // The organization's metadata may leave the flag unset: a customer's column is custom, or the import leaves it as it is.
            if (PlanBuilder.PrefixOf(column) is not null) choice.IsCustomAttribute = true;
            foreach (var v in group)
            {
                var source = schema.OptionValues.FirstOrDefault(o => o.Value == v.Value && (maps.TargetOf(o.Table) ?? o.Table) == table && o.Column == column);
                choice.OptionSet!.Options!.Add(Option(SourceMetadataConverter.LabelOf(source?.Metadata, v.Label ?? v.Value!.Value.ToString(CultureInfo.InvariantCulture)), v.Value));
            }
            AddAttribute(table, choice);
        }

        foreach (var group in components.Where(c => c.Kind == PlanKind.StatusReason).GroupBy(c => c.Table!))
        {
            var table = group.Key;
            var existing = target.GetTable(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == "statuscode") as StatusColumn;
            var status = existing is not null ? (StatusColumn)MetadataJson.Clone<ColumnDefinition>(existing) : NewStatus();
            foreach (var v in group)
            {
                var source = schema.StatusValues.FirstOrDefault(o => o.Table == table && o.Value == v.Value);
                status.OptionSet!.Options!.Add(new StatusOption
                {
                    Value = v.Value!.Value, State = v.State,
                    Label = SourceMetadataConverter.LabelOf(source?.Metadata, v.Label ?? v.Value.Value.ToString(CultureInfo.InvariantCulture)),
                });
            }
            AddAttribute(table, status);
        }

        foreach (var r in components.Where(c => c.Kind == PlanKind.Relationship))
        {
            var source = schema.Relationships.First(x => (maps.RelationshipTargetOf(x.SchemaName) ?? x.SchemaName) == r.Name);
            var nn = SourceMetadataConverter.ManyToManyOf(source.Metadata);
            nn.SchemaName = r.Name;
            nn.Entity1LogicalName = r.From;
            nn.Entity2LogicalName = r.To;
            nn.IntersectEntityName ??= r.Name;
            nn.IsCustomRelationship = true;
            relationships.Add(nn);
            roots.Add((ComponentType.EntityRelationship, r.Name, 0));
        }

        foreach (var name in optionSets.Keys) roots.Add((ComponentType.OptionSet, name, 0));
        var friendly = Label(publisher.FriendlyName.Length > 0 ? publisher.FriendlyName : publisher.UniqueName);
        // The model definitions built here, handed to the package as they are, in list order (S.2h2b2, Decision 3).
        return new SolutionPackage(
            new PackagePublisher(publisher.UniqueName, publisher.Prefix, publisher.OptionValuePrefix, friendly),
            new Xrmd.Solution.PackageSolution(uniqueName, version, false,
                Label($"{publisher.UniqueName} migration diff"), 1033),
            [.. entities.Values], lookups, relationships, [.. optionSets.Values],
            [], [], [], [], [], [], [], [], roots, new Dictionary<string, XElement>());
    }

    /// <summary>A label in English: one localized label and no user label, as an SDK <c>new Label(text, 1033)</c> reads through its JSON.</summary>
    internal static LabelSet Label(string text) => new() { LocalizedLabels = [new LocalizedText { Label = text, LanguageCode = 1033 }] };

    /// <summary>An option of <paramref name="value"/> with <paramref name="label"/>, as an SDK <c>new OptionMetadata(label, value)</c>.</summary>
    private static ChoiceOption Option(LabelSet label, int? value) => new() { Label = label, Value = value };

    /// <summary>The status column of a new table: the two default reasons (1 active, 2 inactive) the planned ones are added to.</summary>
    private static StatusColumn NewStatus() => new()
    {
        LogicalName = "statuscode", SchemaName = "statuscode",
        OptionSet = new ChoiceSet
        {
            IsGlobal = false, OptionSetType = ChoiceSetKind.Status,
            Options = [new StatusOption { Value = 1, State = 0, Label = Label("Active") }, new StatusOption { Value = 2, State = 1, Label = Label("Inactive") }],
        },
    };

    private static SourceSchemaColumn SourceColumn(SourceSchema schema, MapSet maps, PlanComponent c) =>
        schema.Columns.FirstOrDefault(s => (maps.TargetOf(s.Table) ?? s.Table) == c.Table
                                           && (maps.BySource(s.Table)?.Columns.TryGetValue(s.Column, out var m) == true ? m.Target : s.Column) == c.Name)
        ?? throw new InvalidOperationException($"The column '{c.Table}.{c.Name}' is not in the package's source schema.");

    private static ColumnDefinition Attribute(SourceSchemaColumn source, string table, string? name = null)
    {
        var item = new JsonObject { ["type"] = source.Type, ["metadata"] = source.Metadata.DeepClone() };
        var attribute = SourceMetadataConverter.Column(item, table);
        if (name is not null && name != attribute.LogicalName)
        {
            attribute.LogicalName = name;
            attribute.SchemaName = name;
        }
        attribute.EntityLogicalName = table;
        attribute.IsCustomAttribute = true;
        return attribute;
    }

    /// <summary>Whether the organization already has <paramref name="c"/> (added since the dry run, or by an earlier diff solution).</summary>
    public static bool Present(PlanComponent c, IMetadataStore target)
    {
        var table = c.Table is null ? null : target.GetTable(c.Table);
        return c.Kind switch
        {
            PlanKind.Table => target.GetTable(c.Name) is not null,
            PlanKind.Column => table?.Attributes?.Any(a => a.LogicalName == c.Name) == true,
            PlanKind.OptionValue => table?.Attributes?.FirstOrDefault(a => a.LogicalName == c.Column) is Xrmd.Model.Metadata.ChoiceColumnBase choice
                                    && choice.OptionSet?.Options?.Any(o => o.Value == c.Value) == true,
            PlanKind.StatusReason => table?.Attributes?.FirstOrDefault(a => a.LogicalName == "statuscode") is Xrmd.Model.Metadata.ChoiceColumnBase status
                                     && status.OptionSet?.Options?.Any(o => o.Value == c.Value) == true,
            PlanKind.Relationship => target.GetRelationshipDefinition(c.Name) is not null,
            _ => false,
        };
    }

    /// <summary>
    /// The publisher a component belongs to: the one whose prefix its name (a column's, a relationship's) starts with; for a status reason
    /// or option value, the one whose option value prefix its value carries (value / 10 000), else the plan's first publisher.
    /// </summary>
    private static Xrmd.Migration.Source.SourcePublisher? PublisherOf(PlanComponent c, SourceSchema schema, MigrationPlan plan)
    {
        if (c.Kind is PlanKind.StatusReason or PlanKind.OptionValue && c.Value is { } value)
            return schema.Publishers.FirstOrDefault(p => p.OptionValuePrefix == value / 10_000)
                   ?? schema.Publishers.FirstOrDefault(p => plan.Publishers.Any(x => x.Prefix == p.Prefix));
        var prefix = PlanBuilder.PrefixOf(c.Name);
        return schema.Publishers.FirstOrDefault(p => string.Equals(p.Prefix, prefix, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// The archive tables of a plan as a solution (migration scenarios spec §5.3, table mapping spec §8.7): the tables, columns and lookups
/// <see cref="ArchiveSchema"/> would create, in the unmanaged solution <see cref="ArchiveSchema.SolutionName"/> of the publisher
/// <see cref="ArchiveSchema.PublisherUniqueName"/>, spelled with the same requests and written as a solution file instead of applied.
/// The definitions are taken from the model requests as they are and handed to the package in list order (S.2h2b2, Decision 4).
/// </summary>
internal static class ArchiveDiff
{
    /// <param name="planned">The new tables of the plan's other diff solutions: a lookup to one of them is kept (import those first).</param>
    public static SolutionPackage Package(IReadOnlyList<ArchiveSchema.Build> builds, MapSet maps, SourceCatalog catalog, IMetadataStore metadata,
        IReadOnlySet<string> planned, string version)
    {
        var archived = builds.ToDictionary(b => b.Entry.Source, StringComparer.Ordinal);
        var sources = catalog.Tables.GroupBy(t => t.LogicalName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        bool Kept(string table) => archived.ContainsKey(table) || metadata.GetTable(maps.TargetOf(table) ?? table) is not null || planned.Contains(maps.TargetOf(table) ?? table);
        string Referenced(string source) => archived.TryGetValue(source, out var b) ? b.Entry.Target : maps.TargetOf(source) ?? source;
        string KeyOf(string source) => archived.TryGetValue(source, out var b)
            ? (sources.GetValueOrDefault(source)?.IsActivity == true ? "activityid" : b.Entry.Target + "id")
            : metadata.GetTable(Referenced(source))?.PrimaryIdAttribute ?? Referenced(source) + "id";

        var entities = new List<TableDefinition>();
        var lookups = new List<LookupColumn>();
        var relationships = new List<RelationshipDefinition>();
        var roots = new List<(int Type, string SchemaNameOrId, int Behavior)>();
        foreach (var build in builds)
        {
            var create = ArchiveSchemaRequests.CreateEntity(build.Entry.Target, build.DisplayName, build.Source, build.Primary, build.PrimaryName, catalog);
            var entity = (TableDefinition)create["Entity"]!;
            entity.HasNotes = (bool)create["HasNotes"]!;
            entity.HasActivities = (bool)create["HasActivities"]!;
            var primary = (ColumnDefinition)create["PrimaryAttribute"]!;
            primary.IsPrimaryName = true;
            var attributes = new List<ColumnDefinition> { PrimaryKey(build), primary };
            foreach (var column in build.Columns.Where(c => c.Kind is ArchiveColumnKind.Copied or ArchiveColumnKind.LookupAsText && c != build.Primary))
                attributes.Add((ColumnDefinition)ArchiveSchemaRequests.CreateAttribute(build.Entry.Target, build.Source, column, catalog)["Attribute"]!);
            foreach (var a in attributes) Custom(a, build.Entry.Target);
            entity.Attributes = attributes;
            entities.Add(entity);
            roots.Add((ComponentType.Entity, build.Entry.Target, 0));
            foreach (var column in build.Columns.Where(c => c.Kind == ArchiveColumnKind.Lookup && ArchiveColumns.KeepsLookup(c.Source, Kept)))
            {
                var request = ArchiveSchemaRequests.Lookup(build.Entry.Target, build.Source, column, Referenced, KeyOf);
                var lookup = (LookupColumn)request["Lookup"]!;
                Custom(lookup, build.Entry.Target);
                switch (request.Name)
                {
                    case "CreateOneToMany":
                        lookups.Add(lookup);
                        Add((OneToManyRelationship)request["OneToManyRelationship"]!, lookup.LogicalName!);
                        break;
                    case "CreateCustomerRelationships":
                        var customer = (OneToManyRelationship[])request["OneToManyRelationships"]!;
                        // A solution file spells the request's Customer column by its type and targets.
                        lookup.AttributeType = ColumnTypeCode.Customer;
                        lookup.Targets = [.. customer.Select(r => r.ReferencedEntity!)];
                        lookups.Add(lookup);
                        foreach (var r in customer)
                        {
                            // What CreateCustomerRelationships applies itself: a Customer relationship removes its link when the row goes.
                            r.CascadeConfiguration ??= new CascadeSettings();
                            if (r.CascadeConfiguration.Delete is null or CascadeAction.NoCascade) r.CascadeConfiguration.Delete = CascadeAction.RemoveLink;
                            Add(r, lookup.LogicalName!);
                        }
                        break;
                }
            }
        }

        void Add(OneToManyRelationship r, string lookup)
        {
            r.ReferencingAttribute ??= lookup;
            r.IsCustomRelationship = true;
            relationships.Add(r);
            roots.Add((ComponentType.EntityRelationship, r.SchemaName!, 0));
        }

        return new SolutionPackage(
            new PackagePublisher(ArchiveSchema.PublisherUniqueName, ArchiveSchema.PublisherPrefix, ArchiveSchema.OptionValuePrefix,
                DiffSolutionBuilder.Label(ArchiveSchema.PublisherFriendlyName)),
            new Xrmd.Solution.PackageSolution(ArchiveSchema.SolutionName, version, false, DiffSolutionBuilder.Label("xrmverse migration archive"), 1033),
            entities, lookups, relationships, [], [], [], [], [], [], [], [], [], roots,
            new Dictionary<string, XElement>());
    }

    private static ColumnDefinition PrimaryKey(ArchiveSchema.Build build) => SourceMetadataConverter.Column(new JsonObject
    {
        ["type"] = "Uniqueidentifier",
        ["metadata"] = new JsonObject
        {
            ["LogicalName"] = build.PrimaryKey, ["SchemaName"] = build.PrimaryKey, ["AttributeType"] = "Uniqueidentifier", ["IsPrimaryId"] = true,
        },
    }, build.Entry.Target);

    private static void Custom(ColumnDefinition attribute, string table)
    {
        attribute.EntityLogicalName = table;
        if (attribute.IsPrimaryId != true) attribute.IsCustomAttribute = true;
    }
}
