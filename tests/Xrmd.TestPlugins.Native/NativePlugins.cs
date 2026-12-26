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

/// <summary>
/// Writes what it reads of its context to the log, one value per line; with the configuration <c>input</c>, also the input
/// parameter <c>Text</c> (<c>input:Text=</c> and its value).
/// </summary>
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
        if (context.Configuration == "input") context.Log.Write("input:Text=" + context.Input["Text"]);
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
/// Creates a contact as the step's user (<see cref="PluginContext.Records"/>) and one as SYSTEM (<see cref="PluginContext.RecordsAsSystem"/>),
/// their last names "user " and "system " and the configuration; logs "user:created" or, when the first call is refused,
/// "user:refused " and its code (caught), then "system:created".
/// </summary>
public sealed class CreatesContactBoth : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.Records.CreateAsync(new Record("contact") { ["lastname"] = "user " + context.Configuration }, cancellationToken);
            context.Log.Write("user:created");
        }
        catch (RecordServiceException ex)
        {
            context.Log.Write("user:refused 0x" + ex.ErrorCode.ToString("x8", System.Globalization.CultureInfo.InvariantCulture));
        }

        await context.RecordsAsSystem.CreateAsync(new Record("contact") { ["lastname"] = "system " + context.Configuration },
            cancellationToken);
        context.Log.Write("system:created");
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

/// <summary>The configuration <c>source=destination</c> sets <c>Target[destination] = Target[source]</c>.</summary>
public sealed class CopiesColumn : IXrmPlugin
{
    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var parts = context.Configuration!.Split('=');
        context.Target![parts[1]] = context.Target[parts[0]];
        return Task.CompletedTask;
    }
}

/// <summary>
/// Reads or writes shared variables. <c>set</c> puts one value of each kind of value under <c>n.&lt;kind&gt;</c>;
/// <c>read|&lt;prefix&gt;</c> writes to the log one line per key that starts with the prefix, keys sorted ordinally,
/// <c>&lt;key&gt;=&lt;type name&gt;:&lt;value&gt;</c> (<see cref="Describe"/>), and <c>&lt;none&gt;</c> when there is none;
/// <c>put|&lt;key&gt;|&lt;value&gt;</c> sets one text; <c>putchoice|&lt;key&gt;|&lt;value&gt;</c> sets one choice.
/// </summary>
public sealed class SharedValues : IXrmPlugin
{
    /// <summary>The id the reference values carry.</summary>
    public static readonly Guid ReferenceId = new("00000000-0000-0000-0000-0000000000a1");

