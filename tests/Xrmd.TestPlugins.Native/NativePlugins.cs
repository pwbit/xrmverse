using Xrmd.Plugins;

namespace Xrmd.TestPlugins.Native;

/// <summary>
/// Sets a text column of the Target to "native " and the step's configuration: <c>accountnumber</c> on an account (the seeded account
/// has no description column), <c>jobtitle</c> on a contact (which has no account number).
/// </summary>
public sealed class StampDescription : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Target![context.TableName == "contact" ? "jobtitle" : "accountnumber"] = "native " + context.Configuration;
        context.Log.Write("stamped");
        return Task.CompletedTask;
    }
}

/// <summary>Refuses the operation with "refused: " and the step's configuration.</summary>
public sealed class Refuses : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
        throw new PluginException("refused: " + context.Configuration);
}

/// <summary>Fails with an exception that is not a <see cref="PluginException"/>.</summary>
public sealed class Crashes : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("native crash");
}

/// <summary>Writes what it reads of its context to the log, one value per line.</summary>
public sealed class LogsContext : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Log.Write("message:" + context.Message);
        context.Log.Write("stage:" + (int)context.Stage);
        context.Log.Write("async:" + context.IsAsynchronous);
        context.Log.Write("depth:" + context.Depth);
        context.Log.Write("user:" + context.Caller.UserId);
        context.Log.Write("config:" + context.Configuration + "|" + context.SecureConfiguration);
        context.Log.Write("pre:" + Name(context.PreImages, "pre"));
        context.Log.Write("post:" + Name(context.PostImages, "post"));
        return Task.CompletedTask;
    }

    private static string Name(IReadOnlyDictionary<string, Record> images, string alias) =>
        images.TryGetValue(alias, out var image) ? image["name"]?.ToString() ?? "" : "-";
}

/// <summary>Creates a contact named after the Target's <c>name</c>, its parent the Target's record; logs the new id.</summary>
public sealed class CreatesContact : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var id = await context.Records.CreateAsync(new Record("contact")
        {
            ["lastname"] = context.Target!["name"],
            ["parentcustomerid"] = new RecordRef(context.TableName!, context.RecordId!.Value),
        }, cancellationToken);
        context.Log.Write(id.ToString());
    }
}

/// <summary>Creates five contacts at once (<see cref="Task.WhenAll(Task[])"/>), named after the configuration and a number.</summary>
public sealed class CreatesInParallel : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
        Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            context.Records.CreateAsync(new Record("contact") { ["lastname"] = $"{context.Configuration} {i}" }, cancellationToken)));
}

/// <summary>Updates its own record's <c>accountnumber</c> (the seeded account has no description column) to "again " and the depth.</summary>
public sealed class TouchesItself : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
        context.Records.UpdateAsync(new Record(context.TableName!, context.RecordId!.Value) { ["accountnumber"] = "again " + context.Depth },
            cancellationToken);
}

/// <summary>Waits ten seconds ignoring the token, then creates a contact named "late " and the configuration.</summary>
public sealed class WaitsPastTheTimeout : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
        await context.Records.CreateAsync(new Record("contact") { ["lastname"] = "late " + context.Configuration }, CancellationToken.None);
    }
}

/// <summary>Updates its own record's <c>accountnumber</c> (the seeded account has no description column) to "async native".</summary>
public sealed class UpdatesAfterCommit : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
        context.Records.UpdateAsync(new Record(context.TableName!, context.RecordId!.Value) { ["accountnumber"] = "async native" },
            cancellationToken);
}

/// <summary>Copies the input parameter <c>Text</c> to the output parameter <c>Echo</c>.</summary>
public sealed class EchoApi : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Output["Echo"] = context.Input["Text"];
        return Task.CompletedTask;
    }
}

/// <summary>Runs WhoAmI as the caller and as the system; logs both user ids.</summary>
public sealed class WhoAmI : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var user = await context.Records.ExecuteAsync("WhoAmI", new(), cancellationToken);
        var system = await context.RecordsAsSystem.ExecuteAsync("WhoAmI", new(), cancellationToken);
        context.Log.Write("user:" + user["UserId"]);
        context.Log.Write("system:" + system["UserId"]);
    }
}

/// <summary>
/// Retrieves a contact that does not exist, catches the refusal of the record service, logs its code and returns normally.
/// </summary>
public sealed class SwallowsAFailedCall : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.Records.RetrieveAsync("contact", Guid.NewGuid(), ["lastname"], cancellationToken);
        }
        catch (RecordServiceException ex)
        {
            context.Log.Write("caught:" + ex.ErrorCode.ToString("x8"));
        }
    }
}

/// <summary>A plug-in whose constructor throws.</summary>
public sealed class ThrowsInConstructor : IXrmPlugin
{
    public ThrowsInConstructor() => throw new InvalidOperationException("native constructor failed");

    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Puts a value of a type <c>Xrmd.Plugins</c> does not know (a <see cref="DateTimeOffset"/>) in the Target's <c>accountnumber</c>.</summary>
public sealed class PassesAForeignValue : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Target!["accountnumber"] = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        return Task.CompletedTask;
    }
}

/// <summary>An abstract plug-in base: not a plug-in type itself.</summary>
public abstract class AbstractBase : IXrmPlugin
{
    public abstract Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken);
}

/// <summary>A plug-in through a base class of this assembly; logs "derived".</summary>
public sealed class Derived : AbstractBase
{
    public override Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Log.Write("derived");
        return Task.CompletedTask;
    }
}

/// <summary>A plug-in without a public parameterless constructor: refused at registration.</summary>
public sealed class NoConstructor(string value) : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.Log.Write(value);
        return Task.CompletedTask;
    }
}

/// <summary>A public class that is not a plug-in.</summary>
public sealed class NotAPlugin
{
    public override string ToString() => nameof(NotAPlugin);
}

/// <summary>Returns null instead of a task.</summary>
public sealed class ReturnsNoTask : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) => null!;
}

/// <summary>
/// Creates a contact named after the Target's <c>name</c> with a token of its own, cancelled before the call (configuration
/// <c>before</c>) or one second into it (any other configuration); logs "cancelled" when the call ends with the cancellation.
/// </summary>
public sealed class CancelsItsOwnCall : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        using var own = new CancellationTokenSource();
        if (context.Configuration == "before") await own.CancelAsync();
        else own.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await context.Records.CreateAsync(new Record("contact") { ["lastname"] = context.Target!["name"] }, own.Token);
            context.Log.Write("created");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == own.Token)
        {
            context.Log.Write("cancelled");
        }
    }
}

/// <summary>Waits ten seconds on its token, then sets the Target's <c>jobtitle</c> to "waited".</summary>
public sealed class WaitsOnItsToken : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        context.Target!["jobtitle"] = "waited";
    }
}
