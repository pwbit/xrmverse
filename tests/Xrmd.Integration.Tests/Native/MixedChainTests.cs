using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// Microsoft SDK and native plug-ins on one chain (S.4b, Decisions 5 and 6): whatever the order of the kinds, a change, a nested
/// write, a failure and the shared variables of one kind are seen by the other. Each theory runs over the kinds of its two steps;
/// where both orders of one kind are listed too, they are the reference the mixed rows equal. Mixing exists only in an organization
/// on the Microsoft SDK.
/// </summary>
public sealed partial class NativePluginMicrosoftSdkTests
{
    private const string SdkNs = "Xrmd.TestPlugins.";

    /// <summary>The id the reference values of the shared value plug-ins carry.</summary>
    private const string ReferenceId = "00000000-0000-0000-0000-0000000000a1";

    private Guid? _sdkAssembly;

    [Fact]
    public async Task Kind_function_answers_microsoft_sdk_for_an_sdk_assembly()
    {
        var assembly = await AssemblyAsync("Xrmd.TestPlugins", PluginTestHelper.TestPluginBytes);

        var answer = await GetAsync($"pluginassemblies({assembly})/{KindFunction}()");

        answer["Kind"]!.GetValue<string>().Should().Be("MicrosoftSdk");
    }

    [Theory]
    [InlineData("sdk", "native")]
    [InlineData("native", "sdk")]
    [InlineData("sdk", "sdk")]
    [InlineData("native", "native")]
    public async Task Stage_20_change_of_the_first_is_seen_by_the_second(string first, string second)
    {
        await KindStepAsync(first, "SetAttributePlugin", "accountnumber=first", "StampDescription", "first", "Create", "account", 20, rank: 1);
        await KindStepAsync(second, "CopyAttributePlugin", "accountnumber=telephone1", "CopiesColumn", "accountnumber=telephone1",
            "Create", "account", 20, rank: 2);

        var id = await CreateAccountAsync("Mixed change " + first + " " + second);

        var expected = first == "sdk" ? "first" : "native first";
        var row = await ColumnsAsync(id, "accountnumber,telephone1");
        row["accountnumber"]!.GetValue<string>().Should().Be(expected);
        row["telephone1"]!.GetValue<string>().Should().Be(expected);
    }

    [Theory]
    [InlineData("sdk", "native")]
    [InlineData("native", "sdk")]
    [InlineData("sdk", "sdk")]
    [InlineData("native", "native")]
    public async Task Failure_of_the_second_rolls_back_the_first(string first, string second)
    {
        await EnsurePipeAsync();
        await KindStepAsync(first, "CreateRecordPlugin", TestEntities.PipeLog, "CreatesContact", null, "Create", "account", 40, rank: 1);
        await KindStepAsync(second, "ThrowPlugin", "invalid:refused: second", "Refuses", "second", "Create", "account", 40, rank: 2);
        var id = Guid.NewGuid();
        var name = "Mixed failure " + id.ToString("N");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "accounts", new JsonObject { ["accountid"] = id, ["name"] = name });

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var error = JsonNode.Parse(body)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("0x80040265");
        error["message"]!.GetValue<string>().Should().Be("refused: second");
        (await GetAsync($"accounts?$select=accountid&$filter=accountid eq {id}"))["value"]!.AsArray().Should().BeEmpty();
        (await ContactsNamedAsync(name)).Should().BeEmpty();
        (await PipeLogsAsync($"Create|40|1|{id}")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("sdk", "native")]
    [InlineData("native", "sdk")]
    public async Task Nested_write_fires_the_steps_of_the_other_kind(string writer, string stamper)
    {
        await KindStepAsync(writer, "SharedValuesPlugin", "createandread|jobtitle", "CreatesContact", null, "Create", "account", 40);
        await KindStepAsync(stamper, "SetAttributePlugin", "jobtitle=native nested", "StampDescription", "nested", "Create", "contact", 20);
        var name = "Mixed nested " + Guid.NewGuid().ToString("N");

        await CreateAccountAsync(name);

        var contacts = await ContactsNamedAsync(name, "jobtitle");
        contacts.Should().ContainSingle();
        contacts[0]!["jobtitle"]!.GetValue<string>().Should().Be("native nested");
    }

    [Theory]
    [InlineData("sdk")]
    [InlineData("native")]
    public async Task Native_stage_20_change_reaches_the_sdk_callers_record(string stamper)
    {
        // The SDK post step creates a contact through its service and stores in the account the jobtitle its own entity holds
        // once Create has returned.
        await SdkStepAsync("SharedValuesPlugin", "Create", "account", 40, config: "createandread|jobtitle");
        await KindStepAsync(stamper, "SetAttributePlugin", "jobtitle=native caller", "StampDescription", "caller", "Create", "contact", 20);

        var id = await CreateAccountAsync("Mixed caller " + Guid.NewGuid().ToString("N"));

        (await StampAsync(id)).Should().Be("native caller");
    }

