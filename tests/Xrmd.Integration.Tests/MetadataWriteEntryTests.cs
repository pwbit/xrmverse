using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Solution.Layers;
using Xunit.Abstractions;
using M = Xrmd.Model.Metadata;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiMetadataWriteProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6d1, Decision 3 and 5: the thirteen metadata writes (CreateEntity to DeleteOptionSet) on the model entry of
/// <see cref="MetadataOperations"/>, and its SDK member as an edge that reads a write in
/// (<see cref="MetadataOperationsSdk.ModelRequestOf"/>) and answers through the model entry. The probe's names and builders are those of
/// <see cref="WebApiMetadataWriteProbeTests"/>; the test's own fixed ids are 3500 to 3999 of its range.
/// </summary>
[Collection("xrmd")]
public sealed partial class MetadataWriteEntryTests(XrmdFixture fx, ITestOutputHelper output)
{
    private const string Base = Probe.Base, Made = Probe.Made, Other = Probe.Other, Text = Probe.Text, Memo = Probe.Memo, Pick = Probe.Pick,
        Image = Probe.Image, Secret = Probe.Secret, LookupId = Probe.LookupId, CustomerId = Probe.CustomerId, OneToMany = Probe.OneToMany,
        ManyToMany = Probe.ManyToMany, CustomerAccount = Probe.CustomerAccount, CustomerContact = Probe.CustomerContact, Choice = Probe.Choice,
        Solution = Probe.Solution, NoSuch = Probe.NoSuch, Ns = "Microsoft.Dynamics.CRM";

    private const int One = Probe.One, Two = Probe.Two;

    private static readonly string NotTakenText =
        "Request '{0}' is not a metadata message the model entry takes yet: use the SDK member (S.2f6c5b1, Decision 3).";

    // ==== Write_requests_read_in_as_model_twins ======================================================================================

