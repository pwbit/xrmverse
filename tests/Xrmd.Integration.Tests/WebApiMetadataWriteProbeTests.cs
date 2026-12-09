using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Solution.Layers;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using Label = Microsoft.Xrm.Sdk.Label;
using M = Xrmd.Model.Metadata;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6d1: the probes of the thirteen metadata writes of <see cref="MetadataOperations"/> (CreateEntity, CreateAttribute, CreateOneToMany,
/// CreateManyToMany, CreateCustomerRelationships, CreateOptionSet, UpdateEntity, UpdateAttribute, UpdateOptionSet, DeleteEntity,
/// DeleteAttribute, DeleteRelationship, DeleteOptionSet), written on the code before those writes move onto the model; the later work
/// keeps them green with the goldens unchanged. They reach the writes over the Web API routes of <see cref="Xrmd.WebApi.MetadataController"/>
/// (and <c>$batch</c>), through the organization service's SDK member and through <see cref="MetadataOperations"/> itself. Each probe
/// writes, per case, the request (method, path, the headers that matter, the body) or the SDK request, and the answer, then what the case
/// leaves behind (the <c>meta.*</c> rows of the probe's components, the <c>solutioncomponent</c> rows, the layers, the views, forms and
/// charts of a deleted table, or the calls the metadata store is handed), to its own file under <c>tests/fixtures/metadata-write-golden/</c>
/// (<see cref="CoreDump.AssertGolden"/>: written once, never rewritten). Every test runs on an organization database of its own (metadata
/// writes reload the metadata cache of the organization they run on), with fixed names and fixed ids.
/// </summary>
[Collection("xrmd")]
public sealed class WebApiMetadataWriteProbeTests(XrmdFixture fx, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Golden = "metadata-write-golden";
    private const string Api = "/api/data/v9.2/";
    private const string Ns = "Microsoft.Dynamics.CRM";
    private const string Json = "application/json";

    /// <summary>The thirteen messages, in the order of the plan.</summary>
    internal static readonly string[] Messages =
    [
        "CreateEntity", "CreateAttribute", "CreateOneToMany", "CreateManyToMany", "CreateCustomerRelationships", "CreateOptionSet", "UpdateEntity",
        "UpdateAttribute", "UpdateOptionSet", "DeleteEntity", "DeleteAttribute", "DeleteRelationship", "DeleteOptionSet",
    ];

    /// <summary>The kept table (user-owned, primary column <c>new_name</c>), the table CreateEntity makes and the other side of the relationships.</summary>
    internal const string Base = "new_f6d1base", Made = "new_f6d1made", Other = "new_f6d1other";

    /// <summary>The columns of <see cref="Base"/> the cases make or change.</summary>
    internal const string Text = "new_f6d1text", Memo = "new_f6d1memo", Pick = "new_f6d1pick", Image = "new_f6d1image", Secret = "new_f6d1secret",
        LookupId = "new_f6d1lookupid", CustomerId = "new_f6d1customerid";

    /// <summary>The relationships the cases make: the one-to-many of <see cref="LookupId"/>, the many-to-many and the two of the Customer column.</summary>
    internal const string OneToMany = "new_f6d1other_new_f6d1base", ManyToMany = "new_f6d1base_other",
        CustomerAccount = "new_f6d1base_customer_account", CustomerContact = "new_f6d1base_customer_contact";

    /// <summary>The global choice.</summary>
    internal const string Choice = "new_f6d1choice";

    /// <summary>The probe's unmanaged solution, made per test with a fixed id.</summary>
    internal const string Solution = "f6d1solution";

    /// <summary>A name no component has.</summary>
    internal const string NoSuch = "new_f6d1nosuch";

    /// <summary>The first option value of the global choice and of the local choice of <see cref="Pick"/>.</summary>
    internal const int One = 100000000, Two = 100000001;

    // ==== ids =======================================================================================================================

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-0000f6d1{n:D4}</c> (answers 0 to 499, rows 500 to 999, store calls 1000 to 1499, faults 1500
    /// to 3499; S.2f6d1's later tasks 3500 to 6999).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-0000f6d1{n:D4}"));

    // ==== values that differ from the stored ones ===================================================================================

    /// <summary>
    /// <paramref name="label"/> (1033), or <paramref name="label"/> followed by " (changed)" when the stored label already is
    /// <paramref name="label"/>: an update case always changes the stored definition, whichever case ran before it.
    /// </summary>
    internal static Label Changed(Label? current, string label) =>
        Lbl(current?.LocalizedLabels.FirstOrDefault(l => l.LanguageCode == 1033)?.Label == label ? label + " (changed)" : label);

    private static AttributeMetadata? ColumnOf(CoreScenarioKit kit, string column) =>
        kit.Store.GetEntity(Base)?.Attributes.FirstOrDefault(a => a.LogicalName == column);

    /// <summary>A label for <see cref="Base"/> that differs from its stored one.</summary>
    internal static Label TableLabel(CoreScenarioKit kit) => Changed(kit.Store.GetEntity(Base)?.DisplayName, "F6d1 base");

    /// <summary>A label for a column of <see cref="Base"/> that differs from its stored one.</summary>
    internal static Label ColumnLabel(CoreScenarioKit kit, string column, string label) => Changed(ColumnOf(kit, column)?.DisplayName, label);

    /// <summary>A label for <see cref="Choice"/> that differs from its stored one.</summary>
    internal static Label ChoiceLabel(CoreScenarioKit kit) => Changed(kit.Store.GetOptionSet(Choice)?.DisplayName, "F6d1 choice");

    /// <summary>The stored <c>MaxLength</c> of a String column of <see cref="Base"/> plus <paramref name="more"/>.</summary>
    internal static int Grown(CoreScenarioKit kit, string column, int more) => ((ColumnOf(kit, column) as StringAttributeMetadata)?.MaxLength ?? 100) + more;

    // ==== the kit ===================================================================================================================

    /// <summary>The kit on an organization database of its own, with the test publishers, <see cref="Base"/> made and the kit's ids named.</summary>
    internal static async Task<CoreScenarioKit> StartAsync(XrmdFixture fx)
    {
        var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: true);
        await TestPublishers.EnsureAsync(kit.ConnectionString);
        kit.Name(NonMember, "non-member object id");
        var tenant = kit.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Auth:TenantId"];
        if (Guid.TryParse(tenant, out var tenantId)) kit.Name(tenantId, "tenant");
        kit.Name(Xrmd.Metadata.SystemSeed.DefaultSolutionId, "Default");
        kit.Name(Xrmd.Metadata.SystemSeed.ActiveSolutionId, "Active");
        foreach (var (uniqueName, _, _) in TestPublishers.All)
            if (await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{uniqueName}'") is Guid id) kit.Name(id, uniqueName);
        if (kit.Store.GetTable(Base) is null)
            await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = BaseEntity(), PrimaryAttribute = Primary() });
        var table = kit.Store.GetTable(Base)!;
        kit.Name(table.MetadataId!.Value, "table " + Base);
        return kit;
    }

    // ==== the SDK inputs ============================================================================================================

    internal static Label Lbl(string text) => new(text, 1033);

    /// <summary>A label in 1033 and 1036 with its <c>UserLocalizedLabel</c> (1033).</summary>
    internal static Label Lbl2(string text, string other)
    {
        var label = new Label { LocalizedLabels = { new LocalizedLabel(text, 1033), new LocalizedLabel(other, 1036) } };
        label.UserLocalizedLabel = new LocalizedLabel(text, 1033);
        return label;
    }

    private static AttributeRequiredLevelManagedProperty Level(AttributeRequiredLevel level = AttributeRequiredLevel.None) => new(level);

    /// <summary>Sets a property whose setter is not public (a server-owned value an SDK caller can still send).</summary>
    private static T With<T>(T target, string property, object? value)
    {
        typeof(T).GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.SetValue(target, value);
        return target;
    }

    internal static EntityMetadata BaseEntity()
    {
        var entity = TestHelpers.Entity(Base, Base, "F6d1 base");
        entity.OwnershipType = OwnershipTypes.UserOwned;
        return entity;
    }

    internal static EntityMetadata MadeEntity() => new()
    {
        LogicalName = Made, SchemaName = "new_F6d1Made", DisplayName = Lbl("F6d1 made"), DisplayCollectionName = Lbl("F6d1 mades"),
        OwnershipType = OwnershipTypes.UserOwned,
    };

    internal static StringAttributeMetadata Primary() => new()
    {
        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Lbl("Name"), RequiredLevel = Level(),
    };

    internal static EntityMetadata OtherEntity() => new()
    {
        LogicalName = Other, SchemaName = "new_F6d1Other", DisplayName = Lbl("F6d1 other"), DisplayCollectionName = Lbl("F6d1 others"),
        OwnershipType = OwnershipTypes.UserOwned,
    };

    internal static StringAttributeMetadata TextColumn() =>
        new() { LogicalName = Text, SchemaName = "new_F6d1Text", MaxLength = 100, DisplayName = Lbl("Text"), RequiredLevel = Level() };

    internal static MemoAttributeMetadata MemoColumn() =>
        new() { LogicalName = Memo, SchemaName = "new_F6d1Memo", MaxLength = 2000, DisplayName = Lbl("Memo"), RequiredLevel = Level() };

    internal static PicklistAttributeMetadata PickColumn() => new()
    {
        LogicalName = Pick, SchemaName = "new_F6d1Pick", DisplayName = Lbl("Pick"), RequiredLevel = Level(),
        OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new(Lbl("One"), 1), new(Lbl("Two"), 2)]))
            { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
    };

    internal static ImageAttributeMetadata ImageColumn() =>
        new() { LogicalName = Image, SchemaName = "new_F6d1Image", DisplayName = Lbl("Image"), RequiredLevel = Level() };

    internal static StringAttributeMetadata SecretColumn() => new()
    {
        LogicalName = Secret, SchemaName = "new_F6d1Secret", MaxLength = 100, DisplayName = Lbl("Secret"), RequiredLevel = Level(), IsSecured = true,
    };

    internal static OneToManyRelationshipMetadata OneToManyRelationship() => new()
    {
        SchemaName = OneToMany, ReferencedEntity = Other, ReferencingEntity = Base, ReferencedAttribute = Other + "id",
    };

    internal static LookupAttributeMetadata Lookup() =>
        new() { LogicalName = LookupId, SchemaName = "new_F6d1LookupId", DisplayName = Lbl("Lookup"), RequiredLevel = Level() };

    internal static ManyToManyRelationshipMetadata ManyToManyRelationship() => new()
    {
        SchemaName = ManyToMany, Entity1LogicalName = Base, Entity2LogicalName = Other, IntersectEntityName = ManyToMany,
    };

    internal static LookupAttributeMetadata CustomerLookup() =>
        new() { LogicalName = CustomerId, SchemaName = "new_F6d1CustomerId", DisplayName = Lbl("Customer"), RequiredLevel = Level() };

    internal static OneToManyRelationshipMetadata CustomerRelationship(string target) => new()
    {
        SchemaName = target == "account" ? CustomerAccount : CustomerContact, ReferencedEntity = target, ReferencingEntity = Base,
        CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.RemoveLink },
    };

    internal static OptionSetMetadata ChoiceSet() => new(new OptionMetadataCollection(
    [
        new(Lbl2("One", "Un"), One),
        new(Lbl("Two"), Two) { Description = Lbl("Second"), Color = "#00FF00" },
    ]))
    {
        Name = Choice, DisplayName = Lbl("F6d1 choice"), IsGlobal = true, OptionSetType = OptionSetType.Picklist,
    };

    /// <summary>A Customer lookup as an SDK caller can send one to CreateAttribute (its <c>AttributeType</c> read from JSON).</summary>
    private static AttributeMetadata CustomerTyped() => MetadataSerializer.DeserializeAttribute(
        $$"""{"@odata.type":"{{Ns}}.LookupAttributeMetadata","AttributeType":"Customer","LogicalName":"{{Memo}}","SchemaName":"new_F6d1Memo","Targets":["account","contact"]}""");

    /// <summary>An option set holding a state option and a status option (Review Focus 1).</summary>
    private static OptionSetMetadata StateAndStatus(string? name) => new(new OptionMetadataCollection(
    [
        new StateOptionMetadata { Value = 7, DefaultStatus = 8, Label = Lbl("State") },
        new StatusOptionMetadata { Value = 8, State = 7, Label = Lbl("Status") },
    ]))
    {
        Name = name, IsGlobal = true, OptionSetType = OptionSetType.Picklist,
    };

    private static OrganizationRequest Plain(string name, params (string Name, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>
    /// Every SDK request of Review Focus 1 to 3, in order, built from the probe's fixed names (and the fixed ids <paramref name="world"/>
    /// takes for the server-owned values): from the world as <see cref="World.StandardAsync"/> leaves it, run as the administrator, they end
    /// with the same components. A request that reads a definition back reads it from the store when it is enumerated.
    /// </summary>
    internal static IEnumerable<(string Label, OrganizationRequest Request)> SdkCases(World world)
    {
        var store = world.Kit.Store;
        IEnumerable<(string Label, object? Value)> Values(object sdk, object model) =>
            [(("AEIOU".Contains(sdk.GetType().Name[0], StringComparison.Ordinal) ? "an " : "a ") + sdk.GetType().Name, sdk),
                ("a " + model.GetType().Name, model), ("a string", "new_f6d1made"), ("null", null)];
        OrganizationRequest Without(OrganizationRequest request, string name)
        {
            var copy = new OrganizationRequest(request.RequestName);
            foreach (var p in request.Parameters.Where(p => p.Key != name)) copy[p.Key] = p.Value;
            return copy;
        }
        OrganizationRequest Replace(OrganizationRequest request, string name, object? value)
        {
            var copy = Without(request, name);
            copy[name] = value;
            return copy;
        }

        // ---- CreateEntity
        CreateEntityRequest CreateEntity() => new() { Entity = MadeEntity(), PrimaryAttribute = Primary() };
        var deleteMade = new DeleteEntityRequest { LogicalName = Made };
        yield return ("CreateEntity", CreateEntity());
        yield return ("CreateEntity, the table exists", CreateEntity());
        var invalid = CreateEntity();
        invalid.Entity.LogicalName = "new_f6d1 made";
        yield return ("CreateEntity, the table exists, an invalid LogicalName", invalid);
        var unprefixed = CreateEntity();
        unprefixed.Entity.LogicalName = "f6d1made";
        unprefixed.Entity.SchemaName = "F6d1Made";
        yield return ("CreateEntity, a LogicalName without a publisher prefix", unprefixed);
        yield return ("DeleteEntity", deleteMade);
        var full = CreateEntity();
        full.Entity.MetadataId = world.Take("given table MetadataId");
        With(full.Entity, nameof(EntityMetadata.IsManaged), true);
        With(full.Entity, nameof(EntityMetadata.IsCustomEntity), true);
        full.Entity.DisplayName = Lbl2("F6d1 made", "F6d1 fait");
        full.Entity.Description = Lbl2("Made by the probe", "Fait par la sonde");
        full.Entity.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = true };
        full.PrimaryAttribute.MetadataId = world.Take("given primary MetadataId");
        full.PrimaryAttribute.RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired);
        full.PrimaryAttribute.DisplayName = Lbl2("Name", "Nom");
        yield return ("CreateEntity, server-owned values (MetadataId, IsManaged, IsCustomEntity) and labels with a UserLocalizedLabel", full);
        yield return ("DeleteEntity", deleteMade);
        var keys = CreateEntity();
        With(keys.Entity, nameof(EntityMetadata.Keys), new[] { new EntityKeyMetadata { LogicalName = "new_f6d1key", SchemaName = "new_F6d1Key", KeyAttributes = ["new_name"], DisplayName = Lbl("Key") } });
        yield return ("CreateEntity, Keys", keys);
        yield return ("DeleteEntity", deleteMade);
        var audit = CreateEntity();
        audit.Entity.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = false };
        yield return ("CreateEntity, IsAuditEnabled with CanBeChanged false", audit);
        var team = CreateEntity();
        team.Entity.OwnershipType = OwnershipTypes.TeamOwned;
        yield return ("CreateEntity, OwnershipType TeamOwned", team);
        var flags = CreateEntity();
        flags.Entity.OwnershipType = OwnershipTypes.BusinessOwned | OwnershipTypes.TeamOwned;
        yield return ("CreateEntity, OwnershipType BusinessOwned | TeamOwned", flags);
        foreach (var (label, value) in Values(ChoiceSet(), new M.TableDefinition { LogicalName = Made, SchemaName = "new_F6d1Made" }))
            yield return ("CreateEntity, Entity " + label, Replace(CreateEntity(), "Entity", value));
        yield return ("CreateEntity, Entity missing", Without(CreateEntity(), "Entity"));
        foreach (var (label, value) in Values(MemoColumn(), new M.TextColumn { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100 }))
            yield return ("CreateEntity, PrimaryAttribute " + label, Replace(CreateEntity(), "PrimaryAttribute", value));
        yield return ("CreateEntity, PrimaryAttribute missing", Without(CreateEntity(), "PrimaryAttribute"));
        var lost = CreateEntity();
        lost.SolutionUniqueName = "f6d1nosuch";
        yield return ("CreateEntity, SolutionUniqueName unknown", lost);
        var inSolution = CreateEntity();
        inSolution.SolutionUniqueName = Solution;
        yield return ("CreateEntity, SolutionUniqueName " + Solution, inSolution);
        yield return ("DeleteEntity", deleteMade);
        yield return ("createentity, the name in another casing", Plain("createentity", ("Entity", MadeEntity()), ("PrimaryAttribute", Primary())));
        yield return ("DELETEENTITY, the name in another casing", Plain("DELETEENTITY", ("LogicalName", Made)));

        // ---- CreateAttribute
        CreateAttributeRequest CreateAttribute() => new() { EntityName = Base, Attribute = MemoColumn() };
        var deleteMemo = new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo };
        yield return ("CreateAttribute, a MemoAttributeMetadata", CreateAttribute());
        yield return ("CreateAttribute, the column exists", CreateAttribute());
        var invalidColumn = CreateAttribute();
        invalidColumn.Attribute.LogicalName = "new_f6d1 memo";
        yield return ("CreateAttribute, the column exists, an invalid LogicalName", invalidColumn);
        var unprefixedColumn = CreateAttribute();
        unprefixedColumn.Attribute.LogicalName = "f6d1memo";
        unprefixedColumn.Attribute.SchemaName = "F6d1Memo";
        yield return ("CreateAttribute, a LogicalName without a publisher prefix", unprefixedColumn);
        yield return ("DeleteAttribute", deleteMemo);
        var fullColumn = CreateAttribute();
        fullColumn.Attribute.MetadataId = world.Take("given column MetadataId");
        With(fullColumn.Attribute, nameof(AttributeMetadata.IsManaged), true);
        With(fullColumn.Attribute, nameof(AttributeMetadata.IsCustomAttribute), true);
        fullColumn.Attribute.DisplayName = Lbl2("Memo", "Mémo");
        fullColumn.Attribute.RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired);
        fullColumn.Attribute.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = true };
        yield return ("CreateAttribute, server-owned values (MetadataId, IsManaged, IsCustomAttribute), labels with a UserLocalizedLabel, RequiredLevel, IsAuditEnabled", fullColumn);
        yield return ("DeleteAttribute", deleteMemo);
        var auditColumn = CreateAttribute();
        auditColumn.Attribute.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = false };
        yield return ("CreateAttribute, IsAuditEnabled with CanBeChanged false", auditColumn);
        yield return ("CreateAttribute, a Customer lookup", new CreateAttributeRequest { EntityName = Base, Attribute = CustomerTyped() });
        foreach (var (label, value) in Values(MadeEntity(), new M.TextColumn { LogicalName = Memo, SchemaName = "new_F6d1Memo", MaxLength = 100 }))
            yield return ("CreateAttribute, Attribute " + label, Replace(CreateAttribute(), "Attribute", value));
        yield return ("CreateAttribute, Attribute missing", Without(CreateAttribute(), "Attribute"));
        yield return ("CreateAttribute, EntityName missing", Without(CreateAttribute(), "EntityName"));
        yield return ("CreateAttribute, EntityName empty", Replace(CreateAttribute(), "EntityName", ""));
        yield return ("CreateAttribute, an unknown table", Replace(CreateAttribute(), "EntityName", NoSuch));
        var columnInSolution = CreateAttribute();
        columnInSolution.SolutionUniqueName = Solution;
        yield return ("CreateAttribute, SolutionUniqueName " + Solution, columnInSolution);

        // ---- CreateOneToMany
        CreateOneToManyRequest CreateOneToMany() => new() { OneToManyRelationship = OneToManyRelationship(), Lookup = Lookup() };
        yield return ("CreateOneToMany", CreateOneToMany());
        yield return ("CreateOneToMany, the relationship exists", CreateOneToMany());
        var security = CreateOneToMany();
        security.OneToManyRelationship.SchemaName = "systemuserroles_association";
        yield return ("CreateOneToMany, a system relationship's SchemaName", security);
        var unprefixedRelationship = CreateOneToMany();
        unprefixedRelationship.OneToManyRelationship.SchemaName = "f6d1other_new_f6d1base";
        yield return ("CreateOneToMany, a SchemaName without a publisher prefix", unprefixedRelationship);
        var unprefixedLookup = CreateOneToMany();
        unprefixedLookup.Lookup.LogicalName = "f6d1lookupid";
        unprefixedLookup.Lookup.SchemaName = "F6d1LookupId";
        yield return ("CreateOneToMany, a lookup without a publisher prefix", unprefixedLookup);
        foreach (var (label, value) in Values(ManyToManyRelationship(), new M.OneToManyRelationship { SchemaName = OneToMany, ReferencedEntity = Other, ReferencingEntity = Base }))
            yield return ("CreateOneToMany, OneToManyRelationship " + label, Replace(CreateOneToMany(), "OneToManyRelationship", value));
        yield return ("CreateOneToMany, OneToManyRelationship missing", Without(CreateOneToMany(), "OneToManyRelationship"));
        foreach (var (label, value) in Values(TextColumn(), new M.LookupColumn { LogicalName = LookupId, SchemaName = "new_F6d1LookupId" }))
            yield return ("CreateOneToMany, Lookup " + label, Replace(CreateOneToMany(), "Lookup", value));
        yield return ("CreateOneToMany, Lookup missing", Without(CreateOneToMany(), "Lookup"));
        var unknownSide = CreateOneToMany();
        unknownSide.OneToManyRelationship.ReferencedEntity = NoSuch;
        unknownSide.OneToManyRelationship.SchemaName = "new_f6d1nosuch_new_f6d1base";
        yield return ("CreateOneToMany, an unknown referenced table", unknownSide);

        // ---- CreateManyToMany
        CreateManyToManyRequest CreateManyToMany() => new() { ManyToManyRelationship = ManyToManyRelationship(), IntersectEntitySchemaName = ManyToMany };
        yield return ("CreateManyToMany", CreateManyToMany());
        yield return ("CreateManyToMany, the relationship exists", CreateManyToMany());
        var securityManyToMany = CreateManyToMany();
        securityManyToMany.ManyToManyRelationship.SchemaName = "systemuserroles_association";
        yield return ("CreateManyToMany, a system relationship's SchemaName", securityManyToMany);
        foreach (var (label, value) in Values(OneToManyRelationship(), new M.ManyToManyRelationship { SchemaName = ManyToMany, Entity1LogicalName = Base, Entity2LogicalName = Other }))
            yield return ("CreateManyToMany, ManyToManyRelationship " + label, Replace(CreateManyToMany(), "ManyToManyRelationship", value));
        yield return ("CreateManyToMany, ManyToManyRelationship missing", Without(CreateManyToMany(), "ManyToManyRelationship"));

        // ---- CreateCustomerRelationships
        CreateCustomerRelationshipsRequest CreateCustomer() =>
            new() { Lookup = CustomerLookup(), OneToManyRelationships = [CustomerRelationship("account"), CustomerRelationship("contact")] };
        yield return ("CreateCustomerRelationships", CreateCustomer());
        yield return ("CreateCustomerRelationships, the column exists", CreateCustomer());
        foreach (var (label, value) in new (string, object?)[]
                 {
                     ("a OneToManyRelationshipMetadata[] of one", new[] { CustomerRelationship("account") }),
                     ("a OneToManyRelationshipMetadata[] of two, one null", new[] { CustomerRelationship("account"), null! }),
                     ("a OneToManyRelationshipMetadata[] of three", new[] { CustomerRelationship("account"), CustomerRelationship("contact"), CustomerRelationship("account") }),
                     ("a RelationshipMetadataBase[] of two one-to-many", new RelationshipMetadataBase[] { CustomerRelationship("account"), CustomerRelationship("contact") }),
                     ("a List<OneToManyRelationshipMetadata>", new List<OneToManyRelationshipMetadata> { CustomerRelationship("account"), CustomerRelationship("contact") }),
                     ("a OneToManyRelationship[]", new M.OneToManyRelationship[]
                     {
                         new() { SchemaName = CustomerAccount, ReferencedEntity = "account", ReferencingEntity = Base },
                         new() { SchemaName = CustomerContact, ReferencedEntity = "contact", ReferencingEntity = Base },
                     }),
                     ("a string", "new_f6d1made"), ("null", null),
                 })
            yield return ("CreateCustomerRelationships, OneToManyRelationships " + label, Replace(CreateCustomer(), "OneToManyRelationships", value));
        yield return ("CreateCustomerRelationships, OneToManyRelationships missing", Without(CreateCustomer(), "OneToManyRelationships"));
        foreach (var (label, value) in Values(TextColumn(), new M.LookupColumn { LogicalName = CustomerId, SchemaName = "new_F6d1CustomerId" }))
            yield return ("CreateCustomerRelationships, Lookup " + label, Replace(CreateCustomer(), "Lookup", value));
        yield return ("CreateCustomerRelationships, Lookup missing", Without(CreateCustomer(), "Lookup"));

        // ---- CreateOptionSet
        CreateOptionSetRequest CreateOptionSet() => new() { OptionSet = ChoiceSet() };
        var deleteChoice = new DeleteOptionSetRequest { Name = Choice };
        yield return ("CreateOptionSet, a state option and a status option", new CreateOptionSetRequest { OptionSet = StateAndStatus(Choice) });
        yield return ("DeleteOptionSet", deleteChoice);
        yield return ("CreateOptionSet, a BooleanOptionSetMetadata", new CreateOptionSetRequest
        {
            OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Lbl("Yes"), 1), new OptionMetadata(Lbl("No"), 0)) { Name = Choice, IsGlobal = true },
        });
        yield return ("DeleteOptionSet", deleteChoice);
        yield return ("CreateOptionSet", CreateOptionSet());
        yield return ("CreateOptionSet, the choice exists", CreateOptionSet());
        var unprefixedChoice = CreateOptionSet();
        unprefixedChoice.OptionSet.Name = "f6d1choice";
        yield return ("CreateOptionSet, a Name without a publisher prefix", unprefixedChoice);
        foreach (var (label, value) in Values(TextColumn(), new M.ChoiceSet { Name = Choice, IsGlobal = true }))
            yield return ("CreateOptionSet, OptionSet " + label, Replace(CreateOptionSet(), "OptionSet", value));
        yield return ("CreateOptionSet, OptionSet missing", Without(CreateOptionSet(), "OptionSet"));

        // ---- UpdateEntity
        UpdateEntityRequest UpdateEntity(Action<EntityMetadata>? change = null)
        {
            var entity = new EntityMetadata { LogicalName = Base };
            change?.Invoke(entity);
            return new UpdateEntityRequest { Entity = entity };
        }
        yield return ("UpdateEntity, the definition read back", new UpdateEntityRequest { Entity = MetadataSerializer.Clone(store.GetEntity(Base)!) });
        yield return ("UpdateEntity, only LogicalName", UpdateEntity());
        yield return ("UpdateEntity, DisplayName", UpdateEntity(e => e.DisplayName = Lbl2("F6d1 base", "Base f6d1")));
        yield return ("UpdateEntity, DisplayName and DisplayCollectionName", UpdateEntity(e =>
        {
            e.DisplayName = TableLabel(world.Kit);
            e.DisplayCollectionName = Changed(store.GetEntity(Base)?.DisplayCollectionName, "F6d1 bases");
        }));
        yield return ("UpdateEntity, a property the store does not apply (IsQuickCreateEnabled)", UpdateEntity(e => e.IsQuickCreateEnabled = true));
        yield return ("UpdateEntity, TableType in another casing (STANDARD)", UpdateEntity(e => e.TableType = "STANDARD"));
        yield return ("UpdateEntity, TableType Elastic", UpdateEntity(e => e.TableType = "Elastic"));
        yield return ("UpdateEntity, IsAuditEnabled with CanBeChanged false", UpdateEntity(e => e.IsAuditEnabled = new BooleanManagedProperty(false) { CanBeChanged = false }));
        foreach (var (label, value) in Values(ChoiceSet(), new M.TableDefinition { LogicalName = Base }))
            yield return ("UpdateEntity, Entity " + label, Plain("UpdateEntity", ("Entity", value)));
        yield return ("UpdateEntity, Entity missing", Plain("UpdateEntity"));
        yield return ("UpdateEntity, an unknown table", new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = NoSuch } });
        var entityInSolution = UpdateEntity(e => e.DisplayName = TableLabel(world.Kit));
        entityInSolution.SolutionUniqueName = Solution;
        yield return ("UpdateEntity, SolutionUniqueName " + Solution, entityInSolution);

        // ---- UpdateAttribute
        UpdateAttributeRequest UpdateAttribute(AttributeMetadata attribute) => new() { EntityName = Base, Attribute = attribute };
        // A caller whose earlier creates were refused has no lookup columns to read back: the case then sends the name alone.
        AttributeMetadata ReadBack(string column) => store.GetEntity(Base)!.Attributes.FirstOrDefault(a => a.LogicalName == column) is { } read
            ? MetadataSerializer.Clone(read)
            : new LookupAttributeMetadata { LogicalName = column };
        foreach (var column in new[] { "new_name", Text, Memo, Pick, Image, Secret, LookupId, CustomerId })
            yield return ($"UpdateAttribute, {column} read back", UpdateAttribute(ReadBack(column)));
        yield return ("UpdateAttribute, " + Text + " only LogicalName", UpdateAttribute(new StringAttributeMetadata { LogicalName = Text }));
        yield return ("UpdateAttribute, " + Text + " DisplayName", UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = Lbl2("Text", "Texte") }));
        yield return ("UpdateAttribute, " + Text + " MaxLength grown by 100", UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, MaxLength = Grown(world.Kit, Text, 100) }));
        yield return ("UpdateAttribute, " + Text + " MaxLength 50", UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, MaxLength = 50 }));
        yield return ("UpdateAttribute, " + Text + " RequiredLevel ApplicationRequired",
            UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired) }));
        yield return ("UpdateAttribute, " + Text + " a property the store does not apply (IsValidForAdvancedFind)",
            UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, IsValidForAdvancedFind = new BooleanManagedProperty(false) }));
        yield return ("UpdateAttribute, " + Text + " IsAuditEnabled true with CanBeChanged true",
            UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = true } }));
        yield return ("UpdateAttribute, " + Text + " sent as a MemoAttributeMetadata", UpdateAttribute(new MemoAttributeMetadata { LogicalName = Text, DisplayName = Lbl("Text") }));
        PicklistAttributeMetadata PickWith(params OptionMetadata[] options) => new()
        {
            LogicalName = Pick, OptionSet = new OptionSetMetadata(new OptionMetadataCollection(options)) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
        };
        yield return ("UpdateAttribute, " + Pick + " an option unchanged", UpdateAttribute(PickWith(new OptionMetadata(Lbl("One"), 1))));
        yield return ("UpdateAttribute, " + Pick + " an option relabelled", UpdateAttribute(PickWith(new OptionMetadata(Lbl("Uno"), 1))));
        yield return ("UpdateAttribute, " + Pick + " a new option", UpdateAttribute(PickWith(new OptionMetadata(Lbl("Three"), 3))));
        yield return ("UpdateAttribute, " + Pick + " an option's colour only", UpdateAttribute(PickWith(new OptionMetadata(Lbl("Two"), 2) { Color = "#123456" })));
        yield return ("UpdateAttribute, " + Image + " IsPrimaryImage true", UpdateAttribute(new ImageAttributeMetadata { LogicalName = Image, IsPrimaryImage = true }));
        yield return ("UpdateAttribute, new_name a label", UpdateAttribute(new StringAttributeMetadata { LogicalName = "new_name", DisplayName = ColumnLabel(world.Kit, "new_name", "Name") }));
        yield return ("UpdateAttribute, new_name MaxLength grown by 50", UpdateAttribute(new StringAttributeMetadata { LogicalName = "new_name", MaxLength = Grown(world.Kit, "new_name", 50) }));
        yield return ("UpdateAttribute, " + Secret + " IsSecured false", UpdateAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = false }));
        yield return ("UpdateAttribute, " + Secret + " IsSecured true", UpdateAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = true }));
        foreach (var (label, value) in Values(MadeEntity(), new M.TextColumn { LogicalName = Text, MaxLength = 100 }))
            yield return ("UpdateAttribute, Attribute " + label, Plain("UpdateAttribute", ("EntityName", Base), ("Attribute", value)));
        yield return ("UpdateAttribute, Attribute missing", Plain("UpdateAttribute", ("EntityName", Base)));
        yield return ("UpdateAttribute, EntityName missing", Plain("UpdateAttribute", ("Attribute", new StringAttributeMetadata { LogicalName = Text })));
        yield return ("UpdateAttribute, an unknown column", UpdateAttribute(new StringAttributeMetadata { LogicalName = NoSuch }));
        yield return ("UpdateAttribute, an unknown table", new UpdateAttributeRequest { EntityName = NoSuch, Attribute = new StringAttributeMetadata { LogicalName = Text } });
        var columnUpdateInSolution = UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(world.Kit, Text, "Text") });
        columnUpdateInSolution.SolutionUniqueName = Solution;
        yield return ("UpdateAttribute, SolutionUniqueName " + Solution, columnUpdateInSolution);

        // ---- UpdateOptionSet
        OptionSetMetadata ChoiceWith(params OptionMetadata[] options) => new(new OptionMetadataCollection(options)) { Name = Choice, IsGlobal = true };
        yield return ("UpdateOptionSet, the definition read back", new UpdateOptionSetRequest
        {
            OptionSet = store.GetOptionSet(Choice) is { } choice ? MetadataSerializer.Clone(choice) : new OptionSetMetadata { Name = Choice },
        });
        yield return ("UpdateOptionSet, only Name", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice } });
        yield return ("UpdateOptionSet, DisplayName", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Lbl2("F6d1 choice", "Choix f6d1") } });
        yield return ("UpdateOptionSet, an option unchanged", new UpdateOptionSetRequest { OptionSet = ChoiceWith(new OptionMetadata(Lbl2("One", "Un"), One)) });
        yield return ("UpdateOptionSet, an option relabelled", new UpdateOptionSetRequest { OptionSet = ChoiceWith(new OptionMetadata(Lbl("Uno"), One)) });
        yield return ("UpdateOptionSet, a new option", new UpdateOptionSetRequest { OptionSet = ChoiceWith(new OptionMetadata(Lbl("Three"), 100000002)) });
        yield return ("UpdateOptionSet, an option's colour only", new UpdateOptionSetRequest { OptionSet = ChoiceWith(new OptionMetadata(Lbl("Two"), Two) { Color = "#654321" }) });
        yield return ("UpdateOptionSet, a state option and a status option", new UpdateOptionSetRequest { OptionSet = StateAndStatus(Choice) });
        yield return ("UpdateOptionSet, a property the store does not apply (IsCustomizable)", new UpdateOptionSetRequest
            { OptionSet = new OptionSetMetadata { Name = Choice, IsCustomizable = new BooleanManagedProperty(false) } });
        yield return ("UpdateOptionSet, a BooleanOptionSetMetadata", new UpdateOptionSetRequest
            { OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Lbl("Yes"), 1), new OptionMetadata(Lbl("No"), 0)) { Name = Choice, IsGlobal = true } });
        foreach (var (label, value) in Values(TextColumn(), new M.ChoiceSet { Name = Choice, IsGlobal = true }))
            yield return ("UpdateOptionSet, OptionSet " + label, Plain("UpdateOptionSet", ("OptionSet", value)));
        yield return ("UpdateOptionSet, OptionSet missing", Plain("UpdateOptionSet"));
        yield return ("UpdateOptionSet, an unknown choice", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = NoSuch } });
        var choiceInSolution = new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = ChoiceLabel(world.Kit) }, SolutionUniqueName = Solution };
        yield return ("UpdateOptionSet, SolutionUniqueName " + Solution, choiceInSolution);

        // ---- the deletes
        yield return ("DeleteRelationship, a relationship of the Customer column", new DeleteRelationshipRequest { Name = CustomerAccount });
        yield return ("DeleteAttribute, the Customer column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = CustomerId });
        yield return ("DeleteRelationship, the many-to-many", new DeleteRelationshipRequest { Name = ManyToMany });
        yield return ("DeleteRelationship, the one-to-many", new DeleteRelationshipRequest { Name = OneToMany });
        yield return ("DeleteAttribute, " + Memo, deleteMemo);
        yield return ("DeleteOptionSet", deleteChoice);
        yield return ("DeleteEntity, an unknown table", new DeleteEntityRequest { LogicalName = NoSuch });
        yield return ("DeleteEntity, a system table (account)", new DeleteEntityRequest { LogicalName = "account" });
        yield return ("DeleteEntity, LogicalName missing", Plain("DeleteEntity"));
        yield return ("DeleteAttribute, a system column (createdon)", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = "createdon" });
        yield return ("DeleteAttribute, the primary name column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = "new_name" });
        yield return ("DeleteAttribute, an unknown column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = NoSuch });
        yield return ("DeleteAttribute, LogicalName missing", Plain("DeleteAttribute", ("EntityLogicalName", Base)));
        yield return ("DeleteAttribute, EntityLogicalName missing", Plain("DeleteAttribute", ("LogicalName", Memo)));
        yield return ("DeleteRelationship, an unknown relationship", new DeleteRelationshipRequest { Name = NoSuch });
        yield return ("DeleteRelationship, Name missing", Plain("DeleteRelationship"));
        yield return ("DeleteOptionSet, an unknown choice", new DeleteOptionSetRequest { Name = NoSuch });
        yield return ("DeleteOptionSet, Name missing", Plain("DeleteOptionSet"));
        yield return ("deleteoptionset, the name in another casing", Plain("deleteoptionset", ("Name", NoSuch)));
    }

    /// <summary>
    /// One success of each message, in order, from the world as <see cref="World.StandardAsync"/> leaves it and back to it (with the
    /// relationships and the Customer column removed at the end): the requests the session, lock and change set cases send.
    /// </summary>
    internal static IEnumerable<(string Label, OrganizationRequest Request)> Lifecycle(CoreScenarioKit kit, string? solution = null)
    {
        T In<T>(T request) where T : OrganizationRequest
        {
            if (solution is not null) request["SolutionUniqueName"] = solution;
            return request;
        }
        yield return ("CreateEntity", In(new CreateEntityRequest { Entity = MadeEntity(), PrimaryAttribute = Primary() }));
        yield return ("CreateAttribute", In(new CreateAttributeRequest { EntityName = Base, Attribute = MemoColumn() }));
        yield return ("CreateOneToMany", In(new CreateOneToManyRequest { OneToManyRelationship = OneToManyRelationship(), Lookup = Lookup() }));
        yield return ("CreateManyToMany", In(new CreateManyToManyRequest { ManyToManyRelationship = ManyToManyRelationship(), IntersectEntitySchemaName = ManyToMany }));
        yield return ("CreateCustomerRelationships", In(new CreateCustomerRelationshipsRequest
            { Lookup = CustomerLookup(), OneToManyRelationships = [CustomerRelationship("account"), CustomerRelationship("contact")] }));
        yield return ("CreateOptionSet", In(new CreateOptionSetRequest { OptionSet = ChoiceSet() }));
        yield return ("UpdateEntity", In(new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, DisplayName = TableLabel(kit) } }));
        yield return ("UpdateAttribute", In(new UpdateAttributeRequest
            { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(kit, Text, "Text") } }));
        yield return ("UpdateOptionSet", In(new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = ChoiceLabel(kit) } }));
        yield return ("DeleteEntity", new DeleteEntityRequest { LogicalName = Made });
        yield return ("DeleteAttribute", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo });
        yield return ("DeleteRelationship", new DeleteRelationshipRequest { Name = ManyToMany });
        yield return ("DeleteOptionSet", new DeleteOptionSetRequest { Name = Choice });
        yield return ("DeleteRelationship, the one-to-many", new DeleteRelationshipRequest { Name = OneToMany });
        yield return ("DeleteAttribute, the Customer column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = CustomerId });
    }

    // ==== the privileges of the members =============================================================================================

    private static readonly (string, DepthMask)[] Reads =
        [("prvReadEntity", DepthMask.Global), ("prvReadAttribute", DepthMask.Global), ("prvReadRelationship", DepthMask.Global), ("prvReadOptionSet", DepthMask.Global)];

    /// <summary><c>f6d1 customizer</c>: the privileges of the thirteen messages, with the reads.</summary>
    internal static (string, DepthMask)[] CustomizerPrivileges =>
    [
        .. new[]
        {
            PrivilegeNames.CreateEntity, PrivilegeNames.CreateAttribute, PrivilegeNames.CreateRelationship, PrivilegeNames.CreateOptionSet,
            PrivilegeNames.WriteEntity, PrivilegeNames.WriteAttribute, PrivilegeNames.WriteOptionSet, PrivilegeNames.DeleteEntity,
            PrivilegeNames.DeleteAttribute, PrivilegeNames.DeleteRelationship, PrivilegeNames.DeleteOptionSet,
        }.Select(p => (p, DepthMask.Global)),
        .. Reads,
    ];

    /// <summary><c>f6d1 relations</c>: <c>prvCreateRelationship</c> with the reads.</summary>
    internal static (string, DepthMask)[] RelationsPrivileges => [(PrivilegeNames.CreateRelationship, DepthMask.Global), .. Reads];

    /// <summary><c>f6d1 reader</c>: the reads.</summary>
    internal static (string, DepthMask)[] ReaderPrivileges => Reads;

    // ==== the world of a test =======================================================================================================

    /// <summary>
    /// The fixed ids of one test, from <paramref name="first"/> to <paramref name="last"/> (a test that runs past the end of its range
    /// fails), each named by role when it is taken; the probe's solution, the owner of its managed layers, its users and roles.
    /// </summary>
    internal sealed class World(CoreScenarioKit kit, int first, int last)
    {
        private int _next = first;

        /// <summary>The definitions a rows dump wrote last, by key (a definition is written again only when it changed).</summary>
        private readonly Dictionary<string, string> _written = new(StringComparer.Ordinal);

        public CoreScenarioKit Kit => kit;
        public List<Guid> Users { get; } = [];
        public List<Guid> Roles { get; } = [];
        public Guid SolutionId { get; private set; }
        public Guid LayerOwnerId { get; private set; }

        public Guid Take(string role)
        {
            if (_next > last)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Fixed id {_next} is past the end of the test's range ({last})."));
            var id = Fixed(_next++);
            kit.Name(id, role);
            return id;
        }

        /// <summary>The solution <see cref="Solution"/>, the id of the owner of a laid managed layer, then <see cref="StandardAsync"/>.</summary>
        public async Task ArrangeAsync()
        {
            var publisher = (Guid)(await kit.ScalarAsync($"SELECT publisherid FROM data.publisher WHERE uniquename = '{TestPublishers.All[0].UniqueName}'"))!;
            SolutionId = Take(Solution);
            await kit.Admin.CreateAsync(new Entity("solution", SolutionId)
            {
                ["uniquename"] = Solution, ["friendlyname"] = Solution, ["version"] = "1.0.0.0", ["publisherid"] = new EntityReference("publisher", publisher),
            });
            LayerOwnerId = Take("managed layer owner");
            await StandardAsync();
        }

        private bool HasColumn(string table, string column) => kit.Store.GetTable(table)?.Attributes?.Any(a => a.LogicalName == column) == true;

        /// <summary>The standard components: <see cref="Other"/>, and on <see cref="Base"/> the text, Picklist, image and secured columns (made when missing).</summary>
        public async Task StandardAsync()
        {
            var admin = kit.Admin;
            if (kit.Store.GetTable(Other) is null) await admin.ExecuteAsync(new CreateEntityRequest { Entity = OtherEntity(), PrimaryAttribute = Primary() });
            foreach (var column in new AttributeMetadata[] { TextColumn(), PickColumn(), ImageColumn(), SecretColumn() })
                if (!HasColumn(Base, column.LogicalName)) await admin.ExecuteAsync(new CreateAttributeRequest { EntityName = Base, Attribute = column });
        }

        /// <summary>
        /// The world put back as <see cref="StandardAsync"/> leaves it: the managed layers and Active markers removed, the step on
        /// <see cref="Made"/> removed, then the per-test components removed by name, as the administrator, and the standard ones made.
        /// </summary>
        public async Task ResetAsync()
        {
            await UnlayAsync();
            await kit.ExecAsync($"DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = '{Fixed(9999):D}'");
            var admin = kit.Admin;
            if (HasColumn(Base, CustomerId)) await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = CustomerId });
            foreach (var relationship in new[] { ManyToMany, OneToMany })
                if (kit.Store.GetRelationshipDefinition(relationship) is not null) await admin.ExecuteAsync(new DeleteRelationshipRequest { Name = relationship });
            if (HasColumn(Base, LookupId)) await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = LookupId });
            if (HasColumn(Base, Memo)) await admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo });
            if (kit.Store.GetTable(Made) is not null) await admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Made });
            if (kit.Store.GetChoiceSet(Choice) is not null) await admin.ExecuteAsync(new DeleteOptionSetRequest { Name = Choice });
            await StandardAsync();
        }

        /// <summary>A user with a role of its own holding <paramref name="privileges"/>; returns its object id.</summary>
        public async Task<Guid> UserAsync(string name, params (string, DepthMask)[] privileges)
        {
            var id = Take(name);
            var oid = Take(name + " object id");
            Users.Add(id);
            await WebApiRelationProbeTests.UserAsync(kit, id, oid, name);
            var roleId = Take(name + " role");
            Roles.Add(roleId);
            await WebApiRelationProbeTests.RoleAsync(kit, roleId, name + " role", privileges);
            await SecurityTestHelper.AssignRoleAsync(kit.ConnectionString, kit.Cache, id, roleId, false);
            return oid;
        }

        /// <summary>The callers of a test: the administrator, the three members and the non-member.</summary>
        public async Task<(string Who, Guid ObjectId)[]> CallersAsync(XrmdFixture fx) =>
        [
            ("the administrator", fx.AdminObjectId),
            ("f6d1 customizer", await UserAsync("f6d1 customizer", CustomizerPrivileges)),
            ("f6d1 relations", await UserAsync("f6d1 relations", RelationsPrivileges)),
            ("f6d1 reader", await UserAsync("f6d1 reader", ReaderPrivileges)),
            ("the non-member", NonMember),
        ];

        // ---- managed layers

        /// <summary>The id of a component of the probe: the table <c>table …</c>, the column <c>column …</c> of <see cref="Base"/> or the choice.</summary>
        public Guid IdOf(string component) => component switch
        {
            "choice" => kit.Store.GetChoiceSet(Choice)!.MetadataId!.Value,
            _ when component.StartsWith("table ", StringComparison.Ordinal) => kit.Store.GetTable(component["table ".Length..])!.MetadataId!.Value,
            _ => kit.Store.GetTable(Base)!.Attributes!.First(a => a.LogicalName == component["column ".Length..]).MetadataId!.Value,
        };

        /// <summary>
        /// A Managed layer of the probe's own (no import) on <paramref name="component"/>, owned by <see cref="LayerOwnerId"/>, whose
        /// element sets each of <paramref name="falseFlags"/> to 0 (none: a layer that allows everything).
        /// </summary>
        public async Task LayAsync(string component, params string[] falseFlags)
        {
            var (type, element) = component switch
            {
                "choice" => (ComponentType.OptionSet, "optionset"),
                _ when component.StartsWith("table ", StringComparison.Ordinal) => (ComponentType.Entity, "entity"),
                _ => (ComponentType.Attribute, "attribute"),
            };
            var payload = JsonSerializer.Serialize(new
            {
                xml = $"<ImportExportXml><{element}>{string.Concat(falseFlags.Select(f => $"<{f}>0</{f}>"))}</{element}></ImportExportXml>",
                files = new Dictionary<string, string>(),
            });
            var id = IdOf(component);
            await TestEntities.InSessionAsync(kit.ConnectionString, s => kit.Services.GetRequiredService<ComponentLayerStore>().UpsertAsync(s,
                new ComponentLayer(type, id, LayerOwnerId, ComponentLayerStore.Order(9, 0), LayerKind.Managed, payload), default));
        }

        /// <summary>Removes the managed layers of the probe and every Active marker of the probe's components.</summary>
        public async Task UnlayAsync()
        {
            var ids = (await KeysAsync()).Keys.ToList();
            await kit.ExecAsync($"DELETE FROM meta.component_layer WHERE solution_id = '{LayerOwnerId:D}'"
                                + (ids.Count == 0 ? "" : $" OR (solution_id = '{Xrmd.Metadata.SystemSeed.ActiveSolutionId:D}' AND object_id IN ({InList(ids)}))"));
        }

        // ---- the view, form and chart of Made, the step

        /// <summary>A view, a form and a chart of <see cref="Made"/> (fixed ids, named), made through the service.</summary>
        public async Task ViewsAsync()
        {
            var admin = kit.Admin;
            await admin.CreateAsync(new Entity("savedquery", Fixed(9990))
            {
                ["name"] = "F6d1 view", ["returnedtypecode"] = Made, ["querytype"] = 0, ["isdefault"] = false,
                ["fetchxml"] = $"<fetch><entity name=\"{Made}\"><attribute name=\"new_name\" /></entity></fetch>",
                ["layoutxml"] = $"<grid name=\"resultset\" object=\"1\" jump=\"new_name\" select=\"1\" icon=\"1\" preview=\"1\"><row name=\"result\" id=\"{Made}id\"><cell name=\"new_name\" width=\"300\" /></row></grid>",
            });
            await admin.CreateAsync(new Entity("systemform", Fixed(9991))
            {
                ["name"] = "F6d1 form", ["objecttypecode"] = Made, ["type"] = new OptionSetValue(2), ["formxml"] = "<form><tabs /></form>",
            });
            await admin.CreateAsync(new Entity("savedqueryvisualization", Fixed(9992))
            {
                ["name"] = "F6d1 chart", ["primaryentitytypecode"] = Made,
                ["datadescription"] = $"<datadefinition><fetchcollection><fetch mapping=\"logical\" aggregate=\"true\"><entity name=\"{Made}\"><attribute name=\"new_name\" alias=\"c\" aggregate=\"count\" /><attribute name=\"new_name\" alias=\"g\" groupby=\"true\" /></entity></fetch></fetchcollection><categorycollection><category><measurecollection><measure alias=\"c\" /></measurecollection></category></categorycollection></datadefinition>",
                ["presentationdescription"] = "<Chart><Series><Series ChartType=\"Column\" /></Series></Chart>",
            });
        }

        /// <summary>A step on Create of <see cref="Made"/> (fixed id), written in SQL as <c>MetadataMessageTests</c> writes one.</summary>
        public Task StepAsync() => TestSql.ExecAsync(kit.ConnectionString, """
            INSERT INTO data.sdkmessageprocessingstep (sdkmessageprocessingstepid, name, sdkmessageid, sdkmessagefilterid, stage, mode, rank, statecode, statuscode)
            VALUES (@id, @name, @message, @filter, 20, 0, 1, 0, 1)
            """, ("@id", Fixed(9999)), ("@name", "f6d1 step"), ("@message", SdkMessageCatalog.MessageId("Create")),
            ("@filter", SdkMessageCatalog.FilterId("Create", Made)));

        // ---- what a case leaves behind

        /// <summary>The <c>meta.*</c> rows of the probe's components by id: key (<c>meta.entity new_f6d1made</c>, …) and stored definition.</summary>
        private async Task<Dictionary<Guid, (string Key, string Definition)>> KeysAsync()
        {
            var keys = new Dictionary<Guid, (string, string)>();
            const string Like = "'new_f6d1%'";
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, logical_name, definition FROM meta.entity WHERE logical_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.entity " + r[1], (string)r[2]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT metadata_id, entity_logical_name, logical_name, definition FROM meta.attribute WHERE entity_logical_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ($"meta.attribute {r[1]}.{r[2]}", (string)r[3]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, schema_name, definition FROM meta.relationship WHERE schema_name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.relationship " + r[1], (string)r[2]!);
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT metadata_id, name, definition FROM meta.optionset WHERE name LIKE {Like}"))
                keys[(Guid)r[0]!] = ("meta.optionset " + r[1], (string)r[2]!);
            return keys;
        }

        /// <summary>
        /// What the probe's components leave: each <c>meta.*</c> row (by key; with <paramref name="definitions"/>, its definition as stored
        /// when new or changed since the last dump, else <c>unchanged</c>; a row gone since the last dump is <c>removed</c>), the
        /// <c>solutioncomponent</c> rows of the probe's components and of <see cref="Solution"/>, the layers of the probe's components and
        /// of the managed layer owner, and the views, forms and charts of <see cref="Made"/>.
        /// </summary>
        public async Task<string> RowsAsync(bool definitions)
        {
            var keys = await KeysAsync();
            var views = new Dictionary<Guid, string>();
            foreach (var (table, idColumn, entityColumn) in new[]
                     {
                         ("savedquery", "savedqueryid", "returnedtypecode"), ("systemform", "systemformid", "objecttypecode"),
                         ("savedqueryvisualization", "savedqueryvisualizationid", "primaryentitytypecode"),
                     })
                foreach (var r in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {idColumn}, name FROM data.{table} WHERE {entityColumn} = '{Made}'"))
                    views[(Guid)r[0]!] = $"{table} {CoreDump.Quote((string)r[1]!)}";
            string Of(object? id) => id is Guid g
                ? keys.TryGetValue(g, out var k) ? k.Key : views.TryGetValue(g, out var v) ? v : g.ToString("D")
                : "null";
            string SolutionOf(object? id) => id is Guid g
                ? g == SolutionId ? Solution : g == Xrmd.Metadata.SystemSeed.DefaultSolutionId ? "Default" : g == Xrmd.Metadata.SystemSeed.ActiveSolutionId
                    ? "Active" : g == LayerOwnerId ? "managed layer owner" : g.ToString("D")
                : "null";
            var text = new StringBuilder("  rows:\n");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, definition) in keys.Values.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                seen.Add(key);
                text.Append("    ").Append(key);
                if (definitions)
                {
                    if (_written.TryGetValue(key, out var last) && last == definition) text.Append(": unchanged");
                    else text.Append(": ").Append(definition);
                    _written[key] = definition;
                }
                text.Append('\n');
            }
            if (definitions)
                foreach (var gone in _written.Keys.Where(k => !seen.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList())
                {
                    text.Append("    ").Append(gone).Append(": removed\n");
                    _written.Remove(gone);
                }
            var ids = keys.Keys.Concat(views.Keys).ToList();
            var lines = new List<string>();
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT solutionid, objectid, componenttype, rootcomponentbehavior FROM data.solutioncomponent WHERE solutionid = '{SolutionId:D}'"
                         + (ids.Count == 0 ? "" : $" OR objectid IN ({InList(ids)})")))
                lines.Add($"    solutioncomponent {Of(r[1])}: {SolutionOf(r[0])}, componenttype {Cell(r[2])}, rootcomponentbehavior {Cell(r[3])}");
            foreach (var r in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT object_id, solution_id, component_type, payload FROM meta.component_layer WHERE solution_id = '{LayerOwnerId:D}'"
                         + (ids.Count == 0 ? "" : $" OR object_id IN ({InList(ids)})")))
                lines.Add($"    layer {Of(r[0])}: {SolutionOf(r[1])}, component_type {Cell(r[2])}, {(r[3] is null or DBNull ? "no payload" : "a payload")}");
            lines.Sort(StringComparer.Ordinal);
            foreach (var line in lines) text.Append(line).Append('\n');
            foreach (var view in views.Values.Order(StringComparer.Ordinal)) text.Append("    ").Append(view).Append('\n');
            return text.ToString();
        }
    }

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static string Cell(object? value) => value switch
    {
        null or DBNull => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== shared pieces =============================================================================================================

    /// <summary>The golden text: the normalisation of <see cref="WebApiFileProbeTests.Normalize"/> (the base URL, dates, etags, versions, ids by role).</summary>
    private string Normalize(CoreScenarioKit kit, string text) => ObjectTypeCodes(new WebApiFileProbeTests(fx, output).Normalize(kit, text));

    /// <summary>The object type codes the organization gives custom tables (10000 and above), numbered <c>{otcN}</c> in first-seen order.</summary>
    private static string ObjectTypeCodes(string text)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return System.Text.RegularExpressions.Regex.Replace(text, "(\"ObjectTypeCode\"\\s*:\\s*)(\\d{5,})", m =>
        {
            if (!seen.TryGetValue(m.Groups[2].Value, out var n)) seen[m.Groups[2].Value] = n = seen.Count + 1;
            return m.Groups[1].Value + "{otc" + n.ToString(CultureInfo.InvariantCulture) + "}";
        });
    }

    private void Timed(Stopwatch clock, string test) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{test}: {clock.Elapsed.TotalSeconds:F1} s ({(TestProvider.IsPostgres ? "PostgreSQL" : "SQL Server")})"));

    /// <summary>
    /// The outcome of an SDK call on one line: the response's type, its <c>ResponseName</c> and its results in the order the response holds
    /// them (S.2f6d1, Decision 3), an array item by item; or the fault.
    /// </summary>
    private static async Task<string> SdkOutcomeAsync(Func<Task<OrganizationResponse>> call)
    {
        try
        {
            var response = await call();
            return "OK " + response.GetType().Name + " " + (response.ResponseName is null ? "(null)" : CoreDump.Quote(response.ResponseName))
                + string.Concat(response.Results.Select(r => " " + r.Key + "=" + OutcomeValue(r.Value)));
        }
        catch (Exception ex)
        {
            return WebApiRecordProbeTests.FaultText(WebApiRecordProbeTests.Unwrap(ex));
        }
    }

    private static string OutcomeValue(object? value) => value switch
    {
        null => "null",
        string s => "String:" + CoreDump.Quote(s),
        Guid g => "Guid:" + g.ToString("D"),
        bool b => b ? "Boolean:true" : "Boolean:false",
        Guid[] ids => "Guid[]:[" + string.Join(",", ids.Select(g => g.ToString("D"))) + "]",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>A parameter value as JSON text: an SDK or model definition as its serializer writes it, a collection item by item.</summary>
    internal static string ValueText(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        EntityMetadata e => MetadataSerializer.Serialize(e),
        AttributeMetadata a => MetadataSerializer.SerializeAttribute(a),
        OptionSetMetadataBase o => MetadataSerializer.SerializeOptionSet(o),
        RelationshipMetadataBase r => MetadataSerializer.SerializeRelationship(r),
        Label l => JsonSerializer.Serialize(l, MetadataSerializer.Options),
        M.TableDefinition t => M.MetadataJson.Serialize(t),
        M.ColumnDefinition c => M.MetadataJson.SerializeColumn(c),
        M.ChoiceSetBase c => M.MetadataJson.SerializeChoiceSet(c),
        M.RelationshipDefinition r => M.MetadataJson.SerializeRelationship(r),
        System.Collections.IEnumerable items => value.GetType().Name + "[" + string.Join(", ", items.Cast<object?>().Select(ValueText)) + "]",
        bool b => b ? "true" : "false",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>The parameters of an SDK request as text, sorted by name.</summary>
    internal static string RequestText(OrganizationRequest request) =>
        string.Join("; ", request.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + ValueText(p.Value)));

    /// <summary>
    /// One SDK case: the outcome, then (with <paramref name="input"/>) the request's parameters as JSON before the call and, after it,
    /// <c>unchanged</c> or what they became.
    /// </summary>
    private static async Task<string> SdkCaseAsync(string label, OrganizationRequest request, Func<OrganizationRequest, Task<OrganizationResponse>> call, bool input)
    {
        var before = input ? RequestText(request) : null;
        var outcome = await SdkOutcomeAsync(() => call(request));
        var text = new StringBuilder("--- ").Append(label).Append('\n').Append("  ").Append(outcome).Append('\n');
        if (before is not null)
        {
            text.Append("  input: ").Append(before).Append('\n');
            var after = RequestText(request);
            text.Append("  input after: ").Append(after == before ? "unchanged" : after).Append('\n');
        }
        return text.ToString();
    }

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    /// <summary>The body of <c>POST EntityDefinitions</c>: the table with its primary name column in <c>Attributes</c> (<c>IsPrimaryName</c> true).</summary>
    private static string EntityBody(EntityMetadata entity, AttributeMetadata primary)
    {
        var body = J(MetadataSerializer.Serialize(entity));
        var column = J(MetadataSerializer.SerializeAttribute(primary));
        column["IsPrimaryName"] = true;
        body["Attributes"] = new JsonArray(column);
        return body.ToJsonString();
    }

    private static string OneToManyBody(OneToManyRelationshipMetadata relationship, AttributeMetadata lookup)
    {
        var body = J(MetadataSerializer.SerializeRelationship(relationship));
        body["Lookup"] = J(MetadataSerializer.SerializeAttribute(lookup));
        return body.ToJsonString();
    }

    private static string CustomerBody(AttributeMetadata lookup, params OneToManyRelationshipMetadata[] relationships) => new JsonObject
    {
        ["Lookup"] = J(MetadataSerializer.SerializeAttribute(lookup)),
        ["OneToManyRelationships"] = new JsonArray([.. relationships.Select(r => (JsonNode)J(MetadataSerializer.SerializeRelationship(r)))]),
    }.ToJsonString();

    private static string EntityPath(string table) => $"{Api}EntityDefinitions(LogicalName='{table}')";

    private static string ColumnPath(string table, string column) => $"{EntityPath(table)}/Attributes(LogicalName='{column}')";

    /// <summary>What the Web API reads back at <paramref name="path"/> (as the administrator), as text; the body of the answer.</summary>
    private async Task<string> GetAsync(HttpClient client, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// The Web API cases of one caller, one per route and outcome a reader of the routes looks for; <paramref name="faults"/> adds the
    /// refusals. Each success is undone by the case after it, so the world ends as <see cref="World.StandardAsync"/> leaves it when every
    /// case succeeds.
    /// </summary>
    private async Task HttpCasesAsync(CoreScenarioKit kit, WebApiComputeProbeTests.Dump dump, HttpClient client, Guid objectId, string? who, bool faults, string? solution)
    {
        (string, string)[] headers = solution is null ? [] : [("MSCRM.SolutionUniqueName", solution)];
        Task Case(string label, HttpMethod method, string path, string? body, params (string, string)[] more) =>
            dump.CaseAsync(label, method, path, body, body is null ? null : Json, objectId, who, [.. headers, .. more]);
        var other = OtherEntity();

        await Case("POST EntityDefinitions", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(MadeEntity(), Primary()));
        if (faults)
        {
            await Case("POST EntityDefinitions, the table exists", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(MadeEntity(), Primary()));
            var invalid = MadeEntity();
            invalid.LogicalName = "new_f6d1 made";
            await Case("POST EntityDefinitions, the table exists, an invalid LogicalName", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(invalid, Primary()));
            var unprefixed = MadeEntity();
            unprefixed.LogicalName = "f6d1made";
            unprefixed.SchemaName = "F6d1Made";
            await Case("POST EntityDefinitions, a LogicalName without a publisher prefix", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(unprefixed, Primary()));
            await Case("POST EntityDefinitions, no primary name column", HttpMethod.Post, Api + "EntityDefinitions", MetadataSerializer.Serialize(MadeEntity()));
            var team = MadeEntity();
            team.OwnershipType = OwnershipTypes.TeamOwned;
            await Case("POST EntityDefinitions, OwnershipType TeamOwned", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(team, Primary()));
            await Case("POST EntityDefinitions, an empty object", HttpMethod.Post, Api + "EntityDefinitions", "{}");
            await Case("POST EntityDefinitions, a body that is not JSON", HttpMethod.Post, Api + "EntityDefinitions", "f6d1");
            await Case("POST EntityDefinitions, no body", HttpMethod.Post, Api + "EntityDefinitions", null);
        }
        await Case("POST EntityDefinitions(…)/Attributes", HttpMethod.Post, EntityPath(Base) + "/Attributes", MetadataSerializer.SerializeAttribute(MemoColumn()));
        if (faults)
        {
            await Case("POST EntityDefinitions(…)/Attributes, the column exists", HttpMethod.Post, EntityPath(Base) + "/Attributes", MetadataSerializer.SerializeAttribute(MemoColumn()));
            await Case("POST EntityDefinitions(…)/Attributes, an unknown table", HttpMethod.Post, EntityPath(NoSuch) + "/Attributes", MetadataSerializer.SerializeAttribute(MemoColumn()));
            await Case("POST EntityDefinitions(…)/Attributes, a Customer lookup", HttpMethod.Post, EntityPath(Base) + "/Attributes", MetadataSerializer.SerializeAttribute(CustomerTyped()));
            await Case("POST EntityDefinitions(…)/Attributes, an EntityMetadata", HttpMethod.Post, EntityPath(Base) + "/Attributes", MetadataSerializer.Serialize(MadeEntity()));
        }
        await Case("POST RelationshipDefinitions, a one-to-many", HttpMethod.Post, Api + "RelationshipDefinitions", OneToManyBody(OneToManyRelationship(), Lookup()));
        if (faults)
        {
            await Case("POST RelationshipDefinitions, a one-to-many, the relationship exists", HttpMethod.Post, Api + "RelationshipDefinitions",
                OneToManyBody(OneToManyRelationship(), Lookup()));
            await Case("POST RelationshipDefinitions, a one-to-many without its Lookup", HttpMethod.Post, Api + "RelationshipDefinitions",
                MetadataSerializer.SerializeRelationship(OneToManyRelationship()));
            var untyped = J(OneToManyBody(OneToManyRelationship(), Lookup()));
            untyped.Remove("@odata.type");
            await Case("POST RelationshipDefinitions, no @odata.type", HttpMethod.Post, Api + "RelationshipDefinitions", untyped.ToJsonString());
        }
        await Case("POST RelationshipDefinitions, a many-to-many", HttpMethod.Post, Api + "RelationshipDefinitions", MetadataSerializer.SerializeRelationship(ManyToManyRelationship()));
        if (faults)
        {
            var unknown = ManyToManyRelationship();
            unknown.SchemaName = "new_f6d1base_nosuch";
            unknown.IntersectEntityName = "new_f6d1base_nosuch";
            unknown.Entity2LogicalName = NoSuch;
            await Case("POST RelationshipDefinitions, a many-to-many with an unknown table", HttpMethod.Post, Api + "RelationshipDefinitions",
                MetadataSerializer.SerializeRelationship(unknown));
        }
        await Case("POST CreateCustomerRelationships", HttpMethod.Post, Api + "CreateCustomerRelationships",
            CustomerBody(CustomerLookup(), CustomerRelationship("account"), CustomerRelationship("contact")));
        if (faults)
        {
            await Case("POST CreateCustomerRelationships, the column exists", HttpMethod.Post, Api + "CreateCustomerRelationships",
                CustomerBody(CustomerLookup(), CustomerRelationship("account"), CustomerRelationship("contact")));
            await Case("POST CreateCustomerRelationships, one relationship", HttpMethod.Post, Api + "CreateCustomerRelationships",
                CustomerBody(CustomerLookup(), CustomerRelationship("account")));
            await Case("POST CreateCustomerRelationships, Lookup missing", HttpMethod.Post, Api + "CreateCustomerRelationships",
                new JsonObject { ["OneToManyRelationships"] = new JsonArray() }.ToJsonString());
        }
        await Case("POST GlobalOptionSetDefinitions", HttpMethod.Post, Api + "GlobalOptionSetDefinitions", MetadataSerializer.SerializeOptionSet(ChoiceSet()));
        if (faults)
        {
            await Case("POST GlobalOptionSetDefinitions, the choice exists", HttpMethod.Post, Api + "GlobalOptionSetDefinitions", MetadataSerializer.SerializeOptionSet(ChoiceSet()));
            await Case("PUT GlobalOptionSetDefinitions(Name=…)", HttpMethod.Put, $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')",
                MetadataSerializer.SerializeOptionSet(new OptionSetMetadata { Name = Choice, DisplayName = Lbl("F6d1 choice") }));
        }

        var entity = await GetAsync(client, EntityPath(Base));
        await Case("PUT EntityDefinitions(…), the definition read back", HttpMethod.Put, EntityPath(Base), entity);
        await Case("PUT EntityDefinitions(…), DisplayName", HttpMethod.Put, EntityPath(Base),
            MetadataSerializer.Serialize(new EntityMetadata { LogicalName = Base, DisplayName = TableLabel(kit) }));
        if (faults)
        {
            await Case("PUT EntityDefinitions(…), a property the store does not apply (IsQuickCreateEnabled)", HttpMethod.Put, EntityPath(Base),
                MetadataSerializer.Serialize(new EntityMetadata { LogicalName = Base, IsQuickCreateEnabled = true }));
            await Case("PUT EntityDefinitions(…), TableType in another casing (STANDARD)", HttpMethod.Put, EntityPath(Base),
                MetadataSerializer.Serialize(new EntityMetadata { LogicalName = Base, TableType = "STANDARD" }));
            await Case("PUT EntityDefinitions(…), the body names another table", HttpMethod.Put, EntityPath(Base), MetadataSerializer.Serialize(other));
            await Case("PUT EntityDefinitions(…), an unknown table", HttpMethod.Put, EntityPath(NoSuch),
                MetadataSerializer.Serialize(new EntityMetadata { DisplayName = Lbl("F6d1 base") }));
        }
        var column = await GetAsync(client, ColumnPath(Base, Text));
        await Case("PUT EntityDefinitions(…)/Attributes(…), the definition read back", HttpMethod.Put, ColumnPath(Base, Text), column);
        await Case("PUT EntityDefinitions(…)/Attributes(…), DisplayName", HttpMethod.Put, ColumnPath(Base, Text),
            MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(kit, Text, "Text") }));
        if (faults)
        {
            await Case("PUT EntityDefinitions(…)/Attributes(…), MaxLength grown by 100", HttpMethod.Put, ColumnPath(Base, Text),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Text, MaxLength = Grown(kit, Text, 100) }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), a property the store does not apply (IsValidForAdvancedFind)", HttpMethod.Put, ColumnPath(Base, Text),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Text, IsValidForAdvancedFind = new BooleanManagedProperty(false) }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), the body names another column", HttpMethod.Put, ColumnPath(Base, Text),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Secret }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), new_name MaxLength grown by 50", HttpMethod.Put, ColumnPath(Base, "new_name"),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = "new_name", MaxLength = Grown(kit, "new_name", 50) }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), new_name a label", HttpMethod.Put, ColumnPath(Base, "new_name"),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = "new_name", DisplayName = ColumnLabel(kit, "new_name", "Name") }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), " + Secret + " IsSecured false", HttpMethod.Put, ColumnPath(Base, Secret),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = false }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), " + Secret + " IsSecured true", HttpMethod.Put, ColumnPath(Base, Secret),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = true }));
            await Case("PUT EntityDefinitions(…)/Attributes(…), an unknown column", HttpMethod.Put, ColumnPath(Base, NoSuch),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { DisplayName = Lbl("Text") }));
        }

        await Case("DELETE RelationshipDefinitions(…), the many-to-many", HttpMethod.Delete, $"{Api}RelationshipDefinitions(SchemaName='{ManyToMany}')", null);
        await Case("DELETE EntityDefinitions(…)/Attributes(…), the Customer column", HttpMethod.Delete, ColumnPath(Base, CustomerId), null);
        await Case("DELETE RelationshipDefinitions(…), the one-to-many", HttpMethod.Delete, $"{Api}RelationshipDefinitions(SchemaName='{OneToMany}')", null);
        await Case("DELETE EntityDefinitions(…)/Attributes(…)", HttpMethod.Delete, ColumnPath(Base, Memo), null);
        await Case("DELETE GlobalOptionSetDefinitions(…)", HttpMethod.Delete, $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')", null);
        await Case("DELETE EntityDefinitions(…)", HttpMethod.Delete, EntityPath(Made), null);
        if (faults)
        {
            await Case("DELETE EntityDefinitions(…), an unknown table", HttpMethod.Delete, EntityPath(NoSuch), null);
            await Case("DELETE EntityDefinitions(…), a system table (account)", HttpMethod.Delete, EntityPath("account"), null);
            await Case("DELETE EntityDefinitions(…)/Attributes(…), a system column (createdon)", HttpMethod.Delete, ColumnPath(Base, "createdon"), null);
            await Case("DELETE EntityDefinitions(…)/Attributes(…), an unknown column", HttpMethod.Delete, ColumnPath(Base, NoSuch), null);
            await Case("DELETE RelationshipDefinitions(…), an unknown relationship", HttpMethod.Delete, $"{Api}RelationshipDefinitions(SchemaName='{NoSuch}')", null);
            await Case("DELETE GlobalOptionSetDefinitions(…), an unknown choice", HttpMethod.Delete, $"{Api}GlobalOptionSetDefinitions(Name='{NoSuch}')", null);
            await Case("POST entitydefinitions, the path in another casing", HttpMethod.Post, Api + "entitydefinitions", EntityBody(MadeEntity(), Primary()));
            await Case("DELETE entitydefinitions(…), the path in another casing", HttpMethod.Delete, $"{Api}entitydefinitions(LogicalName='{Made}')", null);
        }
    }

    // ==== Answers_are_todays ========================================================================================================

    /// <summary>
    /// <c>answers.txt</c>. Section <c>http</c>: one success of each route as the administrator and as <c>f6d1 customizer</c> (with
    /// <c>MSCRM.SolutionUniqueName</c>), then the components left. Section <c>organization service</c>: the thirteen messages through
    /// the SDK member (typed requests, plain requests, names in other casings), each answer with the request's parameters before and
    /// after the call. Section <c>metadata operations</c>: the same through <see cref="MetadataOperations"/>' SDK member with no session,
    /// in a caller's session rolled back and committed, as <see cref="Caller.Internal"/>, and on components under a managed layer of the
    /// probe's own as the administrator, as <see cref="Caller.Internal"/> and inside <see cref="LayerOperationScope"/>.
    /// </summary>
    [Fact]
    public async Task Answers_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 0, 499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ArrangeAsync();
        var callers = await world.CallersAsync(fx);

        dump.Section("http");
        foreach (var (who, objectId) in callers.Take(2))
        {
            dump.Text.Append("=== as ").Append(who).Append(" ===\n");
            var admin = objectId == fx.AdminObjectId;
            await HttpCasesAsync(kit, dump, client, objectId, admin ? null : who, faults: false, admin ? null : Solution);
            dump.Text.Append(await world.RowsAsync(definitions: false));
        }

        dump.Section("organization service");
        async Task RunSdk(string label, OrganizationRequest request, Func<OrganizationRequest, Task<OrganizationResponse>> call, bool input = true) =>
            dump.Text.Append(await SdkCaseAsync(label, request, call, input));
        var service = kit.Admin;
        dump.Text.Append("=== the typed requests ===\n");
        foreach (var (label, request) in Lifecycle(kit)) await RunSdk(label, request, r => service.ExecuteAsync(r));
        dump.Text.Append(await world.RowsAsync(definitions: false));
        dump.Text.Append("=== plain requests ===\n");
        foreach (var (label, request) in Lifecycle(kit))
        {
            var plain = new OrganizationRequest(request.RequestName);
            foreach (var p in request.Parameters) plain[p.Key] = p.Value;
            await RunSdk(label + ", a plain request", plain, r => service.ExecuteAsync(r));
        }
        dump.Text.Append("=== the names in other casings ===\n");
        var casing = 0;
        foreach (var (label, request) in Lifecycle(kit))
        {
            var name = (casing++ % 3) switch { 0 => request.RequestName.ToLowerInvariant(), 1 => request.RequestName.ToUpperInvariant(), _ => char.ToLowerInvariant(request.RequestName[0]) + request.RequestName[1..] };
            var renamed = new OrganizationRequest(name);
            foreach (var p in request.Parameters) renamed[p.Key] = p.Value;
            await RunSdk(label + ", " + name, renamed, r => service.ExecuteAsync(r), input: false);
        }
        dump.Text.Append("=== as f6d1 customizer ===\n");
        var customizer = TestServices.NewOrganizationService(kit.Services, callers[1].ObjectId);
        foreach (var (label, request) in Lifecycle(kit, Solution)) await RunSdk(label, request, r => customizer.ExecuteAsync(r), input: false);
        dump.Text.Append(await world.RowsAsync(definitions: false));

        dump.Section("metadata operations");
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        dump.Text.Append("=== no session ===\n");
        foreach (var (label, request) in Lifecycle(kit)) await RunSdk(label, request, r => metadata.ExecuteAsync(r, adminCaller, null, default));
        dump.Text.Append(await world.RowsAsync(definitions: false));
        foreach (var (state, commit) in new[] { ("rolled back", false), ("committed", true) })
        {
            dump.Text.Append("=== a caller's session ").Append(state).Append(" ===\n");
            await kit.Admin.ExecuteAsync(new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Image });
            await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
            {
                await using var tx = await conn.BeginTransactionAsync();
                var session = new DataSession(conn, tx);
                Task<OrganizationResponse> InSession(OrganizationRequest r) => metadata.ExecuteAsync(r, adminCaller, session, default);
                foreach (var (label, request) in Lifecycle(kit).Take(9)) await RunSdk(label, request, InSession, input: false);
                await RunSdk("UpdateEntity of the table created in the session", new UpdateEntityRequest
                    { Entity = new EntityMetadata { LogicalName = Made, DisplayName = Lbl("F6d1 made") } }, InSession, input: false);
                await RunSdk("UpdateAttribute of the column created in the session", new UpdateAttributeRequest
                    { EntityName = Base, Attribute = new MemoAttributeMetadata { LogicalName = Memo, DisplayName = Lbl("Memo") } }, InSession, input: false);
                await RunSdk("CreateAttribute of the image column", new CreateAttributeRequest { EntityName = Base, Attribute = ImageColumn() }, InSession, input: false);
                await RunSdk("UpdateAttribute of the image column created in the session, IsPrimaryImage true", new UpdateAttributeRequest
                    { EntityName = Base, Attribute = new ImageAttributeMetadata { LogicalName = Image, IsPrimaryImage = true } }, InSession, input: false);
                await RunSdk("UpdateAttribute of the image column created in the session, DisplayName", new UpdateAttributeRequest
                    { EntityName = Base, Attribute = new ImageAttributeMetadata { LogicalName = Image, DisplayName = Lbl("Picture") } }, InSession, input: false);
                foreach (var (label, request) in Lifecycle(kit).Skip(9)) await RunSdk(label + ", in the session", request, InSession, input: false);
                if (commit)
                {
                    await tx.CommitAsync();
                    session.Committed();
                }
                else
                {
                    await tx.RollbackAsync();
                    session.RolledBack();
                }
            }
            dump.Line("the session " + state);
            dump.Text.Append(await world.RowsAsync(definitions: false));
            await world.ResetAsync();
        }
        dump.Text.Append("=== Caller.Internal ===\n");
        foreach (var (label, request) in Lifecycle(kit, Solution)) await RunSdk(label, request, r => metadata.ExecuteAsync(r, Caller.Internal, null, default), input: false);
        dump.Text.Append(await world.RowsAsync(definitions: false));

        dump.Text.Append("=== a managed layer of the probe's own ===\n");
        await kit.Admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = ChoiceSet() });
        (string Label, OrganizationRequest Request)[] Managed() =>
        [
            ("UpdateEntity, DisplayName", new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, DisplayName = Lbl("F6d1 base, managed") } }),
            ("UpdateAttribute, DisplayName", new UpdateAttributeRequest { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, DisplayName = Lbl("Text, managed") } }),
            ("UpdateAttribute, RequiredLevel ApplicationRequired", new UpdateAttributeRequest
                { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired) } }),
            ("UpdateOptionSet, DisplayName", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Lbl("F6d1 choice, managed") } }),
            ("CreateAttribute on the table", new CreateAttributeRequest { EntityName = Base, Attribute = MemoColumn() }),
            ("DeleteAttribute of the new column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo }),
            ("DeleteAttribute of the layered column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Text }),
            ("DeleteOptionSet", new DeleteOptionSetRequest { Name = Choice }),
        ];
        foreach (var flags in new string[][] { [], ["IsCustomizable"] })
            foreach (var (how, call) in new (string, Func<OrganizationRequest, Task<OrganizationResponse>>)[]
                     {
                         ("the administrator", r => metadata.ExecuteAsync(r, adminCaller, null, default)),
                         ("Caller.Internal", r => metadata.ExecuteAsync(r, Caller.Internal, null, default)),
                         ("the administrator inside LayerOperationScope", async r =>
                         {
                             using (LayerOperationScope.Enter()) return await metadata.ExecuteAsync(r, adminCaller, null, default);
                         }),
                     })
            {
                if (kit.Store.GetChoiceSet(Choice) is null) await kit.Admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = ChoiceSet() });
                foreach (var component in new[] { "table " + Base, "column " + Text, "choice" }) await world.LayAsync(component, flags);
                dump.Line($"--- layers on the table, the text column and the choice ({(flags.Length == 0 ? "no flag false" : string.Join(", ", flags) + " 0")}), as {how}");
                dump.Text.Append(await world.RowsAsync(definitions: false));
                foreach (var (label, request) in Managed()) await RunSdk(label + ", " + how, request, call, input: false);
                dump.Text.Append(await world.RowsAsync(definitions: false));
                await world.ResetAsync();
            }
        await world.ResetAsync();
        dump.Section("after the cases");
        dump.Text.Append(await world.RowsAsync(definitions: false));
        CoreDump.AssertGolden("answers.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Answers_are_todays));
    }

    // ==== Rows_are_todays ===========================================================================================================

    /// <summary>
    /// <c>rows.txt</c>: what each success leaves, the stored definitions included. Over the Web API as the administrator (without and with
    /// <c>MSCRM.SolutionUniqueName</c>, and with an unknown solution); through the SDK member with <c>SolutionUniqueName</c>; DeleteEntity of a
    /// table with a view, a form and a chart, refused while a step is registered on it; DeleteEntity of the other side of the one-to-many;
    /// updates of components under a managed layer as the administrator and as <see cref="Caller.Internal"/> (the Active markers).
    /// </summary>
    [Fact]
    public async Task Rows_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 500, 999);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ArrangeAsync();
        async Task RowsAsync() => dump.Text.Append(await world.RowsAsync(definitions: true));
        dump.Section("before the cases");
        await RowsAsync();

        dump.Section("http");
        foreach (var solution in new[] { null, Solution, "f6d1nosuch" })
        {
            (string, string)[] headers = solution is null ? [] : [("MSCRM.SolutionUniqueName", solution)];
            var suffix = solution is null ? "" : ", MSCRM.SolutionUniqueName " + solution;
            await dump.CaseAsync("POST EntityDefinitions" + suffix, HttpMethod.Post, Api + "EntityDefinitions", EntityBody(MadeEntity(), Primary()), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("POST EntityDefinitions(…)/Attributes" + suffix, HttpMethod.Post, EntityPath(Base) + "/Attributes",
                MetadataSerializer.SerializeAttribute(MemoColumn()), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("POST RelationshipDefinitions, a one-to-many" + suffix, HttpMethod.Post, Api + "RelationshipDefinitions",
                OneToManyBody(OneToManyRelationship(), Lookup()), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("POST RelationshipDefinitions, a many-to-many" + suffix, HttpMethod.Post, Api + "RelationshipDefinitions",
                MetadataSerializer.SerializeRelationship(ManyToManyRelationship()), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("POST CreateCustomerRelationships" + suffix, HttpMethod.Post, Api + "CreateCustomerRelationships",
                CustomerBody(CustomerLookup(), CustomerRelationship("account"), CustomerRelationship("contact")), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("POST GlobalOptionSetDefinitions" + suffix, HttpMethod.Post, Api + "GlobalOptionSetDefinitions",
                MetadataSerializer.SerializeOptionSet(ChoiceSet()), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("PUT EntityDefinitions(…)" + suffix, HttpMethod.Put, EntityPath(Base),
                MetadataSerializer.Serialize(new EntityMetadata { LogicalName = Base, DisplayName = TableLabel(kit) }), Json, null, null, headers);
            await RowsAsync();
            await dump.CaseAsync("PUT EntityDefinitions(…)/Attributes(…)" + suffix, HttpMethod.Put, ColumnPath(Base, Text),
                MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(kit, Text, "Text") }), Json, null, null, headers);
            await RowsAsync();
            foreach (var (label, path) in new[]
                     {
                         ("DELETE RelationshipDefinitions(…), the many-to-many", $"{Api}RelationshipDefinitions(SchemaName='{ManyToMany}')"),
                         ("DELETE EntityDefinitions(…)/Attributes(…), the Customer column", ColumnPath(Base, CustomerId)),
                         ("DELETE RelationshipDefinitions(…), the one-to-many", $"{Api}RelationshipDefinitions(SchemaName='{OneToMany}')"),
                         ("DELETE EntityDefinitions(…)/Attributes(…)", ColumnPath(Base, Memo)),
                         ("DELETE GlobalOptionSetDefinitions(…)", $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')"),
                         ("DELETE EntityDefinitions(…)", EntityPath(Made)),
                     })
            {
                await dump.CaseAsync(label + suffix, HttpMethod.Delete, path, null, null, null, null, headers);
                await RowsAsync();
            }
            await world.ResetAsync();
        }

        dump.Section("organization service");
        foreach (var (label, request) in Lifecycle(kit, Solution))
        {
            dump.Line(label + ", SolutionUniqueName " + Solution + ": " + await SdkOutcomeAsync(() => kit.Admin.ExecuteAsync(request)));
            await RowsAsync();
        }

        dump.Section("a table with a view, a form and a chart");
        await kit.Admin.ExecuteAsync(new CreateEntityRequest { Entity = MadeEntity(), PrimaryAttribute = Primary(), SolutionUniqueName = Solution });
        foreach (var (id, role) in new[] { (Fixed(9990), "view"), (Fixed(9991), "form"), (Fixed(9992), "chart"), (Fixed(9999), "step") }) kit.Name(id, role);
        try
        {
            await world.ViewsAsync();
            dump.Line("the view, the form and the chart made");
        }
        catch (Exception ex)
        {
            dump.Line("the view, the form and the chart: " + FaultText(Unwrap(ex)));
        }
        await RowsAsync();
        await world.StepAsync();
        dump.Line("DeleteEntity, a step registered on the table: " + await SdkOutcomeAsync(() => kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Made })));
        await RowsAsync();
        await kit.ExecAsync($"DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = '{Fixed(9999):D}'");
        dump.Line("DeleteEntity: " + await SdkOutcomeAsync(() => kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Made })));
        await RowsAsync();

        dump.Section("a table on the other side of a one-to-many");
        await kit.Admin.ExecuteAsync(new CreateOneToManyRequest { OneToManyRelationship = OneToManyRelationship(), Lookup = Lookup() });
        await RowsAsync();
        dump.Line("DeleteEntity of " + Other + ": " + await SdkOutcomeAsync(() => kit.Admin.ExecuteAsync(new DeleteEntityRequest { LogicalName = Other })));
        await RowsAsync();
        await world.ResetAsync();
        dump.Line("the world put back");
        await RowsAsync();

        dump.Section("a managed layer of the probe's own");
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        await kit.Admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = ChoiceSet() });
        foreach (var (how, caller) in new[] { ("the administrator", adminCaller), ("Caller.Internal", Caller.Internal) })
        {
            foreach (var component in new[] { "table " + Base, "column " + Text, "choice" }) await world.LayAsync(component);
            dump.Line("--- layers on the table, the text column and the choice, as " + how);
            await RowsAsync();
            foreach (var (label, request) in new (string, OrganizationRequest)[]
                     {
                         ("UpdateEntity", new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, DisplayName = Lbl("F6d1 base, " + how) } }),
                         ("UpdateAttribute", new UpdateAttributeRequest { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, DisplayName = Lbl("Text, " + how) } }),
                         ("UpdateOptionSet", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Lbl("F6d1 choice, " + how) } }),
                         ("UpdateAttribute with SolutionUniqueName", new UpdateAttributeRequest
                             { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(kit, Text, "Text") }, SolutionUniqueName = Solution }),
                     })
            {
                dump.Line($"{label}, {how}: " + await SdkOutcomeAsync(() => metadata.ExecuteAsync(request, caller, null, default)));
                await RowsAsync();
            }
            await world.UnlayAsync();
        }
        await world.ResetAsync();
        dump.Section("after the cases");
        await RowsAsync();
        CoreDump.AssertGolden("rows.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Rows_are_todays));
    }

    // ==== Store_calls_are_todays ====================================================================================================

    /// <summary>
    /// <c>store-calls.txt</c>: the cases of <see cref="SdkCases"/> through <see cref="MetadataOperations"/>' SDK member built on a store that
    /// records its calls (<see cref="MetadataWriteRecorder"/>), as the administrator with no session: per case the outcome, then one block
    /// per call of a write member of <see cref="IMetadataStore"/> (the member, its arguments, the model objects handed).
    /// </summary>
    [Fact]
    public async Task Store_calls_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1000, 1499);
        await world.ArrangeAsync();
        var text = new StringBuilder();
        var calls = new List<string>();
        var metadata = RecordedOperations(kit, calls);
        var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        foreach (var (label, request) in SdkCases(world))
        {
            calls.Clear();
            text.Append("--- ").Append(label).Append('\n');
            text.Append("  ").Append(await SdkOutcomeAsync(() => metadata.ExecuteAsync(request, admin, null, default))).Append('\n');
            foreach (var call in calls) text.Append("  ").Append(call).Append('\n');
        }
        CoreDump.AssertGolden("store-calls.txt", Normalize(kit, text.ToString()), Golden);
        Timed(clock, nameof(Store_calls_are_todays));
    }

    /// <summary>The services <see cref="MetadataOperations"/> is built from, with the store wrapped by <see cref="MetadataWriteRecorder"/>.</summary>
    internal static MetadataOperations RecordedOperations(CoreScenarioKit kit, List<string> calls) => new(
        MetadataWriteRecorder.Wrap(kit.Store, calls), kit.Services.GetRequiredService<IDbConnectionFactory>(), kit.Services.GetRequiredService<SecurityGuard>(),
        kit.Services.GetRequiredService<SolutionComponentTracker>(), kit.Services.GetRequiredService<PublisherPrefixRule>());

    // ==== Faults_are_todays =========================================================================================================

    /// <summary>
    /// <c>faults.txt</c>. Section <c>http</c>: the routes' successes and refusals as each of the five callers. Section <c>batch</c>: each route
    /// in a <c>$batch</c> change set and as a batch request outside one. Section <c>organization service</c>: the cases of
    /// <see cref="SdkCases"/> through the SDK member as each caller (the world put back between callers), then the thirteen messages under
    /// the migration lock and in an open change set. Section <c>metadata operations</c>: the thirteen messages in a session without a
    /// transaction; the components under a managed layer of the probe's own (each flag false in turn) as the administrator and as
    /// <c>f6d1 customizer</c>, with a change the store does not apply beside each managed refusal.
    /// </summary>
    [Fact]
    public async Task Faults_are_todays()
    {
        var clock = Stopwatch.StartNew();
        await using var kit = await StartAsync(fx);
        var world = new World(kit, 1500, 3499);
        using var client = kit.CreateClient();
        var dump = new WebApiComputeProbeTests.Dump(fx, client);
        await world.ArrangeAsync();
        var callers = await world.CallersAsync(fx);

        dump.Section("http");
        foreach (var (who, objectId) in callers)
        {
            dump.Text.Append("=== as ").Append(who).Append(" ===\n");
            await HttpCasesAsync(kit, dump, client, objectId, objectId == fx.AdminObjectId ? null : who, faults: true, null);
            dump.Text.Append(await world.RowsAsync(definitions: false));
            await world.ResetAsync();
        }

        dump.Section("batch");
        const string Batch = "batch_f6d1", ChangeSet = "changeset_f6d1";
        static string Part(HttpMethod method, string url, string? json) =>
            "Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 1\r\n\r\n" + $"{method.Method} {url} HTTP/1.1\r\n"
            + (json is null ? "\r\n" : $"Content-Type: application/json\r\n\r\n{json}\r\n");
        static string InChangeSet(string part) =>
            $"--{Batch}\r\nContent-Type: multipart/mixed; boundary={ChangeSet}\r\n\r\n--{ChangeSet}\r\n" + part + $"--{ChangeSet}--\r\n--{Batch}--\r\n";
        static string Outside(string part) => $"--{Batch}\r\n" + part + $"--{Batch}--\r\n";
        var batchType = $"multipart/mixed; boundary=\"{Batch}\"";
        foreach (var (label, method, path, body) in new (string, HttpMethod, string, string?)[]
                 {
                     ("POST EntityDefinitions", HttpMethod.Post, Api + "EntityDefinitions", EntityBody(MadeEntity(), Primary())),
                     ("POST EntityDefinitions(…)/Attributes", HttpMethod.Post, EntityPath(Base) + "/Attributes", MetadataSerializer.SerializeAttribute(MemoColumn())),
                     ("POST RelationshipDefinitions, a one-to-many", HttpMethod.Post, Api + "RelationshipDefinitions", OneToManyBody(OneToManyRelationship(), Lookup())),
                     ("POST RelationshipDefinitions, a many-to-many", HttpMethod.Post, Api + "RelationshipDefinitions", MetadataSerializer.SerializeRelationship(ManyToManyRelationship())),
                     ("POST CreateCustomerRelationships", HttpMethod.Post, Api + "CreateCustomerRelationships",
                         CustomerBody(CustomerLookup(), CustomerRelationship("account"), CustomerRelationship("contact"))),
                     ("POST GlobalOptionSetDefinitions", HttpMethod.Post, Api + "GlobalOptionSetDefinitions", MetadataSerializer.SerializeOptionSet(ChoiceSet())),
                     ("PUT EntityDefinitions(…)", HttpMethod.Put, EntityPath(Base), MetadataSerializer.Serialize(new EntityMetadata { LogicalName = Base, DisplayName = TableLabel(kit) })),
                     ("PUT EntityDefinitions(…)/Attributes(…)", HttpMethod.Put, ColumnPath(Base, Text),
                         MetadataSerializer.SerializeAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = ColumnLabel(kit, Text, "Text") })),
                     ("DELETE RelationshipDefinitions(…), the many-to-many", HttpMethod.Delete, $"{Api}RelationshipDefinitions(SchemaName='{ManyToMany}')", null),
                     ("DELETE EntityDefinitions(…)/Attributes(…), the Customer column", HttpMethod.Delete, ColumnPath(Base, CustomerId), null),
                     ("DELETE RelationshipDefinitions(…), the one-to-many", HttpMethod.Delete, $"{Api}RelationshipDefinitions(SchemaName='{OneToMany}')", null),
                     ("DELETE EntityDefinitions(…)/Attributes(…)", HttpMethod.Delete, ColumnPath(Base, Memo), null),
                     ("DELETE GlobalOptionSetDefinitions(…)", HttpMethod.Delete, $"{Api}GlobalOptionSetDefinitions(Name='{Choice}')", null),
                     ("DELETE EntityDefinitions(…)", HttpMethod.Delete, EntityPath(Made), null),
                 })
        {
            await dump.CaseAsync("a change set: " + label, HttpMethod.Post, Api + "$batch", InChangeSet(Part(method, path, body)), batchType);
            await dump.CaseAsync("a batch request outside a change set: " + label, HttpMethod.Post, Api + "$batch", Outside(Part(method, path, body)), batchType);
        }
        dump.Text.Append(await world.RowsAsync(definitions: false));
        await world.ResetAsync();

        dump.Section("organization service");
        foreach (var (who, objectId) in callers)
        {
            dump.Text.Append("=== as ").Append(who).Append(" ===\n");
            var service = TestServices.NewOrganizationService(kit.Services, objectId);
            foreach (var (label, request) in SdkCases(world))
                dump.Text.Append(await SdkCaseAsync(label, request, r => service.ExecuteAsync(r), input: objectId == fx.AdminObjectId));
            dump.Text.Append(await world.RowsAsync(definitions: false));
            await world.ResetAsync();
        }
        var migrationLock = new Xrmd.Admin.Migration.MigrationLock();
        migrationLock.Set(world.Take("migration run"));
        dump.Text.Append("=== under the migration lock ===\n");
        var locked = new WebApiFileProbeTests(fx, output).LockedService(kit, migrationLock);
        foreach (var (label, request) in Lifecycle(kit)) dump.Text.Append(await SdkCaseAsync(label, request, r => locked.ExecuteAsync(r), input: false));
        dump.Text.Append(await world.RowsAsync(definitions: false));
        await world.ResetAsync();
        dump.Text.Append("=== in a change set ===\n");
        var (inSet, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, fx.AdminObjectId);
        try
        {
            await changeSet.BeginAsync(CancellationToken.None);
            foreach (var (label, request) in Lifecycle(kit)) dump.Text.Append(await SdkCaseAsync(label, request, r => inSet.ExecuteAsync(r), input: false));
        }
        finally
        {
            await changeSet.DisposeAsync();
        }
        dump.Text.Append(await world.RowsAsync(definitions: false));
        await world.ResetAsync();

        dump.Section("metadata operations");
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var adminCaller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        dump.Text.Append("=== a session without a transaction ===\n");
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        {
            var session = new DataSession(conn, null);
            foreach (var (label, request) in Lifecycle(kit))
                dump.Text.Append(await SdkCaseAsync(label, request, r => metadata.ExecuteAsync(r, adminCaller, session, default), input: false));
        }
        dump.Text.Append(await world.RowsAsync(definitions: false));

        dump.Text.Append("=== a managed layer of the probe's own ===\n");
        (string Label, OrganizationRequest Request)[] Managed(string how) =>
        [
            ("UpdateEntity, DisplayName", new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, DisplayName = Lbl("F6d1 base, " + how) } }),
            ("UpdateEntity, a property the store does not apply", new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, IsQuickCreateEnabled = true } }),
            ("UpdateEntity, DisplayName and a property the store does not apply", new UpdateEntityRequest
                { Entity = new EntityMetadata { LogicalName = Base, DisplayName = Lbl("F6d1 base, " + how), IsQuickCreateEnabled = true } }),
            ("UpdateAttribute, DisplayName", new UpdateAttributeRequest { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, DisplayName = Lbl("Text, " + how) } }),
            ("UpdateAttribute, RequiredLevel ApplicationRequired", new UpdateAttributeRequest
                { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired) } }),
            ("UpdateAttribute, a property the store does not apply", new UpdateAttributeRequest
                { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, IsValidForAdvancedFind = new BooleanManagedProperty(false) } }),
            ("UpdateAttribute, RequiredLevel ApplicationRequired and a property the store does not apply", new UpdateAttributeRequest
            {
                EntityName = Base,
                Attribute = new StringAttributeMetadata { LogicalName = Text, RequiredLevel = Level(AttributeRequiredLevel.ApplicationRequired), IsValidForAdvancedFind = new BooleanManagedProperty(false) },
            }),
            ("UpdateAttribute, RequiredLevel back to None", new UpdateAttributeRequest
                { EntityName = Base, Attribute = new StringAttributeMetadata { LogicalName = Text, RequiredLevel = Level() } }),
            ("UpdateOptionSet, DisplayName", new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Lbl("F6d1 choice, " + how) } }),
            ("UpdateOptionSet, a property the store does not apply", new UpdateOptionSetRequest
                { OptionSet = new OptionSetMetadata { Name = Choice, IsCustomizable = new BooleanManagedProperty(false) } }),
            ("CreateAttribute on the table", new CreateAttributeRequest { EntityName = Base, Attribute = MemoColumn() }),
            ("DeleteAttribute of the new column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo }),
            ("CreateOneToMany to the table", new CreateOneToManyRequest { OneToManyRelationship = OneToManyRelationship(), Lookup = Lookup() }),
            ("DeleteRelationship of the new relationship", new DeleteRelationshipRequest { Name = OneToMany }),
            ("DeleteAttribute of the layered column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Text }),
            ("DeleteOptionSet", new DeleteOptionSetRequest { Name = Choice }),
            ("DeleteEntity of the layered table", new DeleteEntityRequest { LogicalName = Base }),
        ];
        foreach (var flag in new[] { "IsCustomizable", "IsRenameable", "CanModifyRequirementLevelSettings", "CanCreateAttributes", "CanBeDeleted" })
            foreach (var (who, objectId) in callers.Take(2))
            {
                if (kit.Store.GetChoiceSet(Choice) is null) await kit.Admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = ChoiceSet() });
                foreach (var component in new[] { "table " + Base, "column " + Text, "choice" }) await world.LayAsync(component, flag);
                dump.Line($"--- layers on the table, the text column and the choice ({flag} 0), as {who}");
                var service = TestServices.NewOrganizationService(kit.Services, objectId);
                foreach (var (label, request) in Managed(who)) dump.Text.Append(await SdkCaseAsync(label, request, r => service.ExecuteAsync(r), input: false));
                await dump.CaseAsync("POST EntityDefinitions(…)/Attributes", HttpMethod.Post, EntityPath(Base) + "/Attributes",
                    MetadataSerializer.SerializeAttribute(MemoColumn()), Json, objectId, objectId == fx.AdminObjectId ? null : who);
                await dump.CaseAsync("DELETE EntityDefinitions(…)/Attributes(…)", HttpMethod.Delete, ColumnPath(Base, Memo), null, null, objectId,
                    objectId == fx.AdminObjectId ? null : who);
                dump.Text.Append(await world.RowsAsync(definitions: false));
                await world.ResetAsync();
            }
        CoreDump.AssertGolden("faults.txt", Normalize(kit, dump.Text.ToString()), Golden);
        Timed(clock, nameof(Faults_are_todays));
    }
}