    [Theory]
    [InlineData("sdk")]
    [InlineData("native")]
    public Task Shared_values_cross_between_kinds(string setter) => SharedValuesCrossAsync(setter, mode: 0);

    [Theory]
    [InlineData("sdk")]
    [InlineData("native")]
    public Task Shared_values_reach_an_asynchronous_step_of_the_other_kind(string setter) => SharedValuesCrossAsync(setter, mode: 1);

    [Fact]
    public async Task Sdk_only_shared_value_survives_a_native_step()
    {
        await EnsurePipeAsync();
        await SdkStepAsync("SharedValuesPlugin", "Create", "account", 20, rank: 1, config: "set");
        var native = await StepAsync("SharedValues", "Create", "account", 20, rank: 2, config: "read|s.sdkonly");
        await StepAsync("SharedValues", "Create", "account", 20, rank: 3, config: "set");
        await SdkStepAsync("SharedValuesPlugin", "Create", "account", 40, config: "read|s.sdkonly|" + TestEntities.PipeLog);

        var id = await CreateAccountAsync("Mixed sdk only " + Guid.NewGuid().ToString("N"));

        (await TracesAsync(native)).Should().ContainSingle().Which.Message.Should().Be("<none>", "a native step never sees the value");
        (await PipeLogsAsync($"Create|40|1|{id}")).Should().Equal("s.sdkonly=Int32[]:1,2");
    }

    [Fact]
    public async Task Last_writer_of_a_shared_key_wins_across_kinds()
    {
        await EnsurePipeAsync();
        var run = Guid.NewGuid().ToString("N")[..8];
        await SdkStepAsync("SharedVariablePlugin", "Create", "account", 20, rank: 1, config: $"set|k|sdk-{run}");
        await StepAsync("SharedValues", "Create", "account", 20, rank: 2, config: $"put|k|native-{run}");
        await SdkStepAsync("SharedVariablePlugin", "Create", "account", 40, config: "record|" + TestEntities.PipeLog + "|k");

        await CreateAccountAsync("Mixed last writer " + run);

        (await GetAsync($"{TestEntities.PipeLog}s?$select=pb_name&$filter=pb_name eq 'Create|40|1|native-{run}'"))["value"]!.AsArray()
            .Should().ContainSingle();
        (await GetAsync($"{TestEntities.PipeLog}s?$select=pb_name&$filter=pb_name eq 'Create|40|1|sdk-{run}'"))["value"]!.AsArray()
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Last_writer_of_a_shared_key_wins_with_its_kinds_type()
    {
        await EnsurePipeAsync();
        // The SDK step sets s.money to a Money, the native step then sets the same key to a choice.
        await SdkStepAsync("SharedValuesPlugin", "Create", "account", 20, rank: 1, config: "set");
        await StepAsync("SharedValues", "Create", "account", 20, rank: 2, config: "putchoice|s.money|3");
        await SdkStepAsync("SharedValuesPlugin", "Create", "account", 40, config: "read|s.money|" + TestEntities.PipeLog);

        var id = await CreateAccountAsync("Mixed typed last writer " + Guid.NewGuid().ToString("N"));

        (await PipeLogsAsync($"Create|40|1|{id}")).Should().Equal("s.money=OptionSetValue:3");
    }

    /// <summary>
    /// The values one kind sets at stage 20 as the other kind reads them at stage 40 (synchronous with <paramref name="mode"/> 0,
    /// asynchronous with 1): each value converted to the reader's type of it, and the value only SDK plug-ins have a type for
    /// absent for a native reader.
    /// </summary>
    private async Task SharedValuesCrossAsync(string setter, int mode)
    {
        await EnsurePipeAsync();
        Guid reader;
        if (setter == "sdk")
        {
            await SdkStepAsync("SharedValuesPlugin", "Create", "account", 20, config: "set");
            reader = await StepAsync("SharedValues", "Create", "account", 40, mode: mode, config: "read|s.");
        }
        else
        {
            await StepAsync("SharedValues", "Create", "account", 20, config: "set");
            reader = await SdkStepAsync("SharedValuesPlugin", "Create", "account", 40, mode: mode, config: "read|n.|" + TestEntities.PipeLog);
        }

        var id = await CreateAccountAsync("Mixed shared " + setter + " " + mode);
        if (mode == 1)
        {
            var job = await RunJobAsync(reader);
            ((int)job["statuscode"]!).Should().Be(30, job.ToJsonString());
        }

        if (setter == "sdk")
        {
            (await TracesAsync(reader)).Should().ContainSingle().Which.Message!.Split('\n').Should().Equal(
                "s.bool=Boolean:True",
                "s.choice=Choice:3",
                "s.choices=ChoiceList:1,2",
                "s.datetime=DateTime:2026-01-02T03:04:05.0000000Z",
                "s.decimal=Decimal:2.5",
                "s.double=Double:1.5",
                $"s.guid=Guid:{ReferenceId}",
                "s.int=Int32:7",
                "s.long=Int64:8",
                "s.money=Money:9.5",
                "s.record=Record:contact",
                $"s.ref=RecordRef:account/{ReferenceId}/r",
                $"s.refs=RecordRefList:account/{ReferenceId}/r",
                "s.string=String:a");
        }
        else
        {
            (await PipeLogsAsync($"Create|40|1|{id}")).Should().Equal(
                "n.bool=Boolean:True",
                "n.choice=OptionSetValue:3",
                "n.choices=OptionSetValueCollection:1,2",
                "n.datetime=DateTime:2026-01-02T03:04:05.0000000Z",
                "n.decimal=Decimal:2.5",
                "n.double=Double:1.5",
                $"n.guid=Guid:{ReferenceId}",
                "n.int=Int32:7",
                "n.long=Int64:8",
                "n.money=Money:9.5",
                "n.record=Entity:contact",
                $"n.ref=EntityReference:account/{ReferenceId}/r",
                $"n.refs=EntityReferenceCollection:account/{ReferenceId}/r",
                "n.string=String:a");
        }
    }

    [Fact]
    public async Task Sdk_main_operation_input_change_reaches_a_native_stage_40()
    {
        var type = await SdkTypeAsync("ChangeApiInputPlugin");
        await WithCustomApiAsync("xm_sdkinput", type, async () =>
        {
            var step = await UnboundStepAsync("LogsContext", "xm_sdkinput", 40, "input");

            var (status, body, _) = await SendAsync(HttpMethod.Post, "xm_sdkinput", new JsonObject { ["Text"] = "hi" });

            status.Should().Be(HttpStatusCode.OK, body);
            JsonNode.Parse(body)!["Echo"]!.GetValue<string>().Should().Be("changed:hi");
            (await TracesAsync(step)).Should().ContainSingle().Which.Message!.Split('\n').Should().Contain("input:Text=changed:hi");
            await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, $"sdkmessageprocessingsteps({step})", null);
        });
    }