    /// <summary>
    /// Review Focus 1: every request of <see cref="WebApiMetadataWriteProbeTests.SdkCases"/> read in by
    /// <see cref="MetadataOperationsSdk.ModelRequestOf"/> keeps its name and its keys in order; an SDK metadata value becomes a fresh model
    /// value that writes the JSON the SDK member's clone of it writes (the object today's body worked on: an option built with the SDK
    /// constructor has no <c>ExternalValue</c>, its clone and its model twin an empty one); an exact <see cref="OneToManyRelationshipMetadata"/>
    /// array becomes a <see cref="M.OneToManyRelationship"/> array of the same length with its nulls; any other array, a string or null is
    /// the same instance; a model metadata value becomes a <c>NotAnSdkDefinition</c> naming its type; the caller's request and objects are
    /// unchanged. Reads the metadata of an organization of its own that holds the probe's table; writes nothing else.
    /// </summary>
    [Fact]
    public async Task Write_requests_read_in_as_model_twins()
    {
        // The read-back cases read the probe's table: the kit on an organization of its own with the table made, and nothing else written.
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 3500, 3599);
        var count = 0;
        var definitions = 0;
        var marks = 0;
        foreach (var (label, request) in Probe.SdkCases(world))
        {
            count++;
            var before = Probe.RequestText(request);
            var model = MetadataOperationsSdk.ModelRequestOf(request);
            var again = MetadataOperationsSdk.ModelRequestOf(request);
            model.Name.Should().Be(request.RequestName, label);
            model.Parameters.Keys.Should().Equal(request.Parameters.Select(p => p.Key), label);
            foreach (var (key, sdk) in request.Parameters)
            {
                var value = model.Parameters[key];
                var because = $"{label}: {key}";
                switch (sdk)
                {
                    case EntityMetadata or AttributeMetadata or OptionSetMetadataBase or RelationshipMetadataBase:
                        definitions++;
                        value.Should().BeAssignableTo(ModelTypeOf(sdk), because);
                        Probe.ValueText(value).Should().Be(Probe.ValueText(SdkClone(sdk)), because);
                        value.Should().NotBeSameAs(again.Parameters[key], because + " (a fresh object)");
                        break;
                    case OneToManyRelationshipMetadata[] items when items.GetType() == typeof(OneToManyRelationshipMetadata[]):
                        var twins = value.Should().BeOfType<M.OneToManyRelationship[]>(because).Subject;
                        twins.Should().HaveCount(items.Length, because);
                        for (var i = 0; i < items.Length; i++)
                            if (items[i] is null) twins[i].Should().BeNull(because);
                            else Probe.ValueText(twins[i]).Should().Be(Probe.ValueText(SdkClone(items[i])), because);
                        value.Should().NotBeSameAs(again.Parameters[key], because + " (a fresh array)");
                        break;
                    case M.TableDefinition or M.ColumnDefinition or M.ChoiceSetBase or M.RelationshipDefinition or M.OneToManyRelationship[]:
                        marks++;
                        value!.GetType().Name.Should().Be("NotAnSdkDefinition", because);
                        value.GetType().GetProperty("TypeName")!.GetValue(value).Should().Be(sdk.GetType().Name, because);
                        break;
                    case null or string or Array or IList:
                        value.Should().BeSameAs(sdk, because);
                        break;
                    default:
                        Probe.ValueText(value).Should().Be(Probe.ValueText(sdk), because);
                        break;
                }
            }
            Probe.RequestText(request).Should().Be(before, label + " (the caller's request is unchanged)");
        }
        output.WriteLine($"{count} requests, {definitions} definitions, {marks} model values");
        count.Should().BeGreaterThan(150);
        definitions.Should().BeGreaterThan(100);
        marks.Should().BeGreaterThanOrEqualTo(12);
    }

    /// <summary>The model type the SDK value reads in as.</summary>
    private static Type ModelTypeOf(object sdk) => sdk switch
    {
        EntityMetadata => typeof(M.TableDefinition),
        AttributeMetadata => typeof(M.ColumnDefinition),
        OptionSetMetadataBase => typeof(M.ChoiceSetBase),
        _ => typeof(M.RelationshipDefinition),
    };

    /// <summary>The SDK member's clone of an SDK definition (<see cref="MetadataSerializer.Clone{T}"/>), as today's body took it.</summary>
    private static object SdkClone(object sdk) => sdk switch
    {
        EntityMetadata e => MetadataSerializer.Clone(e),
        AttributeMetadata a => MetadataSerializer.Clone(a),
        OptionSetMetadataBase o => MetadataSerializer.Clone(o),
        RelationshipMetadataBase r => MetadataSerializer.Clone(r),
        _ => throw new ArgumentException(sdk.GetType().Name),
    };

    // ==== Model_entry_takes_every_write ==============================================================================================

    /// <summary>
    /// <see cref="MetadataOperations.IsModelMessage"/> is true for each of the thirteen messages in three casings and false for the six
    /// reads, <c>WhoAmI</c>, null and the empty name; the model entry refuses <c>RetrieveEntity</c>, <c>RetrieveOptionSet</c>,
    /// <c>RetrieveAllEntities</c> and <c>WhoAmI</c> with its <see cref="NotSupportedException"/> text unchanged (S.2f6d1, Decision 3).
    /// </summary>
    [Fact]
    public async Task Model_entry_takes_every_write()
    {
        foreach (var name in Probe.Messages)
            foreach (var casing in new[] { name, name.ToLowerInvariant(), name.ToUpperInvariant() })
                MetadataOperations.IsModelMessage(casing).Should().BeTrue(casing);
        MetadataReads.Messages.Should().HaveCount(6);
        foreach (var name in MetadataReads.Messages.Append("WhoAmI").Append(null).Append(""))
            MetadataOperations.IsModelMessage(name).Should().BeFalse(name ?? "null");

        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        foreach (var name in new[] { "RetrieveEntity", "RetrieveOptionSet", "RetrieveAllEntities", "WhoAmI" })
        {
            var call = () => metadata.ExecuteAsync(new ModelRequest { Name = name }, Caller.Internal, null, CancellationToken.None);
            (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should().Be(
                string.Format(CultureInfo.InvariantCulture, NotTakenText, name));
        }
    }

    // ==== Entry_answers_like_the_sdk_member ==========================================================================================

    /// <summary>
    /// Review Focus 1, 2 and 4: a table of cases, each with the SDK request and a model request the test builds itself (model definitions
    /// written directly, their JSON checked against the SDK one's model twin first), run once through the SDK member and once through the
    /// model entry, each run on an organization database of its own arranged the same way (so each case starts from the same arrangement
    /// on both paths): per case the same answer (name, then each result with its CLR type, ids by role) or the same exception type, code,
    /// status and text, and the same <c>meta.*</c>, <c>solutioncomponent</c> and layer rows. Cases: one success per message and the
    /// administrator's edge inputs of <c>faults.txt</c> (no session), a caller's session committed, <see cref="Caller.Internal"/>, managed
    /// layers with and without <see cref="LayerOperationScope"/>, a session without a transaction.
    /// </summary>
    [Fact]
    public async Task Entry_answers_like_the_sdk_member()
    {
        var sdk = await TranscriptAsync(model: false);
        var model = await TranscriptAsync(model: true);
        model.Select(c => c.Label).Should().Equal(sdk.Select(c => c.Label));
        for (var i = 0; i < sdk.Count; i++) model[i].Text.Should().Be(sdk[i].Text, sdk[i].Label);
        output.WriteLine($"{sdk.Count} cases alike");
        sdk.Count.Should().BeGreaterThan(100);
    }

    /// <summary>A case: its label, the SDK request and the model request (built when the case runs, from the world as it is then).</summary>
    private sealed record Case(string Label, Func<Probe.World, OrganizationRequest> Sdk, Func<Probe.World, ModelRequest> Model);

    /// <summary>Every case on an organization of its own, through the SDK member or through the model entry: per case its label and text, normalised.</summary>
    private async Task<List<(string Label, string Text)>> TranscriptAsync(bool model)
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 3600, 3999);
        await world.ArrangeAsync();
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        var cases = new List<(string Label, string Text)>();
        var transcript = new Normalizer();

        async Task<string> Run(Case c, Caller caller, DataSession? session)
        {
            var sdkRequest = c.Sdk(world);
            var modelRequest = c.Model(world).WithTypedDefaults(sdkRequest);
            TwinText(modelRequest).Should().Be(TwinText(sdkRequest), c.Label + ": the model request is the SDK request's twin");
            try
            {
                if (model) return Answer(await metadata.ExecuteAsync(modelRequest, caller, session, CancellationToken.None));
                var typed = await metadata.ExecuteAsync(sdkRequest, caller, session, CancellationToken.None);
                return Answer(new ModelResponse { Name = typed.ResponseName, Results = Results(typed) });
            }
            catch (Exception ex)
            {
                return "fault " + WebApiRecordProbeTests.FaultText(WebApiRecordProbeTests.Unwrap(ex));
            }
        }

        async Task Each(string section, IEnumerable<Case> list, Caller caller, bool rows = true)
        {
            foreach (var c in list)
            {
                var text = new StringBuilder(await Run(c, caller, null)).Append('\n');
                if (rows) text.Append(await world.RowsAsync(definitions: true));
                cases.Add((section + ": " + c.Label, transcript.Of(text.ToString())));
            }
        }

        await Each("the administrator", AdministratorCases(kit), admin);
        await world.ResetAsync();

        // A caller's session, committed.
        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        {
            await using var tx = await conn.BeginTransactionAsync();
            var session = new DataSession(conn, tx);
            foreach (var c in SessionCases(kit)) cases.Add(("a caller's session: " + c.Label, transcript.Of(await Run(c, admin, session))));
            await tx.CommitAsync();
            session.Committed();
        }
        cases.Add(("a caller's session: committed", transcript.Of(await world.RowsAsync(definitions: true))));
        await world.ResetAsync();

        await Each("Caller.Internal", Lifecycle(kit, Solution), Caller.Internal);
        await world.ResetAsync();

        foreach (var (how, scope) in new[] { ("the administrator", false), ("the administrator inside LayerOperationScope", true) })
        {
            if (kit.Store.GetChoiceSet(Choice) is null) await kit.Admin.ExecuteAsync(new CreateOptionSetRequest { OptionSet = Probe.ChoiceSet() });
            foreach (var component in new[] { "table " + Base, "column " + Text, "choice" }) await world.LayAsync(component, "IsCustomizable");
            foreach (var c in ManagedCases())
            {
                string answer;
                if (scope)
                    using (LayerOperationScope.Enter()) answer = await Run(c, admin, null);
                else answer = await Run(c, admin, null);
                cases.Add(($"managed layers, {how}: {c.Label}", transcript.Of(answer + "\n" + await world.RowsAsync(definitions: true))));
            }
            await world.ResetAsync();
        }

        await using (var conn = await TestProvider.OpenAsync(kit.ConnectionString))
        {
            var session = new DataSession(conn, null);
            foreach (var c in Lifecycle(kit, null))
                cases.Add(("a session without a transaction: " + c.Label, transcript.Of(await Run(c, admin, session))));
        }
        cases.Add(("after the cases", transcript.Of(await world.RowsAsync(definitions: true))));
        return cases;
    }

    /// <summary>The results of a typed SDK response, in its order.</summary>
    private static Xrmd.Model.Messages.ParameterBag Results(OrganizationResponse response)
    {
        var results = new Xrmd.Model.Messages.ParameterBag();
        foreach (var (key, value) in response.Results) results[key] = value;
        return results;
    }

    /// <summary>An answer: its name, then each result in order with its CLR type and value (an array item by item).</summary>
    private static string Answer(ModelResponse response) =>
        "answer " + (response.Name ?? "(null)") + string.Concat(response.Results.Select(r => "; " + r.Key + "=" + r.Value switch
        {
            null => "null",
            Guid[] ids => "Guid[]:[" + string.Join(",", ids.Select(g => g.ToString("D"))) + "]",
            _ => r.Value.GetType().Name + ":" + Convert.ToString(r.Value, CultureInfo.InvariantCulture),
        }));

    /// <summary>
    /// A transcript's text with each id numbered in first-seen order (<c>{idN}</c>) and each custom object type code numbered
    /// (<c>{otcN}</c>): the ids the store gives a new component differ between the two organizations, their roles do not.
    /// </summary>
    private sealed partial class Normalizer
    {
        private readonly Dictionary<string, string> _ids = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _codes = new(StringComparer.Ordinal);

        public string Of(string text)
        {
            text = Guids().Replace(text, m => _ids.TryGetValue(m.Value, out var n) ? n : _ids[m.Value] = "{id" + (_ids.Count + 1).ToString(CultureInfo.InvariantCulture) + "}");
            return Codes().Replace(text, m => m.Groups[1].Value + (_codes.TryGetValue(m.Groups[2].Value, out var n) ? n
                : _codes[m.Groups[2].Value] = "{otc" + (_codes.Count + 1).ToString(CultureInfo.InvariantCulture) + "}"));
        }

        [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
        private static partial Regex Guids();

        [GeneratedRegex("(\"ObjectTypeCode\"\\s*:\\s*)(\\d{5,})")]
        private static partial Regex Codes();
    }

    // ==== the requests' twin text ====================================================================================================

    /// <summary>
    /// The text both requests of a case must share: the name and each parameter in order, an SDK definition as the JSON of its model twin
    /// (an array or a list item by item), so a model request built by hand is checked to be the SDK request's twin before it runs.
    /// </summary>
    private static string TwinText(OrganizationRequest request) =>
        request.RequestName + string.Concat(request.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "; " + p.Key + "=" + ModelText(SdkTwin(p.Value))));

    private static string TwinText(ModelRequest request) =>
        request.Name + string.Concat(request.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "; " + p.Key + "=" + ModelText(p.Value)));

    private static object? SdkTwin(object? value) => value switch
    {
        EntityMetadata e => SdkMetadataBridge.ToModel(e),
        AttributeMetadata a => SdkMetadataBridge.ToModel(a),
        OptionSetMetadataBase o => SdkMetadataBridge.ToModel(o),
        RelationshipMetadataBase r => SdkMetadataBridge.ToModel(r),
        Label l => System.Text.Json.JsonSerializer.Deserialize<M.LabelSet>(System.Text.Json.JsonSerializer.Serialize(l, MetadataSerializer.Options), M.MetadataJson.Options),
        Array items => items.Cast<object?>().Select(SdkTwin).ToArray(),
        IList items => items.Cast<object?>().Select(SdkTwin).ToList(),
        _ => value,
    };

    private static string ModelText(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        M.LabelSet l => System.Text.Json.JsonSerializer.Serialize(l, M.MetadataJson.Options),
        IList items => (value is Array ? "array" : "list") + "[" + string.Join(", ", items.Cast<object?>().Select(ModelText)) + "]",
        _ => Probe.ValueText(value),
    };

    // ==== the model definitions, written directly ====================================================================================

    private static M.LabelSet Lbl(string text) => new() { LocalizedLabels = [new M.LocalizedText { Label = text, LanguageCode = 1033 }] };

    private static M.LabelSet Lbl2(string text, string other) => new()
    {
        LocalizedLabels = [new M.LocalizedText { Label = text, LanguageCode = 1033 }, new M.LocalizedText { Label = other, LanguageCode = 1036 }],
        UserLocalizedLabel = new M.LocalizedText { Label = text, LanguageCode = 1033 },
    };

    private static M.RequiredLevelSetting Level(M.RequirementLevel level = M.RequirementLevel.None) =>
        new() { Value = level };

    private static M.TableDefinition MadeTable() => new()
    {
        LogicalName = Made, SchemaName = "new_F6d1Made", DisplayName = Lbl("F6d1 made"), DisplayCollectionName = Lbl("F6d1 mades"),
        OwnershipType = M.TableOwnership.UserOwned,
    };

    private static M.TextColumn Primary() => new()
    {
        LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100, DisplayName = Lbl("Name"), RequiredLevel = Level(),
    };

    private static M.MemoColumn MemoColumn() =>
        new() { LogicalName = Memo, SchemaName = "new_F6d1Memo", MaxLength = 2000, DisplayName = Lbl("Memo"), RequiredLevel = Level() };

    private static M.TextColumn TextColumn() =>
        new() { LogicalName = Text, SchemaName = "new_F6d1Text", MaxLength = 100, DisplayName = Lbl("Text"), RequiredLevel = Level() };

    private static M.OneToManyRelationship OneToManyRelationship() => new()
    {
        SchemaName = OneToMany, ReferencedEntity = Other, ReferencingEntity = Base, ReferencedAttribute = Other + "id",
    };

    private static M.LookupColumn Lookup() =>
        new() { LogicalName = LookupId, SchemaName = "new_F6d1LookupId", DisplayName = Lbl("Lookup"), RequiredLevel = Level() };

    private static M.ManyToManyRelationship ManyToManyRelationship() => new()
    {
        SchemaName = ManyToMany, Entity1LogicalName = Base, Entity2LogicalName = Other, IntersectEntityName = ManyToMany,
    };

    private static M.LookupColumn CustomerLookup() =>
        new() { LogicalName = CustomerId, SchemaName = "new_F6d1CustomerId", DisplayName = Lbl("Customer"), RequiredLevel = Level() };

    private static M.OneToManyRelationship CustomerRelationship(string target) => new()
    {
        SchemaName = target == "account" ? CustomerAccount : CustomerContact, ReferencedEntity = target, ReferencingEntity = Base,
        CascadeConfiguration = new M.CascadeSettings { Delete = M.CascadeAction.RemoveLink },
    };

    private static M.ChoiceOption Option(M.LabelSet label, int value) => new() { Label = label, Value = value };

    private static M.ChoiceSet ChoiceSet() => new()
    {
        Name = Choice, DisplayName = Lbl("F6d1 choice"), IsGlobal = true, OptionSetType = M.ChoiceSetKind.Picklist,
        Options = [Option(Lbl2("One", "Un"), One), new() { Label = Lbl("Two"), Value = Two, Description = Lbl("Second"), Color = "#00FF00" }],
    };

    private static M.ChoiceSet StateAndStatus(string? name) => new()
    {
        Name = name, IsGlobal = true, OptionSetType = M.ChoiceSetKind.Picklist,
        Options = [new M.StateOption { Value = 7, DefaultStatus = 8, Label = Lbl("State") }, new M.StatusOption { Value = 8, State = 7, Label = Lbl("Status") }],
    };

    private static M.BooleanChoiceSet BooleanChoice() =>
        new() { Name = Choice, IsGlobal = true, TrueOption = Option(Lbl("Yes"), 1), FalseOption = Option(Lbl("No"), 0) };

    private static M.ChoiceColumn PickWith(params M.ChoiceOption[] options) => new()
    {
        LogicalName = Pick, OptionSet = new M.ChoiceSet { Options = [.. options], IsGlobal = false, OptionSetType = M.ChoiceSetKind.Picklist },
    };

    private static M.ChoiceSet ChoiceWith(params M.ChoiceOption[] options) => new() { Name = Choice, IsGlobal = true, Options = [.. options] };

    private static ModelRequest Request(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new ModelRequest { Name = name };
        foreach (var (key, value) in parameters) request.Parameters[key] = value;
        return request;
    }

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    /// <summary>The label <paramref name="label"/>, or with " (changed)" when the stored one already is it (as <see cref="WebApiMetadataWriteProbeTests.Changed"/>).</summary>
    private static string Changed(M.LabelSet? current, string label) =>
        current?.LocalizedLabels?.FirstOrDefault(l => l.LanguageCode == 1033)?.Label == label ? label + " (changed)" : label;

    private static M.TableDefinition? BaseTable(CoreScenarioKit kit) => kit.Store.GetTable(Base);

    private static M.ColumnDefinition? ColumnOf(CoreScenarioKit kit, string column) => BaseTable(kit)?.Attributes?.FirstOrDefault(a => a.LogicalName == column);

    // ==== the cases ==================================================================================================================

    /// <summary>The SDK typed requests' parameters of CreateEntity (the SDK sends <c>HasActivities</c> and <c>HasNotes</c> too).</summary>
    private static (string, object?)[] EntityParameters(object? entity, object? primary, bool withEntity = true, bool withPrimary = true) =>
    [
        .. withEntity ? new (string, object?)[] { ("Entity", entity) } : [],
        .. withPrimary ? new (string, object?)[] { ("PrimaryAttribute", primary) } : [],
    ];

    /// <summary>
    /// One success of each message and the administrator's edge inputs of <c>faults.txt</c> (no session), from the world as
    /// <see cref="WebApiMetadataWriteProbeTests.World.StandardAsync"/> leaves it and back to it.
    /// </summary>
    private static IEnumerable<Case> AdministratorCases(CoreScenarioKit kit)
    {
        Case Same(string label, OrganizationRequest sdk, ModelRequest model) => new(label, _ => sdk, _ => model);

        // ---- CreateEntity
        CreateEntityRequest CreateEntity() => new() { Entity = Probe.MadeEntity(), PrimaryAttribute = Probe.Primary() };
        ModelRequest CreateTable(Action<M.TableDefinition>? change = null)
        {
            var table = MadeTable();
            change?.Invoke(table);
            return Request("CreateEntity", ("Entity", table), ("PrimaryAttribute", Primary()));
        }
        OrganizationRequest CreateEntityWith(Action<EntityMetadata> change)
        {
            var request = CreateEntity();
            change(request.Entity);
            return request;
        }
        OrganizationRequest Replace(OrganizationRequest request, string name, object? value, bool remove = false)
        {
            var copy = new OrganizationRequest(request.RequestName);
            foreach (var p in request.Parameters.Where(p => p.Key != name)) copy[p.Key] = p.Value;
            if (!remove) copy[name] = value;
            return copy;
        }
        ModelRequest ReplaceModel(ModelRequest request, string name, object? value, bool remove = false)
        {
            var copy = new ModelRequest { Name = request.Name };
            foreach (var p in request.Parameters.Where(p => p.Key != name)) copy.Parameters[p.Key] = p.Value;
            if (!remove) copy.Parameters[name] = value;
            return copy;
        }
        var deleteMade = Same("DeleteEntity", new DeleteEntityRequest { LogicalName = Made }, Request("DeleteEntity", ("LogicalName", Made)));
        yield return new("CreateEntity", _ => CreateEntity(), _ => CreateTable());
        yield return new("CreateEntity, the table exists", _ => CreateEntity(), _ => CreateTable());
        yield return new("CreateEntity, the table exists, an invalid LogicalName",
            _ => CreateEntityWith(e => e.LogicalName = "new_f6d1 made"), _ => CreateTable(t => t.LogicalName = "new_f6d1 made"));
        yield return new("CreateEntity, a LogicalName without a publisher prefix", _ => CreateEntityWith(e => (e.LogicalName, e.SchemaName) = ("f6d1made", "F6d1Made")),
            _ => CreateTable(t => (t.LogicalName, t.SchemaName) = ("f6d1made", "F6d1Made")));
        yield return deleteMade;
        yield return new("CreateEntity, Keys", _ => CreateEntityWith(e => typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Keys))!.SetValue(e,
                new[] { new EntityKeyMetadata { LogicalName = "new_f6d1key", SchemaName = "new_F6d1Key", KeyAttributes = ["new_name"], DisplayName = Probe.Lbl("Key") } })),
            _ => CreateTable(t => t.Keys = [new M.TableKey { LogicalName = "new_f6d1key", SchemaName = "new_F6d1Key", KeyAttributes = ["new_name"], DisplayName = Lbl("Key") }]));
        yield return new("CreateEntity, IsAuditEnabled with CanBeChanged false",
            _ => CreateEntityWith(e => e.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = false }),
            _ => CreateTable(t => t.IsAuditEnabled = new M.ManagedFlag { Value = true, CanBeChanged = false }));
        yield return new("CreateEntity, OwnershipType TeamOwned", _ => CreateEntityWith(e => e.OwnershipType = OwnershipTypes.TeamOwned),
            _ => CreateTable(t => t.OwnershipType = M.TableOwnership.TeamOwned));
        yield return new("CreateEntity, OwnershipType BusinessOwned | TeamOwned", _ => CreateEntityWith(e => e.OwnershipType = OwnershipTypes.BusinessOwned | OwnershipTypes.TeamOwned),
            _ => CreateTable(t => t.OwnershipType = M.TableOwnership.BusinessOwned | M.TableOwnership.TeamOwned));
        foreach (var (label, sdkValue, modelValue) in new (string, Func<object?>, Func<object?>)[]
                 {
                     ("a choice", () => Probe.ChoiceSet(), () => ChoiceSet()), ("a string", () => Made, () => Made), ("null", () => null, () => null),
                 })
            yield return new("CreateEntity, Entity " + label, _ => Replace(CreateEntity(), "Entity", sdkValue()), _ => ReplaceModel(CreateTable(), "Entity", modelValue()));
        yield return new("CreateEntity, Entity missing", _ => Replace(CreateEntity(), "Entity", null, remove: true), _ => ReplaceModel(CreateTable(), "Entity", null, remove: true));
        yield return new("CreateEntity, PrimaryAttribute a memo column", _ => Replace(CreateEntity(), "PrimaryAttribute", Probe.MemoColumn()),
            _ => ReplaceModel(CreateTable(), "PrimaryAttribute", MemoColumn()));
        yield return new("CreateEntity, PrimaryAttribute a table", _ => Replace(CreateEntity(), "PrimaryAttribute", Probe.MadeEntity()),
            _ => ReplaceModel(CreateTable(), "PrimaryAttribute", MadeTable()));
        yield return new("CreateEntity, PrimaryAttribute missing", _ => Replace(CreateEntity(), "PrimaryAttribute", null, remove: true),
            _ => ReplaceModel(CreateTable(), "PrimaryAttribute", null, remove: true));
        yield return new("CreateEntity, SolutionUniqueName unknown", _ => Replace(CreateEntity(), "SolutionUniqueName", "f6d1nosuch"),
            _ => ReplaceModel(CreateTable(), "SolutionUniqueName", "f6d1nosuch"));
        yield return new("CreateEntity, SolutionUniqueName " + Solution, _ => Replace(CreateEntity(), "SolutionUniqueName", Solution),
            _ => ReplaceModel(CreateTable(), "SolutionUniqueName", Solution));
        yield return deleteMade;
        yield return new("createentity, the name in another casing", _ => Plain("createentity", ("Entity", Probe.MadeEntity()), ("PrimaryAttribute", Probe.Primary())),
            _ => Request("createentity", ("Entity", MadeTable()), ("PrimaryAttribute", Primary())));
        yield return Same("DELETEENTITY, the name in another casing", Plain("DELETEENTITY", ("LogicalName", Made)), Request("DELETEENTITY", ("LogicalName", Made)));

        // ---- CreateAttribute
        CreateAttributeRequest CreateAttribute() => new() { EntityName = Base, Attribute = Probe.MemoColumn() };
        ModelRequest CreateColumn(M.ColumnDefinition? column = null) => Request("CreateAttribute", ("EntityName", Base), ("Attribute", column ?? MemoColumn()));
        var deleteMemo = Same("DeleteAttribute", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Memo },
            Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", Memo)));
        yield return new("CreateAttribute, a memo column", _ => CreateAttribute(), _ => CreateColumn());
        yield return new("CreateAttribute, the column exists", _ => CreateAttribute(), _ => CreateColumn());
        yield return deleteMemo;
        yield return new("CreateAttribute, IsAuditEnabled with CanBeChanged false", _ =>
        {
            var request = CreateAttribute();
            request.Attribute.IsAuditEnabled = new BooleanManagedProperty(true) { CanBeChanged = false };
            return request;
        }, _ =>
        {
            var column = MemoColumn();
            column.IsAuditEnabled = new M.ManagedFlag { Value = true, CanBeChanged = false };
            return CreateColumn(column);
        });
        yield return new("CreateAttribute, a Customer lookup", _ => new CreateAttributeRequest
        {
            EntityName = Base,
            Attribute = MetadataSerializer.DeserializeAttribute(
                $$"""{"@odata.type":"{{Ns}}.LookupAttributeMetadata","AttributeType":"Customer","LogicalName":"{{Memo}}","SchemaName":"new_F6d1Memo","Targets":["account","contact"]}"""),
        }, _ => CreateColumn(new M.LookupColumn { AttributeType = M.ColumnTypeCode.Customer, LogicalName = Memo, SchemaName = "new_F6d1Memo", Targets = ["account", "contact"] }));
        yield return new("CreateAttribute, Attribute a table", _ => Replace(CreateAttribute(), "Attribute", Probe.MadeEntity()), _ => CreateColumn().With("Attribute", MadeTable()));
        yield return new("CreateAttribute, Attribute missing", _ => Replace(CreateAttribute(), "Attribute", null, remove: true), _ => ReplaceModel(CreateColumn(), "Attribute", null, remove: true));
        yield return new("CreateAttribute, EntityName missing", _ => Replace(CreateAttribute(), "EntityName", null, remove: true), _ => ReplaceModel(CreateColumn(), "EntityName", null, remove: true));
        yield return new("CreateAttribute, EntityName empty", _ => Replace(CreateAttribute(), "EntityName", ""), _ => CreateColumn().With("EntityName", ""));
        yield return new("CreateAttribute, an unknown table", _ => Replace(CreateAttribute(), "EntityName", NoSuch), _ => CreateColumn().With("EntityName", NoSuch));
        yield return new("CreateAttribute, SolutionUniqueName " + Solution, _ => Replace(CreateAttribute(), "SolutionUniqueName", Solution),
            _ => CreateColumn().With("SolutionUniqueName", Solution));

        // ---- CreateOneToMany
        CreateOneToManyRequest CreateOneToMany() => new() { OneToManyRelationship = Probe.OneToManyRelationship(), Lookup = Probe.Lookup() };
        ModelRequest CreateOneToManyModel(Action<M.OneToManyRelationship>? change = null, M.LookupColumn? lookup = null)
        {
            var relationship = OneToManyRelationship();
            change?.Invoke(relationship);
            return Request("CreateOneToMany", ("OneToManyRelationship", relationship), ("Lookup", lookup ?? Lookup()));
        }
        yield return new("CreateOneToMany", _ => CreateOneToMany(), _ => CreateOneToManyModel());
        yield return new("CreateOneToMany, the relationship exists", _ => CreateOneToMany(), _ => CreateOneToManyModel());
        yield return new("CreateOneToMany, a system relationship's SchemaName", _ =>
        {
            var request = CreateOneToMany();
            request.OneToManyRelationship.SchemaName = "systemuserroles_association";
            return request;
        }, _ => CreateOneToManyModel(r => r.SchemaName = "systemuserroles_association"));
        yield return new("CreateOneToMany, OneToManyRelationship a many-to-many", _ => Replace(CreateOneToMany(), "OneToManyRelationship", Probe.ManyToManyRelationship()),
            _ => CreateOneToManyModel().With("OneToManyRelationship", ManyToManyRelationship()));
        yield return new("CreateOneToMany, OneToManyRelationship missing", _ => Replace(CreateOneToMany(), "OneToManyRelationship", null, remove: true),
            _ => ReplaceModel(CreateOneToManyModel(), "OneToManyRelationship", null, remove: true));
        yield return new("CreateOneToMany, Lookup a text column", _ => Replace(CreateOneToMany(), "Lookup", Probe.TextColumn()), _ => CreateOneToManyModel().With("Lookup", TextColumn()));
        yield return new("CreateOneToMany, Lookup missing", _ => Replace(CreateOneToMany(), "Lookup", null, remove: true), _ => ReplaceModel(CreateOneToManyModel(), "Lookup", null, remove: true));
        yield return new("CreateOneToMany, an unknown referenced table", _ =>
        {
            var request = CreateOneToMany();
            request.OneToManyRelationship.ReferencedEntity = NoSuch;
            request.OneToManyRelationship.SchemaName = "new_f6d1nosuch_new_f6d1base";
            return request;
        }, _ => CreateOneToManyModel(r => (r.ReferencedEntity, r.SchemaName) = (NoSuch, "new_f6d1nosuch_new_f6d1base")));

        // ---- CreateManyToMany
        CreateManyToManyRequest CreateManyToMany() => new() { ManyToManyRelationship = Probe.ManyToManyRelationship(), IntersectEntitySchemaName = ManyToMany };
        ModelRequest CreateManyToManyModel() =>
            Request("CreateManyToMany", ("ManyToManyRelationship", ManyToManyRelationship()), ("IntersectEntitySchemaName", ManyToMany));
        yield return new("CreateManyToMany", _ => CreateManyToMany(), _ => CreateManyToManyModel());
        yield return new("CreateManyToMany, the relationship exists", _ => CreateManyToMany(), _ => CreateManyToManyModel());
        yield return new("CreateManyToMany, ManyToManyRelationship a one-to-many", _ => Replace(CreateManyToMany(), "ManyToManyRelationship", Probe.OneToManyRelationship()),
            _ => CreateManyToManyModel().With("ManyToManyRelationship", OneToManyRelationship()));

        // ---- CreateCustomerRelationships
        CreateCustomerRelationshipsRequest CreateCustomer() =>
            new() { Lookup = Probe.CustomerLookup(), OneToManyRelationships = [Probe.CustomerRelationship("account"), Probe.CustomerRelationship("contact")] };
        ModelRequest CreateCustomerModel() => Request("CreateCustomerRelationships", ("Lookup", CustomerLookup()),
            ("OneToManyRelationships", new[] { CustomerRelationship("account"), CustomerRelationship("contact") }));
        yield return new("CreateCustomerRelationships", _ => CreateCustomer(), _ => CreateCustomerModel());
        yield return new("CreateCustomerRelationships, the column exists", _ => CreateCustomer(), _ => CreateCustomerModel());
        foreach (var (label, sdkValue, modelValue) in new (string, Func<object?>, Func<object?>)[]
                 {
                     ("an array of one", () => new[] { Probe.CustomerRelationship("account") }, () => new[] { CustomerRelationship("account") }),
                     ("an array of two, one null", () => new[] { Probe.CustomerRelationship("account"), null! }, () => new[] { CustomerRelationship("account"), null! }),
                     ("an array of three", () => new[] { Probe.CustomerRelationship("account"), Probe.CustomerRelationship("contact"), Probe.CustomerRelationship("account") },
                         () => new[] { CustomerRelationship("account"), CustomerRelationship("contact"), CustomerRelationship("account") }),
                     ("an array of the base type", () => new RelationshipMetadataBase[] { Probe.CustomerRelationship("account"), Probe.CustomerRelationship("contact") },
                         () => new M.RelationshipDefinition[] { CustomerRelationship("account"), CustomerRelationship("contact") }),
                     ("a list", () => new List<OneToManyRelationshipMetadata> { Probe.CustomerRelationship("account"), Probe.CustomerRelationship("contact") },
                         () => new List<M.OneToManyRelationship> { CustomerRelationship("account"), CustomerRelationship("contact") }),
                     ("a string", () => Made, () => Made), ("null", () => null, () => null),
                 })
            yield return new("CreateCustomerRelationships, OneToManyRelationships " + label, _ => Replace(CreateCustomer(), "OneToManyRelationships", sdkValue()),
                _ => CreateCustomerModel().With("OneToManyRelationships", modelValue()));
        yield return new("CreateCustomerRelationships, OneToManyRelationships missing", _ => Replace(CreateCustomer(), "OneToManyRelationships", null, remove: true),
            _ => ReplaceModel(CreateCustomerModel(), "OneToManyRelationships", null, remove: true));
        yield return new("CreateCustomerRelationships, Lookup a text column", _ => Replace(CreateCustomer(), "Lookup", Probe.TextColumn()),
            _ => CreateCustomerModel().With("Lookup", TextColumn()));

        // ---- CreateOptionSet
        var deleteChoice = Same("DeleteOptionSet", new DeleteOptionSetRequest { Name = Choice }, Request("DeleteOptionSet", ("Name", Choice)));
        yield return new("CreateOptionSet, a state option and a status option", _ => new CreateOptionSetRequest { OptionSet = StateAndStatusSdk(Choice) },
            _ => Request("CreateOptionSet", ("OptionSet", StateAndStatus(Choice))));
        yield return deleteChoice;
        yield return new("CreateOptionSet, a Boolean choice", _ => new CreateOptionSetRequest { OptionSet = BooleanChoiceSdk() },
            _ => Request("CreateOptionSet", ("OptionSet", BooleanChoice())));
        yield return deleteChoice;
        yield return new("CreateOptionSet", _ => new CreateOptionSetRequest { OptionSet = Probe.ChoiceSet() }, _ => Request("CreateOptionSet", ("OptionSet", ChoiceSet())));
        yield return new("CreateOptionSet, the choice exists", _ => new CreateOptionSetRequest { OptionSet = Probe.ChoiceSet() }, _ => Request("CreateOptionSet", ("OptionSet", ChoiceSet())));
        yield return new("CreateOptionSet, a Name without a publisher prefix", _ =>
        {
            var set = Probe.ChoiceSet();
            set.Name = "f6d1choice";
            return new CreateOptionSetRequest { OptionSet = set };
        }, _ =>
        {
            var set = ChoiceSet();
            set.Name = "f6d1choice";
            return Request("CreateOptionSet", ("OptionSet", set));
        });
        yield return new("CreateOptionSet, OptionSet a text column", _ => Plain("CreateOptionSet", ("OptionSet", Probe.TextColumn())), _ => Request("CreateOptionSet", ("OptionSet", TextColumn())));

        // ---- UpdateEntity
        ModelRequest UpdateTable(Action<M.TableDefinition>? change = null)
        {
            var table = new M.TableDefinition { LogicalName = Base };
            change?.Invoke(table);
            return Request("UpdateEntity", ("Entity", table));
        }
        UpdateEntityRequest UpdateEntity(Action<EntityMetadata>? change = null)
        {
            var entity = new EntityMetadata { LogicalName = Base };
            change?.Invoke(entity);
            return new UpdateEntityRequest { Entity = entity };
        }
        yield return new("UpdateEntity, the definition read back", _ => new UpdateEntityRequest { Entity = MetadataSerializer.Clone(kit.Store.GetEntity(Base)!) },
            _ => Request("UpdateEntity", ("Entity", M.MetadataJson.Clone(BaseTable(kit)!))));
        yield return new("UpdateEntity, DisplayName and DisplayCollectionName", _ => UpdateEntity(e =>
            {
                e.DisplayName = Probe.Lbl(Changed(BaseTable(kit)?.DisplayName, "F6d1 base"));
                e.DisplayCollectionName = Probe.Lbl(Changed(BaseTable(kit)?.DisplayCollectionName, "F6d1 bases"));
            }),
            _ => UpdateTable(t =>
            {
                t.DisplayName = Lbl(Changed(BaseTable(kit)?.DisplayName, "F6d1 base"));
                t.DisplayCollectionName = Lbl(Changed(BaseTable(kit)?.DisplayCollectionName, "F6d1 bases"));
            }));
        yield return new("UpdateEntity, a property the store does not apply (IsQuickCreateEnabled)", _ => UpdateEntity(e => e.IsQuickCreateEnabled = true),
            _ => UpdateTable(t => t.IsQuickCreateEnabled = true));
        yield return new("UpdateEntity, TableType in another casing (STANDARD)", _ => UpdateEntity(e => e.TableType = "STANDARD"), _ => UpdateTable(t => t.TableType = "STANDARD"));
        yield return new("UpdateEntity, TableType Elastic", _ => UpdateEntity(e => e.TableType = "Elastic"), _ => UpdateTable(t => t.TableType = "Elastic"));
        yield return new("UpdateEntity, IsAuditEnabled with CanBeChanged false",
            _ => UpdateEntity(e => e.IsAuditEnabled = new BooleanManagedProperty(false) { CanBeChanged = false }),
            _ => UpdateTable(t => t.IsAuditEnabled = new M.ManagedFlag { Value = false, CanBeChanged = false }));
        yield return new("UpdateEntity, Entity a choice", _ => Plain("UpdateEntity", ("Entity", Probe.ChoiceSet())), _ => Request("UpdateEntity", ("Entity", ChoiceSet())));
        yield return Same("UpdateEntity, Entity missing", Plain("UpdateEntity"), Request("UpdateEntity"));
        yield return new("UpdateEntity, an unknown table", _ => new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = NoSuch } },
            _ => Request("UpdateEntity", ("Entity", new M.TableDefinition { LogicalName = NoSuch })));
        yield return new("UpdateEntity, SolutionUniqueName " + Solution, _ =>
        {
            var request = UpdateEntity(e => e.DisplayName = Probe.Lbl(Changed(BaseTable(kit)?.DisplayName, "F6d1 base")));
            request.SolutionUniqueName = Solution;
            return request;
        }, _ => UpdateTable(t => t.DisplayName = Lbl(Changed(BaseTable(kit)?.DisplayName, "F6d1 base"))).With("SolutionUniqueName", Solution));

        // ---- UpdateAttribute
        ModelRequest UpdateColumn(M.ColumnDefinition column) => Request("UpdateAttribute", ("EntityName", Base), ("Attribute", column));
        UpdateAttributeRequest UpdateAttribute(AttributeMetadata attribute) => new() { EntityName = Base, Attribute = attribute };
        foreach (var column in new[] { "new_name", Text, Pick, Image, Secret })
            yield return new($"UpdateAttribute, {column} read back", _ => UpdateAttribute(MetadataSerializer.Clone(kit.Store.GetEntity(Base)!.Attributes.First(a => a.LogicalName == column))),
                _ => UpdateColumn(M.MetadataJson.Clone(ColumnOf(kit, column)!)));
        yield return new("UpdateAttribute, " + Text + " DisplayName", _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = Probe.Lbl2("Text", "Texte") }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Text, DisplayName = Lbl2("Text", "Texte") }));
        yield return new("UpdateAttribute, " + Text + " MaxLength grown by 100",
            _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, MaxLength = ((ColumnOf(kit, Text) as M.TextColumn)?.MaxLength ?? 100) + 100 }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Text, MaxLength = ((ColumnOf(kit, Text) as M.TextColumn)?.MaxLength ?? 100) + 100 }));
        yield return new("UpdateAttribute, " + Text + " MaxLength 50", _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, MaxLength = 50 }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Text, MaxLength = 50 }));
        yield return new("UpdateAttribute, " + Text + " RequiredLevel ApplicationRequired",
            _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.ApplicationRequired) }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Text, RequiredLevel = Level(M.RequirementLevel.ApplicationRequired) }));
        yield return new("UpdateAttribute, " + Text + " a property the store does not apply (IsValidForAdvancedFind)",
            _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, IsValidForAdvancedFind = new BooleanManagedProperty(false) }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Text, IsValidForAdvancedFind = new M.ManagedFlag { Value = false } }));
        yield return new("UpdateAttribute, " + Text + " sent as a memo column", _ => UpdateAttribute(new MemoAttributeMetadata { LogicalName = Text, DisplayName = Probe.Lbl("Text") }),
            _ => UpdateColumn(new M.MemoColumn { LogicalName = Text, DisplayName = Lbl("Text") }));
        PicklistAttributeMetadata PickWithSdk(params OptionMetadata[] options) => new()
        {
            LogicalName = Pick, OptionSet = new OptionSetMetadata(new OptionMetadataCollection(options)) { IsGlobal = false, OptionSetType = OptionSetType.Picklist },
        };
        yield return new("UpdateAttribute, " + Pick + " an option unchanged", _ => UpdateAttribute(PickWithSdk(new OptionMetadata(Probe.Lbl("One"), 1))),
            _ => UpdateColumn(PickWith(Option(Lbl("One"), 1))));
        yield return new("UpdateAttribute, " + Pick + " an option relabelled", _ => UpdateAttribute(PickWithSdk(new OptionMetadata(Probe.Lbl("Uno"), 1))),
            _ => UpdateColumn(PickWith(Option(Lbl("Uno"), 1))));
        yield return new("UpdateAttribute, " + Pick + " a new option", _ => UpdateAttribute(PickWithSdk(new OptionMetadata(Probe.Lbl("Three"), 3))),
            _ => UpdateColumn(PickWith(Option(Lbl("Three"), 3))));
        yield return new("UpdateAttribute, " + Pick + " an option's colour only", _ => UpdateAttribute(PickWithSdk(new OptionMetadata(Probe.Lbl("Two"), 2) { Color = "#123456" })),
            _ => UpdateColumn(PickWith(new M.ChoiceOption { Label = Lbl("Two"), Value = 2, Color = "#123456" })));
        yield return new("UpdateAttribute, " + Image + " IsPrimaryImage true", _ => UpdateAttribute(new ImageAttributeMetadata { LogicalName = Image, IsPrimaryImage = true }),
            _ => UpdateColumn(new M.ImageColumn { LogicalName = Image, IsPrimaryImage = true }));
        yield return new("UpdateAttribute, new_name MaxLength grown by 50",
            _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = "new_name", MaxLength = ((ColumnOf(kit, "new_name") as M.TextColumn)?.MaxLength ?? 100) + 50 }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = "new_name", MaxLength = ((ColumnOf(kit, "new_name") as M.TextColumn)?.MaxLength ?? 100) + 50 }));
        yield return new("UpdateAttribute, " + Secret + " IsSecured false", _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = false }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Secret, IsSecured = false }));
        yield return new("UpdateAttribute, " + Secret + " IsSecured true", _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = Secret, IsSecured = true }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = Secret, IsSecured = true }));
        yield return new("UpdateAttribute, Attribute a table", _ => Plain("UpdateAttribute", ("EntityName", Base), ("Attribute", Probe.MadeEntity())),
            _ => Request("UpdateAttribute", ("EntityName", Base), ("Attribute", MadeTable())));
        yield return Same("UpdateAttribute, Attribute missing", Plain("UpdateAttribute", ("EntityName", Base)), Request("UpdateAttribute", ("EntityName", Base)));
        yield return new("UpdateAttribute, EntityName missing", _ => Plain("UpdateAttribute", ("Attribute", new StringAttributeMetadata { LogicalName = Text })),
            _ => Request("UpdateAttribute", ("Attribute", new M.TextColumn { LogicalName = Text })));
        yield return new("UpdateAttribute, an unknown column", _ => UpdateAttribute(new StringAttributeMetadata { LogicalName = NoSuch }),
            _ => UpdateColumn(new M.TextColumn { LogicalName = NoSuch }));
        yield return new("UpdateAttribute, an unknown table", _ => new UpdateAttributeRequest { EntityName = NoSuch, Attribute = new StringAttributeMetadata { LogicalName = Text } },
            _ => Request("UpdateAttribute", ("EntityName", NoSuch), ("Attribute", new M.TextColumn { LogicalName = Text })));
        yield return new("UpdateAttribute, SolutionUniqueName " + Solution, _ =>
        {
            var request = UpdateAttribute(new StringAttributeMetadata { LogicalName = Text, DisplayName = Probe.Lbl(Changed(ColumnOf(kit, Text)?.DisplayName, "Text")) });
            request.SolutionUniqueName = Solution;
            return request;
        }, _ => UpdateColumn(new M.TextColumn { LogicalName = Text, DisplayName = Lbl(Changed(ColumnOf(kit, Text)?.DisplayName, "Text")) }).With("SolutionUniqueName", Solution));

        // ---- UpdateOptionSet
        OptionSetMetadata ChoiceWithSdk(params OptionMetadata[] options) => new(new OptionMetadataCollection(options)) { Name = Choice, IsGlobal = true };
        ModelRequest UpdateChoice(M.ChoiceSetBase set) => Request("UpdateOptionSet", ("OptionSet", set));
        yield return new("UpdateOptionSet, the definition read back", _ => new UpdateOptionSetRequest { OptionSet = MetadataSerializer.Clone(kit.Store.GetOptionSet(Choice)!) },
            _ => UpdateChoice(M.MetadataJson.Clone(kit.Store.GetChoiceSet(Choice)!)));
        yield return new("UpdateOptionSet, DisplayName", _ => new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Probe.Lbl2("F6d1 choice", "Choix f6d1") } },
            _ => UpdateChoice(new M.ChoiceSet { Name = Choice, DisplayName = Lbl2("F6d1 choice", "Choix f6d1") }));
        yield return new("UpdateOptionSet, an option unchanged", _ => new UpdateOptionSetRequest { OptionSet = ChoiceWithSdk(new OptionMetadata(Probe.Lbl2("One", "Un"), One)) },
            _ => UpdateChoice(ChoiceWith(Option(Lbl2("One", "Un"), One))));
        yield return new("UpdateOptionSet, an option relabelled", _ => new UpdateOptionSetRequest { OptionSet = ChoiceWithSdk(new OptionMetadata(Probe.Lbl("Uno"), One)) },
            _ => UpdateChoice(ChoiceWith(Option(Lbl("Uno"), One))));
        yield return new("UpdateOptionSet, a new option", _ => new UpdateOptionSetRequest { OptionSet = ChoiceWithSdk(new OptionMetadata(Probe.Lbl("Three"), 100000002)) },
            _ => UpdateChoice(ChoiceWith(Option(Lbl("Three"), 100000002))));
        yield return new("UpdateOptionSet, an option's colour only", _ => new UpdateOptionSetRequest { OptionSet = ChoiceWithSdk(new OptionMetadata(Probe.Lbl("Two"), Two) { Color = "#654321" }) },
            _ => UpdateChoice(ChoiceWith(new M.ChoiceOption { Label = Lbl("Two"), Value = Two, Color = "#654321" })));
        yield return new("UpdateOptionSet, a state option and a status option", _ => new UpdateOptionSetRequest { OptionSet = StateAndStatusSdk(Choice) },
            _ => UpdateChoice(StateAndStatus(Choice)));
        yield return new("UpdateOptionSet, a property the store does not apply (IsCustomizable)",
            _ => new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, IsCustomizable = new BooleanManagedProperty(false) } },
            _ => UpdateChoice(new M.ChoiceSet { Name = Choice, IsCustomizable = new M.ManagedFlag { Value = false } }));
        yield return new("UpdateOptionSet, a Boolean choice", _ => new UpdateOptionSetRequest { OptionSet = BooleanChoiceSdk() }, _ => UpdateChoice(BooleanChoice()));
        yield return new("UpdateOptionSet, OptionSet a text column", _ => Plain("UpdateOptionSet", ("OptionSet", Probe.TextColumn())), _ => Request("UpdateOptionSet", ("OptionSet", TextColumn())));
        yield return Same("UpdateOptionSet, OptionSet missing", Plain("UpdateOptionSet"), Request("UpdateOptionSet"));
        yield return new("UpdateOptionSet, an unknown choice", _ => new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = NoSuch } },
            _ => UpdateChoice(new M.ChoiceSet { Name = NoSuch }));

        // ---- the deletes
        yield return Same("DeleteRelationship, a relationship of the Customer column", new DeleteRelationshipRequest { Name = CustomerAccount },
            Request("DeleteRelationship", ("Name", CustomerAccount)));
        yield return Same("DeleteAttribute, the Customer column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = CustomerId },
            Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", CustomerId)));
        yield return Same("DeleteRelationship, the many-to-many", new DeleteRelationshipRequest { Name = ManyToMany }, Request("DeleteRelationship", ("Name", ManyToMany)));
        yield return Same("DeleteRelationship, the one-to-many", new DeleteRelationshipRequest { Name = OneToMany }, Request("DeleteRelationship", ("Name", OneToMany)));
        yield return deleteMemo;
        yield return deleteChoice;
        yield return Same("DeleteEntity, an unknown table", new DeleteEntityRequest { LogicalName = NoSuch }, Request("DeleteEntity", ("LogicalName", NoSuch)));
        yield return Same("DeleteEntity, a system table (account)", new DeleteEntityRequest { LogicalName = "account" }, Request("DeleteEntity", ("LogicalName", "account")));
        yield return Same("DeleteEntity, LogicalName missing", Plain("DeleteEntity"), Request("DeleteEntity"));
        yield return Same("DeleteAttribute, a system column (createdon)", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = "createdon" },
            Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", "createdon")));
        yield return Same("DeleteAttribute, an unknown column", new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = NoSuch },
            Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", NoSuch)));
        yield return Same("DeleteAttribute, EntityLogicalName missing", Plain("DeleteAttribute", ("LogicalName", Memo)), Request("DeleteAttribute", ("LogicalName", Memo)));
        yield return Same("DeleteRelationship, an unknown relationship", new DeleteRelationshipRequest { Name = NoSuch }, Request("DeleteRelationship", ("Name", NoSuch)));
        yield return Same("DeleteRelationship, Name missing", Plain("DeleteRelationship"), Request("DeleteRelationship"));
        yield return Same("DeleteOptionSet, an unknown choice", new DeleteOptionSetRequest { Name = NoSuch }, Request("DeleteOptionSet", ("Name", NoSuch)));
        yield return Same("deleteoptionset, the name in another casing", Plain("deleteoptionset", ("Name", NoSuch)), Request("deleteoptionset", ("Name", NoSuch)));
    }

    private static OptionSetMetadata StateAndStatusSdk(string? name) => new(new OptionMetadataCollection(
    [
        new StateOptionMetadata { Value = 7, DefaultStatus = 8, Label = Probe.Lbl("State") },
        new StatusOptionMetadata { Value = 8, State = 7, Label = Probe.Lbl("Status") },
    ]))
    {
        Name = name, IsGlobal = true, OptionSetType = OptionSetType.Picklist,
    };

    private static BooleanOptionSetMetadata BooleanChoiceSdk() =>
        new(new OptionMetadata(Probe.Lbl("Yes"), 1), new OptionMetadata(Probe.Lbl("No"), 0)) { Name = Choice, IsGlobal = true };

    /// <summary>
    /// One success of each message, in order, from the world as <see cref="WebApiMetadataWriteProbeTests.World.StandardAsync"/> leaves it
    /// and back to it (as <see cref="WebApiMetadataWriteProbeTests.Lifecycle"/>), with <c>SolutionUniqueName</c> on the creates and updates
    /// when <paramref name="solution"/> is given.
    /// </summary>
    private static IEnumerable<Case> Lifecycle(CoreScenarioKit kit, string? solution)
    {
        var sdk = Probe.Lifecycle(kit, solution).Select(c => c.Label).ToList();
        ModelRequest In(ModelRequest request) => solution is null ? request : request.With("SolutionUniqueName", solution);
        Func<Probe.World, OrganizationRequest> Sdk(int index) => _ => Probe.Lifecycle(kit, solution).ElementAt(index).Request;
        var models = new Func<Probe.World, ModelRequest>[]
        {
            _ => In(Request("CreateEntity", ("Entity", MadeTable()), ("PrimaryAttribute", Primary()))),
            _ => In(Request("CreateAttribute", ("EntityName", Base), ("Attribute", MemoColumn()))),
            _ => In(Request("CreateOneToMany", ("OneToManyRelationship", OneToManyRelationship()), ("Lookup", Lookup()))),
            _ => In(Request("CreateManyToMany", ("ManyToManyRelationship", ManyToManyRelationship()), ("IntersectEntitySchemaName", ManyToMany))),
            _ => In(Request("CreateCustomerRelationships", ("Lookup", CustomerLookup()),
                ("OneToManyRelationships", new[] { CustomerRelationship("account"), CustomerRelationship("contact") }))),
            _ => In(Request("CreateOptionSet", ("OptionSet", ChoiceSet()))),
            _ => In(Request("UpdateEntity", ("Entity", new M.TableDefinition { LogicalName = Base, DisplayName = Lbl(Changed(BaseTable(kit)?.DisplayName, "F6d1 base")) }))),
            _ => In(Request("UpdateAttribute", ("EntityName", Base),
                ("Attribute", new M.TextColumn { LogicalName = Text, DisplayName = Lbl(Changed(ColumnOf(kit, Text)?.DisplayName, "Text")) }))),
            _ => In(Request("UpdateOptionSet", ("OptionSet", new M.ChoiceSet { Name = Choice, DisplayName = Lbl(Changed(kit.Store.GetChoiceSet(Choice)?.DisplayName, "F6d1 choice")) }))),
            _ => Request("DeleteEntity", ("LogicalName", Made)),
            _ => Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", Memo)),
            _ => Request("DeleteRelationship", ("Name", ManyToMany)),
            _ => Request("DeleteOptionSet", ("Name", Choice)),
            _ => Request("DeleteRelationship", ("Name", OneToMany)),
            _ => Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", CustomerId)),
        };
        sdk.Should().HaveCount(models.Length);
        for (var i = 0; i < models.Length; i++) yield return new(sdk[i], Sdk(i), models[i]);
    }

    /// <summary>
    /// A caller's session: the creates and updates of <see cref="Lifecycle"/>, an update of the table created in the session, an update
    /// of the column created in it, then the deletes (S.2f6d1, Decision 9).
    /// </summary>
    private static IEnumerable<Case> SessionCases(CoreScenarioKit kit)
    {
        var lifecycle = Lifecycle(kit, null).ToList();
        foreach (var c in lifecycle.Take(9)) yield return c;
        yield return new("UpdateEntity of the table created in the session",
            _ => new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Made, DisplayName = Probe.Lbl("F6d1 made") } },
            _ => Request("UpdateEntity", ("Entity", new M.TableDefinition { LogicalName = Made, DisplayName = Lbl("F6d1 made") })));
        yield return new("UpdateAttribute of the column created in the session",
            _ => new UpdateAttributeRequest { EntityName = Base, Attribute = new MemoAttributeMetadata { LogicalName = Memo, DisplayName = Probe.Lbl("Memo") } },
            _ => Request("UpdateAttribute", ("EntityName", Base), ("Attribute", new M.MemoColumn { LogicalName = Memo, DisplayName = Lbl("Memo") })));
        foreach (var c in lifecycle.Skip(9)) yield return c with { Label = c.Label + ", in the session" };
    }

    /// <summary>The cases of the managed layers of <c>faults.txt</c> (<c>IsCustomizable</c> 0 on the table, the text column and the choice).</summary>
    private static IEnumerable<Case> ManagedCases()
    {
        yield return new("UpdateEntity, DisplayName", _ => new UpdateEntityRequest { Entity = new EntityMetadata { LogicalName = Base, DisplayName = Probe.Lbl("F6d1 base, managed") } },
            _ => Request("UpdateEntity", ("Entity", new M.TableDefinition { LogicalName = Base, DisplayName = Lbl("F6d1 base, managed") })));
        yield return new("UpdateAttribute, RequiredLevel ApplicationRequired", _ => new UpdateAttributeRequest
            {
                EntityName = Base,
                Attribute = new StringAttributeMetadata { LogicalName = Text, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.ApplicationRequired) },
            },
            _ => Request("UpdateAttribute", ("EntityName", Base), ("Attribute", new M.TextColumn { LogicalName = Text, RequiredLevel = Level(M.RequirementLevel.ApplicationRequired) })));
        yield return new("UpdateOptionSet, DisplayName", _ => new UpdateOptionSetRequest { OptionSet = new OptionSetMetadata { Name = Choice, DisplayName = Probe.Lbl("F6d1 choice, managed") } },
            _ => Request("UpdateOptionSet", ("OptionSet", new M.ChoiceSet { Name = Choice, DisplayName = Lbl("F6d1 choice, managed") })));
        yield return new("CreateAttribute on the table", _ => new CreateAttributeRequest { EntityName = Base, Attribute = Probe.MemoColumn() },
            _ => Request("CreateAttribute", ("EntityName", Base), ("Attribute", MemoColumn())));
        yield return new("CreateOneToMany to the table", _ => new CreateOneToManyRequest { OneToManyRelationship = Probe.OneToManyRelationship(), Lookup = Probe.Lookup() },
            _ => Request("CreateOneToMany", ("OneToManyRelationship", OneToManyRelationship()), ("Lookup", Lookup())));
        yield return new("DeleteAttribute of the layered column", _ => new DeleteAttributeRequest { EntityLogicalName = Base, LogicalName = Text },
            _ => Request("DeleteAttribute", ("EntityLogicalName", Base), ("LogicalName", Text)));
        yield return new("DeleteOptionSet", _ => new DeleteOptionSetRequest { Name = Choice }, _ => Request("DeleteOptionSet", ("Name", Choice)));
    }
}

