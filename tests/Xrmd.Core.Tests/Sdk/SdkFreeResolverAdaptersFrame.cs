using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Xrmd.Abstractions.Sdk;

// A caller in the adapters' namespace (no reference to the adapters project is needed): the adapters are never loaded in an
// organization on the xrmverse SDK, so the resolver names this frame like any other (S.2i3c2, Decision 8).
namespace Xrmd.Sdk.Adapters.ResolverProbe
{
    internal static class AdaptersFrame
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Assembly? Resolve(string name) =>
            SdkFreeResolver.OnResolving(AssemblyLoadContext.Default, new AssemblyName(name));
    }
}