    /// <summary>
    /// Registers a step of the SDK type <paramref name="sdkType"/> or of the native type <paramref name="nativeType"/>, by
    /// <paramref name="kind"/> (<c>sdk</c> or <c>native</c>), each with its configuration.
    /// </summary>
    private Task<Guid> KindStepAsync(string kind, string sdkType, string? sdkConfig, string nativeType, string? nativeConfig,
        string message, string table, int stage, int mode = 0, int rank = 1) =>
        kind == "sdk"
            ? SdkStepAsync(sdkType, message, table, stage, mode, rank, sdkConfig)
            : StepAsync(nativeType, message, table, stage, mode, rank, nativeConfig);

    /// <summary>Registers a step of the SDK type <paramref name="type"/> of <c>Xrmd.TestPlugins</c> (its name without the namespace).</summary>
    private async Task<Guid> SdkStepAsync(string type, string message, string table, int stage, int mode = 0, int rank = 1,
        string? config = null)
    {
        _sdkAssembly ??= await AssemblyAsync("Xrmd.TestPlugins", PluginTestHelper.TestPluginBytes);
        return await StepOfAsync(_sdkAssembly.Value, SdkNs + type, message, table, stage, mode, rank, config);
    }

    /// <summary>Registers the SDK type <paramref name="type"/> of <c>Xrmd.TestPlugins</c> (its name without the namespace) and returns its id.</summary>
    private async Task<Guid> SdkTypeAsync(string type)
    {
        _sdkAssembly ??= await AssemblyAsync("Xrmd.TestPlugins", PluginTestHelper.TestPluginBytes);
        return await CreateAsync("plugintypes", new JsonObject
        {
            ["typename"] = SdkNs + type, ["name"] = SdkNs + type + " " + Guid.NewGuid().ToString("N")[..8],
            ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({_sdkAssembly})",
        });
    }

    private Task EnsurePipeAsync() => TestEntities.EnsurePipeAsync(Fx.App.Services.GetRequiredService<IMetadataStore>());

    /// <summary>The lines (<c>pb_data</c> split at <c>;</c>) of the <c>pb_pipelog</c> rows named <paramref name="name"/>, all rows joined.</summary>
    private async Task<IReadOnlyList<string>> PipeLogsAsync(string name)
    {
        var rows = (await GetAsync($"{TestEntities.PipeLog}s?$select=pb_data&$filter=pb_name eq '{name}'"))["value"]!.AsArray();
        return rows.SelectMany(r => (r!["pb_data"]?.GetValue<string>() ?? "").Split(';')).ToList();
    }
}
