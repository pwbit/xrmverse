using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Xrmd.Abstractions.Sdk;

// A caller in the adapters' namespace (the skip is by namespace, so no reference to the adapters project is needed): the resolver
// names the product method that called it, not this one (S.2i3c1, Decision 7).
namespace Xrmd.Sdk.Adapters.ResolverProbe
{
    internal static class AdaptersFrame
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Assembly? Resolve(string name) =>
            SdkFreeResolver.OnResolving(AssemblyLoadContext.Default, new AssemblyName(name));
    }
}
