using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Admin.Migration.Mapping;
using Xrmd.Admin.Migration.Planning;
using Xrmd.Core.Errors;
using Xrmd.Core;
using Xrmd.Metadata.Sdk;
using Xrmd.Metadata;
using Xrmd.Migration.Mapping;
using Xrmd.Migration.Packaging;
using Xrmd.Migration.Planning;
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
                var entity = JsonSerializer.Deserialize<EntityMetadata>(Clean(item["metadata"], null)!, MetadataSerializer.Options)!;
                var primaryName = entity.PrimaryNameAttribute ?? "";
                var primary = columns.FirstOrDefault(c => (string?)c["table"] == table && (string?)c["column"] == primaryName) is { } p
                    ? Attribute(p) as StringAttributeMetadata : null;
                primary ??= new StringAttributeMetadata { LogicalName = primaryName, SchemaName = primaryName, MaxLength = 100,
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.ApplicationRequired) };
                // The table settings of the source (IsValidForQueue too, plan 4.1a) travel on the entity; the store applies their rules.
                return new CreateEntityRequest
                {
                    Entity = entity, PrimaryAttribute = primary, HasActivities = entity.HasActivities ?? false, HasNotes = entity.HasNotes ?? false,
                };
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
                    var lookup = (LookupAttributeMetadata)Attribute(item, table);
                    var oneToMany = (OneToManyRelationshipMetadata)JsonSerializer.Deserialize<RelationshipMetadataBase>(
                        Clean(relationship, "OneToManyRelationshipMetadata")!, MetadataSerializer.Options)!;
                    // R5: both ends under their target names; a referenced table that is mapped is referenced by its own key.
                    oneToMany.ReferencingEntity = table;
                    if (oneToMany.ReferencedEntity is { } referenced && maps.TargetOf(referenced) is { } target)
                    {
                        oneToMany.ReferencedEntity = target;
                        oneToMany.ReferencedAttribute = services.GetRequiredService<IMetadataStore>().GetTable(target)?.PrimaryIdAttribute
                            ?? throw new InvalidOperationException($"The target table '{target}' of '{referenced}' does not exist.");
                    }
                    if (lookup.Targets is { } targets) lookup.Targets = [.. targets.Select(TableOf)];
                    return new CreateOneToManyRequest { Lookup = lookup, OneToManyRelationship = oneToMany };
                }, ct);
            }
            else await ApplyAsync("column", $"{table}.{column}", table, column, () => new CreateAttributeRequest { EntityName = table, Attribute = Attribute(item, table) }, ct);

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
                var relationship = (ManyToManyRelationshipMetadata)JsonSerializer.Deserialize<RelationshipMetadataBase>(
                    Clean(item["metadata"], "ManyToManyRelationshipMetadata")!, MetadataSerializer.Options)!;
                // R5: an end that is mapped is the target table (the intersect columns are the server's).
                if (relationship.Entity1LogicalName is { } one) relationship.Entity1LogicalName = TableOf(one);
                if (relationship.Entity2LogicalName is { } two) relationship.Entity2LogicalName = TableOf(two);
                return new CreateManyToManyRequest { ManyToManyRelationship = relationship, IntersectEntitySchemaName = relationship.IntersectEntityName ?? name };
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
                && (set is null || services.GetRequiredService<IMetadataStore>().GetOptionSet(set) is null)) continue;
            var option = item["metadata"] as JsonObject;
            await ApplyAsync("option", $"{set ?? $"{table}.{column}"}:{value}", table is null ? null : TableOf(table), column, () =>
            {
                var request = new InsertOptionValueRequest
                {
                    Value = value,
                    Label = option?["Label"] is JsonObject label ? JsonSerializer.Deserialize<Label>(label.ToJsonString(), MetadataSerializer.Options)! : new Label(value.ToString(), 1033),
                };
                // The Web API can name a local option set too (M6 run): only a global set the organization has is one.
                if (set is not null && (table is null || column is null || services.GetRequiredService<IMetadataStore>().GetOptionSet(set) is not null))
                    request.OptionSetName = set;
                else
                {
                    request.EntityLogicalName = table is null ? null : TableOf(table);
                    request.AttributeLogicalName = column;
                }
                return request;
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
    private async Task ApplyAsync(string kind, string name, string? table, string? column, Func<OrganizationRequest> build, CancellationToken ct)
    {
        var key = $"schema/delta/{kind}/{name}";
        if (await context.Store.IsChunkDoneAsync(context.RunId, key, ct)) return;
        try
        {
            var request = build();
            // Checked first: the create's own checks (a custom name's publisher prefix) would fail an item that exists.
            if (Exists(request)) throw new XrmdFaultException(ErrorCodes.DuplicateRecord, "exists", 412);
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

    /// <summary>Whether the published metadata already has what <paramref name="request"/> creates.</summary>
    private bool Exists(OrganizationRequest request)
    {
        var store = services.GetRequiredService<IMetadataStore>();
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        switch (request)
        {
            case CreateEntityRequest r:
                return store.GetEntity(r.Entity.LogicalName ?? r.Entity.SchemaName?.ToLowerInvariant() ?? "") is not null;
            case CreateAttributeRequest r:
                return store.GetEntity(r.EntityName)?.Attributes?.Any(a => Same(a.LogicalName, r.Attribute.LogicalName ?? r.Attribute.SchemaName)) == true;
            case CreateOneToManyRequest r:
                return store.GetRelationship(r.OneToManyRelationship.SchemaName) is not null
                    || store.GetEntity(r.OneToManyRelationship.ReferencingEntity)?.Attributes?.Any(a => Same(a.LogicalName, r.Lookup.LogicalName ?? r.Lookup.SchemaName)) == true;
            case CreateManyToManyRequest r:
                return store.GetRelationship(r.ManyToManyRelationship.SchemaName) is not null;
            case InsertOptionValueRequest r when r.OptionSetName is null:
                return store.GetEntity(r.EntityLogicalName)?.Attributes?.FirstOrDefault(a => Same(a.LogicalName, r.AttributeLogicalName)) is EnumAttributeMetadata e
                    && e.OptionSet?.Options.Any(o => o.Value == r.Value) == true;
            case InsertOptionValueRequest r:
                return store.GetOptionSet(r.OptionSetName) is OptionSetMetadata set && set.Options.Any(o => o.Value == r.Value);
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
        if (store.GetEntity(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column) is not EnumAttributeMetadata existing) return;
        var have = existing.OptionSet?.Options.Select(o => o.Value).ToHashSet() ?? [];
        var global = existing.OptionSet is { IsGlobal: true, Name: { } name } ? name : null;
        var options = (item["metadata"]?["OptionSet"] as JsonObject ?? item["metadata"]?["GlobalOptionSet"] as JsonObject)?["Options"] as JsonArray;
        foreach (var option in options?.OfType<JsonObject>() ?? [])
        {
            if ((int?)option["Value"] is not int value || have.Contains(value)) continue;
            await ApplyAsync("option", $"{table}.{column}:{value}", table, column, () => new InsertOptionValueRequest
            {
                Value = value,
                Label = option["Label"] is JsonObject label ? JsonSerializer.Deserialize<Label>(Clean(label, null)!, MetadataSerializer.Options)! : new Label(value.ToString(), 1033),
                OptionSetName = global,
                EntityLogicalName = global is null ? table : null,
                AttributeLogicalName = global is null ? column : null,
            }, ct);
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

    private static AttributeMetadata Attribute(JsonObject item, string? table = null) => SourceMetadataConverter.Attribute(item, table);

    internal static string? Clean(JsonNode? metadata, string? defaultType) => SourceMetadataConverter.Clean(metadata, defaultType);

    private static List<JsonObject> Items(JsonObject delta, string name) => delta[name] is JsonArray a ? [.. a.OfType<JsonObject>()] : [];

    private static async Task<JsonNode?> ReadAsync(PackageReader package, string path, CancellationToken ct)
    {
        await using var s = package.OpenEntry(path);
        return await JsonNode.ParseAsync(s, cancellationToken: ct);
    }
}

/// <summary>
/// The SDK requests of the archive tables (<see cref="Mapping.ArchiveSchema"/>, GAP-27): their metadata (CreateEntity, CreateAttribute,
/// CreateOneToMany, CreateCustomerRelationships) and their publisher, solution, form and view rows. They live beside the schema delta's
/// metadata requests so that the archive's own code stays free of the Microsoft SDK (S.2); the archive decides what to create, this
/// class only spells it as requests.
/// </summary>
internal static class ArchiveSchemaRequests
{
    /// <summary>The language of the labels the archive writes: the organization's base language (xrmverse labels in 1033).</summary>
    private const int Language = Mapping.MetadataMapTarget.BaseLanguage;

    private const string SolutionName = Mapping.ArchiveSchema.SolutionName;

    /// <summary>The archive table, with its primary name column: <paramref name="primary"/> (a copied text column of the source) when
    /// given, <c>subject</c> for an activity, else a text column <paramref name="primaryName"/> of its own.</summary>
    public static OrganizationRequest CreateEntity(string table, string displayName, SourceCatalogTable source, ArchiveColumn? primary,
        string primaryName, SourceCatalog catalog)
    {
        var activity = source.IsActivity;
        var entity = new EntityMetadata
        {
            LogicalName = table,
            SchemaName = table,
            DisplayName = Label(displayName),
            DisplayCollectionName = Label(displayName),
            OwnershipType = source.Ownership == "organization" ? OwnershipTypes.OrganizationOwned : OwnershipTypes.UserOwned,
        };
        if (activity) entity.IsActivity = true;
        StringAttributeMetadata primaryAttribute;
        if (activity)
        {
            var subject = source.Columns.FirstOrDefault(c => c.LogicalName == "subject");
            primaryAttribute = new StringAttributeMetadata
            {
                LogicalName = "subject", SchemaName = "Subject", MaxLength = Length(subject?.MaxLength, 200, 4000), DisplayName = Label(subject?.DisplayName ?? "subject"),
            };
        }
        else if (primary is { } column) primaryAttribute = (StringAttributeMetadata)Attribute(source, column, catalog);
        else primaryAttribute = new StringAttributeMetadata { LogicalName = primaryName, SchemaName = primaryName, MaxLength = 100, DisplayName = Label("Name") };
        primaryAttribute.RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None);
        // Notes and activities of other tables can then regard an archived row (R5 points them here).
        return new CreateEntityRequest
        {
            Entity = entity, PrimaryAttribute = primaryAttribute, HasNotes = true, HasActivities = !activity, SolutionUniqueName = SolutionName,
        };
    }

    /// <summary>The archive column of a copied source column, or the text column of a lookup the archive does not keep.</summary>
    public static OrganizationRequest CreateAttribute(string table, SourceCatalogTable source, ArchiveColumn column, SourceCatalog catalog) =>
        new CreateAttributeRequest { EntityName = table, Attribute = Attribute(source, column, catalog), SolutionUniqueName = SolutionName };

    /// <summary>A lookup the archive keeps: to <paramref name="referenced"/> of each of its source's targets, by that table's key.</summary>
    public static OrganizationRequest Lookup(string table, SourceCatalogTable source, ArchiveColumn column, Func<string, string> referenced,
        Func<string, string> keyOf)
    {
        var c = column.Source;
        var lookup = Named(new LookupAttributeMetadata(), column.Target!, c.DisplayName ?? c.LogicalName);
        OneToManyRelationshipMetadata Relationship(string target, string name) => new()
        {
            SchemaName = name, ReferencedEntity = referenced(target), ReferencedAttribute = keyOf(target), ReferencingEntity = table,
        };
        if (c.AttributeType == "Customer")
            return new CreateCustomerRelationshipsRequest
            {
                Lookup = lookup,
                OneToManyRelationships = [.. ArchiveColumns.CustomerTargets.Select(t => Relationship(t, ArchiveNames.Relationship(source.LogicalName, c.LogicalName + "_" + t)))],
                SolutionUniqueName = SolutionName,
            };
        return new CreateOneToManyRequest
        {
            Lookup = lookup,
            OneToManyRelationship = Relationship(c.Targets[0], ArchiveNames.Relationship(source.LogicalName, c.LogicalName)),
            SolutionUniqueName = SolutionName,
        };
    }

    public static OrganizationRequest CreatePublisher(Guid id, string uniqueName, string friendlyName, string prefix, int optionValuePrefix) =>
        new CreateRequest
        {
            Target = new Entity("publisher", id)
            {
                ["uniquename"] = uniqueName, ["friendlyname"] = friendlyName, ["customizationprefix"] = prefix,
                ["customizationoptionvalueprefix"] = optionValuePrefix,
            },
        };

    public static OrganizationRequest CreateSolution(string uniqueName, string friendlyName, string version, Guid publisherId, string description) =>
        new CreateRequest
        {
            Target = new Entity("solution")
            {
                ["uniquename"] = uniqueName, ["friendlyname"] = friendlyName, ["version"] = version,
                ["publisherid"] = new EntityReference("publisher", publisherId),
                ["description"] = description,
            },
        };

    /// <summary>The default main form (type 2, active) of <paramref name="table"/>, in the archive solution.</summary>
    public static OrganizationRequest CreateMainForm(Guid formId, string name, string table, string formXml) =>
        new CreateRequest
        {
            Target = new Entity("systemform", formId)
            {
                ["name"] = name, ["objecttypecode"] = table, ["type"] = new OptionSetValue(2), ["isdefault"] = true,
                ["formactivationstate"] = new OptionSetValue(1), ["formxml"] = formXml,
            },
            ["SolutionUniqueName"] = SolutionName,
        };

    /// <summary>The default public view (query type 0) of <paramref name="table"/>, in the archive solution.</summary>
    public static OrganizationRequest CreateView(string name, string table, string fetchXml, string layoutXml) =>
        new CreateRequest
        {
            Target = new Entity("savedquery")
            {
                ["name"] = name, ["returnedtypecode"] = table, ["querytype"] = 0, ["isdefault"] = true,
                ["fetchxml"] = fetchXml, ["layoutxml"] = layoutXml,
            },
            ["SolutionUniqueName"] = SolutionName,
        };

    public static OrganizationRequest UpdateFormXml(Guid formId, string formXml) =>
        new UpdateRequest { Target = new Entity("systemform", formId) { ["formxml"] = formXml } };

    private static AttributeMetadata Attribute(SourceCatalogTable source, ArchiveColumn column, SourceCatalog catalog)
    {
        var c = column.Source;
        if (column.Kind == ArchiveColumnKind.LookupAsText)
            return Named(new StringAttributeMetadata { MaxLength = 4000 }, column.TextTarget!, (c.DisplayName ?? c.LogicalName) + " (name)");
        AttributeMetadata attribute = c.AttributeType switch
        {
            "String" => new StringAttributeMetadata { MaxLength = Length(c.MaxLength, 100, 4000), Format = Enum<StringFormat>(c.Format, StringFormats) },
            "Memo" => new MemoAttributeMetadata { MaxLength = Length(c.MaxLength, 2000, 1_048_576) },
            "Integer" => new IntegerAttributeMetadata
            {
                MinValue = Whole(c.MinValue), MaxValue = Whole(c.MaxValue), Format = Enum<IntegerFormat>(c.Format, IntegerFormats),
            },
            "BigInt" => new BigIntAttributeMetadata(),
            "Decimal" => new DecimalAttributeMetadata
            {
                Precision = c.Precision, MinValue = c.MinValue is double min ? (decimal)min : null, MaxValue = c.MaxValue is double max ? (decimal)max : null,
            },
            "Double" => new DoubleAttributeMetadata { Precision = c.Precision, MinValue = c.MinValue, MaxValue = c.MaxValue },
            "Money" => new MoneyAttributeMetadata { Precision = c.Precision, MinValue = c.MinValue, MaxValue = c.MaxValue },
            "Boolean" => new BooleanAttributeMetadata(new BooleanOptionSetMetadata(
                new OptionMetadata(Label(OptionLabel(catalog, source, c, 1) ?? "Yes"), 1), new OptionMetadata(Label(OptionLabel(catalog, source, c, 0) ?? "No"), 0))),
            "DateTime" => new DateTimeAttributeMetadata
            {
                Format = c.Format == "DateOnly" || c.DateBehavior == "DateOnly" ? DateTimeFormat.DateOnly : DateTimeFormat.DateAndTime,
                DateTimeBehavior = c.DateBehavior switch
                {
                    "DateOnly" => DateTimeBehavior.DateOnly,
                    "TimeZoneIndependent" => DateTimeBehavior.TimeZoneIndependent,
                    _ => DateTimeBehavior.UserLocal,
                },
            },
            "Picklist" or "State" or "Status" => new PicklistAttributeMetadata { OptionSet = Options(catalog, source, c) },
            "Virtual" when column.IsMultiSelect => new MultiSelectPicklistAttributeMetadata { OptionSet = Options(catalog, source, c) },
            _ => throw new NotSupportedException($"The column '{source.LogicalName}.{c.LogicalName}' of type {c.AttributeType} has no archive column."),
        };
        return Named(attribute, column.Target!, c.DisplayName ?? c.LogicalName);
    }

    private static T Named<T>(T attribute, string name, string label) where T : AttributeMetadata
    {
        attribute.LogicalName = name;
        attribute.SchemaName = name;
        attribute.DisplayName = Label(label);
        attribute.RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None);
        return attribute;
    }

    private static readonly string[] StringFormats = ["Text", "TextArea", "Email", "Url", "Phone", "TickerSymbol"];
    private static readonly string[] IntegerFormats = ["None", "Duration", "TimeZone", "Language", "Locale"];

    /// <summary>A format the archive can take (the source's name of it); null (the default) for another or none.</summary>
    private static T? Enum<T>(string? name, string[] allowed) where T : struct, Enum =>
        name is not null && allowed.Contains(name, StringComparer.OrdinalIgnoreCase) && System.Enum.TryParse<T>(name, true, out var value) ? value : null;

    private static int Length(int? given, int fallback, int max) => Math.Clamp(given is > 0 ? given.Value : fallback, 1, max);

    private static int? Whole(double? value) => value is double v ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : null;

    private static OptionSetMetadata Options(SourceCatalog catalog, SourceCatalogTable table, SourceCatalogColumn column) =>
        new(new OptionMetadataCollection([.. catalog.Options
            .Where(o => o.Table == table.LogicalName && o.Column == column.LogicalName)
            .DistinctBy(o => o.Value).OrderBy(o => o.Value)
            .Select(o => new OptionMetadata(Label(string.IsNullOrWhiteSpace(o.Label) ? o.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : o.Label!), o.Value))]))
        {
            IsGlobal = false, OptionSetType = OptionSetType.Picklist,
        };

    private static string? OptionLabel(SourceCatalog catalog, SourceCatalogTable table, SourceCatalogColumn column, int value) =>
        catalog.Options.FirstOrDefault(o => o.Table == table.LogicalName && o.Column == column.LogicalName && o.Value == value)?.Label is { Length: > 0 } label
            ? label : null;

    private static Label Label(string text) => new(text, Language);
}

/// <summary>
/// Turns the Web API metadata of a source Dataverse environment (as <c>schema/source.json</c> and <c>schema/delta.json</c> hold it) into
/// SDK metadata: OData annotations and the source server's own properties left out, <c>@odata.type</c> first.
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

    /// <summary>The column of <paramref name="item"/>, on <paramref name="table"/> (the target table of a mapped one).</summary>
    public static AttributeMetadata Attribute(JsonObject item, string? table = null)
    {
        var type = (string?)item["type"];
        var json = Clean(item["metadata"], type is not null ? AttributeTypes.GetValueOrDefault(type) : null)!;
        if (table is not null && JsonNode.Parse(json) is JsonObject metadata && metadata.ContainsKey("EntityLogicalName"))
        {
            metadata["EntityLogicalName"] = table;
            json = metadata.ToJsonString();
        }
        return JsonSerializer.Deserialize<AttributeMetadata>(json, MetadataSerializer.Options)!;
    }

    /// <summary>
    /// The metadata JSON without its OData annotations and the source server's own properties (at every depth), with
    /// <c>@odata.type</c> first (as the serializer requires), taken from the JSON or else from <paramref name="defaultType"/>.
    /// </summary>
    public static string? Clean(JsonNode? metadata, string? defaultType)
    {
        if (metadata is not JsonObject source) return null;
        var type = ((string?)source[MetadataSerializer.ODataTypeProperty])?.TrimStart('#');
        if (type is not null && type.StartsWith(MetadataSerializer.ODataTypePrefix, StringComparison.Ordinal)) type = type[MetadataSerializer.ODataTypePrefix.Length..];
        type ??= defaultType;
        var clean = new JsonObject();
        if (type is not null) clean[MetadataSerializer.ODataTypeProperty] = MetadataSerializer.ODataTypePrefix + type;
        foreach (var (key, value) in source)
            if (!key.Contains("@odata.", StringComparison.Ordinal) && !key.StartsWith('@') && !ServerOwned.Contains(key))
                clean[key] = Strip(value);
        return clean.ToJsonString();
    }

    private static JsonNode? Strip(JsonNode? node) => node switch
    {
        JsonObject o when o[MetadataSerializer.ODataTypeProperty] is not null => JsonNode.Parse(Clean(o, null)!),
        JsonObject o => new JsonObject(o.Where(p => !p.Key.Contains("@odata.", StringComparison.Ordinal) && !ServerOwned.Contains(p.Key))
            .Select(p => KeyValuePair.Create(p.Key, Strip(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Strip)]),
        _ => node?.DeepClone(),
    };


    public static EntityMetadata Entity(JsonNode metadata) =>
        JsonSerializer.Deserialize<EntityMetadata>(Clean(metadata, null)!, MetadataSerializer.Options)!;

    public static OneToManyRelationshipMetadata OneToMany(JsonNode metadata) =>
        (OneToManyRelationshipMetadata)JsonSerializer.Deserialize<RelationshipMetadataBase>(Clean(metadata, "OneToManyRelationshipMetadata")!, MetadataSerializer.Options)!;

    public static ManyToManyRelationshipMetadata ManyToMany(JsonNode metadata) =>
        (ManyToManyRelationshipMetadata)JsonSerializer.Deserialize<RelationshipMetadataBase>(Clean(metadata, "ManyToManyRelationshipMetadata")!, MetadataSerializer.Options)!;

    /// <summary>The <c>Label</c> of an option's Web API metadata; <paramref name="fallback"/> in English when it has none.</summary>
    public static Label Label(JsonObject? option, string fallback) =>
        option?["Label"] is JsonObject label ? JsonSerializer.Deserialize<Label>(Clean(label, null)!, MetadataSerializer.Options)! : new Label(fallback, 1033);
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

    private static SolutionPackage Package(SourceSchema schema, MapSet maps, IMetadataStore target, List<PlanComponent> components,
        Xrmd.Migration.Source.SourcePublisher publisher, string uniqueName, string version)
    {
        var entities = new Dictionary<string, EntityMetadata>(StringComparer.Ordinal);
        var newTables = new HashSet<string>(StringComparer.Ordinal);
        var lookups = new List<LookupAttributeMetadata>();
        var optionSets = new Dictionary<string, OptionSetMetadataBase>(StringComparer.OrdinalIgnoreCase);

        // A column bound to a global choice the organization lacks brings the choice; the file names it from the column.
        void AddGlobal(AttributeMetadata attribute)
        {
            if (attribute is not EnumAttributeMetadata { OptionSet: { IsGlobal: true, Name: { } name } set } || optionSets.ContainsKey(name)
                || target.GetOptionSet(name) is not null) return;
            optionSets[name] = MetadataSerializer.Clone<OptionSetMetadataBase>(set);
        }
        var relationships = new List<RelationshipMetadataBase>();
        var roots = new List<(int Type, string SchemaNameOrId, int Behavior)>();

        EntityMetadata EntityOf(string table)
        {
            if (entities.TryGetValue(table, out var e)) return e;
            EntityMetadata shell;
            if (target.GetEntity(table) is { } existing) shell = MetadataSerializer.Clone(existing);
            // A table another diff solution of the plan creates (imported first): its source metadata as the shell.
            else if (schema.Tables.FirstOrDefault(x => x.Table == table) is { } planned) shell = SourceMetadataConverter.Entity(planned.Metadata);
            else throw new DiffSolutionException($"The table '{table}' is neither in the organization nor in the package's source schema.");
            Set(shell, nameof(EntityMetadata.Attributes), Array.Empty<AttributeMetadata>());
            roots.Add((ComponentType.Entity, table, 2));
            return entities[table] = shell;
        }

        void AddAttribute(string table, AttributeMetadata attribute)
        {
            var entity = EntityOf(table);
            var attributes = (entity.Attributes ?? []).Where(a => a.LogicalName != attribute.LogicalName).Append(attribute).ToArray();
            Set(entity, nameof(EntityMetadata.Attributes), attributes);
        }

        foreach (var t in components.Where(c => c.Kind == PlanKind.Table))
        {
            var source = schema.Tables.First(x => x.Table == t.Name);
            var entity = SourceMetadataConverter.Entity(source.Metadata);
            var primaryId = (string?)source.Metadata["PrimaryIdAttribute"] ?? t.Name + "id";
            var primaryName = (string?)source.Metadata["PrimaryNameAttribute"];
            var attributes = new List<AttributeMetadata>
            {
                SourceMetadataConverter.Attribute(new JsonObject
                {
                    ["type"] = "Uniqueidentifier",
                    ["metadata"] = new JsonObject { ["LogicalName"] = primaryId, ["SchemaName"] = primaryId, ["AttributeType"] = "Uniqueidentifier", ["IsPrimaryId"] = true },
                }, t.Name),
            };
            // The primary name always comes with its table, whatever the plan says of the column.
            if (primaryName is not null && schema.Columns.FirstOrDefault(c => c.Table == t.Name && c.Column == primaryName) is { } name)
            {
                var attribute = Attribute(name, t.Name);
                Set(attribute, nameof(AttributeMetadata.IsPrimaryName), true);
                attributes.Add(attribute);
            }
            Set(entity, nameof(EntityMetadata.Attributes), attributes.ToArray());
            entities[t.Name] = entity;
            newTables.Add(t.Name);
            roots.Add((ComponentType.Entity, t.Name, 0));
        }

        foreach (var c in components.Where(c => c.Kind == PlanKind.Column))
        {
            var source = SourceColumn(schema, maps, c);
            if (newTables.Contains(c.Table!) && entities[c.Table!].Attributes!.Any(a => a.LogicalName == c.Name)) continue;
            var attribute = Attribute(source, c.Table!, c.Name);
            if (attribute is LookupAttributeMetadata lookup)
            {
                EntityOf(c.Table!);
                lookups.Add(lookup);
                if (source.Relationship is { } r)
                {
                    var oneToMany = SourceMetadataConverter.OneToMany(r);
                    oneToMany.ReferencingEntity = c.Table;
                    oneToMany.ReferencingAttribute = c.Name;
                    if (oneToMany.ReferencedEntity is { } referenced && maps.TargetOf(referenced) is { } mapped)
                    {
                        oneToMany.ReferencedEntity = mapped;
                        oneToMany.ReferencedAttribute = target.GetTable(mapped)?.PrimaryIdAttribute ?? mapped + "id";
                    }
                    oneToMany.IsCustomRelationship = true;
                    relationships.Add(oneToMany);
                    roots.Add((ComponentType.EntityRelationship, oneToMany.SchemaName, 0));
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
            var existing = target.GetEntity(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == column) as EnumAttributeMetadata
                ?? throw new InvalidOperationException($"The choice column '{table}.{column}' is not in the organization.");
            if (existing.OptionSet is { IsGlobal: true, Name: { } globalName })
            {
                // A global choice gains its values as the choice itself (the column only names it).
                var global = optionSets.TryGetValue(globalName, out var known) ? (OptionSetMetadata)known
                    : (OptionSetMetadata)MetadataSerializer.Clone<OptionSetMetadataBase>(target.GetOptionSet(globalName) ?? existing.OptionSet);
                foreach (var v in group.Where(v => global.Options.All(o => o.Value != v.Value)))
                {
                    var source = schema.OptionValues.FirstOrDefault(o => o.Value == v.Value && o.Column == column);
                    global.Options.Add(new OptionMetadata(SourceMetadataConverter.Label(source?.Metadata, v.Label ?? v.Value!.Value.ToString(CultureInfo.InvariantCulture)), v.Value));
                }
                optionSets[globalName] = global;
                continue;
            }
            var choice = (EnumAttributeMetadata)MetadataSerializer.Clone<AttributeMetadata>(existing);
            // The organization's metadata view may leave the flag unset: a customer's column is custom, or the import leaves it as it is.
            if (PlanBuilder.PrefixOf(column) is not null) Set(choice, nameof(AttributeMetadata.IsCustomAttribute), true);
            foreach (var v in group)
            {
                var source = schema.OptionValues.FirstOrDefault(o => o.Value == v.Value && (maps.TargetOf(o.Table) ?? o.Table) == table && o.Column == column);
                choice.OptionSet.Options.Add(new OptionMetadata(SourceMetadataConverter.Label(source?.Metadata, v.Label ?? v.Value!.Value.ToString(CultureInfo.InvariantCulture)), v.Value));
            }
            AddAttribute(table, choice);
        }

        foreach (var group in components.Where(c => c.Kind == PlanKind.StatusReason).GroupBy(c => c.Table!))
        {
            var table = group.Key;
            var existing = target.GetEntity(table)?.Attributes?.FirstOrDefault(a => a.LogicalName == "statuscode") as StatusAttributeMetadata;
            var status = existing is not null ? MetadataSerializer.Clone(existing) : NewStatus();
            foreach (var v in group)
            {
                var source = schema.StatusValues.FirstOrDefault(o => o.Table == table && o.Value == v.Value);
                status.OptionSet.Options.Add(new StatusOptionMetadata(v.Value!.Value, v.State)
                {
                    Label = SourceMetadataConverter.Label(source?.Metadata, v.Label ?? v.Value.Value.ToString(CultureInfo.InvariantCulture)),
                });
            }
            AddAttribute(table, status);
        }

        foreach (var r in components.Where(c => c.Kind == PlanKind.Relationship))
        {
            var source = schema.Relationships.First(x => (maps.RelationshipTargetOf(x.SchemaName) ?? x.SchemaName) == r.Name);
            var nn = SourceMetadataConverter.ManyToMany(source.Metadata);
            nn.SchemaName = r.Name;
            nn.Entity1LogicalName = r.From;
            nn.Entity2LogicalName = r.To;
            nn.IntersectEntityName ??= r.Name;
            nn.IsCustomRelationship = true;
            relationships.Add(nn);
            roots.Add((ComponentType.EntityRelationship, r.Name, 0));
        }

        foreach (var name in optionSets.Keys) roots.Add((ComponentType.OptionSet, name, 0));
        var friendly = new Label(publisher.FriendlyName.Length > 0 ? publisher.FriendlyName : publisher.UniqueName, 1033);
        // The SDK objects built here, handed to the package as their model twins, in list order (S.2g2b, Decision 3).
        return new SolutionPackage(
            new PackagePublisher(publisher.UniqueName, publisher.Prefix, publisher.OptionValuePrefix, ModelTwin.Of(friendly)),
            new Xrmd.Solution.PackageSolution(uniqueName, version, false,
                ModelTwin.Of(new Label($"{friendly.UserLocalizedLabel?.Label ?? publisher.UniqueName} migration diff", 1033)), 1033),
            ModelTwin.Of(entities.Values), ModelTwin.Of(lookups), ModelTwin.Of(relationships), ModelTwin.Of(optionSets.Values),
            [], [], [], [], [], [], [], [], roots, new Dictionary<string, XElement>());
    }

    /// <summary>Sets an SDK metadata property whose setter is not public (the server owns it; a solution file carries it).</summary>
    private static void Set(object target, string property, object? value)
    {
        var info = target.GetType().GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                   ?? throw new InvalidOperationException($"{target.GetType().Name} has no property {property}.");
        var setter = info.GetSetMethod(nonPublic: true) ?? info.DeclaringType?.GetProperty(property)?.GetSetMethod(nonPublic: true)
                     ?? throw new InvalidOperationException($"{target.GetType().Name}.{property} has no setter.");
        setter.Invoke(target, [value]);
    }

    /// <summary>The status column of a new table: the two default reasons (1 active, 2 inactive) the planned ones are added to.</summary>
    private static StatusAttributeMetadata NewStatus() => new()
    {
        LogicalName = "statuscode", SchemaName = "statuscode",
        OptionSet = new OptionSetMetadata
        {
            IsGlobal = false, OptionSetType = OptionSetType.Status,
            Options = { new StatusOptionMetadata(1, 0) { Label = new Label("Active", 1033) }, new StatusOptionMetadata(2, 1) { Label = new Label("Inactive", 1033) } },
        },
    };

    private static SourceSchemaColumn SourceColumn(SourceSchema schema, MapSet maps, PlanComponent c) =>
        schema.Columns.FirstOrDefault(s => (maps.TargetOf(s.Table) ?? s.Table) == c.Table
                                           && (maps.BySource(s.Table)?.Columns.TryGetValue(s.Column, out var m) == true ? m.Target : s.Column) == c.Name)
        ?? throw new InvalidOperationException($"The column '{c.Table}.{c.Name}' is not in the package's source schema.");

    private static AttributeMetadata Attribute(SourceSchemaColumn source, string table, string? name = null)
    {
        var item = new JsonObject { ["type"] = source.Type, ["metadata"] = source.Metadata.DeepClone() };
        var attribute = SourceMetadataConverter.Attribute(item, table);
        if (name is not null && name != attribute.LogicalName)
        {
            attribute.LogicalName = name;
            attribute.SchemaName = name;
        }
        Set(attribute, nameof(AttributeMetadata.EntityLogicalName), table);
        Set(attribute, nameof(AttributeMetadata.IsCustomAttribute), true);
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

        var entities = new List<EntityMetadata>();
        var lookups = new List<LookupAttributeMetadata>();
        var relationships = new List<RelationshipMetadataBase>();
        var roots = new List<(int Type, string SchemaNameOrId, int Behavior)>();
        foreach (var build in builds)
        {
            var create = (CreateEntityRequest)ArchiveSchemaRequests.CreateEntity(build.Entry.Target, build.DisplayName, build.Source, build.Primary, build.PrimaryName, catalog);
            var entity = create.Entity;
            entity.HasNotes = create.HasNotes;
            entity.HasActivities = create.HasActivities;
            Set(create.PrimaryAttribute, nameof(AttributeMetadata.IsPrimaryName), true);
            var attributes = new List<AttributeMetadata> { PrimaryKey(build), create.PrimaryAttribute };
            foreach (var column in build.Columns.Where(c => c.Kind is ArchiveColumnKind.Copied or ArchiveColumnKind.LookupAsText && c != build.Primary))
                attributes.Add(((CreateAttributeRequest)ArchiveSchemaRequests.CreateAttribute(build.Entry.Target, build.Source, column, catalog)).Attribute);
            foreach (var a in attributes) Custom(a, build.Entry.Target);
            Set(entity, nameof(EntityMetadata.Attributes), attributes.ToArray());
            entities.Add(entity);
            roots.Add((ComponentType.Entity, build.Entry.Target, 0));
            foreach (var column in build.Columns.Where(c => c.Kind == ArchiveColumnKind.Lookup && ArchiveColumns.KeepsLookup(c.Source, Kept)))
            {
                switch (ArchiveSchemaRequests.Lookup(build.Entry.Target, build.Source, column, Referenced, KeyOf))
                {
                    case CreateOneToManyRequest one:
                        Custom(one.Lookup, build.Entry.Target);
                        lookups.Add(one.Lookup);
                        Add(one.OneToManyRelationship, one.Lookup.LogicalName);
                        break;
                    case CreateCustomerRelationshipsRequest customer:
                        Custom(customer.Lookup, build.Entry.Target);
                        // A solution file spells the request's Customer column by its type and targets.
                        Set(customer.Lookup, nameof(AttributeMetadata.AttributeType), (AttributeTypeCode?)AttributeTypeCode.Customer);
                        customer.Lookup.Targets = [.. customer.OneToManyRelationships.Select(r => r.ReferencedEntity)];
                        lookups.Add(customer.Lookup);
                        foreach (var r in customer.OneToManyRelationships)
                        {
                            // What CreateCustomerRelationships applies itself: a Customer relationship removes its link when the row goes.
                            r.CascadeConfiguration ??= new CascadeConfiguration();
                            if (r.CascadeConfiguration.Delete is null or CascadeType.NoCascade) r.CascadeConfiguration.Delete = CascadeType.RemoveLink;
                            Add(r, customer.Lookup.LogicalName);
                        }
                        break;
                }
            }
        }

        void Add(OneToManyRelationshipMetadata r, string lookup)
        {
            r.ReferencingAttribute ??= lookup;
            r.IsCustomRelationship = true;
            relationships.Add(r);
            roots.Add((ComponentType.EntityRelationship, r.SchemaName, 0));
        }

        var friendly = new Label(ArchiveSchema.PublisherFriendlyName, 1033);
        // The SDK objects built here, handed to the package as their model twins, in list order (S.2g2b, Decision 3).
        return new SolutionPackage(
            new PackagePublisher(ArchiveSchema.PublisherUniqueName, ArchiveSchema.PublisherPrefix, ArchiveSchema.OptionValuePrefix, ModelTwin.Of(friendly)),
            new Xrmd.Solution.PackageSolution(ArchiveSchema.SolutionName, version, false, ModelTwin.Of(new Label("xrmverse migration archive", 1033)), 1033),
            ModelTwin.Of(entities), ModelTwin.Of(lookups), ModelTwin.Of(relationships), [], [], [], [], [], [], [], [], [], roots,
            new Dictionary<string, XElement>());
    }

    private static AttributeMetadata PrimaryKey(ArchiveSchema.Build build) => SourceMetadataConverter.Attribute(new System.Text.Json.Nodes.JsonObject
    {
        ["type"] = "Uniqueidentifier",
        ["metadata"] = new System.Text.Json.Nodes.JsonObject
        {
            ["LogicalName"] = build.PrimaryKey, ["SchemaName"] = build.PrimaryKey, ["AttributeType"] = "Uniqueidentifier", ["IsPrimaryId"] = true,
        },
    }, build.Entry.Target);

    private static void Custom(AttributeMetadata attribute, string table)
    {
        Set(attribute, nameof(AttributeMetadata.EntityLogicalName), table);
        if (attribute.IsPrimaryId != true) Set(attribute, nameof(AttributeMetadata.IsCustomAttribute), true);
    }

    private static void Set(object target, string property, object? value)
    {
        var info = target.GetType().GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!;
        (info.GetSetMethod(nonPublic: true) ?? info.DeclaringType!.GetProperty(property)!.GetSetMethod(nonPublic: true)!).Invoke(target, [value]);
    }
}

/// <summary>
/// The model twins of the SDK metadata the diff solutions build (S.2g2b, Decision 3): what <c>SdkTwin.Model</c> gives for an object
/// that is not a view of the store, through the same converters (<see cref="SdkMetadataBridge"/>; a label through the JSON of
/// <see cref="MetadataSerializer"/> and <see cref="Xrmd.Model.Metadata.MetadataJson"/>), item by item, in list order.
/// </summary>
internal static class ModelTwin
{
    public static Xrmd.Model.Metadata.LabelSet Of(Label label) =>
        JsonSerializer.Deserialize<Xrmd.Model.Metadata.LabelSet>(JsonSerializer.Serialize(label, MetadataSerializer.Options),
            Xrmd.Model.Metadata.MetadataJson.Options)!;

    public static List<Xrmd.Model.Metadata.TableDefinition> Of(IEnumerable<EntityMetadata> entities) =>
        [.. entities.Select(SdkMetadataBridge.ToModel)];

    public static List<Xrmd.Model.Metadata.LookupColumn> Of(IEnumerable<LookupAttributeMetadata> lookups) =>
        [.. lookups.Select(l => (Xrmd.Model.Metadata.LookupColumn)SdkMetadataBridge.ToModel(l))];

    public static List<Xrmd.Model.Metadata.RelationshipDefinition> Of(IEnumerable<RelationshipMetadataBase> relationships) =>
        [.. relationships.Select(SdkMetadataBridge.ToModel)];

    public static List<Xrmd.Model.Metadata.ChoiceSetBase> Of(IEnumerable<OptionSetMetadataBase> optionSets) =>
        [.. optionSets.Select(SdkMetadataBridge.ToModel)];
}