/// <summary>
/// A <see cref="IMetadataStore"/> that forwards every member to an inner store and appends one line per call of a write member (every
/// member but the reads: <c>Get…</c>, the properties and <c>ActivityDeleteRefusalAsync</c>): the member, its plain arguments in order,
/// then each model object it is handed as <see cref="M.MetadataJson"/> writes it. A copy of <see cref="StoreCallRecorder"/> that records
/// every write, so that the option value goldens keep the calls they record.
/// </summary>
// Not sealed: DispatchProxy.Create<T, TProxy> refuses a sealed TProxy.
internal class MetadataWriteRecorder : DispatchProxy
{
    private IMetadataStore _inner = null!;
    private List<string> _calls = null!;

    /// <summary><paramref name="inner"/> with its write members recorded into <paramref name="calls"/>.</summary>
    public static IMetadataStore Wrap(IMetadataStore inner, List<string> calls)
    {
        var proxy = Create<IMetadataStore, MetadataWriteRecorder>();
        var recorder = (MetadataWriteRecorder)(object)proxy;
        recorder._inner = inner;
        recorder._calls = calls;
        return proxy;
    }

    private static bool IsWrite(MethodInfo method) =>
        !method.IsSpecialName && !method.Name.StartsWith("Get", StringComparison.Ordinal) && method.Name != "ActivityDeleteRefusalAsync";

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (IsWrite(targetMethod)) lock (_calls) _calls.Add(Describe(targetMethod, args ?? []));
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string Describe(MethodInfo method, object?[] args)
    {
        var text = new StringBuilder(method.Name);
        var objects = new List<string>();
        foreach (var arg in args)
            switch (arg)
            {
                case null: text.Append(" null"); break;
                case DataSession: text.Append(" session"); break;
                case CancellationToken: break;
                case string s: text.Append(' ').Append(CoreDump.Quote(s)); break;
                case bool b: text.Append(b ? " true" : " false"); break;
                case int i: text.Append(' ').Append(i.ToString(CultureInfo.InvariantCulture)); break;
                case M.TableDefinition t: text.Append(" table"); objects.Add(M.MetadataJson.Serialize(t)); break;
                case M.ColumnDefinition c: text.Append(" column"); objects.Add(M.MetadataJson.SerializeColumn(c)); break;
                case M.ChoiceSetBase c: text.Append(" choice"); objects.Add(M.MetadataJson.SerializeChoiceSet(c)); break;
                case M.RelationshipDefinition r: text.Append(" relationship"); objects.Add(M.MetadataJson.SerializeRelationship(r)); break;
                case IEnumerable<M.RelationshipDefinition> list:
                    text.Append(" relationships");
                    objects.AddRange(list.Select(r => M.MetadataJson.SerializeRelationship(r)));
                    break;
                default: text.Append(' ').Append(arg.GetType().Name); break;
            }
        foreach (var json in objects) text.Append("\n    ").Append(json);
        return text.ToString();
    }
}
