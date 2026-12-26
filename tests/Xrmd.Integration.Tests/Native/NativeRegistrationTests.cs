using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions.Sdk;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// Native plug-in assemblies and their types register through the Web API in both kinds of organization, with the native rules
/// (S.4a, Decisions 7 and 8); plug-in assemblies built on the Microsoft SDK are still refused in an organization on the xrmverse SDK
/// and still register in one on the Microsoft SDK.
/// </summary>
[Collection("xrmd")]
public sealed class NativeRegistrationTests(XrmdFixture fx, NativeSdkFreeApp sdkFree) : IClassFixture<NativeSdkFreeApp>, IAsyncLifetime
{
    private const string Standard = "standard";
    private const string None = "none";
    private const string AssemblyName = "Xrmd.TestPlugins.Native";
    private const string Ns = "Xrmd.TestPlugins.Native.";
    private const string InvalidArgumentHex = "0x80040203";
    private const string FeatureNotAvailableHex = "0x80090900";

    public static TheoryData<string> Kinds() => [Standard, None];

    public async Task InitializeAsync()
    {
        await PluginTestHelper.ClearAsync(fx);
        await sdkFree.ClearAsync(fx);
    }

    public async Task DisposeAsync()
    {
        await PluginTestHelper.ClearAsync(fx);
        await sdkFree.ClearAsync(fx);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Native_assembly_and_types_register(string kind)
    {
        var client = await ClientAsync(kind);

        var assemblyId = await RegisterNativeAssemblyAsync(client);
        var row = await GetSingleAsync(client, $"pluginassemblies({assemblyId})?$select=name,version");
        row["name"]!.GetValue<string>().Should().Be(AssemblyName);
        row["version"]!.GetValue<string>().Should().Be("1.0.0.0");

        var typeId = Guid.NewGuid();
        var res = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(typeId, assemblyId, Ns + "StampDescription"));
        res.StatusCode.Should().Be(HttpStatusCode.NoContent, await res.Content.ReadAsStringAsync());
        var type = await GetSingleAsync(client, $"plugintypes({typeId})?$select=typename,isworkflowactivity");
        type["typename"]!.GetValue<string>().Should().Be(Ns + "StampDescription");
        type["isworkflowactivity"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Type_without_constructor_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var assemblyId = await RegisterNativeAssemblyAsync(client);

        await ShouldBeRefusedAsync(client, assemblyId, Type(Guid.NewGuid(), assemblyId, Ns + "NoConstructor"),
            $"Plug-in type '{Ns}NoConstructor' in assembly '{AssemblyName}' has no public parameterless constructor: " +
            "a native plug-in reads its configuration from PluginContext.Configuration.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Type_that_is_not_a_plugin_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var assemblyId = await RegisterNativeAssemblyAsync(client);

        foreach (var name in new[] { Ns + "NotAPlugin", Ns + "AbstractBase", Ns + "NoSuchType" })
            await ShouldBeRefusedAsync(client, assemblyId, Type(Guid.NewGuid(), assemblyId, name),
                $"Plug-in type '{name}' was not found in assembly '{AssemblyName}' or does not implement Xrmd.Plugins.IXrmPlugin.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Workflow_activity_flag_on_a_native_type_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var assemblyId = await RegisterNativeAssemblyAsync(client);
        var body = Type(Guid.NewGuid(), assemblyId, Ns + "StampDescription");
        body["isworkflowactivity"] = true;

        await ShouldBeRefusedAsync(client, assemblyId, body, "A native plug-in assembly has no custom workflow activities.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Native_assembly_that_also_references_the_sdk_is_refused(string kind)
    {
        var client = await ClientAsync(kind);

        await ShouldBeAnAssemblyRefusalAsync(client, PluginTestHelper.NativeSdkPluginBytes, "Xrmd.TestPlugins.NativeSdk",
            "The assembly 'Xrmd.TestPlugins.NativeSdk' references Xrmd.Plugins and the Microsoft SDK (Microsoft.Xrm.Sdk): " +
            "a plug-in assembly is built on one of them only.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Native_assembly_built_against_another_major_is_refused(string kind)
    {
        var client = await ClientAsync(kind);

        foreach (var version in new[] { new Version(2, 0, 0, 0), new Version(0, 9, 0, 0) })
            await ShouldBeAnAssemblyRefusalAsync(client,
                Xrmd.Pipeline.Tests.Native.CraftedAssembly.WithPluginsVersion(PluginTestHelper.NativePluginBytes, version), AssemblyName,
                $"The assembly '{AssemblyName}' is built against Xrmd.Plugins {version}; " +
                "this server accepts plug-ins built against Xrmd.Plugins 1.x.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Native_assembly_whose_types_cannot_be_read_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var crafted = new Xrmd.Pipeline.Tests.Native.CraftedAssembly();
        var type = crafted.AddClass("Self", System.Reflection.TypeAttributes.NestedPublic, implements: true);
        crafted.Nest(type, type);

        await ShouldBeAnAssemblyRefusalAsync(client, crafted.ToBytes(), "Crafted",
            "The assembly content is not a valid plug-in assembly.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Native_assembly_with_a_cyclic_generic_base_chain_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var content = Xrmd.Pipeline.Tests.Native.CraftedAssembly.CyclicChain(Xrmd.Pipeline.Tests.Native.CraftedAssembly.BaseForm.GenericInstance);

        await ShouldBeAnAssemblyRefusalAsync(client, content, "Crafted", "The assembly content is not a valid plug-in assembly.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Doctor_checks_a_native_assembly(string kind)
    {
        var client = await ClientAsync(kind);
        await RegisterNativeAssemblyAsync(client);

        var res = await SendAsync(client, HttpMethod.Get, "/admin/doctor");
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var check = JsonNode.Parse(text)!["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "pluginAssembly:" + AssemblyName)!;
        check["status"]!.GetValue<string>().Should().Be("ok", check.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Doctor_names_a_missing_dependency_of_a_native_assembly(string kind)
    {
        var client = await ClientAsync(kind);
        var crafted = new Xrmd.Pipeline.Tests.Native.CraftedAssembly();
        crafted.AddClass("Plugin", implements: true, constructor: true);
        crafted.AddReference("Xrmd.TestMissingDependency");
        var assemblyId = Guid.NewGuid();
        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(assemblyId, crafted.ToBytes()));
        res.StatusCode.Should().Be(HttpStatusCode.NoContent, await res.Content.ReadAsStringAsync());
        var type = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(Guid.NewGuid(), assemblyId, "Crafted.Plugin"));
        type.StatusCode.Should().Be(HttpStatusCode.NoContent, await type.Content.ReadAsStringAsync());

        var doctor = await SendAsync(client, HttpMethod.Get, "/admin/doctor");
        var text = await doctor.Content.ReadAsStringAsync();
        doctor.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var check = JsonNode.Parse(text)!["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "pluginAssembly:Crafted")!;
        check["status"]!.GetValue<string>().Should().Be("error", check.ToJsonString());
        check["detail"]!.GetValue<string>().Should().Be("Xrmd.TestMissingDependency", check.ToJsonString());
    }

    [Fact]
    public async Task Crafted_sdk_assembly_with_a_cyclic_base_chain_is_refused()
    {
        var client = await ClientAsync(Standard);
        var crafted = new Xrmd.Pipeline.Tests.Native.CraftedAssembly(sdk: true);
        var first = crafted.NextRow;
        crafted.AddClass("First", baseRow: first + 1, implements: true, constructor: true);
        crafted.AddClass("Second", baseRow: first, implements: true, constructor: true);

        await ShouldBeAnAssemblyRefusalAsync(client, crafted.ToBytes(), "Crafted",
            "The assembly content is not a valid plug-in assembly.");
        var whoAmI = await SendAsync(client, HttpMethod.Get, "WhoAmI");
        whoAmI.StatusCode.Should().Be(HttpStatusCode.OK, await whoAmI.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Crafted_sdk_assembly_with_a_cyclic_generic_base_chain_is_refused()
    {
        var client = await ClientAsync(Standard);
        var content = Xrmd.Pipeline.Tests.Native.CraftedAssembly.CyclicChain(Xrmd.Pipeline.Tests.Native.CraftedAssembly.BaseForm.GenericInstance,
            sdk: true);

        await ShouldBeAnAssemblyRefusalAsync(client, content, "Crafted", "The assembly content is not a valid plug-in assembly.");
        var whoAmI = await SendAsync(client, HttpMethod.Get, "WhoAmI");
        whoAmI.StatusCode.Should().Be(HttpStatusCode.OK, await whoAmI.Content.ReadAsStringAsync());
    }

    /// <summary>Each kind of organization with each way metadata can write a base class that compilers do not emit.</summary>
    public static TheoryData<string, string> KindsAndOtherBaseForms()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { Standard, None })
            foreach (var form in Xrmd.Pipeline.Tests.Native.CraftedAssembly.RefusedForms)
                data.Add(kind, form.ToString());
        return data;
    }

    [Theory]
    [MemberData(nameof(KindsAndOtherBaseForms))]
    public async Task Native_assembly_with_a_base_class_in_a_form_compilers_do_not_emit_is_refused(string kind, string formName)
    {
        var client = await ClientAsync(kind);
        var form = Enum.Parse<Xrmd.Pipeline.Tests.Native.CraftedAssembly.BaseForm>(formName);
        var content = Xrmd.Pipeline.Tests.Native.CraftedAssembly.LeafChain(2, form);

        await ShouldBeAnAssemblyRefusalAsync(client, content, "Crafted", "The assembly content is not a valid plug-in assembly.");
    }

    [Theory]
    [MemberData(nameof(OtherBaseForms))]
    public async Task Crafted_sdk_assembly_with_a_base_class_in_a_form_compilers_do_not_emit_is_refused(string formName)
    {
        var client = await ClientAsync(Standard);
        var form = Enum.Parse<Xrmd.Pipeline.Tests.Native.CraftedAssembly.BaseForm>(formName);
        var content = Xrmd.Pipeline.Tests.Native.CraftedAssembly.LeafChain(2, form, sdk: true);

        await ShouldBeAnAssemblyRefusalAsync(client, content, "Crafted", "The assembly content is not a valid plug-in assembly.");
    }

    public static TheoryData<string> OtherBaseForms() =>
        [.. Xrmd.Pipeline.Tests.Native.CraftedAssembly.RefusedForms.Select(f => f.ToString())];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Assembly_with_an_unreadable_culture_is_refused(string kind)
    {
        var client = await ClientAsync(kind);
        var content = Xrmd.Pipeline.Tests.Native.CraftedAssembly.WithUnreadableCulture(PluginTestHelper.NativePluginBytes);

        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(Guid.NewGuid(), content));
        var notAnAssembly = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(Guid.NewGuid(), [1, 2, 3]));

        // The answer of content that is not an assembly, in each kind of organization.
        var text = await res.Content.ReadAsStringAsync();
        var expected = await notAnAssembly.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        notAnAssembly.StatusCode.Should().Be(HttpStatusCode.BadRequest, expected);
        var error = JsonNode.Parse(text)!["error"]!;
        var expectedError = JsonNode.Parse(expected)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be(expectedError["code"]!.GetValue<string>());
        error["message"]!.GetValue<string>().Should().Be(expectedError["message"]!.GetValue<string>());
        if (kind == Standard)
        {
            error["code"]!.GetValue<string>().Should().Be(InvalidArgumentHex);
            error["message"]!.GetValue<string>().Should().Be("The assembly content is not a valid plug-in assembly.");
        }

        (await ListAsync(client, $"pluginassemblies?$select=name&$filter=name eq '{AssemblyName}'")).Should().BeEmpty();
    }

    [Fact]
    public async Task Sdk_assembly_is_still_refused()
    {
        var client = await ClientAsync(None);

        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(Guid.NewGuid(), PluginTestHelper.TestPluginBytes));

        await ShouldBeTheSdkRefusalAsync(res);
        (await ListAsync(client, "pluginassemblies?$select=name")).Should().BeEmpty();
    }

    [Fact]
    public async Task Replacing_native_content_with_sdk_content_is_refused()
    {
        var client = await ClientAsync(None);
        var assemblyId = await RegisterNativeAssemblyAsync(client);
        var before = await GetSingleAsync(client, $"pluginassemblies({assemblyId})?$select=content,version");

        var res = await SendAsync(client, HttpMethod.Patch, $"pluginassemblies({assemblyId})", new JsonObject
        {
            ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes),
        });

        await ShouldBeTheSdkRefusalAsync(res);
        var after = await GetSingleAsync(client, $"pluginassemblies({assemblyId})?$select=content,version");
        after["content"]!.GetValue<string>().Should().Be(before["content"]!.GetValue<string>());
        after["version"]!.GetValue<string>().Should().Be("1.0.0.0");
    }

    [Fact]
    public async Task Update_of_a_native_assembly_without_content_passes()
    {
        var client = await ClientAsync(None);
        var assemblyId = await RegisterNativeAssemblyAsync(client);

        var res = await SendAsync(client, HttpMethod.Patch, $"pluginassemblies({assemblyId})", new JsonObject { ["description"] = "native" });

        res.StatusCode.Should().Be(HttpStatusCode.NoContent, await res.Content.ReadAsStringAsync());
        (await GetSingleAsync(client, $"pluginassemblies({assemblyId})?$select=description"))["description"]!.GetValue<string>()
            .Should().Be("native");
    }

    [Fact]
    public async Task Type_in_a_missing_assembly_is_refused()
    {
        var client = await ClientAsync(None);
        var missing = Guid.NewGuid();

        var unnamed = await SendAsync(client, HttpMethod.Post, "plugintypes", new JsonObject { ["typename"] = Ns + "StampDescription" });
        var named = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(Guid.NewGuid(), missing, Ns + "StampDescription"));

        await ShouldBeTheSdkRefusalAsync(unnamed);
        // A bind to an assembly that does not exist is answered 404, as before.
        var text = await named.Content.ReadAsStringAsync();
        named.StatusCode.Should().Be(HttpStatusCode.NotFound, text);
        JsonNode.Parse(text)!["error"]!["message"]!.GetValue<string>().Should().Be($"pluginassembly With Id = {missing} Does Not Exist");
        (await ListAsync(client, "plugintypes?$select=typename")).Should().BeEmpty();
    }

    [Fact]
    public async Task Type_in_an_assembly_without_content_is_refused()
    {
        var client = await ClientAsync(None);
        var assemblyId = await StoreAssemblyAsync(null);

        var res = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(Guid.NewGuid(), assemblyId, Ns + "StampDescription"));

        await ShouldBeTheSdkRefusalAsync(res);
        (await ListAsync(client, $"plugintypes?$select=typename&$filter=_pluginassemblyid_value eq {assemblyId}")).Should().BeEmpty();
    }

    [Fact]
    public async Task Type_in_an_sdk_assembly_is_refused()
    {
        var client = await ClientAsync(None);
        var assemblyId = await StoreAssemblyAsync(PluginTestHelper.TestPluginBytes);

        foreach (var name in new[] { "Xrmd.TestPlugins.SetAttributePlugin", "Xrmd.TestPlugins.NoSuchType", "" })
        {
            var res = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(Guid.NewGuid(), assemblyId, name));
            await ShouldBeTheSdkRefusalAsync(res);
        }

        (await ListAsync(client, $"plugintypes?$select=typename&$filter=_pluginassemblyid_value eq {assemblyId}")).Should().BeEmpty();
    }

    [Fact]
    public async Task Sdk_assembly_still_registers()
    {
        var client = await ClientAsync(Standard);
        var assemblyId = Guid.NewGuid();

        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(assemblyId, PluginTestHelper.TestPluginBytes));
        res.StatusCode.Should().Be(HttpStatusCode.NoContent, await res.Content.ReadAsStringAsync());
        var type = await SendAsync(client, HttpMethod.Post, "plugintypes", Type(Guid.NewGuid(), assemblyId, "Xrmd.TestPlugins.SetAttributePlugin"));

        type.StatusCode.Should().Be(HttpStatusCode.NoContent, await type.Content.ReadAsStringAsync());
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private async Task<HttpClient> ClientAsync(string kind) => kind == None ? await sdkFree.ClientAsync(fx) : fx.Client;

    private static JsonObject Assembly(Guid id, byte[] content) => new()
    {
        ["pluginassemblyid"] = id.ToString(),
        ["content"] = Convert.ToBase64String(content),
        ["sourcetype"] = 0,
        ["isolationmode"] = 2,
    };

    private static JsonObject Type(Guid id, Guid assemblyId, string typeName) => new()
    {
        ["plugintypeid"] = id.ToString(),
        ["typename"] = typeName,
        ["name"] = typeName,
        ["pluginassemblyid@odata.bind"] = $"/pluginassemblies({assemblyId})",
    };

    private async Task<Guid> RegisterNativeAssemblyAsync(HttpClient client)
    {
        var id = Guid.NewGuid();
        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(id, PluginTestHelper.NativePluginBytes));
        res.StatusCode.Should().Be(HttpStatusCode.NoContent, await res.Content.ReadAsStringAsync());
        return id;
    }

    /// <summary>
    /// A pluginassembly row inserted directly into the database of the organization on the xrmverse SDK (as one stored before the
    /// organization's kind changed); <paramref name="content"/> null stores none.
    /// </summary>
    private async Task<Guid> StoreAssemblyAsync(byte[]? content)
    {
        var app = await sdkFree.AppAsync(fx);
        var id = Guid.NewGuid();
        await using var conn = await TestProvider.OpenAsync(app.Services.GetRequiredService<IConfiguration>().GetConnectionString("Org")!);
        await using var cmd = TestSql.Command(conn,
            "INSERT INTO data.pluginassembly (pluginassemblyid, name, content) VALUES (@id, @name, @content)",
            ("@id", id), ("@name", "Stored " + id.ToString("N")[..8]), ("@content", content is null ? null : Convert.ToBase64String(content)));
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task ShouldBeRefusedAsync(HttpClient client, Guid assemblyId, JsonObject body, string message)
    {
        var res = await SendAsync(client, HttpMethod.Post, "plugintypes", body);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonNode.Parse(text)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be(InvalidArgumentHex);
        error["message"]!.GetValue<string>().Should().Be(message);
        (await ListAsync(client, $"plugintypes?$select=typename&$filter=_pluginassemblyid_value eq {assemblyId}")).Should().BeEmpty();
    }

    /// <summary>A pluginassembly Create of <paramref name="content"/> is refused (400) with <paramref name="message"/> and writes nothing.</summary>
    private async Task ShouldBeAnAssemblyRefusalAsync(HttpClient client, byte[] content, string name, string message)
    {
        var res = await SendAsync(client, HttpMethod.Post, "pluginassemblies", Assembly(Guid.NewGuid(), content));
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonNode.Parse(text)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be(InvalidArgumentHex);
        error["message"]!.GetValue<string>().Should().Be(message);
        (await ListAsync(client, $"pluginassemblies?$select=name&$filter=name eq '{name}'")).Should().BeEmpty();
    }

    private static async Task ShouldBeTheSdkRefusalAsync(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonNode.Parse(text)!["error"]!;
        error["code"]!.GetValue<string>().Should().Be(FeatureNotAvailableHex);
        error["message"]!.GetValue<string>().Should().Be(SdkFreeMessages.PluginAssembly);
    }

    private async Task<JsonObject> GetSingleAsync(HttpClient client, string path)
    {
        var res = await SendAsync(client, HttpMethod.Get, path);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<JsonArray> ListAsync(HttpClient client, string path) => (await GetSingleAsync(client, path))["value"]!.AsArray();

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, JsonObject? body = null)
    {
        using var req = new HttpRequestMessage(method, path.StartsWith('/') ? path : "api/data/v9.2/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, client.BaseAddress!.ToString()));
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await client.SendAsync(req);
    }
}
