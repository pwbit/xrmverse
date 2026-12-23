using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.Registration;
using ModelRequest = Xrmd.Model.Messages.Request;
using RecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f5b, Task 1: the probes of the organization service's elastic edge, written on the code before the elastic bulk singles run on the
/// pipeline's model entry and before <c>StoredPartitionAsync</c>, the <c>CalculateRollupField</c> Target and the Retrieve/Delete key
/// routing move onto the model members; Tasks 2 and 3 keep them green and the goldens unchanged. Each test runs on the shared organization
/// with the S.2e4d1 tables (<see cref="ElasticEdgeProbeTests.EnsureTablesAsync"/>) and <c>new_ed2cosmos</c>
/// (<see cref="ElasticMessageProbeTests.EnsureCosmosTableAsync"/>), through the organization service only, as the administrator and as a
/// non-member (an Entra object id no <c>systemuser</c> has). Fixed ids in the <c>f5b</c> range (<see cref="Fixed"/>); each test removes
/// the rows of its ids before each case and in a <c>finally</c>, and the plug-in steps and types it registers by their ids. The goldens are
/// under <c>tests/fixtures/org-elastic-golden/</c>: written once, never rewritten (see its README).
/// </summary>
[Collection("xrmd")]
public sealed class OrgElasticEdgeProbeTests(XrmdFixture fx)
{
    private const string Golden = "org-elastic-golden";
    private const string Sensor = "new_ed1sensor", SensorId = "new_ed1sensorid";
    private const string Cosmos = "new_ed2cosmos", CosmosId = "new_ed2cosmosid";
    private const string Pid = "partitionid", Ttl = "ttlinseconds", SessionToken = "x-ms-session-token", PartitionParameter = "partitionId";
    private const string BulkDetails = "Plugin.BulkApiErrorDetails";
    private const string P1 = "f5b-p1", P2 = "f5b-p2";
    private const int ChoiceA = 100000000, ChoiceB = 100000001;

    private static readonly Regex SessionTokenPattern = new("^0:[0-9]+$");
    private static readonly Regex PluginToken = new("@obj[0-9a-f]{8}-[0-9]+");

    /// <summary>
    /// A fixed id: <c>d0d0d0d0-0000-4000-8000-000000f5b{n:D3}</c> (bulk 1xx, rollup 2xx, partition 3xx, keys 4xx, Task 2's test 5xx; the
    /// non-member's Entra object id 999).
    /// </summary>
    internal static Guid Fixed(int n) => new(string.Create(CultureInfo.InvariantCulture, $"d0d0d0d0-0000-4000-8000-000000f5b{n:D3}"));

    /// <summary>The Entra object id of the non-member: no <c>systemuser</c> has it.</summary>
    internal static Guid NonMember => Fixed(999);

    // ---- shared helpers -----------------------------------------------------------------------------------------------------

