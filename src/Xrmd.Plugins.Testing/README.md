# Xrmd.Plugins.Testing

A test kit for native xrmverse plug-ins built on `Xrmd.Plugins`: an in-memory context, record service and log, and a runner, so a
plug-in is unit-tested without a server. The record service answers as the server where it can, with the same error codes and
texts and the same refused values; it does not run joins, FetchXML or messages without a handler.

```csharp
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;
using Record = Xrmd.Plugins.Record; // xUnit has a Record too

[Fact]
public async Task Fills_the_account_number()
{
    var builder = new PluginContextBuilder("Create", PipelineStage.PreOperation)
        .Target(new Record("account") { ["name"] = "Alder Works" })
        .Configuration("AC-0001");
    var context = builder.Build();

    await PluginRunner.RunAsync<SetAccountNumber>(context);

    Assert.Equal("AC-0001", context.Target!["accountnumber"]);
    Assert.Equal("Account number set to AC-0001.", Assert.Single(builder.Log.Lines));
}
```

The kit gives `PluginContextBuilder`, `InMemoryRecordService` (seed rows, read the calls, answer queries and messages),
`TestPluginLog`, `PluginRunner` (with the server's timeout) and `PluginValues` (the values the server accepts).

Documentation: https://xrmverse.com

xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. Microsoft, Dataverse, Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies.
