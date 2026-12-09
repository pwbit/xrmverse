using System.Data;
using System.Runtime.ExceptionServices;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Solution.Layers;

namespace Xrmd.Core;

/// <summary>
/// The thirteen metadata writes on the model (S.2f6d1, Decision 4): CreateEntity, CreateAttribute, CreateOneToMany, CreateManyToMany,
/// CreateCustomerRelationships, CreateOptionSet, UpdateEntity, UpdateAttribute, UpdateOptionSet, DeleteEntity, DeleteAttribute,
/// DeleteRelationship and DeleteOptionSet, run by the model entry (<see cref="ExecuteAsync(Request, Caller, DataSession?, CancellationToken)"/>)
/// with the body the SDK member ran, statement for statement. This part names no SDK type.
/// </summary>
public sealed partial class MetadataOperations
{
    /// <summary>
    /// A value the SDK member was given for a definition parameter that it refuses but the model body would take (a model definition): the
    /// edge hands it on as this mark, which is no model type, so the body refuses it with the SDK member's text (S.2f6d1, Decision 5).
    /// </summary>
    /// <param name="TypeName">The CLR type name of the value the SDK member was given.</param>
    private sealed record NotAnSdkDefinition(string TypeName);

    /// <summary>
    /// An SDK definition whose conversion to the model threw: the body rethrows the exception where the SDK member's clone threw it
    /// (S.2f6d1, Decision 5).
    /// </summary>
    /// <param name="Error">The conversion's exception.</param>
    private sealed record UnreadDefinition(ExceptionDispatchInfo Error);

