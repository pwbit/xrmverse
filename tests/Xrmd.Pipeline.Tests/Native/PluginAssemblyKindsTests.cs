using System.Runtime.Loader;
using FluentAssertions;
using Xrmd.Pipeline.Native;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// The kind of a plug-in assembly (S.4c, Decision 5), read from the loader's per-version cache: native, built on the Microsoft SDK,
/// or unknown when the content is not an assembly or cannot be read.
/// </summary>
public sealed class PluginAssemblyKindsTests
{
    [Fact]
    public async Task Native_test_assembly_is_native()
    {
        (await PluginAssemblyKinds.KindAsync(new NativePluginLoader(), Guid.NewGuid(), 1, Content(NativeAssemblyReaderTests.NativeBytes), default))
            .Should().Be(PluginAssemblyKind.Native);
    }

    [Fact]
    public async Task Sdk_test_assembly_is_microsoft_sdk()
    {
        (await PluginAssemblyKinds.KindAsync(new NativePluginLoader(), Guid.NewGuid(), 1, Content(TestPluginAssembly.Bytes), default))
            .Should().Be(PluginAssemblyKind.MicrosoftSdk);
    }

    [Fact]
    public async Task Content_that_is_not_an_assembly_is_unknown()
    {
        (await PluginAssemblyKinds.KindAsync(new NativePluginLoader(), Guid.NewGuid(), 1, Content([1, 2, 3]), default))
            .Should().Be(PluginAssemblyKind.Unknown);
    }

    [Fact]
    public async Task Unreadable_content_is_unknown()
    {
        (await PluginAssemblyKinds.KindAsync(new NativePluginLoader(), Guid.NewGuid(), 1,
                _ => throw new InvalidOperationException("Plug-in assembly has no content."), default))
            .Should().Be(PluginAssemblyKind.Unknown);
    }

    [Fact]
    public async Task Cancellation_is_not_unknown()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => PluginAssemblyKinds.KindAsync(new NativePluginLoader(), Guid.NewGuid(), 1,
                ct => Task.FromCanceled<byte[]>(ct), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Kind_is_read_once_per_version()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        var reads = 0;
        Task<byte[]> Read(CancellationToken _)
        {
            reads++;
            return Task.FromResult(NativeAssemblyReaderTests.NativeBytes);
        }

        (await PluginAssemblyKinds.KindAsync(loader, id, 1, Read, default)).Should().Be(PluginAssemblyKind.Native);
        (await PluginAssemblyKinds.KindAsync(loader, id, 1, Read, default)).Should().Be(PluginAssemblyKind.Native);
        reads.Should().Be(1, "one version is read once");

        (await PluginAssemblyKinds.KindAsync(loader, id, 2, Read, default)).Should().Be(PluginAssemblyKind.Native);
        reads.Should().Be(2, "a new version is read again");
    }

    [Fact]
    public async Task Reading_the_kind_loads_no_assembly()
    {
        var loader = new NativePluginLoader();
        var native = Guid.NewGuid();
        var sdk = Guid.NewGuid();

        (await PluginAssemblyKinds.KindAsync(loader, native, 1, Content(NativeAssemblyReaderTests.NativeBytes), default))
            .Should().Be(PluginAssemblyKind.Native);
        (await PluginAssemblyKinds.KindAsync(loader, sdk, 1, Content(TestPluginAssembly.Bytes), default))
            .Should().Be(PluginAssemblyKind.MicrosoftSdk);

        LoadContexts(native).Should().BeEmpty("the kind is read from the metadata only");
        LoadContexts(sdk).Should().BeEmpty("the kind is read from the metadata only");
    }

    [Fact]
    public async Task A_run_after_a_kind_read_loads_and_resolves_the_assembly()
    {
        var loader = new NativePluginLoader();
        var id = Guid.NewGuid();
        var reads = 0;
        Task<byte[]> Read(CancellationToken _)
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(NativeAssemblyReaderTests.NativeBytes);
        }

        (await PluginAssemblyKinds.KindAsync(loader, id, 1, Read, default)).Should().Be(PluginAssemblyKind.Native);
        (await loader.InfoAsync(id, 1, Read, default))!.IsNative.Should().BeTrue("the router sees the kind the read cached");
        reads.Should().Be(1, "the kind read and the router share the per-version cache");

        var type = await loader.ResolveAsync(id, 1, "Xrmd.TestPlugins.Native.StampDescription", Read, default);

        type.FullName.Should().Be("Xrmd.TestPlugins.Native.StampDescription");
        LoadContexts(id).Should().ContainSingle().Which.Should().BeSameAs(AssemblyLoadContext.GetLoadContext(type.Assembly));
        (await PluginAssemblyKinds.KindAsync(loader, id, 1, Read, default)).Should().Be(PluginAssemblyKind.Native);
        (await loader.ResolveAsync(id, 1, "Xrmd.TestPlugins.Native.StampDescription", Read, default)).Should().BeSameAs(type);
        LoadContexts(id).Should().ContainSingle();
    }

    /// <summary>The load contexts the loader made for assembly <paramref name="id"/> (it names each after the id and version).</summary>
    private static List<AssemblyLoadContext> LoadContexts(Guid id) =>
        AssemblyLoadContext.All.Where(c => c.Name?.StartsWith($"xrmd-native-{id:N}-", StringComparison.Ordinal) == true).ToList();

    private static Func<CancellationToken, Task<byte[]>> Content(byte[] bytes) => _ => Task.FromResult(bytes);
}
