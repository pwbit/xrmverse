using System.Runtime.Loader;
using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The loader of native plug-in assemblies (S.4a, Decision 9).</summary>
public sealed class NativePluginLoaderTests
{
    private const string Stamp = "Xrmd.TestPlugins.Native.StampDescription";

    [Fact]
    public async Task Resolves_a_type_and_shares_Xrmd_Plugins()
    {
        var loader = new NativePluginLoader();

        var type = await loader.ResolveAsync(Guid.NewGuid(), 1, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);

        type.FullName.Should().Be(Stamp);
        typeof(IXrmPlugin).IsAssignableFrom(type).Should().BeTrue();
        AssemblyLoadContext.GetLoadContext(type.Assembly).Should().NotBeSameAs(AssemblyLoadContext.Default);
        AssemblyLoadContext.GetLoadContext(type.Assembly)!.IsCollectible.Should().BeTrue();
        Activator.CreateInstance(type).Should().BeAssignableTo<IXrmPlugin>();
    }

    [Fact]
    public async Task New_version_gets_a_new_context()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();

        var first = await loader.ResolveAsync(id, 1, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);
        var second = await loader.ResolveAsync(id, 2, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);

        second.Should().NotBeSameAs(first);
        AssemblyLoadContext.GetLoadContext(second.Assembly).Should().NotBeSameAs(AssemblyLoadContext.GetLoadContext(first.Assembly));
    }

    [Fact]
    public async Task New_version_unloads_the_older_context()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        var first = await loader.ResolveAsync(id, 1, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);
        var older = AssemblyLoadContext.GetLoadContext(first.Assembly)!;
        var unloading = false;
        older.Unloading += _ => unloading = true;

        await loader.ResolveAsync(id, 2, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);

        unloading.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_resolves_of_one_version_share_one_context()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        using var start = new ManualResetEventSlim();

        var resolves = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await loader.ResolveAsync(id, 1, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default);
        })).ToList();
        start.Set();
        var types = await Task.WhenAll(resolves);

        types.Distinct().Should().ContainSingle();
        (await loader.ResolveAsync(id, 1, Stamp, Content(NativeAssemblyReaderTests.NativeBytes), default)).Should().BeSameAs(types[0]);
    }

    [Fact]
    public async Task Content_is_read_once_per_version()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        var reads = 0;
        Func<CancellationToken, Task<byte[]>> content = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(NativeAssemblyReaderTests.NativeBytes);
        };

        (await loader.InfoAsync(id, 1, content, default))!.IsNative.Should().BeTrue();
        await loader.InfoAsync(id, 1, content, default);
        await loader.ResolveAsync(id, 1, Stamp, content, default);
        await loader.ResolveAsync(id, 1, "Xrmd.TestPlugins.Native.Derived", content, default);
        reads.Should().Be(1);

        await loader.InfoAsync(id, 2, content, default);
        await loader.ResolveAsync(id, 2, Stamp, content, default);
        reads.Should().Be(2);
    }

    [Fact]
    public async Task Sdk_assembly_is_read_but_not_resolved()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();

        var info = await loader.InfoAsync(id, 1, Content(TestPluginAssembly.Bytes), default);
        var act = () => loader.ResolveAsync(id, 1, "Xrmd.TestPlugins.SetAttributePlugin", Content(TestPluginAssembly.Bytes), default);

        info!.IsNative.Should().BeFalse();
        (await act.Should().ThrowAsync<XrmdFaultException>()).Which.Message.Should().Be("The assembly content is not a native plug-in assembly.");
    }

    [Fact]
    public async Task Native_assembly_that_references_the_sdk_is_never_loaded()
    {
        var loader = new NativePluginLoader();
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.NativeSdk.dll"));

        var act = () => loader.ResolveAsync(Guid.NewGuid(), 1, "Xrmd.TestPlugins.NativeSdk.NamesAnSdkType", Content(bytes), default);

        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.ErrorCode.Should().Be(ErrorCodes.InvalidArgument);
        fault.Message.Should().Be("The assembly 'Xrmd.TestPlugins.NativeSdk' references Xrmd.Plugins and the Microsoft SDK (Microsoft.Xrm.Sdk): "
                                  + "a plug-in assembly is built on one of them only.");
        AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Should().NotContain(a => a.GetName().Name == "Xrmd.TestPlugins.NativeSdk");
    }

    [Fact]
    public async Task Native_assembly_built_against_another_major_is_never_loaded()
    {
        var loader = new NativePluginLoader();
        var bytes = CraftedAssembly.WithPluginsVersion(NativeAssemblyReaderTests.NativeBytes, new Version(2, 0, 0, 0));

        var act = () => loader.ResolveAsync(Guid.NewGuid(), 1, Stamp, Content(bytes), default);

        (await act.Should().ThrowAsync<XrmdFaultException>()).Which.Message.Should().StartWith(
            "The assembly 'Xrmd.TestPlugins.Native' is built against Xrmd.Plugins 2.0.0.0;");
    }

    [Fact]
    public async Task Missing_type_is_refused()
    {
        var loader = new NativePluginLoader();

        var act = () => loader.ResolveAsync(Guid.NewGuid(), 1, "Xrmd.TestPlugins.Native.NotAPlugin", Content(NativeAssemblyReaderTests.NativeBytes), default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Plug-in type 'Xrmd.TestPlugins.Native.NotAPlugin' was not found*");
    }

    [Fact]
    public async Task Native_assembly_that_cannot_be_loaded_is_read_and_fails_on_every_resolve()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        var bytes = ReferenceAssembly();

        var info = await loader.InfoAsync(id, 1, Content(bytes), default);
        var act = () => loader.ResolveAsync(id, 1, "Crafted.Plugin", Content(bytes), default);

        info!.IsNative.Should().BeTrue();
        info.PluginTypes.Should().Equal("Crafted.Plugin");
        var first = (await act.Should().ThrowAsync<BadImageFormatException>()).Which;
        (await loader.InfoAsync(id, 1, Content(bytes), default))!.IsNative.Should().BeTrue();
        var second = (await act.Should().ThrowAsync<BadImageFormatException>()).Which;
        second.Message.Should().Be(first.Message);
    }

    /// <summary>A native plug-in assembly whose metadata reads but that the runtime refuses to load: a reference assembly.</summary>
    internal static byte[] ReferenceAssembly()
    {
        var crafted = new CraftedAssembly();
        crafted.AddClass("Plugin", implements: true, constructor: true);
        crafted.MarkAsReferenceAssembly();
        return crafted.ToBytes();
    }

    private static Func<CancellationToken, Task<byte[]>> Content(byte[] bytes) => _ => Task.FromResult(bytes);
}