    public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var parts = context.Configuration!.Split('|');
        var shared = context.Shared;
        switch (parts[0])
        {
            case "set":
                shared["n.string"] = "a";
                shared["n.int"] = 7;
                shared["n.long"] = 8L;
                shared["n.bool"] = true;
                shared["n.double"] = 1.5;
                shared["n.decimal"] = 2.5m;
                shared["n.guid"] = ReferenceId;
                shared["n.datetime"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                shared["n.money"] = new Money(9.5m);
                shared["n.choice"] = new Choice(3);
                shared["n.ref"] = new RecordRef("account", ReferenceId) { Name = "r" };
                shared["n.record"] = new Record("contact") { ["lastname"] = "x" };
                shared["n.choices"] = new ChoiceList { new(1), new(2) };
                shared["n.refs"] = new RecordRefList { new RecordRef("account", ReferenceId) { Name = "r" } };
                break;
            case "read":
                var keys = shared.Keys.Where(k => k.StartsWith(parts[1], StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
                if (keys.Count == 0) context.Log.Write("<none>");
                foreach (var key in keys) context.Log.Write(key + "=" + Describe(shared[key]));
                break;
            case "put":
                shared[parts[1]] = parts[2];
                break;
            case "putchoice":
                shared[parts[1]] = new Choice(int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture));
                break;
            default:
                throw new PluginException("unknown mode " + parts[0]);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// <c>&lt;type name&gt;:&lt;value&gt;</c>: the value in the invariant culture, a date in the round-trip format, a reference as
    /// <c>table/id/name</c>, a record as its table, a list as its items joined with commas.
    /// </summary>
    public static string Describe(object? value) => value is null ? "null" : value.GetType().Name + ":" + Text(value);

    private static string Text(object value) => value switch
    {
        DateTime date => date.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        Money money => money.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Choice choice => choice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        RecordRef reference => $"{reference.TableName}/{reference.Id}/{reference.Name}",
        Record record => record.TableName,
        ChoiceList choices => string.Join(",", choices.Select(c => Text(c))),
        RecordRefList references => string.Join(",", references.Select(r => Text(r))),
        IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}

/// <summary>
/// The main operation of a custom API: <c>Input["Text"] = "changed:" + Input["Text"]</c>, then <c>Output["Echo"] = Input["Text"]</c>.
/// When the text starts with <c>nested </c>, it then creates a contact whose last name is the text it received.
/// </summary>
public sealed class ChangesApiInput : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var text = (string)context.Input["Text"]!;
        context.Input["Text"] = "changed:" + text;
        context.Output["Echo"] = context.Input["Text"];
        if (text.StartsWith("nested ", StringComparison.Ordinal))
            await context.Records.CreateAsync(new Record("contact") { ["lastname"] = text }, cancellationToken);
    }
}

/// <summary>
/// Runs typed queries of <c>contact</c> and writes what they return to the log. The configuration <c>&lt;prefix&gt;</c>: the contacts
/// whose last name begins with the prefix, last name descending, at most two, joined to their parent account (alias <c>a</c>, column
/// <c>name</c>), one line per row <c>lastname|a.name</c>. <c>page|&lt;prefix&gt;</c>: the same contacts two per page, last name
/// ascending, page 1 then page 2 with the cookie of page 1, one line per page <c>p&lt;n&gt;:&lt;rows&gt;:&lt;more records&gt;</c>.
/// <c>bad</c>: a condition with a record as its value; <c>between</c>: <c>Between</c> with one value; each catches the refusal of
/// the record service and logs <c>&lt;configuration&gt;:0x&lt;code&gt;:&lt;message&gt;</c>.
/// </summary>
public sealed class QueriesTyped : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        var parts = context.Configuration!.Split('|');
        switch (parts[0])
        {
            case "page":
                await PagesAsync(context, parts[1], cancellationToken);
                break;
            case "bad":
                await RefusedAsync(context, "bad",
                    new Query("contact").Where("lastname", Comparison.Equal, new Record("contact")), cancellationToken);
                break;
            case "between":
                await RefusedAsync(context, "between",
                    new Query("contact").Where("lastname", Comparison.Between, "a"), cancellationToken);
                break;
            case "null":
                await RefusedAsync(context, "null",
                    new Query("contact").Where("lastname", Comparison.Equal, (object?)null), cancellationToken);
                break;
            case "nocolumns":
                await NoJoinedColumnsAsync(context, parts[1], cancellationToken);
                break;
            default:
                await JoinedAsync(context, parts[0], cancellationToken);
                break;
        }
    }

    private static async Task JoinedAsync(PluginContext context, string prefix, CancellationToken cancellationToken)
    {
        var query = new Query("contact") { Columns = ["lastname"], Top = 2 }
            .Where("lastname", Comparison.BeginsWith, prefix)
            .OrderBy("lastname", descending: true);
        var account = new Join("account", "parentcustomerid", "accountid") { Alias = "a" };
        account.Columns.Add("name");
        query.Joins.Add(account);

        foreach (var row in await context.Records.QueryAsync(query, cancellationToken))
            context.Log.Write(row["lastname"] + "|" + ((AliasedValue)row["a.name"]!).Value);
    }