/// <summary>Builders of the model requests of <see cref="MetadataWriteEntryTests"/>.</summary>
internal static class ModelRequestCopies
{
    /// <summary>A copy of <paramref name="request"/> with <paramref name="name"/> set to <paramref name="value"/> (in place when it is there, else last).</summary>
    public static Xrmd.Model.Messages.Request With(this Xrmd.Model.Messages.Request request, string name, object? value)
    {
        var copy = new Xrmd.Model.Messages.Request { Name = request.Name };
        foreach (var (key, v) in request.Parameters) copy.Parameters[key] = v;
        copy.Parameters[name] = value;
        return copy;
    }

    /// <summary>
    /// <paramref name="request"/> with the plain parameters (a Boolean, a number) of the typed SDK request <paramref name="typed"/> that it
    /// does not hold: the defaults a typed request sends, as CreateEntity's <c>HasActivities</c> and <c>HasNotes</c>.
    /// </summary>
    public static Xrmd.Model.Messages.Request WithTypedDefaults(this Xrmd.Model.Messages.Request request, OrganizationRequest typed)
    {
        var copy = new Xrmd.Model.Messages.Request { Name = request.Name };
        foreach (var (key, value) in request.Parameters) copy.Parameters[key] = value;
        foreach (var (key, value) in typed.Parameters)
            if (value is bool or int && !copy.Parameters.ContainsKey(key)) copy.Parameters[key] = value;
        return copy;
    }
}
