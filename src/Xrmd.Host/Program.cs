using System.Runtime.CompilerServices;
using Xrmd.Abstractions.Sdk;
using Xrmd.Host;

var builder = WebApplication.CreateBuilder(args);

// An invalid Proxy:TrustedProxies or Proxy:AllowedHosts entry refuses the start, naming the entry (ruling H4).
if (ProxyOptions.Validate(builder.Configuration) is { } proxyRefusal)
{
    await Console.Error.WriteLineAsync(proxyRefusal);
    return ProxyOptions.ExitCode;
}

// The SDK recorded in the organization's database is checked before any SDK is loaded (S.2m2, Decision 5).
if (await SdkModeGuard.CheckAsync(builder.Configuration) is { } sdkRecordRefusal)
{
    await Console.Error.WriteLineAsync(sdkRecordRefusal);
    return SdkBootstrap.ExitCode;
}

// The Microsoft SDK comes from the customer's SDK folder (Plan 12): load it before anything that uses it is compiled.
if (SdkBootstrap.Ensure(builder.Configuration) is { } refusal)
{
    await Console.Error.WriteLineAsync(refusal);
    return SdkBootstrap.ExitCode;
}

if (await Program.RunAsync(builder) is { } sdkFreeRefusal)
{
    await Console.Error.WriteLineAsync(sdkFreeRefusal);
    return SdkBootstrap.ExitCode;
}

// Environment.ExitCode, not 0: the instance lock watchdog sets 1 when the host stops because it lost its lock.
return Environment.ExitCode;

public partial class Program
{
    /// <summary>The host itself; not inlined into the entry point, so nothing of it is compiled before <see cref="SdkBootstrap.Ensure"/>.</summary>
    /// <remarks>
    /// Null once the host has run. In mode <c>none</c> (plan S.2a), a part of the host that requests the SDK fails to load (the
    /// <see cref="SdkFreeResolver"/> refuses the assembly): the result is then the message naming it, without a stack trace. No part
    /// of this build does; the refusal stays as a safety net (S.2i4, Decision 5).
    /// A configured SDK that differs from the one recorded in the organization's database gives its text the same way (S.2m2,
    /// Decision 6). A host whose SDK adapters are missing or cannot be loaded gives their text the same way (S.2i3c1, Decision 5).
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string?> RunAsync(WebApplicationBuilder builder)
    {
        try
        {
            builder.AddXrmd();
            var app = builder.Build();
            await app.UseXrmdAsync();
            await app.RunAsync();
            return null;
        }
        catch (Exception ex) when (SdkBootstrap.Mode == SdkMode.None && SdkFreeResolver.RefusedAssembly(ex) is not null)
        {
            return SdkFreeResolver.SdkRequestedMessage(SdkFreeResolver.Refusals.FirstOrDefault()?.RequestedBy);
        }
        catch (Xrmd.Admin.SdkModeMismatchException ex)
        {
            // The SDK recorded in the organization's database is not the configured one (S.2m2, Decision 6): the text, no stack trace.
            return ex.Message;
        }
        catch (SdkAdaptersMissingException ex)
        {
            // The SDK adapters are missing (S.2i3c1, Decision 5): the text, no stack trace.
            return ex.Message;
        }
    }
}
