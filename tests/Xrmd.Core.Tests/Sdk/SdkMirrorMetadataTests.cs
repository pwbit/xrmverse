using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.Tests.Sdk;

/// <summary>
/// S.2e3c3b2b2, Task 3 (Decision 3): the metadata twins of the mirror, installed by the SDK adapters' module. Each response is built as
/// the boundary builds it: a model <see cref="Response"/> paired with its typed SDK response, then written out.
/// </summary>
public sealed class SdkMirrorMetadataTests
{
    /// <summary>The text of the refusal of a model metadata value when no converter is installed.</summary>
    private const string NoConverter =
        "The model metadata value 'TableDefinition' cannot cross the mirror: no metadata converter is installed (the SDK adapters install it).";

    private static (SdkMirror Mirror, Response Response, OrganizationResponse Typed) Out(string name, OrganizationResponse typed, string key,
        object value)
    {
        RuntimeHelpers.RunModuleConstructor(typeof(SdkMetadataBridge).Module.ModuleHandle);
        var mirror = new SdkMirror();
        var response = new Response { Name = name, Results = { [key] = value } };
        typed.ResponseName = name;
        mirror.Pair(response, typed);
        mirror.Out(response).Should().BeSameAs(typed);
        return (mirror, response, typed);
    }

    [Fact]
    public void Model_table_crosses_out_once_and_back_as_itself()
    {
        var table = new TableDefinition { LogicalName = "t", Attributes = [new TextColumn { LogicalName = "n" }] };
        var (mirror, response, typed) = Out("RetrieveEntity", new RetrieveEntityResponse(), "EntityMetadata", table);

        var entity = ((RetrieveEntityResponse)typed).EntityMetadata;
        entity.Should().BeOfType<EntityMetadata>();
        entity.LogicalName.Should().Be("t");
        entity.Attributes.Should().ContainSingle().Which.LogicalName.Should().Be("n");
        mirror.In(entity).Should().BeSameAs(table);

        var count = mirror.SyncCount;
        mirror.Out(response);
        typed.Results["EntityMetadata"].Should().BeSameAs(entity, "one bridge per value: a second Out gives the paired SDK value");
        mirror.SyncCount.Should().Be(count + 1, "only the response itself is written again");
    }

    [Fact]
    public void Model_arrays_cross_with_the_sdk_element_types()
    {
        var (_, _, entities) = Out("RetrieveAllEntities", new RetrieveAllEntitiesResponse(), "EntityMetadata",
            new[] { new TableDefinition { LogicalName = "a" }, new TableDefinition { LogicalName = "b" } });
        entities.Results["EntityMetadata"].Should().BeOfType<EntityMetadata[]>()
            .Which.Select(e => e.LogicalName).Should().Equal("a", "b");

        var (_, _, optionSets) = Out("RetrieveAllOptionSets", new RetrieveAllOptionSetsResponse(), "OptionSetMetadata",
            new ChoiceSetBase[] { new ChoiceSet { Name = "o" } });
        optionSets.Results["OptionSetMetadata"].Should().BeOfType<OptionSetMetadataBase[]>()
            .Which.Should().ContainSingle().Which.Should().BeOfType<OptionSetMetadata>().Which.Name.Should().Be("o");

        var (_, _, attribute) = Out("RetrieveAttribute", new RetrieveAttributeResponse(), "AttributeMetadata",
            new TextColumn { LogicalName = "n" });
        attribute.Results["AttributeMetadata"].Should().BeAssignableTo<AttributeMetadata>().Which.LogicalName.Should().Be("n");

        var (_, _, relationship) = Out("RetrieveRelationship", new RetrieveRelationshipResponse(), "RelationshipMetadata",
            new ManyToManyRelationship { SchemaName = "r" });
        relationship.Results["RelationshipMetadata"].Should().BeOfType<ManyToManyRelationshipMetadata>()
            .Which.SchemaName.Should().Be("r");
    }

