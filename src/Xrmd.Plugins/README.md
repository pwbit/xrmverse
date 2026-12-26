# Xrmd.Plugins

The API of native plug-ins for xrmverse: in-process .NET plug-ins that need no Microsoft SDK. A plug-in is a public class with a
public parameterless constructor that implements `IXrmPlugin`; it reads and changes its context (`PluginContext`) and calls the
server through `IRecordService`, as the caller or as the system.

```csharp
using Xrmd.Plugins;

public sealed class SetAccountNumber : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        if (context.Target is { } account && account.Get<string>("accountnumber") is null)
        {
            account["accountnumber"] = context.Configuration ?? "unassigned";
            context.Log.Write($"Account number set to {account["accountnumber"]}.");
        }
        return Task.CompletedTask;
    }
}
```

Register the assembly with `xrmd plugin register` and add a step with `xrmd plugin step add`. To unit-test a plug-in without a
server, use the package `Xrmd.Plugins.Testing`. The server accepts plug-ins built against any 1.x version of this package.

Documentation: https://xrmverse.com

xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. Microsoft, Dataverse, Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies.