    /// <summary>One write message on a session, on the model (S.2f6d1, Decision 4).</summary>
    /// <param name="Checked">Check existence against the published metadata first (404/412); false in a caller's session.</param>
    /// <param name="Unrestricted">The caller may change system components beyond their labels.</param>
    /// <param name="Internal">The caller is <see cref="Caller.Internal"/> (a layer operation): no Active marker (ruling M4).</param>
    /// <param name="Bypass">The managed properties and the managed-component rules do not apply (plan 2.6, rulings M13, M14 and
    /// R2: <see cref="ManagedProperties.Bypassed"/>).</param>
    private sealed record Write(MetadataOperations Ops, Request Request, string Message, bool Checked, bool Unrestricted,
        bool Internal, bool Bypass)
    {
        private IMetadataStore Store => Ops.Store;

        public async Task<Response> RunAsync(DataSession session, CancellationToken ct)
        {
            switch (Message)
            {
                case "CreateEntity": return await CreateEntityAsync(session, ct);
                case "CreateAttribute": return await CreateAttributeAsync(session, ct);
                case "CreateOneToMany": return await CreateOneToManyAsync(session, ct);
                case "CreateManyToMany": return await CreateManyToManyAsync(session, ct);
                case "CreateCustomerRelationships": return await CreateCustomerRelationshipsAsync(session, ct);
                case "CreateOptionSet": return await CreateOptionSetAsync(session, ct);
                case "UpdateEntity":
                    var entity = MetadataJson.Clone(Definition<TableDefinition>("Entity", "EntityMetadata"));
                    EnsureEntity(entity.LogicalName);
                    var currentEntity = Store.GetTable(entity.LogicalName ?? string.Empty) ?? throw NotPublished("Entity", entity.LogicalName);
                    // The type is fixed at creation (plan 3.4): any case of the same value passes; the store refuses a change.
                    if (entity.TableType is not null && ElasticTables.NormalizeTableType(entity.TableType) == ElasticTables.NormalizeTableType(currentEntity.TableType))
                        entity.TableType = ElasticTables.NormalizeTableType(currentEntity.TableType);
                    // Compared with the definition as a read shows it (with the settings the export writes).
                    if (MetadataRequestRules.UnappliedEntityChanges(ExportedSettings.Entity(Store, currentEntity, attributes: false), entity) is { Count: > 0 } entityChanges)
                        throw Unapplied("UpdateEntity", $"entity '{entity.LogicalName}'", entityChanges);
                    if (await ManagedAsync(session, ComponentType.Entity, currentEntity.MetadataId, ct) is { } managedEntity)
                    {
                        var what = $"table '{entity.LogicalName}'";
                        if (!managedEntity.Flags.IsCustomizable) throw ManagedProperties.NotCustomizable(what, managedEntity);
                        if (!managedEntity.Flags.IsRenameable
                            && (Renamed(entity.DisplayName, currentEntity.DisplayName) || Renamed(entity.DisplayCollectionName, currentEntity.DisplayCollectionName)))
                            throw ManagedProperties.NotRenameable(what, managedEntity);
                    }
                    await Store.UpdateEntityAsync(session, entity, ct);
                    await TrackChangedAsync(session, ComponentType.Entity, currentEntity.MetadataId, ct);
                    return new Response { Name = Message };
                case "UpdateAttribute":
                    var entityName = CoreOperations.StringParameter(Request, "EntityName");
                    // Cloned before the rules compare its options, as the SDK member cloned it (S.2f6d1, Decision 4).
                    var attribute = MetadataJson.Clone(Definition<ColumnDefinition>("Attribute", "AttributeMetadata"));
                    EnsureAttribute(entityName, attribute.LogicalName);
                    if (Published(entityName, attribute.LogicalName) is null && IsPrimaryImageClaim(attribute))
                    {
                        // A create ignores IsPrimaryImage = true when the table already has an image column, so making
                        // an image created in this transaction primary takes an update; the store applies it to its
                        // pending definition. Any other change still needs the published definition to compare with.
                        await Store.UpdateAttributeAsync(session, entityName, attribute, ct);
                        return new Response { Name = Message };
                    }
                    var (owner, published) = Published(entityName, attribute.LogicalName) ?? throw NotPublished("Attribute", $"{entityName}.{attribute.LogicalName}");
                    var current = ExportedSettings.Attribute(Store, entityName, published); // as a read shows it
                    if (attribute.GetType() == current.GetType())
                    {
                        if (MetadataRequestRules.UnappliedAttributeChanges(current, attribute, labelsOnly: false) is { Count: > 0 } attributeChanges)
                            throw Unapplied("UpdateAttribute", $"attribute '{entityName}.{attribute.LogicalName}'", attributeChanges);
                        if (!Unrestricted && IsSystemComponent(owner, current)
                            && MetadataRequestRules.UnappliedAttributeChanges(current, attribute, labelsOnly: true) is [var change, ..])
                            throw OnlyLabels(owner, current, change);
                        MetadataRequestRules.RemoveUnchangedOptions(current, attribute);
                    }
                    if (await ManagedAsync(session, ComponentType.Attribute, published.MetadataId, ct) is { } managedAttribute)
                    {
                        var what = $"attribute '{entityName}.{attribute.LogicalName}'";
                        if (!managedAttribute.Flags.IsCustomizable) throw ManagedProperties.NotCustomizable(what, managedAttribute);
                        if (!managedAttribute.Flags.IsRenameable && Renamed(attribute.DisplayName, published.DisplayName))
                            throw ManagedProperties.NotRenameable(what, managedAttribute);
                        if (!managedAttribute.Flags.CanModifyRequirementLevel && attribute.RequiredLevel?.Value is { } level
                            && level != (published.RequiredLevel?.Value ?? RequirementLevel.None))
                            throw ManagedProperties.RequirementLevelFixed(what, managedAttribute);
                    }
                    await Store.UpdateAttributeAsync(session, entityName, attribute, ct);
                    await TrackChangedAsync(session, ComponentType.Attribute, Published(entityName, attribute.LogicalName)?.Column.MetadataId, ct);
                    return new Response { Name = Message };
                case "UpdateOptionSet":
                    var optionSet = MetadataJson.Clone(Definition<ChoiceSetBase>("OptionSet", "OptionSetMetadataBase"));
                    EnsureOptionSet(optionSet.Name);
                    if (optionSet is ChoiceSet givenSet)
                    {
                        var publishedSet = Store.GetChoiceSet(givenSet.Name ?? "") as ChoiceSet ?? throw NotPublished("Global option set", givenSet.Name);
                        if (MetadataRequestRules.UnappliedOptionSetChanges(publishedSet, givenSet) is { Count: > 0 } optionSetChanges)
                            throw Unapplied("UpdateOptionSet", $"global option set '{givenSet.Name}'", optionSetChanges);
                    }
                    await DemandCustomizableAsync(session, ComponentType.OptionSet, OptionSetIdOf(optionSet.Name), $"global option set '{optionSet.Name}'", ct);
                    await Store.UpdateOptionSetAsync(session, optionSet, ct);
                    await TrackChangedAsync(session, ComponentType.OptionSet, OptionSetIdOf(optionSet.Name), ct);
                    return new Response { Name = Message };
                case "DeleteEntity": return await DeleteEntityAsync(session, ct);
                case "DeleteAttribute":
                    var deletedFrom = CoreOperations.StringParameter(Request, "EntityLogicalName");
                    var deleted = CoreOperations.StringParameter(Request, "LogicalName");
                    EnsureAttribute(deletedFrom, deleted);
                    await DemandDeletableAsync(session, ComponentType.Attribute,
                        Store.GetTable(deletedFrom)?.Attributes?.FirstOrDefault(a => a.LogicalName == deleted)?.MetadataId,
                        $"attribute '{deletedFrom}.{deleted}'", ct);
                    var attributeComponents = AttributeComponents(deletedFrom, deleted);
                    await Store.DeleteAttributeAsync(session, deletedFrom, deleted, ct);
                    await Ops.Tracker.RemoveDeletedAsync(session, attributeComponents, ct, [deletedFrom]);
                    return new Response { Name = Message };
                case "DeleteRelationship":
                    var relationship = CoreOperations.StringParameter(Request, "Name");
                    if (Checked && Store.GetRelationshipDefinition(relationship) is null)
                        throw NotFound($"Could not find relationship with SchemaName '{relationship}'.");
                    await DemandDeletableAsync(session, ComponentType.EntityRelationship, Store.GetRelationshipDefinition(relationship)?.MetadataId,
                        $"relationship '{relationship}'", ct);
                    var relationshipComponents = RelationshipComponents(relationship);
                    var relationshipTables = RelationshipTables(Store.GetRelationshipDefinition(relationship));
                    await Store.DeleteRelationshipAsync(session, relationship, ct);
                    await Ops.Tracker.RemoveDeletedAsync(session, relationshipComponents, ct, relationshipTables);
                    return new Response { Name = Message };
                case "DeleteOptionSet":
                    var optionSetName = CoreOperations.StringParameter(Request, "Name");
                    EnsureOptionSet(optionSetName);
                    await DemandDeletableAsync(session, ComponentType.OptionSet, OptionSetIdOf(optionSetName), $"global option set '{optionSetName}'", ct);
                    await Store.DeleteOptionSetAsync(session, optionSetName, ct);
                    await Ops.Tracker.RemoveDeletedAsync(session, [MetadataStore.OptionSetId(optionSetName)], ct);
                    return new Response { Name = Message };
                default:
                    throw new NotSupportedException($"Request '{Message}' is not supported yet.");
            }
        }

        private async Task<Response> CreateEntityAsync(DataSession session, CancellationToken ct)
        {
            var entity = MetadataJson.Clone(Definition<TableDefinition>("Entity", "EntityMetadata"));
            if (Definition<ColumnDefinition>("PrimaryAttribute", "AttributeMetadata") is not TextColumn primaryAttribute)
                throw XrmdFaultException.InvalidArgument("PrimaryAttribute must be a StringAttributeMetadata.");
            var primary = (TextColumn)MetadataJson.Clone<ColumnDefinition>(primaryAttribute);
            ServerOwnedProperties.Clear(entity);
            ServerOwnedProperties.Clear(primary);
            // The request's HasActivities and HasNotes (plan 2.11 A5): the SDK sends both, false unless the caller set them, so only
            // true asks for something; it turns the setting on as the entity's own would.
            if (Request.Parameters.TryGetValue("HasActivities", out var hasActivities) && hasActivities is true) entity.HasActivities = true;
            if (Request.Parameters.TryGetValue("HasNotes", out var hasNotes) && hasNotes is true) entity.HasNotes = true;
            LogicalNameValidator.EnsureValid(entity.LogicalName, "entity");
            Ops.Prefixes.DemandEntity(entity, primary);
            MetadataRequestRules.DemandSupportedEntity(entity, isNew: true);
            MetadataRequestRules.DemandOnlyModelledSettings(entity, primary.LogicalName);
            foreach (var given in (entity.Attributes ?? []).Append(primary))
                MetadataRequestRules.DemandOnlyModelledAttributeSettings(given, entity.LogicalName);
            entity.EntitySetName ??= entity.LogicalName + "s";
            if (!LogicalNameValidator.IsValidEntitySetName(entity.EntitySetName))
                throw XrmdFaultException.InvalidArgument(LogicalNameValidator.InvalidEntitySetNameMessage(entity.EntitySetName));
            if (Checked)
            {
                if (Store.GetTable(entity.LogicalName!) is not null
                    || (entity.EntitySetName is { } set && Store.GetAllTables().Any(e => string.Equals(e.EntitySetName, set, StringComparison.OrdinalIgnoreCase))))
                    throw Duplicate($"An entity with LogicalName '{entity.LogicalName}' or EntitySetName '{entity.EntitySetName}' already exists.");
                // Privilege names are built from the SchemaName (compared ignoring case): two entities must not share one.
                var schemaName = entity.SchemaName ?? entity.LogicalName;
                if (Store.GetAllTables().FirstOrDefault(e =>
                        string.Equals(e.SchemaName ?? e.LogicalName, schemaName, StringComparison.OrdinalIgnoreCase)) is { } clash)
                    throw XrmdFaultException.InvalidArgument(
                        $"SchemaName '{schemaName}' is already used by entity '{clash.LogicalName}' (SchemaName is unique, ignoring case).");
            }

            entity.MetadataId = Guid.NewGuid();
            primary.MetadataId = Guid.NewGuid();
            await CreatingAsync(() => Store.CreateEntityAsync(session, entity, primary, ct));
            await TrackCreatedAsync(session, ComponentType.Entity, entity.MetadataId.Value, ct);
            return new Response
            {
                Name = Message, Results = { ["EntityId"] = entity.MetadataId.Value, ["AttributeId"] = primary.MetadataId.Value },
            };
        }

        private async Task<Response> CreateAttributeAsync(DataSession session, CancellationToken ct)
        {
            var entityName = CoreOperations.StringParameter(Request, "EntityName");
            var attribute = MetadataJson.Clone(Definition<ColumnDefinition>("Attribute", "AttributeMetadata"));
            ServerOwnedProperties.Clear(attribute);
            if (CustomerColumns.IsCustomer(attribute))
                throw XrmdFaultException.InvalidArgument(CustomerColumns.OnlyViaMessage($"Attribute '{entityName}.{attribute.LogicalName}'"));
            LogicalNameValidator.EnsureValid(attribute.LogicalName, "attribute"); // a missing or malformed name before the prefix rule
            Ops.Prefixes.Demand(attribute.LogicalName, "column");
            MetadataRequestRules.DemandOnlyModelledAttributeSettings(attribute, entityName);
            if (Checked)
            {
                var entity = EnsureEntity(entityName)!;
                if ((entity.Attributes ?? []).Any(a => a.LogicalName == attribute.LogicalName))
                    throw Duplicate($"Attribute '{attribute.LogicalName}' already exists on entity '{entityName}'.");
            }

            await DemandTableCustomizableAsync(session, entityName, $"attribute '{attribute.LogicalName}'", ct);
            attribute.MetadataId = Guid.NewGuid();
            await CreatingAsync(() => Store.AddAttributeAsync(session, entityName, attribute, ct));
            await TrackCreatedAsync(session, ComponentType.Attribute, attribute.MetadataId.Value, ct);
            return new Response { Name = Message, Results = { ["AttributeId"] = attribute.MetadataId.Value } };
        }

        private async Task<Response> CreateOneToManyAsync(DataSession session, CancellationToken ct)
        {
            var relationship = (OneToManyRelationship)MetadataJson.Clone<RelationshipDefinition>(
                Definition<OneToManyRelationship>("OneToManyRelationship", "OneToManyRelationshipMetadata"));
            if (Definition<ColumnDefinition>("Lookup", "AttributeMetadata") is not LookupColumn lookupAttribute)
                throw XrmdFaultException.InvalidArgument("Lookup must be a LookupAttributeMetadata.");
            var lookup = (LookupColumn)MetadataJson.Clone<ColumnDefinition>(lookupAttribute);
            ServerOwnedProperties.Clear(lookup);
            if (CustomerColumns.IsCustomer(lookup))
                throw XrmdFaultException.InvalidArgument(CustomerColumns.OnlyViaMessage($"Lookup '{relationship.ReferencingEntity}.{lookup.LogicalName}'"));
            MetadataRequestRules.DemandOnlyModelledAttributeSettings(lookup, relationship.ReferencingEntity);
            EnsureNotSecurityRelationship(relationship.SchemaName);
            if (relationship.ReferencingEntity == FileColumns.AttachmentEntity && lookup.LogicalName == FileColumns.AttachmentLookup)
                throw XrmdFaultException.InvalidArgument(FileColumns.ManagedMessage($"Lookup '{relationship.ReferencingEntity}.{lookup.LogicalName}'"));
            LogicalNameValidator.EnsureValid(lookup.LogicalName, "attribute"); // a missing or malformed name before the prefix rule
            Ops.Prefixes.Demand(lookup.LogicalName, "column");
            // The relationship's name is the caller's only when it gave one; otherwise the store derives it from the lookup.
            if (!string.IsNullOrEmpty(relationship.SchemaName)) Ops.Prefixes.Demand(relationship.SchemaName, "relationship");
            if (Checked)
            {
                EnsureNewRelationship(relationship.SchemaName);
                var referencing = EnsureEntity(relationship.ReferencingEntity)!;
                EnsureEntity(relationship.ReferencedEntity);
                if ((referencing.Attributes ?? []).Any(a => a.LogicalName == lookup.LogicalName))
                    throw Duplicate($"Attribute '{lookup.LogicalName}' already exists on entity '{referencing.LogicalName}'.");
            }

            var oneToMany = $"relationship '{(string.IsNullOrEmpty(relationship.SchemaName) ? lookup.LogicalName : relationship.SchemaName)}'";
            await DemandTableCustomizableAsync(session, relationship.ReferencingEntity, oneToMany, ct);
            await DemandTableCustomizableAsync(session, relationship.ReferencedEntity, oneToMany, ct);
            relationship.MetadataId = Guid.NewGuid();
            lookup.MetadataId = Guid.NewGuid();
            await CreatingAsync(() => Store.CreateOneToManyAsync(session, relationship, lookup, ct));
            await TrackCreatedAsync(session, ComponentType.EntityRelationship, relationship.MetadataId.Value, ct);
            await TrackCreatedAsync(session, ComponentType.Attribute, lookup.MetadataId.Value, ct);
            return new Response
            {
                Name = Message,
                Results = { ["RelationshipId"] = relationship.MetadataId.Value, ["AttributeId"] = lookup.MetadataId.Value },
            };
        }

        private async Task<Response> CreateCustomerRelationshipsAsync(DataSession session, CancellationToken ct)
        {
            if (Definition<ColumnDefinition>("Lookup", "AttributeMetadata") is not LookupColumn lookupAttribute)
                throw XrmdFaultException.InvalidArgument("Lookup must be a LookupAttributeMetadata.");
            var lookup = (LookupColumn)MetadataJson.Clone<ColumnDefinition>(lookupAttribute);
            ServerOwnedProperties.Clear(lookup);
            if (!Request.Parameters.TryGetValue("OneToManyRelationships", out var given)) given = null;
            if (given is UnreadDefinition unread) unread.Error.Throw();
            if (given is not OneToManyRelationship[] sent)
                throw XrmdFaultException.InvalidArgument(
                    "OneToManyRelationships must be an array of the two OneToManyRelationshipMetadata, one to account and one to contact.");
            if (sent.Length != 2 || sent.Any(r => r is null))
                throw XrmdFaultException.InvalidArgument(
                    "OneToManyRelationships must hold exactly two OneToManyRelationshipMetadata, one to account and one to contact.");
            var relationships = sent.Select(r => (OneToManyRelationship)MetadataJson.Clone<RelationshipDefinition>(r)).ToList();
            var referencing = relationships.FirstOrDefault()?.ReferencingEntity;
            // The relationships' SchemaNames are the caller's (the rule applies to each), the navigation names are not names of a component.
            LogicalNameValidator.EnsureValid(lookup.LogicalName, "attribute"); // a missing or malformed name before the prefix rule
            Ops.Prefixes.Demand(lookup.LogicalName, "column");
            foreach (var relationship in relationships.Where(r => !string.IsNullOrEmpty(r.SchemaName)))
                Ops.Prefixes.Demand(relationship.SchemaName, "relationship");
            MetadataRequestRules.DemandOnlyModelledAttributeSettings(lookup, referencing);
            foreach (var relationship in relationships) EnsureNotSecurityRelationship(relationship.SchemaName);
            if (Checked)
            {
                foreach (var relationship in relationships) EnsureNewRelationship(relationship.SchemaName);
                var entity = EnsureEntity(referencing)!;
                foreach (var target in CustomerColumns.Targets) EnsureEntity(target);
                if ((entity.Attributes ?? []).Any(a => a.LogicalName == lookup.LogicalName))
                    throw Duplicate($"Attribute '{lookup.LogicalName}' already exists on entity '{entity.LogicalName}'.");
            }

            await DemandTableCustomizableAsync(session, referencing, $"attribute '{lookup.LogicalName}'", ct);
            foreach (var target in CustomerColumns.Targets)
                await DemandTableCustomizableAsync(session, target, $"attribute '{lookup.LogicalName}'", ct);
            lookup.MetadataId = Guid.NewGuid();
            foreach (var relationship in relationships) relationship.MetadataId = Guid.NewGuid();
            await CreatingAsync(() => Store.CreateCustomerRelationshipsAsync(session, lookup, relationships, ct));
            await TrackCreatedAsync(session, ComponentType.Attribute, lookup.MetadataId.Value, ct);
            foreach (var relationship in relationships)
                await TrackCreatedAsync(session, ComponentType.EntityRelationship, relationship.MetadataId!.Value, ct);
            return new Response
            {
                Name = Message,
                Results = { ["AttributeId"] = lookup.MetadataId.Value, ["RelationshipIds"] = relationships.Select(r => r.MetadataId!.Value).ToArray() },
            };
        }

        private async Task<Response> CreateManyToManyAsync(DataSession session, CancellationToken ct)
        {
            var relationship = (ManyToManyRelationship)MetadataJson.Clone<RelationshipDefinition>(
                Definition<ManyToManyRelationship>("ManyToManyRelationship", "ManyToManyRelationshipMetadata"));
            EnsureNotSecurityRelationship(relationship.SchemaName);
            if (Request.Parameters.TryGetValue("IntersectEntitySchemaName", out var value) && value is string { Length: > 0 } intersect)
                relationship.IntersectEntityName ??= intersect.ToLowerInvariant();
            // The intersect table named by the caller is a custom table; one derived from the relationship name is generated.
            if (!string.IsNullOrEmpty(relationship.SchemaName)) Ops.Prefixes.Demand(relationship.SchemaName, "relationship");
            if (!string.IsNullOrEmpty(relationship.IntersectEntityName)) Ops.Prefixes.Demand(relationship.IntersectEntityName, "table");
            if (Checked)
            {
                EnsureNewRelationship(relationship.SchemaName);
                EnsureEntity(relationship.Entity1LogicalName);
                EnsureEntity(relationship.Entity2LogicalName);
                var intersectName = relationship.IntersectEntityName ?? relationship.SchemaName?.ToLowerInvariant();
                if (intersectName is not null && Store.GetTable(intersectName) is not null)
                    throw Duplicate($"An entity with LogicalName '{intersectName}' already exists.");
            }

            var manyToMany = $"relationship '{relationship.SchemaName}'";
            await DemandTableCustomizableAsync(session, relationship.Entity1LogicalName, manyToMany, ct);
            await DemandTableCustomizableAsync(session, relationship.Entity2LogicalName, manyToMany, ct);
            relationship.MetadataId = Guid.NewGuid();
            await CreatingAsync(() => Store.CreateManyToManyAsync(session, relationship, ct));
            await TrackCreatedAsync(session, ComponentType.EntityRelationship, relationship.MetadataId.Value, ct);
            return new Response
            {
                Name = Message, Results = { ["ManyToManyRelationshipId"] = relationship.MetadataId.Value },
            };
        }

        private async Task<Response> CreateOptionSetAsync(DataSession session, CancellationToken ct)
        {
            var optionSet = MetadataJson.Clone(Definition<ChoiceSetBase>("OptionSet", "OptionSetMetadataBase"));
            Ops.Prefixes.Demand(optionSet.Name, "choice");
            if (Checked && optionSet.Name is not null && Store.GetChoiceSet(optionSet.Name) is not null)
                throw Duplicate($"A global option set named '{optionSet.Name}' already exists.");

            await CreatingAsync(() => Store.CreateOptionSetAsync(session, optionSet, ct));
            await TrackCreatedAsync(session, ComponentType.OptionSet, MetadataStore.OptionSetId(optionSet.Name!), ct);
            return new Response
            {
                // The store derives the id from the name (the same in every org).
                Name = Message, Results = { ["OptionSetId"] = MetadataStore.OptionSetId(optionSet.Name!) },
            };
        }

        /// <summary>
        /// Deletes the entity unless a plug-in step is registered on it (400, the Ruling's message): the store would delete
        /// such steps with the entity.
        /// </summary>
        private async Task<Response> DeleteEntityAsync(DataSession session, CancellationToken ct)
        {
            var name = CoreOperations.StringParameter(Request, "LogicalName");
            var entity = EnsureEntity(name);
            // A managed table goes with its solution's uninstall (ruling M14), before any other refusal.
            await DemandDeletableAsync(session, ComponentType.Entity, Store.GetTable(name)?.MetadataId, $"table '{name}'", ct);
            // A system entity is the store's 403, whatever is registered on it.
            if (!(entity is not null && MetadataStore.IsSystemEntity(entity)) && await StepOnAsync(session, name, ct) is { } step)
                throw XrmdFaultException.InvalidArgument($"The component cannot be deleted because it is referenced by step '{step}'.");
            var components = EntityComponents(name);
            await Store.DeleteEntityAsync(session, name, ct);
            var viewsAndForms = await DeleteViewsAndFormsAsync(session, name, ct);
            await Ops.Tracker.RemoveDeletedAsync(session, [.. components, .. viewsAndForms], ct);
            return new Response { Name = Message };
        }

        /// <summary>
        /// Deletes the views (<c>savedquery.returnedtypecode</c>), forms (<c>systemform.objecttypecode</c>) and system charts
        /// (<c>savedqueryvisualization.primaryentitytypecode</c>, plan 3.5 UI-1f) of a deleted entity, as Dataverse deletes a
        /// table's views, forms and charts with it; after the metadata writes. Returns their ids (to leave every solution).
        /// </summary>
        private static async Task<Guid[]> DeleteViewsAndFormsAsync(DataSession session, string entity, CancellationToken ct)
        {
            var d = session.Dialect;
            string[] query = ["savedqueryid"], form = ["systemformid"], chart = ["savedqueryvisualizationid"];
            await using var cmd = session.Command($"""
                DELETE FROM data.savedquery{d.ReturningInline(query, RowImage.Deleted)} WHERE returnedtypecode = @entity{d.ReturningTrailing(query, RowImage.Deleted)};
                DELETE FROM data.systemform{d.ReturningInline(form, RowImage.Deleted)} WHERE objecttypecode = @entity{d.ReturningTrailing(form, RowImage.Deleted)};
                DELETE FROM data.savedqueryvisualization{d.ReturningInline(chart, RowImage.Deleted)} WHERE primaryentitytypecode = @entity{d.ReturningTrailing(chart, RowImage.Deleted)};
                """);
            cmd.AddParameter("@entity", DbType.String, entity);
            var ids = new List<Guid>();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            do
            {
                while (await rd.ReadAsync(ct)) ids.Add(rd.GetGuid(0));
            }
            while (await rd.NextResultAsync(ct));
            return [.. ids];
        }

        /// <summary>The name of a step registered on <paramref name="entity"/> (the first by name); null when there is none.</summary>
        private async Task<string?> StepOnAsync(DataSession session, string entity, CancellationToken ct)
        {
            if (Store.GetTable("sdkmessageprocessingstep") is null || Store.GetTable("sdkmessagefilter") is null) return null;
            // A plain read (no lock kept): the metadata write lock is taken after it, never while data locks are held.
            await using var cmd = session.Command(session.Dialect.Limit("""
                SELECT s.name FROM data.sdkmessageprocessingstep AS s
                JOIN data.sdkmessagefilter AS f ON f.sdkmessagefilterid = s.sdkmessagefilterid
                WHERE f.primaryobjecttypecode = @entity
                ORDER BY s.name
                """, "1"));
            cmd.AddParameter("@entity", DbType.String, entity);
            return await cmd.ExecuteScalarAsync(ct) is string step ? step : null;
        }

        /// <summary>The <c>SolutionUniqueName</c> parameter; null when absent or empty.</summary>
        private string? SolutionUniqueName =>
            Request.Parameters.TryGetValue("SolutionUniqueName", out var value) && value is string { Length: > 0 } name ? name : null;

        /// <summary>A created component: in <c>Default</c> and in the <c>SolutionUniqueName</c> solution (after the metadata writes).</summary>
        private Task TrackCreatedAsync(DataSession session, int type, Guid objectId, CancellationToken ct) =>
            Ops.Tracker.TrackAsync(session, type, objectId, SolutionUniqueName, ct, markActive: !Internal);

        /// <summary>
        /// A changed component whose id is known (published; a component created earlier in the caller's session has none
        /// here): added to the <c>SolutionUniqueName</c> solution when one is given, and given its Active marker when it is
        /// layered (plan 2.6, ruling M4), unless the caller is <see cref="Caller.Internal"/>.
        /// </summary>
        private async Task TrackChangedAsync(DataSession session, int type, Guid? objectId, CancellationToken ct)
        {
            if (objectId is not { } id) return;
            if (SolutionUniqueName is not null) await Ops.Tracker.TrackAsync(session, type, id, SolutionUniqueName, ct, markActive: !Internal);
            else if (!Internal) await Ops.Tracker.MarkChangedAsync(session, type, id, ct);
        }

        private static Guid? OptionSetIdOf(string? name) => name is null ? null : MetadataStore.OptionSetId(name);

        /// <summary>
        /// The managed state of a published component (plan 2.6, rulings M13 and M14); null when the rules do not apply
        /// (<see cref="Bypass"/>), the id is unknown or the component has no Managed layer.
        /// </summary>
        private async Task<ManagedState?> ManagedAsync(DataSession session, int type, Guid? id, CancellationToken ct) =>
            Bypass || id is not { } value ? null : await ManagedProperties.StateAsync(session, type, value, ct);

        /// <summary>400 when a managed solution delivers the component with <c>IsCustomizable</c> false (ruling M13).</summary>
        private async Task DemandCustomizableAsync(DataSession session, int type, Guid? id, string what, CancellationToken ct)
        {
            if (await ManagedAsync(session, type, id, ct) is { Flags.IsCustomizable: false } state)
                throw ManagedProperties.NotCustomizable(what, state);
        }

        /// <summary>
        /// 400 when <paramref name="table"/> is delivered with <c>IsCustomizable</c> or <c>CanCreateAttributes</c> false: no new
        /// column or relationship on it (M13).
        /// </summary>
        private async Task DemandTableCustomizableAsync(DataSession session, string? table, string what, CancellationToken ct)
        {
            if (table is null || Store.GetTable(table) is not { } entity
                || await ManagedAsync(session, ComponentType.Entity, entity.MetadataId, ct) is not { } state) return;
            if (!state.Flags.IsCustomizable) throw ManagedProperties.TableNotCustomizable(what, table, state);
            if (!state.Flags.CanCreateAttributes) throw ManagedProperties.TableFlagFalse(what, table, "CanCreateAttributes", state);
        }

        /// <summary>400 for a managed component: it goes with the uninstall of its solution (rulings M13 <c>CanBeDeleted</c>, M14).</summary>
        private async Task DemandDeletableAsync(DataSession session, int type, Guid? id, string what, CancellationToken ct)
        {
            if (await ManagedAsync(session, type, id, ct) is { } state) throw ManagedProperties.NotDeletable(what, state);
        }

        private static bool Renamed(LabelSet? given, LabelSet? current) => ManagedProperties.Renamed(given, current);

        /// <summary>The published ids a deleted entity takes with it: its own, its attributes' and its relationships'.</summary>
        private Guid[] EntityComponents(string entity)
        {
            var e = Store.GetTable(entity);
            if (e is null) return [];
            var relationships = Store.GetOneToManyDefinitions()
                .Where(r => r.ReferencingEntity == entity || r.ReferencedEntity == entity).Select(r => r.MetadataId)
                .Concat(Store.GetManyToManyDefinitions()
                    .Where(r => r.Entity1LogicalName == entity || r.Entity2LogicalName == entity).Select(r => r.MetadataId));
            return (e.Attributes ?? []).Select(a => a.MetadataId).Prepend(e.MetadataId).Concat(relationships)
                .OfType<Guid>().Distinct().ToArray();
        }

        /// <summary>The published ids a deleted attribute takes with it: its own and those of the relationships of a lookup.</summary>
        private Guid[] AttributeComponents(string entity, string attribute) =>
            Store.GetOneToManyDefinitions()
                .Where(r => r.ReferencingEntity == entity && r.ReferencingAttribute == attribute).Select(r => r.MetadataId)
                .Prepend(Published(entity, attribute)?.Column.MetadataId)
                .OfType<Guid>().Distinct().ToArray();

        /// <summary>The published ids a deleted relationship takes with it: its own and, for a one-to-many one, its lookup's.</summary>
        private Guid[] RelationshipComponents(string schemaName) => Store.GetRelationshipDefinition(schemaName) switch
        {
            OneToManyRelationship r when r.ReferencingEntity is { } entity && r.ReferencingAttribute is { } lookup =>
                AttributeComponents(entity, lookup).Append(r.MetadataId ?? Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray(),
            { MetadataId: { } id } => [id],
            _ => [],
        };

        /// <summary>
        /// Runs a store create: its <see cref="MetadataComponentExistsException"/> (the component exists) is 412
        /// DuplicateRecord; any other exception stays what it is.
        /// </summary>
        private static async Task CreatingAsync(Func<Task> create)
        {
            try
            {
                await create();
            }
            catch (MetadataComponentExistsException ex)
            {
                throw Duplicate(ex.Message);
            }
        }

        /// <summary>400 for the SchemaName of a security relationship (<c>systemuserroles_association</c>, ...).</summary>
        private static void EnsureNotSecurityRelationship(string? schemaName)
        {
            if (SecurityAdministration.FindRelationship(schemaName) is not null)
                throw XrmdFaultException.InvalidArgument($"SchemaName '{schemaName}' is the name of a system relationship.");
        }

        /// <summary>An update that only sets IsPrimaryImage = true on an image column, and changes nothing else.</summary>
        private static bool IsPrimaryImageClaim(ColumnDefinition attribute) =>
            attribute is ImageColumn { IsPrimaryImage: true }
            && MetadataJson.SerializeColumn(attribute) == MetadataJson.SerializeColumn(
                new ImageColumn { LogicalName = attribute.LogicalName, IsPrimaryImage = true });

        /// <summary>The published table and column; null when either is not published (created in the caller's session).</summary>
        private (TableDefinition Table, ColumnDefinition Column)? Published(string entityLogicalName, string? attributeLogicalName) =>
            Store.GetTable(entityLogicalName) is { } table
            && (table.Attributes ?? []).FirstOrDefault(a => a.LogicalName == attributeLogicalName) is { } column
                ? (table, column)
                : null;

        private void EnsureNewRelationship(string? schemaName)
        {
            if (schemaName is not null && Store.GetRelationshipDefinition(schemaName) is not null)
                throw Duplicate($"A relationship with SchemaName '{schemaName}' already exists.");
        }

        /// <summary>The published table; 404 when it does not exist (only when <see cref="Checked"/>; null otherwise).</summary>
        private TableDefinition? EnsureEntity(string? logicalName)
        {
            if (!Checked) return null;
            return Store.GetTable(logicalName ?? "") ?? throw NotFound($"Could not find an entity with name {logicalName}.");
        }

        private ColumnDefinition? EnsureAttribute(string entityLogicalName, string? attributeLogicalName)
        {
            var entity = EnsureEntity(entityLogicalName);
            if (entity is null) return null;
            return (entity.Attributes ?? []).FirstOrDefault(a => a.LogicalName == attributeLogicalName)
                   ?? throw NotFound($"Could not find attribute {attributeLogicalName} of entity {entityLogicalName}.");
        }

        private void EnsureOptionSet(string? name)
        {
            if (Checked && Store.GetChoiceSet(name ?? "") is null) throw NotFound($"Could not find optionset with Name '{name}'.");
        }

        /// <summary>
        /// The definition parameter <paramref name="name"/>: 400 when missing or not a <typeparamref name="T"/>, with the SDK member's text
        /// naming the SDK type <paramref name="sdkTypeName"/>; an SDK definition whose conversion threw rethrows that exception here, where
        /// the SDK member's clone threw it (S.2f6d1, Decisions 4 and 5).
        /// </summary>
        private T Definition<T>(string name, string sdkTypeName) where T : class
        {
            if (Request.Parameters.TryGetValue(name, out var value) && value is UnreadDefinition unread) unread.Error.Throw();
            return CoreOperations.Parameter<T>(Request, name, sdkTypeName);
        }
    }

    /// <summary>The tables a stored relationship joins (the model twin of <c>MetadataSerializer.RelationshipTables</c>), for the
    /// tracker's deletes (X.17b).</summary>
    private static IReadOnlyList<string> RelationshipTables(RelationshipDefinition? relationship) =>
        (relationship switch
        {
            OneToManyRelationship oneToMany => new[] { oneToMany.ReferencedEntity, oneToMany.ReferencingEntity },
            ManyToManyRelationship manyToMany => [manyToMany.Entity1LogicalName, manyToMany.Entity2LogicalName],
            _ => [],
        }).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
}