    /// <summary>Removes the rows of <paramref name="ids"/>: the S.2e4d1 tables, accounts and contacts, and <c>new_ed2cosmos</c>.</summary>
    private static async Task ForgetAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        await kit.ExecAsync($"DELETE FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(list)})");
        await ElasticEdgeProbeTests.ForgetRowsAsync(kit, list);
    }

    private static string InList(IEnumerable<Guid> ids) => string.Join(", ", ids.Select(i => "'" + i.ToString("D") + "'"));

    private static Exception Unwrap(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner : ex;

    private static async Task<(OrganizationResponse? Response, Exception? Fault)> RunAsync(OrganizationService service, OrganizationRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return (await service.ExecuteAsync(request, ct), null);
        }
        catch (Exception ex)
        {
            return (null, Unwrap(ex));
        }
    }

    private static string OneLine(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// <c>{case}: {type}|0x{code:X8}|{status}|{message}</c>, or <c>OK {type}|{ResponseName}</c>; then each error detail of a fault, as it is.
    /// </summary>
    private static string OutcomeLine(string name, OrganizationResponse? response, Exception? fault)
    {
        var outcome = fault switch
        {
            null => "OK " + response!.GetType().Name + "|" + response.ResponseName,
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => fault.GetType().Name + "|-|-|" + OneLine(fault.Message),
        };
        var text = new StringBuilder(name).Append(": ").Append(outcome).Append('\n');
        if (fault is XrmdFaultException { ErrorDetails.Count: > 0 } withDetails)
            foreach (var (key, value) in withDetails.ErrorDetails.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.Append("  error detail ").Append(key).Append(": ").Append(value is string s ? s : Short(value)).Append('\n');
        return text.ToString();
    }

    /// <summary>A short invariant text of a value: strings quoted, ids <c>D</c>, references <c>{table}:{id}</c>, choices <c>option:{n}</c>.</summary>
    private static string Short(object? value) => value switch
    {
        null => "null",
        string s => CoreDump.Quote(s),
        Guid g => g.ToString("D"),
        EntityReference r => r.LogicalName + ":" + r.Id.ToString("D"),
        OptionSetValue o => "option:" + o.Value.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    /// <summary>A stored value without its engine's CLR type (the goldens hold for both engines).</summary>
    private static string Cell(object? value) => value switch
    {
        null => "null",
        DateTime => "{date}",
        DateTimeOffset => "{date}",
        bool b => b ? "1" : "0",
        Guid g => g.ToString("D"),
        string s => CoreDump.Quote(s),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// The rows of <paramref name="sql"/>, one line each (<c>column=value</c>, in the select's order), in the order of their
    /// <see cref="CoreScenarioKit.Mask"/>; <c>--- {title}: no row ---</c> when there is none.
    /// </summary>
    private static async Task<string> RowsAsync(CoreScenarioKit kit, string title, string sql)
    {
        var rows = new List<string>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, sql))
            rows.Add(string.Join(", ", row.Select((v, i) => (v, i)).Select(c => ColumnsOf(sql)[c.i] + "=" + Cell(c.v))));
        if (rows.Count == 0) return "  --- " + title + ": no row ---\n";
        var text = new StringBuilder("  --- ").Append(title).Append(": ").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append(" row(s) ---\n");
        foreach (var row in rows.OrderBy(kit.Mask, StringComparer.Ordinal).ThenBy(r => r, StringComparer.Ordinal)) text.Append("  ").Append(row).Append('\n');
        return text.ToString();
    }

    /// <summary>The column names of a <c>SELECT a, b FROM …</c>.</summary>
    private static string[] ColumnsOf(string sql) =>
        [.. sql["SELECT ".Length..sql.IndexOf(" FROM ", StringComparison.Ordinal)].Split(',').Select(c => c.Trim())];

    /// <summary>The stored <c>new_ed1sensor</c> and <c>new_ed2cosmos</c> rows of <paramref name="ids"/>.</summary>
    private static async Task<string> StoredAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        return await RowsAsync(kit, "stored " + Sensor, $"SELECT {SensorId}, new_name, {Pid} FROM data.{Sensor} WHERE {SensorId} IN ({InList(list)})")
            + await RowsAsync(kit, "stored " + Cosmos, $"SELECT {CosmosId}, pb_name, {Pid}, new_choice FROM data.{Cosmos} WHERE {CosmosId} IN ({InList(list)})");
    }

    /// <summary>The <c>versionnumber</c> of each stored sensor and cosmos row of <paramref name="ids"/>, mapped to the row's id.</summary>
    private static async Task<IReadOnlyDictionary<long, Guid>> VersionsAsync(CoreScenarioKit kit, IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        var versions = new Dictionary<long, Guid>();
        foreach (var (table, pk) in new[] { (Sensor, SensorId), (Cosmos, CosmosId) })
            foreach (var row in await TestSql.RowsAsync(kit.ConnectionString,
                         $"SELECT {pk}, CAST(versionnumber AS bigint) FROM data.{table} WHERE {pk} IN ({InList(list)})"))
                versions[Convert.ToInt64(row[1], CultureInfo.InvariantCulture)] = (Guid)row[0]!;
        return versions;
    }

    /// <summary>A session token by role: <c>0:{version} = version of row {id}</c> (or <c>= no stored row's version</c>), <c>none</c> for none.</summary>
    private static string TokenText(object? value, IReadOnlyDictionary<long, Guid> versions) => value switch
    {
        null => "none",
        string s when SessionTokenPattern.IsMatch(s) =>
            versions.TryGetValue(long.Parse(s[2..], CultureInfo.InvariantCulture), out var row) ? "0:{version} = version of row " + row.ToString("D")
            : "0:{version} = no stored row's version",
        _ => "UNEXPECTED " + value,
    };

    // ---- Review Focus 1 to 3: the bulk singles --------------------------------------------------------------------------------

    /// <summary>How a bulk case runs: as whom, in a change set or not, and the step registered around it.</summary>
    private enum BulkStep
    {
        None,

        /// <summary><c>InPlaceOptionPlugin</c> at 40 on Create of <c>new_ed2cosmos</c>: the choice of the row <c>f5b-row1</c> set to Beta in place.</summary>
        PostOperationChoice,

        /// <summary><c>ContextDumpPlugin</c> at 20 on Create of <c>new_ed2cosmos</c>, writing to <c>pb_pipe2log</c>.</summary>
        Dump,
    }

    /// <param name="Arrange">The rows created before the case: <c>(table, id, partition)</c>.</param>
    private sealed record BulkCase(string Name, Func<Guid[], IEnumerable<(string Table, Guid Id, string? Partition)>> Arrange,
        Func<Guid[], OrganizationRequest> Request, bool AsNonMember = false, bool InChangeSet = false, BulkStep Step = BulkStep.None);

    private static EntityCollection Targets(string table, params Entity?[] targets) => new(targets.ToList()) { EntityName = table };

    private static Entity SensorRow(Guid id, string name, string? partition = P1)
    {
        var row = new Entity(Sensor, id) { ["new_name"] = name };
        if (partition is not null) row[Pid] = partition;
        return row;
    }

    /// <summary>A name the sensor's <c>new_name</c> (100 characters) refuses: 104 characters.</summary>
    private static readonly string TooLong = "f5b-" + new string('x', 100);

    private static KeyAttributeCollection Keys(string pk, Guid id, string? partition)
    {
        var keys = new KeyAttributeCollection { { pk, id } };
        if (partition is not null) keys.Add(Pid, partition);
        return keys;
    }

    private static List<BulkCase> BulkCases()
    {
        static IEnumerable<(string, Guid, string?)> None(Guid[] _) => [];
        static IEnumerable<(string, Guid, string?)> TwoSensors(Guid[] i) => [(Sensor, i[0], P1), (Sensor, i[1], P1)];
        return
        [
            new("post-op shared choice", None, i =>
            {
                var choice = new OptionSetValue(ChoiceA);
                return new CreateMultipleRequest
                {
                    Targets = Targets(Cosmos,
                        new Entity(Cosmos, i[0]) { ["pb_name"] = "f5b-row1", [Pid] = P1, ["new_choice"] = choice },
                        new Entity(Cosmos, i[1]) { ["pb_name"] = "f5b-row2", [Pid] = P1, ["new_choice"] = choice }),
                };
            }, Step: BulkStep.PostOperationChoice),
            new("non-member order", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], TooLong), SensorRow(i[1], "f5b-valid")) }, AsNonMember: true),
            new("non-member valid targets", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], "f5b-valid"), SensorRow(i[1], "f5b-valid")) }, AsNonMember: true),
            new("administrator order twin", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], TooLong), SensorRow(i[1], "f5b-valid")) }),
            new("validation after key fill", TwoSensors,
                i => new UpdateMultipleRequest
                {
                    Targets = Targets(Sensor,
                        new Entity(Sensor, Keys(SensorId, i[0], P1)) { ["new_name"] = TooLong },
                        new Entity(Sensor, Keys(SensorId, i[1], P1)) { ["new_name"] = "f5b-updated" }),
                }),
            new("validation after key fill, non-member", TwoSensors,
                i => new UpdateMultipleRequest
                {
                    Targets = Targets(Sensor,
                        new Entity(Sensor, Keys(SensorId, i[0], P1)) { ["new_name"] = TooLong },
                        new Entity(Sensor, Keys(SensorId, i[1], P1)) { ["new_name"] = "f5b-updated" }),
                }, AsNonMember: true),
            new("non-member DeleteMultiple by key", TwoSensors,
                i => new DeleteMultipleRequest { Targets = [new EntityReference(Sensor, Keys(SensorId, i[0], P1)), new EntityReference(Sensor, Keys(SensorId, i[1], P1))] },
                AsNonMember: true),
            new("optional parameters", None, i =>
            {
                var request = new CreateMultipleRequest
                {
                    Targets = Targets(Cosmos, new Entity(Cosmos, i[0]) { ["pb_name"] = "f5b-opt1" }, new Entity(Cosmos, i[1]) { ["pb_name"] = "f5b-opt2" }),
                };
                request["SuppressDuplicateDetection"] = true;
                request["SolutionUniqueName"] = "f5bnosuchsolution";
                request[PartitionParameter] = P2;
                return request;
            }, Step: BulkStep.Dump),
            new("null target", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], "f5b-valid"), null) }),
            new("change set, administrator", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], "f5b-valid"), SensorRow(i[1], "f5b-valid")) }, InChangeSet: true),
            new("change set, non-member", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], "f5b-valid"), SensorRow(i[1], "f5b-valid")) },
                AsNonMember: true, InChangeSet: true),
            new("change set, invalid first target", None,
                i => new CreateMultipleRequest { Targets = Targets(Sensor, SensorRow(i[0], TooLong), SensorRow(i[1], "f5b-valid")) }, InChangeSet: true),
        ];
    }

    /// <summary>
    /// An entity of the caller after the call: <c>Id</c>, <c>partitionid</c> (or <c>absent</c>), <c>KeyAttributes</c> by name, and the
    /// attribute keys in order.
    /// </summary>
    private static string EntityText(string label, Entity? entity) => entity is null
        ? "  " + label + ": null\n"
        : new StringBuilder("  ").Append(label).Append(": ").Append(entity.LogicalName).Append(" Id=").Append(entity.Id.ToString("D"))
            .Append(", partitionid=").Append(entity.Attributes.TryGetValue(Pid, out var p) ? Short(p) : "absent")
            .Append(", KeyAttributes=[").Append(string.Join(", ", entity.KeyAttributes.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => k.Key + "=" + Short(k.Value)))).Append(']')
            .Append(", Attributes=[").Append(string.Join(", ", entity.Attributes.Keys)).Append("]\n").ToString();

    /// <summary>
    /// The caller's <c>Targets</c> after the call: each entity or reference, and for each choice or lookup value the rows hold, the values
    /// and whether they are still one instance.
    /// </summary>
    private static string TargetsText(OrganizationRequest request)
    {
        var text = new StringBuilder();
        switch (request.Parameters.TryGetValue("Targets", out var targets) ? targets : null)
        {
            case EntityCollection collection:
                for (var i = 0; i < collection.Entities.Count; i++) text.Append(EntityText($"caller Targets[{i}]", collection.Entities[i]));
                var entities = collection.Entities.Where(e => e is not null).ToList();
                foreach (var name in entities.SelectMany(e => e.Attributes).Where(a => a.Value is EntityReference or OptionSetValue)
                             .Select(a => a.Key).Distinct().Order(StringComparer.Ordinal))
                {
                    var values = entities.Select(e => e.Attributes.TryGetValue(name, out var v) ? v : null).Where(v => v is not null).ToList();
                    text.Append("  caller Targets ").Append(name).Append(": ").Append(string.Join(", ", values.Select(Short))).Append(", one instance=")
                        .Append(values.Distinct(ReferenceEqualityComparer.Instance).Count() == 1 ? "true" : "false").Append('\n');
                }
                break;
            case EntityReferenceCollection references:
                for (var i = 0; i < references.Count; i++)
                    text.Append("  caller Targets[").Append(i).Append("]: ").Append(references[i].LogicalName).Append(" Id=").Append(references[i].Id.ToString("D"))
                        .Append(", KeyAttributes=[").Append(string.Join(", ", references[i].KeyAttributes.OrderBy(k => k.Key, StringComparer.Ordinal)
                            .Select(k => k.Key + "=" + Short(k.Value)))).Append("]\n");
                break;
            case var other:
                text.Append("  caller Targets: ").Append(other?.GetType().Name ?? "null").Append('\n');
                break;
        }
        return text.ToString();
    }

    /// <summary>The response's <c>Ids</c> (a list) and session token (by role, <c>none</c> when absent); other results by name and type.</summary>
    private static string ResultsText(OrganizationResponse? response, IReadOnlyDictionary<long, Guid> versions)
    {
        if (response is null) return "";
        var text = new StringBuilder();
        foreach (var (key, value) in response.Results.OrderBy(p => p.Key, StringComparer.Ordinal))
            text.Append("  result ").Append(key).Append(": ").Append(value switch
            {
                Guid[] ids => "Guid[" + ids.Length.ToString(CultureInfo.InvariantCulture) + "] [" + string.Join(", ", ids.Select(i => i.ToString("D"))) + "]",
                _ when key == SessionToken => TokenText(value, versions),
                _ => value?.GetType().Name ?? "null",
            }).Append('\n');
        if (!response.Results.ContainsKey(SessionToken)) text.Append("  result ").Append(SessionToken).Append(": none\n");
        return text.ToString();
    }

    /// <summary>The ids of the <c>pb_pipe2log</c> rows (the context dump's log).</summary>
    private static async Task<HashSet<Guid>> DumpIdsAsync(CoreScenarioKit kit) =>
        [.. (await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id FROM data.{TestEntities.PipeLog2}")).Select(r => (Guid)r[0]!)];

    /// <summary>
    /// The dumps the call wrote (the <c>pb_pipe2log</c> rows not in <paramref name="before"/>), in their sequence order: the
    /// <c>InputParameters</c> block of each (the rows are deleted by <see cref="ForgetDumpsAsync"/>).
    /// </summary>
    private static async Task<string> DumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        var dumps = new List<(int Seq, Guid Id, string Name, string Data)>();
        foreach (var row in await TestSql.RowsAsync(kit.ConnectionString, $"SELECT {TestEntities.PipeLog2}id, pb_name, pb_data FROM data.{TestEntities.PipeLog2}"))
        {
            var id = (Guid)row[0]!;
            if (before.Contains(id)) continue;
            var data = ((string?)row[2] ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = data.IndexOf('\n', StringComparison.Ordinal);
            dumps.Add((int.Parse(data[..eol].Replace("Seq: ", "", StringComparison.Ordinal), CultureInfo.InvariantCulture), id, (string)row[1]!, data[(eol + 1)..]));
        }
        var text = new StringBuilder("  dumps: ").Append(dumps.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var (_, _, name, data) in dumps.OrderBy(d => d.Seq))
            text.Append("  --- dump ").Append(name).Append(" ---\n").Append(string.Concat(Block(data, "InputParameters").Split('\n').Where(l => l.Length > 0)
                .Select(l => "  " + l + "\n")));
        return PluginTokens(text.ToString());
    }

    /// <summary>Deletes, by id, the <c>pb_pipe2log</c> rows not in <paramref name="before"/> (the rows a case's step wrote).</summary>
    private static async Task ForgetDumpsAsync(CoreScenarioKit kit, HashSet<Guid> before)
    {
        foreach (var id in await DumpIdsAsync(kit))
            if (!before.Contains(id))
                await TestSql.ExecAsync(kit.ConnectionString, $"DELETE FROM data.{TestEntities.PipeLog2} WHERE {TestEntities.PipeLog2}id = @id", ("@id", id));
    }

    /// <summary>The context property <paramref name="name"/> of a dump with its nested lines (the lines up to the next property).</summary>
    private static string Block(string dump, string name)
    {
        var lines = dump.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("  " + name + ":", StringComparison.Ordinal));
        start.Should().BeGreaterThan(0, $"the dump has {name}");
        var text = new StringBuilder(lines[start]).Append('\n');
        for (var i = start + 1; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++) text.Append(lines[i]).Append('\n');
        return text.ToString();
    }

    /// <summary>The plug-in's identity tokens numbered <c>@1</c>, <c>@2</c>... in first-seen order (the same instance, the same number).</summary>
    private static string PluginTokens(string text)
    {
        var tokens = new Dictionary<string, string>();
        return PluginToken.Replace(text, m =>
        {
            if (!tokens.TryGetValue(m.Value, out var n)) tokens[m.Value] = n = "@" + (tokens.Count + 1).ToString(CultureInfo.InvariantCulture);
            return n;
        });
    }

    /// <summary>Deletes the steps and plug-in types of <paramref name="steps"/> and <paramref name="types"/> by id, then invalidates the step registry.</summary>
    private static async Task ForgetRegistrationsAsync(CoreScenarioKit kit, IEnumerable<Guid> steps, IEnumerable<Guid> types)
    {
        foreach (var step in steps)
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.sdkmessageprocessingstep WHERE sdkmessageprocessingstepid = @id", ("@id", step));
        foreach (var type in types)
            await TestSql.ExecAsync(kit.ConnectionString, "DELETE FROM data.plugintype WHERE plugintypeid = @id", ("@id", type));
        kit.Services.GetRequiredService<StepRegistry>().Invalidate();
    }

    /// <summary>
    /// Review Focus 1 to 3 (<c>bulk.txt</c>), through the organization service only, as the administrator or the non-member: a
    /// post-operation step that changes in place the choice two CreateMultiple rows share (the same request without the step is
    /// <c>elastic-message-golden/bulk.txt</c>); a CreateMultiple with an invalid and a valid target, and with two valid targets; an
    /// UpdateMultiple by key whose first target is invalid; a DeleteMultiple by key; the optional parameters of a CreateMultiple and
    /// what a single's step at 20 sees of them; a null target; a CreateMultiple in a change set. Per case: the outcome (and the fault's
    /// <c>Plugin.BulkApiErrorDetails</c>), the response's <c>Ids</c> and session token by role, the caller's <c>Targets</c> after the
    /// call, the stored rows, and the dumps of a
    /// step.
    /// </summary>
    [Fact]
    public async Task Bulk_singles_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        await kit.EnsurePipeAsync();
        var cases = BulkCases();
        var all = Enumerable.Range(0, 5 * cases.Count).Select(k => Fixed(100 + k)).ToList();
        var (steps, types) = (new List<Guid>(), new List<Guid>());
        await ForgetAsync(kit, all);
        var file = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(kit.Admin, PluginTestHelper.TestPluginBytes);
            for (var c = 0; c < cases.Count; c++)
            {
                var bulk = cases[c];
                var ids = Enumerable.Range(0, 5).Select(k => Fixed(100 + 5 * c + k)).ToArray();
                for (var k = 0; k < ids.Length; k++) kit.Name(ids[k], $"case {c} row {k}");
                await ForgetAsync(kit, ids);
                foreach (var (table, id, partition) in bulk.Arrange(ids))
                {
                    var row = table == Cosmos
                        ? new Entity(Cosmos, id) { ["pb_name"] = "f5b-arranged", ["new_choice"] = new OptionSetValue(ChoiceA) }
                        : new Entity(Sensor, id) { ["new_name"] = "f5b-arranged", [Ttl] = 3600 };
                    if (partition is not null) row[Pid] = partition;
                    await kit.Admin.CreateAsync(row);
                }
                var registered = new List<Guid>();
                var registeredTypes = new List<Guid>();
                var before = await DumpIdsAsync(kit);
                try
                {
                    switch (bulk.Step)
                    {
                        case BulkStep.PostOperationChoice:
                            var inPlace = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.InPlaceOptionPlugin");
                            registeredTypes.Add(inPlace);
                            registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, inPlace, "Create", Cosmos, 40,
                                config: $"new_choice={ChoiceB}|pb_name=f5b-row1"));
                            break;
                        case BulkStep.Dump:
                            var dump = await PluginTestHelper.RegisterTypeAsync(kit.Admin, assembly, "Xrmd.TestPlugins.ContextDumpPlugin");
                            registeredTypes.Add(dump);
                            registered.Add(await PluginTestHelper.RegisterStepAsync(kit.Admin, dump, "Create", Cosmos, 20, config: TestEntities.PipeLog2));
                            break;
                    }
                    steps.AddRange(registered);
                    types.AddRange(registeredTypes);
                    kit.Services.GetRequiredService<StepRegistry>().Invalidate();

                    var request = bulk.Request(ids);
                    var objectId = bulk.AsNonMember ? NonMember : fx.AdminObjectId;
                    (OrganizationResponse? Response, Exception? Fault) outcome;
                    if (bulk.InChangeSet)
                    {
                        var (service, changeSet) = TestServices.NewOrganizationServiceInChangeSet(kit.Services, objectId);
                        await using (changeSet)
                        {
                            await changeSet.BeginAsync(default);
                            outcome = await RunAsync(service, request);
                        }
                    }
                    else outcome = await RunAsync(TestServices.NewOrganizationService(kit.Services, objectId), request);

                    file.Append(OutcomeLine(bulk.Name, outcome.Response, outcome.Fault))
                        .Append(ResultsText(outcome.Response, await VersionsAsync(kit, ids)))
                        .Append(TargetsText(request))
                        .Append(await StoredAsync(kit, ids));
                    if (bulk.Step == BulkStep.Dump) file.Append(await DumpsAsync(kit, before));
                }
                finally
                {
                    try { await ForgetRegistrationsAsync(kit, registered, registeredTypes); }
                    finally { await ForgetDumpsAsync(kit, before); }
                }
            }
            CoreDump.AssertGolden("bulk.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetRegistrationsAsync(kit, steps, types);
            await ForgetAsync(kit, all);
        }
    }

    /// <summary>
    /// Task 2, Review Focus 1: the administrator's CreateMultiple of two <c>new_ed2cosmos</c> rows that share one choice and one lookup
    /// to an account the test creates. The singles run on one request chain over the bulk request's mirror, so the two model Creates
    /// the core sees hold one model instance for each shared value; both rows are stored with that choice and account.
    /// </summary>
    [Fact]
    public async Task Bulk_singles_share_one_model_value()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var (first, second, account) = (Fixed(500), Fixed(501), Fixed(502));
        var all = new List<Guid> { first, second, account };
        await ForgetAsync(kit, all);
        try
        {
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f5b-shared" });
            var (choice, lookup) = (new OptionSetValue(ChoiceA), new EntityReference("account", account));
            var request = new CreateMultipleRequest
            {
                Targets = Targets(Cosmos,
                    new Entity(Cosmos, first) { ["pb_name"] = "f5b-share1", [Pid] = P1, ["new_choice"] = choice, ["new_accountid"] = lookup },
                    new Entity(Cosmos, second) { ["pb_name"] = "f5b-share2", [Pid] = P1, ["new_choice"] = choice, ["new_accountid"] = lookup }),
            };
            var seen = new List<ModelRequest>();
            CoreOperations.MessageRequest.Value = seen.Add;
            (OrganizationResponse? Response, Exception? Fault) outcome;
            try
            {
                outcome = await RunAsync(TestServices.NewOrganizationService(kit.Services, fx.AdminObjectId), request);
            }
            finally
            {
                CoreOperations.MessageRequest.Value = null;
            }

            outcome.Fault.Should().BeNull();
            var creates = seen.Where(r => r.Name == "Create").ToList();
            creates.Should().HaveCount(2);
            var targets = creates.Select(r => r.Parameters["Target"].Should().BeOfType<Xrmd.Model.Records.Record>().Subject).ToList();
            targets.Select(t => t.Id).Should().Equal(first, second);
            targets[1]["new_choice"].Should().NotBeNull().And.BeSameAs(targets[0]["new_choice"]);
            targets[1]["new_accountid"].Should().NotBeNull().And.BeSameAs(targets[0]["new_accountid"]);
            var rows = await TestSql.RowsAsync(kit.ConnectionString,
                $"SELECT {CosmosId}, new_choice, new_accountid FROM data.{Cosmos} WHERE {CosmosId} IN ({InList([first, second])}) ORDER BY {CosmosId}");
            rows.Should().HaveCount(2);
            foreach (var row in rows)
            {
                Convert.ToInt32(row[1], CultureInfo.InvariantCulture).Should().Be(ChoiceA);
                row[2].Should().Be(account);
            }
        }
        finally
        {
            await ForgetAsync(kit, all);
        }
    }

    // ---- Review Focus 4: the rollup Target ------------------------------------------------------------------------------------

    /// <summary>
    /// Review Focus 4 (<c>rollup.txt</c>): <c>CalculateRollupField</c> through the organization service, as the administrator and as the
    /// non-member, with the field <c>xrmv_ordertotal</c> on <c>account</c> and <c>name</c> on the elastic <c>new_ed1sensor</c> (as
    /// <c>rollup-edge-golden</c>): a key on a standard table, a standard row by id (no such row), an elastic primary-id key without a row
    /// and of a stored row, an id and a key that differ, a key attribute that is not a key, an unknown table, an upper-case standard and
    /// elastic table name, and a <c>Target</c> that is an <c>Entity</c>. Per case the outcome and the caller's <c>Target</c> after the call.
    /// </summary>
    [Fact]
    public async Task Rollup_targets_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        const string Total = "xrmv_ordertotal";
        var (missingAccount, missingSensor, stored, other, upper) = (Fixed(200), Fixed(201), Fixed(202), Fixed(203), Fixed(204));
        var all = Enumerable.Range(200, 10).Select(Fixed).ToList();
        await ForgetAsync(kit, all);
        var file = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            kit.Name(missingAccount, "missing account");
            kit.Name(missingSensor, "missing sensor");
            kit.Name(stored, "stored sensor");
            kit.Name(other, "other id");
            kit.Name(upper, "upper-case sensor key");
            await kit.Admin.CreateAsync(new Entity(Sensor, stored) { ["new_name"] = "f5b-rollup", [Pid] = P1, [Ttl] = 3600 });
            static CalculateRollupFieldRequest Calculate(EntityReference target, string field) => new() { Target = target, FieldName = field };
            var cases = new (string Name, Func<OrganizationRequest> Request)[]
            {
                ("standard table by key", () => Calculate(new EntityReference("account") { KeyAttributes = { ["accountnumber"] = "f5b-1" } }, Total)),
                ("standard table by id, no row", () => Calculate(new EntityReference("account", missingAccount), Total)),
                ("elastic primary-id key, no row", () => Calculate(new EntityReference(Sensor) { KeyAttributes = { [SensorId] = missingSensor } }, "name")),
                ("elastic primary-id key and partition of a stored row",
                    () => Calculate(new EntityReference(Sensor) { KeyAttributes = { [SensorId] = stored, [Pid] = P1 } }, "name")),
                ("elastic id and key differ", () => Calculate(new EntityReference(Sensor, other) { KeyAttributes = { [SensorId] = missingSensor } }, "name")),
                ("elastic key attribute that is not a key", () => Calculate(new EntityReference(Sensor) { KeyAttributes = { ["new_name"] = "f5b-rollup" } }, "name")),
                ("unknown table", () => Calculate(new EntityReference("new_f5bnosuch", missingAccount), Total)),
                ("upper-case standard table", () => Calculate(new EntityReference("ACCOUNT", missingAccount), Total)),
                ("upper-case elastic table by key", () => Calculate(new EntityReference("NEW_ED1SENSOR") { KeyAttributes = { ["new_ed1sensorid"] = upper } }, "name")),
                ("Target an Entity", () => new OrganizationRequest("CalculateRollupField")
                {
                    ["Target"] = new Entity("account", missingAccount), ["FieldName"] = Total,
                }),
            };
            foreach (var (who, objectId) in new[] { ("administrator", fx.AdminObjectId), ("non-member", NonMember) })
            {
                file.Append("=== ").Append(who).Append(" ===\n");
                foreach (var (name, build) in cases)
                {
                    var request = build();
                    var (response, fault) = await RunAsync(TestServices.NewOrganizationService(kit.Services, objectId), request);
                    file.Append(OutcomeLine(name, response, fault));
                    file.Append(string.Concat(CoreDump.ValueText("caller Target", request.Parameters.TryGetValue("Target", out var t) ? t : null)
                        .Split('\n').Where(l => l.Length > 0).Select(l => "  " + l + "\n")));
                }
            }
            CoreDump.AssertGolden("rollup.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, all);
        }
    }

    // ---- Review Focus 5: the stored partition and the key routing --------------------------------------------------------------

    /// <summary>
    /// Review Focus 5 (<c>partition.txt</c>): <see cref="OrganizationService.StoredPartitionAsync"/> as the administrator and as the
    /// non-member on a standard table, a missing elastic row, rows stored in two partitions and without one, an unknown table and the
    /// upper-case names of a standard and an elastic table. Per case <c>{case}: {partition or "null"}</c> or the fault line.
    /// </summary>
    [Fact]
    public async Task Stored_partitions_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var (account, missing, first, second, none) = (Fixed(300), Fixed(301), Fixed(302), Fixed(303), Fixed(304));
        var all = Enumerable.Range(300, 10).Select(Fixed).ToList();
        await ForgetAsync(kit, all);
        var file = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            kit.Name(account, "account");
            kit.Name(missing, "missing sensor");
            kit.Name(first, "sensor in f5b-p1");
            kit.Name(second, "sensor in f5b-p2");
            kit.Name(none, "sensor without partition");
            await kit.Admin.CreateAsync(new Entity("account", account) { ["name"] = "f5b-partition" });
            await kit.Admin.CreateAsync(new Entity(Sensor, first) { ["new_name"] = "f5b-partition", [Pid] = P1, [Ttl] = 3600 });
            await kit.Admin.CreateAsync(new Entity(Sensor, second) { ["new_name"] = "f5b-partition", [Pid] = P2, [Ttl] = 3600 });
            await kit.Admin.CreateAsync(new Entity(Sensor, none) { ["new_name"] = "f5b-partition", [Ttl] = 3600 });
            var cases = new (string Name, string Table, Guid Id)[]
            {
                ("standard table, a stored row", "account", account),
                ("standard table, no row", "account", missing),
                ("elastic table, missing row", Sensor, missing),
                ("elastic row in f5b-p1", Sensor, first),
                ("elastic row in f5b-p2", Sensor, second),
                ("elastic row without partition", Sensor, none),
                ("unknown table", "new_f5bnosuch", first),
                ("upper-case standard table", "ACCOUNT", account),
                ("upper-case elastic table", "NEW_ED1SENSOR", first),
            };
            foreach (var (who, objectId) in new[] { ("administrator", fx.AdminObjectId), ("non-member", NonMember) })
            {
                file.Append("=== ").Append(who).Append(" ===\n");
                foreach (var (name, table, id) in cases)
                {
                    try
                    {
                        var partition = await TestServices.NewOrganizationService(kit.Services, objectId).StoredPartitionAsync(table, id);
                        file.Append(name).Append(": ").Append(partition is null ? "null" : CoreDump.Quote(partition)).Append('\n');
                    }
                    catch (Exception ex)
                    {
                        file.Append(OutcomeLine(name, null, Unwrap(ex)));
                    }
                }
            }
            CoreDump.AssertGolden("partition.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, all);
        }
    }

    /// <summary>
    /// What the <c>CoreOperations.MessageRequest</c> seam saw at the core: per model request <c>seam: {name}({parameter names in order})</c>
    /// and its <c>Target</c> reference (table, id, key attribute names); <c>seam: not reached</c> when the core saw none.
    /// </summary>
    private static string SeamText(List<ModelRequest> seen)
    {
        if (seen.Count == 0) return "  seam: not reached\n";
        var text = new StringBuilder();
        foreach (var request in seen)
        {
            text.Append("  seam: ").Append(request.Name).Append('(').Append(string.Join(", ", request.Parameters.Keys.Order(StringComparer.Ordinal))).Append(')');
            if (request.Parameters.TryGetValue("Target", out var target) && target is RecordReference reference)
                text.Append(" Target=").Append(reference.LogicalName).Append(' ').Append(reference.Id.ToString("D"))
                    .Append(" KeyAttributes=[").Append(string.Join(", ", reference.KeyAttributes.Keys)).Append(']');
            if (request.Parameters.TryGetValue(PartitionParameter, out var partition)) text.Append(' ').Append(PartitionParameter).Append('=').Append(Short(partition));
            text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// Review Focus 5 (<c>keys.txt</c>), through
    /// <see cref="OrganizationServiceSdk.ExecuteAsync(OrganizationService, OrganizationRequest, CancellationToken)"/> as the
    /// administrator: Delete of a standard row with the <c>partitionId</c> parameter and by key (their Retrieve twins are already in
    /// <c>elastic-edge-golden/keys.txt</c>), Retrieve and Delete with an unknown table and the upper-case names of a standard and an
    /// elastic table; and the non-member's Retrieve of an unknown table, of a standard row by id, and Delete
    /// of a standard row by key. Per case the outcome, what the <c>CoreOperations.MessageRequest</c> seam saw at the core (the route the
    /// edge took), the returned <c>Entity</c>'s id and <c>partitionid</c> (Retrieve) and whether the arranged row is gone or kept.
    /// </summary>
    [Fact]
    public async Task Key_references_are_todays()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await ElasticEdgeProbeTests.EnsureTablesAsync(kit);
        await ElasticMessageProbeTests.EnsureCosmosTableAsync(kit);
        var all = Enumerable.Range(400, 20).Select(Fixed).ToList();
        await ForgetAsync(kit, all);
        var file = new StringBuilder();
        try
        {
            kit.Name(NonMember, "non-member object id");
            // (name, as the non-member, the row arranged: (table, id, partition, account number), the request, the table the row is in)
            var cases = new (string Name, bool NonMember, (string Table, Guid Id, string? Partition, string? Number)? Row, Func<OrganizationRequest> Request)[]
            {
                ("Delete standard row by id with the partitionId parameter", false, ("account", Fixed(400), null, null),
                    () => new DeleteRequest { Target = new EntityReference("account", Fixed(400)), [PartitionParameter] = P1 }),
                ("Delete standard row by key", false, ("account", Fixed(401), null, "f5b-401"),
                    () => new DeleteRequest { Target = new EntityReference("account") { KeyAttributes = { ["accountnumber"] = "f5b-401" } } }),
                ("Retrieve unknown table", false, null,
                    () => new RetrieveRequest { Target = new EntityReference("new_f5bnosuch", Fixed(402)), ColumnSet = new ColumnSet(true) }),
                ("Delete unknown table", false, null, () => new DeleteRequest { Target = new EntityReference("new_f5bnosuch", Fixed(402)) }),
                ("Retrieve upper-case standard table", false, ("account", Fixed(403), null, null),
                    () => new RetrieveRequest { Target = new EntityReference("ACCOUNT", Fixed(403)), ColumnSet = new ColumnSet("name") }),
                ("Delete upper-case standard table", false, ("account", Fixed(404), null, null),
                    () => new DeleteRequest { Target = new EntityReference("ACCOUNT", Fixed(404)) }),
                ("Retrieve upper-case elastic table with the partitionId parameter", false, (Sensor, Fixed(405), P1, null),
                    () => new RetrieveRequest { Target = new EntityReference("NEW_ED1SENSOR", Fixed(405)), ColumnSet = new ColumnSet("new_name"), [PartitionParameter] = P1 }),
                ("Delete upper-case elastic table by key", false, (Sensor, Fixed(406), P1, null),
                    () => new DeleteRequest { Target = new EntityReference("NEW_ED1SENSOR", Keys(SensorId, Fixed(406), P1)) }),
                ("non-member Retrieve unknown table", true, null,
                    () => new RetrieveRequest { Target = new EntityReference("new_f5bnosuch", Fixed(402)), ColumnSet = new ColumnSet(true) }),
                ("non-member Retrieve standard row by id", true, ("account", Fixed(407), null, null),
                    () => new RetrieveRequest { Target = new EntityReference("account", Fixed(407)), ColumnSet = new ColumnSet("name") }),
                ("non-member Delete standard row by key", true, ("account", Fixed(408), null, "f5b-408"),
                    () => new DeleteRequest { Target = new EntityReference("account") { KeyAttributes = { ["accountnumber"] = "f5b-408" } } }),
            };
            foreach (var (name, nonMember, row, build) in cases)
            {
                if (row is { } arranged)
                {
                    kit.Name(arranged.Id, name + " row");
                    await ForgetAsync(kit, [arranged.Id]);
                    var entity = arranged.Table == "account"
                        ? new Entity("account", arranged.Id) { ["name"] = "f5b-keys" }
                        : new Entity(Sensor, arranged.Id) { ["new_name"] = "f5b-keys", [Ttl] = 3600 };
                    if (arranged.Partition is not null) entity[Pid] = arranged.Partition;
                    if (arranged.Number is not null) entity["accountnumber"] = arranged.Number;
                    await kit.Admin.CreateAsync(entity);
                }
                var request = build();
                var seen = new List<ModelRequest>();
                CoreOperations.MessageRequest.Value = seen.Add;
                (OrganizationResponse? Response, Exception? Fault) outcome;
                try
                {
                    outcome = await RunAsync(TestServices.NewOrganizationService(kit.Services, nonMember ? NonMember : fx.AdminObjectId), request);
                }
                finally
                {
                    CoreOperations.MessageRequest.Value = null;
                }
                var (response, fault) = outcome;
                file.Append(OutcomeLine(name, response, fault)).Append(SeamText(seen));
                if (response?.Results.TryGetValue("Entity", out var value) == true && value is Entity entityBack)
                    file.Append("  Entity: ").Append(entityBack.LogicalName).Append(" Id=").Append(entityBack.Id.ToString("D")).Append(", partitionid=")
                        .Append(entityBack.Attributes.TryGetValue(Pid, out var p) ? Short(p) : "absent").Append('\n');
                if (row is { } kept)
                {
                    var pk = kept.Table + "id";
                    var count = await TestSql.CountAsync(kit.ConnectionString, $"SELECT COUNT(*) FROM data.{kept.Table} WHERE {pk} = @id", ("@id", kept.Id));
                    file.Append("  row: ").Append(count > 0 ? "kept" : "gone").Append('\n');
                }
            }
            CoreDump.AssertGolden("keys.txt", kit.Normalize(file.ToString()), Golden);
        }
        finally
        {
            await ForgetAsync(kit, all);
        }
    }

    /// <summary>
    /// Decision 3: <c>ElasticRecordKey</c> and <c>ElasticRecords</c> have no SDK member left, the SDK <c>NormalizeRollupTarget</c> is gone,
    /// their SDK half file is deleted, <c>StoredPartitionAsync</c> is in the SDK-free part of the organization service and its SDK
    /// edge calls none of the removed members.
    /// </summary>
    [Fact]
    public void Elastic_sdk_half_is_gone()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        static bool IsSdk(Type type) =>
            (type.IsByRef || type.IsArray ? type.GetElementType()! : type).Namespace is { } ns
            && (ns.StartsWith("Microsoft.Xrm", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm", StringComparison.Ordinal));
        foreach (var type in new[] { typeof(Xrmd.Core.Elastic.ElasticRecordKey), typeof(Xrmd.Core.Elastic.ElasticRecords) })
            foreach (var method in type.GetMethods(all))
                method.GetParameters().Where(p => IsSdk(p.ParameterType)).Should().BeEmpty($"{type.Name}.{method.Name} is on the model");
        typeof(CoreOperations).GetMethods(all)
            .Where(m => m.Name == "NormalizeRollupTarget" && m.GetParameters().Any(p => p.ParameterType == typeof(EntityReference)))
            .Should().BeEmpty("the SDK twin is removed");
        var root = ElasticEdgeProbeTests.RepositoryRoot();
        File.Exists(Path.Combine(root, "src/Xrmd.Core/Sdk/Elastic.Sdk.cs")).Should().BeFalse("the SDK half of the elastic members is deleted");
        File.ReadAllText(Path.Combine(root, "src/Xrmd.Core/OrganizationService.cs")).Should().Contain("Task<string?> StoredPartitionAsync(",
            "the stored partition is read on the model");
        var edge = File.ReadAllText(Path.Combine(root, "src/Xrmd.Sdk.Adapters/Core/Sdk/OrganizationService.Sdk.cs"));
        foreach (var call in new[]
                 {
                     "ElasticRecords.CarryParameters(", "ElasticRecords.CarrySessionToken(", "ElasticRecords.NeedsKey(", "ElasticRecords.StoredPartitionAsync(",
                 })
            edge.Should().NotContain(call, "the SDK edge uses its own helpers and the model members");
    }
}