    [Fact]
    public void Marked_column_crosses_with_its_nulls()
    {
        var column = new TextColumn { LogicalName = "n", AttributeType = null };
        EmptiedSettings.Mark(column, ["AttributeType"]);
        var (_, _, marked) = Out("RetrieveAttribute", new RetrieveAttributeResponse(), "AttributeMetadata", column);
        ((RetrieveAttributeResponse)marked).AttributeMetadata.AttributeType.Should().BeNull("the mark crosses with the read's own instance");

        EmptiedSettings.Mark(column, []);
        var (_, _, unmarked) = Out("RetrieveAttribute", new RetrieveAttributeResponse(), "AttributeMetadata", column);
        ((RetrieveAttributeResponse)unmarked).AttributeMetadata.AttributeType.Should().Be(AttributeTypeCode.String,
            "an unmarked null takes the constructor's default");
    }

    /// <summary>
    /// The emptied settings of the probes (<c>edge-emptied.txt</c>: <c>AttributeType</c> and <c>AttributeTypeName</c> of
    /// <c>new_crgtracked.new_name</c>, <c>IsValidForCreate</c> and <c>IsValidForUpdate</c> of <c>new_crgfile.new_doc</c>), marked as
    /// <c>ExportedSettings</c> marks them, stay null on the columns of a table crossing out; <c>createdon</c> keeps its defaults.
    /// </summary>
    [Fact]
    public void Marked_columns_of_a_table_cross_with_their_nulls()
    {
        var name = new TextColumn { LogicalName = "new_name", AttributeType = null, AttributeTypeName = null };
        EmptiedSettings.Mark(name, ["AttributeType", "AttributeTypeName"]);
        var doc = new FileColumn { LogicalName = "new_doc", IsValidForCreate = null, IsValidForUpdate = null };
        EmptiedSettings.Mark(doc, ["IsValidForCreate", "IsValidForUpdate"]);
        var createdOn = new DateTimeColumn { LogicalName = "createdon", AttributeType = null };
        var table = new TableDefinition { LogicalName = "new_crgtracked", Attributes = [name, doc, createdOn] };

        var (_, _, typed) = Out("RetrieveEntity", new RetrieveEntityResponse(), "EntityMetadata", table);

        var attributes = ((RetrieveEntityResponse)typed).EntityMetadata.Attributes;
        attributes[0].AttributeType.Should().BeNull();
        attributes[0].AttributeTypeName.Should().BeNull();
        attributes[1].AttributeType.Should().Be(AttributeTypeCode.Virtual);
        attributes[1].IsValidForCreate.Should().BeNull();
        attributes[1].IsValidForUpdate.Should().BeNull();
        attributes[2].AttributeType.Should().Be(AttributeTypeCode.DateTime, "an unmarked null takes the constructor's default");
    }

    [Fact]
    public void Unpaired_sdk_metadata_is_its_own_twin()
    {
        var mirror = new SdkMirror();
        var e = new EntityMetadata { LogicalName = "t" };
        var a = new StringAttributeMetadata { LogicalName = "n" };
        var sdk = new CreateEntityRequest { Entity = e, PrimaryAttribute = a };

        var model = mirror.In(sdk)!;
        model.Parameters["Entity"].Should().BeSameAs(e);
        model.Parameters["PrimaryAttribute"].Should().BeSameAs(a);

        var back = (CreateEntityRequest)mirror.Out(model)!;
        back.Should().BeSameAs(sdk);
        back.Entity.Should().BeSameAs(e);
        back.PrimaryAttribute.Should().BeSameAs(a);
    }

    [Fact]
    public void Entity_filters_cross_by_value()
    {
        var mirror = new SdkMirror();
        var sdk = new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Attributes | EntityFilters.Relationships };
        var boxed = sdk.Parameters["EntityFilters"];