    /// <summary>
    /// A join with no columns: one line per row, <c>lastname|joined columns:&lt;count of joined columns&gt;</c>; then the same
    /// query with a join filter that matches no account, one line <c>no account|rows:&lt;count of rows&gt;</c>.
    /// </summary>
    private static async Task NoJoinedColumnsAsync(PluginContext context, string prefix, CancellationToken cancellationToken)
    {
        var query = new Query("contact") { Columns = ["lastname"], Top = 2 }
            .Where("lastname", Comparison.BeginsWith, prefix)
            .OrderBy("lastname", descending: true);
        var account = new Join("account", "parentcustomerid", "accountid") { Alias = "a" };
        account.Filter.Where("name", Comparison.Equal, "Q " + prefix);
        query.Joins.Add(account);

        foreach (var row in await context.Records.QueryAsync(query, cancellationToken))
        {
            var joined = row.Count(c => c.Value is AliasedValue || c.Key.StartsWith("a.", StringComparison.Ordinal));
            context.Log.Write(row["lastname"] + "|joined columns:" + joined.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var none = new Query("contact") { Columns = ["lastname"], Top = 2 }.Where("lastname", Comparison.BeginsWith, prefix);
        var noAccount = new Join("account", "parentcustomerid", "accountid") { Alias = "a" };
        noAccount.Filter.Where("name", Comparison.Equal, "none " + prefix);
        none.Joins.Add(noAccount);
        var rows = await context.Records.QueryAsync(none, cancellationToken);
        context.Log.Write("no account|rows:" + rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task PagesAsync(PluginContext context, string prefix, CancellationToken cancellationToken)
    {
        Query Page(int page, string? cookie) => new Query("contact") { Columns = ["lastname"], PageSize = 2, Page = page, PagingCookie = cookie }
            .Where("lastname", Comparison.BeginsWith, prefix)
            .OrderBy("lastname");

        var first = await context.Records.QueryAsync(Page(1, null), cancellationToken);
        context.Log.Write($"p1:{first.Count}:{first.MoreRecords}");
        if (first.PagingCookie is null) throw new PluginException("page 1 has no paging cookie");
        var second = await context.Records.QueryAsync(Page(2, first.PagingCookie), cancellationToken);
        context.Log.Write($"p2:{second.Count}:{second.MoreRecords}");
    }

    private static async Task RefusedAsync(PluginContext context, string name, Query query, CancellationToken cancellationToken)
    {
        try
        {
            await context.Records.QueryAsync(query, cancellationToken);
            context.Log.Write(name + ":ran");
        }
        catch (RecordServiceException ex)
        {
            context.Log.Write(name + ":0x" + ex.ErrorCode.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + ":" + ex.Message);
        }
    }
}

/// <summary>
/// Runs the record calls its configuration lists, separated by <c>;</c> (<c>retrieve|table|id|column,column</c>,
/// <c>query|table|id|column,column</c> (the rows whose primary key is the id), <c>distinct|table|id|column,column</c> (the same
/// query, distinct), <c>associate|relationship|table|id|related table|related id</c>
/// and <c>disassociate|…</c> the same), and logs one line per call: the call, <c> => </c> and its answer, the columns returned
/// (<c>name=value</c>, ordered by name; the rows of a query separated by <c> / </c>), <c>ok</c>, or the code and text of the refusal,
/// which ends the run.
/// </summary>
public sealed class AnswersRecordCalls : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        foreach (var call in context.Configuration!.Split(';'))
        {
            var parts = call.Split('|');
            string answer;
            try
            {
                answer = await AnswerAsync(context.Records, parts, cancellationToken);
            }
            catch (RecordServiceException ex)
            {
                context.Log.Write(call + " => 0x" + ex.ErrorCode.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + " " + ex.Message);
                return;
            }

            context.Log.Write(call + " => " + answer);
        }
    }

    private static async Task<string> AnswerAsync(IRecordService records, string[] parts, CancellationToken cancellationToken)
    {
        switch (parts[0])
        {
            case "retrieve":
                var row = await records.RetrieveAsync(parts[1], Guid.Parse(parts[2]), parts[3].Split(','), cancellationToken);
                return Columns(row);
            case "query" or "distinct":
                var query = new Query(parts[1]) { Columns = [.. parts[3].Split(',')], Distinct = parts[0] == "distinct" }
                    .Where(parts[1] + "id", Comparison.Equal, Guid.Parse(parts[2]));
                return string.Join(" / ", (await records.QueryAsync(query, cancellationToken)).Select(Columns));
            case "associate":
                await records.AssociateAsync(new RecordRef(parts[2], Guid.Parse(parts[3])), parts[1],
                    [new RecordRef(parts[4], Guid.Parse(parts[5]))], cancellationToken);
                return "ok";
            case "disassociate":
                await records.DisassociateAsync(new RecordRef(parts[2], Guid.Parse(parts[3])), parts[1],
                    [new RecordRef(parts[4], Guid.Parse(parts[5]))], cancellationToken);
                return "ok";
            default:
                throw new PluginException("unknown call: " + parts[0]);
        }
    }

    private static string Columns(Record row) => string.Join(",", row.Columns.Order(StringComparer.Ordinal).Select(c => c + "=" + row[c]));
}