        var model = mirror.In(sdk)!;
        model.Parameters["EntityFilters"].Should().Be(MetadataFilters.Attributes | MetadataFilters.Relationships)
            .And.BeOfType<MetadataFilters>();
        mirror.Out(model);
        ReferenceEquals(sdk.Parameters["EntityFilters"], boxed).Should().BeTrue("the slot keeps its boxed instance");

        var undefined = new OrganizationRequest("RetrieveAllEntities") { ["EntityFilters"] = (EntityFilters)64 };
        mirror.In(undefined)!.Parameters["EntityFilters"].Should().Be((MetadataFilters)64).And.BeOfType<MetadataFilters>();

        var fresh = mirror.Out(new Request { Name = "RetrieveAllEntities", Parameters = { ["EntityFilters"] = MetadataFilters.All } })!;
        fresh.Parameters["EntityFilters"].Should().Be(EntityFilters.All).And.BeOfType<EntityFilters>();

        var number = new OrganizationRequest("RetrieveAllEntities") { ["EntityFilters"] = 2 };
        mirror.In(number)!.Parameters["EntityFilters"].Should().Be(2).And.BeOfType<int>();
    }

    [Fact]
    public void Model_metadata_without_a_hook_is_refused()
    {
        var mirror = new SdkMirror();
        var response = new Response { Name = "RetrieveEntity", Results = { ["EntityMetadata"] = new TableDefinition { LogicalName = "t" } } };
        mirror.Pair(response, new RetrieveEntityResponse { ResponseName = "RetrieveEntity" });

        using (MetadataTwins.Suspend())
        {
            var act = () => mirror.Out(response);
            act.Should().Throw<InvalidOperationException>().WithMessage(NoConverter);
        }
    }

    [Fact]
    public void Metadata_module_installs_the_hook()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(SdkMetadataBridge).Module.ModuleHandle);
        var mirror = new SdkMirror();
        var response = new Response { Name = "RetrieveEntity", Results = { ["EntityMetadata"] = new TableDefinition { LogicalName = "t" } } };
        var typed = new RetrieveEntityResponse { ResponseName = "RetrieveEntity" };
        mirror.Pair(response, typed);
        mirror.Out(response);
        typed.Results["EntityMetadata"].Should().BeOfType<EntityMetadata>("the module installed the bridge's converter");

        var act = () => MetadataTwins.Install(model => model);
        act.Should().Throw<InvalidOperationException>("one converter is installed");
    }

    /// <summary>The name the mirror finds the installer by is the bridge, and the bridge's module initializer installs the converter.</summary>
    [Fact]
    public void Mirror_finds_the_metadata_installer_by_name()
    {
        Type.GetType(MetadataTwins.Installer).Should().Be(typeof(SdkMetadataBridge));

        var initializer = typeof(SdkMetadataBridge).GetMethod("InstallMirrorTwins", BindingFlags.NonPublic | BindingFlags.Static);
        initializer.Should().NotBeNull();
        initializer!.IsDefined(typeof(ModuleInitializerAttribute), inherit: false).Should().BeTrue();
        initializer.Module.Should().BeSameAs(typeof(SdkMetadataBridge).Module);
    }

    /// <summary>
    /// The hook names no SDK type and holds only BCL or own statics, so touching it (the module initializer of the bridge's module
    /// does) never loads the Microsoft SDK.
    /// </summary>
    [Fact]
    public void Metadata_twins_hook_names_no_sdk_type()
    {
        var root = FindRepoRoot();
        var text = File.ReadAllText(Path.Combine(root, "src", "Xrmd.Abstractions", "Sdk", "MetadataTwins.cs"));
        text.Should().NotContain("Microsoft.", "the hook must load without the SDK");

        var types = new[] { typeof(MetadataTwins) }.Concat(typeof(MetadataTwins).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public));
        foreach (var type in types)
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                         | BindingFlags.DeclaredOnly))
                IsBclOrOwn(field.FieldType).Should().BeTrue("{0}.{1} is a BCL or own type, not {2}", type.Name, field.Name, field.FieldType);
        }

        static bool IsBclOrOwn(Type t) =>
            t.Assembly == typeof(MetadataTwins).Assembly
            || (t.Assembly == typeof(object).Assembly || t.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
            && (!t.IsGenericType || t.GetGenericArguments().All(IsBclOrOwn));
    }

    /// <summary>
    /// The module initializer of the bridge's module touches the hook only, never <see cref="SdkMirror"/> (whose static constructor
    /// loads the SDK): every method and field its body references belongs to the hook, the bridge (its converter and the compiler's
    /// delegate cache) or the delegate type.
    /// </summary>
    [Fact]
    public void Metadata_module_initializer_references_only_the_hook()
    {
        var initializer = typeof(SdkMetadataBridge).GetMethod("InstallMirrorTwins", BindingFlags.NonPublic | BindingFlags.Static)!;
        var members = ReferencedMembers(initializer);

        members.Should().Contain(m => m.DeclaringType == typeof(MetadataTwins) && m.Name == nameof(MetadataTwins.Install));
        members.Should().OnlyContain(m => m.DeclaringType == typeof(MetadataTwins) || m.DeclaringType == typeof(Func<object, object>)
            || m.DeclaringType == typeof(SdkMetadataBridge) || m.DeclaringType!.DeclaringType == typeof(SdkMetadataBridge),
            "the initializer must not touch SdkMirror or any SDK type");
        members.Should().NotContain(m => m.DeclaringType == typeof(SdkMirror));
    }

    /// <summary>
    /// Run for real: in a fresh load context, running the module initializer of the bridge's module installs the converter without
    /// loading the Microsoft SDK (it would load into that context, from the test's output folder, if anything needed it).
    /// </summary>
    [Fact]
    public void Metadata_module_initializer_does_not_load_the_sdk()
    {
        var context = new BinFolderContext();
        try
        {
            var metadata = context.LoadFromAssemblyName(typeof(SdkMetadataBridge).Assembly.GetName());
            RuntimeHelpers.RunModuleConstructor(metadata.ManifestModule.ModuleHandle);

            context.Assemblies.Select(a => a.GetName().Name).Should().Contain("Xrmd.Abstractions")
                .And.NotContain(n => n!.StartsWith("Microsoft.Xrm", StringComparison.Ordinal) || n.StartsWith("Microsoft.Crm", StringComparison.Ordinal)
                    || n.StartsWith("Microsoft.PowerPlatform", StringComparison.Ordinal));
            var hook = context.Assemblies.Single(a => a.GetName().Name == "Xrmd.Abstractions").GetType(typeof(MetadataTwins).FullName!)!;
            hook.GetField("_converter", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null).Should().NotBeNull("the module installed it");
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>A collectible context that loads every assembly found in the test's output folder itself (the framework from the default).</summary>
    private sealed class BinFolderContext() : AssemblyLoadContext("metadata-module-probe", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    /// <summary>The methods and fields an IL body references (call, ldftn, newobj, ldsfld, stsfld and the other token operands).</summary>
    private static List<MemberInfo> ReferencedMembers(MethodInfo method)
    {
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        var oneByte = new Dictionary<short, OpCode>();
        var twoByte = new Dictionary<short, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)f.GetValue(null)!;
            (op.Size == 1 ? oneByte : twoByte)[op.Value] = op;
        }
        var members = new List<MemberInfo>();
        for (var i = 0; i < il.Length;)
        {
            var op = il[i] == 0xFE ? twoByte[unchecked((short)(0xFE00 | il[i + 1]))] : oneByte[il[i]];
            i += op.Size;
            switch (op.OperandType)
            {
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok:
                    members.Add(method.Module.ResolveMember(BitConverter.ToInt32(il, i))!);
                    i += 4;
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    i += 8;
                    break;
                case OperandType.InlineSwitch:
                    i += 4 + 4 * BitConverter.ToInt32(il, i);
                    break;
                default:
                    i += 4;
                    break;
            }
        }
        return members;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
