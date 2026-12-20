using System.Data.Common;
using System.Globalization;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiUnboundProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2f6c5a (Decision 3): the model twin <see cref="AutoNumberMessages.ExecuteAsync(ModelRequest, Caller, DataSession?, CancellationToken)"/>
/// and the SDK shim <see cref="SdkAutoNumberMessagesTestExtensions.ExecuteAsync(AutoNumberMessages, OrganizationRequest, Caller, DataSession?, CancellationToken)"/> answer,
/// refuse and leave the stored sequence as a written-out copy of the SDK body they replace (<see cref="TodaysExecuteAsync"/>), on the
/// autonumber column of the table of <see cref="WebApiUnboundProbeTests"/> (<c>new_f6c5aseed.new_code</c>), each input run on a fresh
/// sequence. The test's own ids are <c>d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}</c>, 7000 to 7099.
/// </summary>
[Collection("xrmd")]
public sealed class AutoNumberTwinTests(XrmdFixture fx)
{
    private const string Table = Probe.Table, Code = Probe.Code;

    private static string I(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static OrganizationRequest Set(object? value, string table = Table, string column = Code) =>
        Plain("SetAutoNumberSeed", ("EntityName", table), ("AttributeName", column), ("Value", value));

    private static OrganizationRequest Get(string name, string table = Table, string column = Code) =>
        Plain(name, ("EntityName", table), ("AttributeName", column));

    /// <summary>Every accepted input, each with whether the sequence has given a value since its seed before the call.</summary>
    private static IEnumerable<(string Label, OrganizationRequest Request, bool Taken)> Inputs()
    {
        foreach (var taken in new[] { false, true })
        {
            var state = taken ? ", a value taken" : ", at its seed";
            yield return ("SetAutoNumberSeed typed" + state, new SetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code, Value = 2500 }, taken);
            yield return ("GetAutoNumberSeed typed" + state, new GetAutoNumberSeedRequest { EntityName = Table, AttributeName = Code }, taken);
            yield return ("GetNextAutoNumberValue typed" + state, new GetNextAutoNumberValueRequest { EntityName = Table, AttributeName = Code }, taken);
            yield return ("GetAutoNumberSeed plain" + state, Get("GetAutoNumberSeed"), taken);
            yield return ("GetNextAutoNumberValue plain" + state, Get("GetNextAutoNumberValue"), taken);
        }
        yield return ("SetAutoNumberSeed, Value an Int32", Set(2600), false);
        yield return ("SetAutoNumberSeed, Value an Int64", Set(2700L), false);
        yield return ("SetAutoNumberSeed, Value an Int64 beyond Int32", Set(5000000000L), false);
        yield return ("SetAutoNumberSeed, Value Int64.MaxValue", Set(long.MaxValue), false);
        yield return ("SetAutoNumberSeed, Value an Int32 zero", Set(0), false);
        yield return ("SetAutoNumberSeed, Value an Int64 zero", Set(0L), false);
        yield return ("SetAutoNumberSeed, the table and the column in upper case", Set(2800L, Table.ToUpperInvariant(), Code.ToUpperInvariant()), false);
        yield return ("GetAutoNumberSeed, the table and the column in upper case", Get("GetAutoNumberSeed", Table.ToUpperInvariant(), Code.ToUpperInvariant()), false);
        yield return ("GetNextAutoNumberValue, the table and the column in upper case", Get("GetNextAutoNumberValue", Table.ToUpperInvariant(), Code.ToUpperInvariant()), true);
        yield return ("SetAutoNumberSeed, the parameters in another order", Plain("SetAutoNumberSeed", ("Value", 2900L), ("AttributeName", Code), ("EntityName", Table)), false);
        yield return ("SetAutoNumberSeed, an unknown parameter", Plain("SetAutoNumberSeed", ("EntityName", Table), ("AttributeName", Code), ("Value", 3000L), ("Foo", 1)), false);
        yield return ("GetAutoNumberSeed, an unknown parameter", Plain("GetAutoNumberSeed", ("EntityName", Table), ("AttributeName", Code), ("Value", 1)), false);
        foreach (var name in new[] { "setautonumberseed", "SETAUTONUMBERSEED", "getAutoNumberSeed", "GETNEXTAUTONUMBERVALUE", "getnextautonumbervalue" })
            yield return (name + ", the name in another casing", Plain(name, ("EntityName", Table), ("AttributeName", Code), ("Value", 3100L)), true);
    }

    /// <summary>
    /// For each input, on a fresh sequence each time: the shim (given the request as it is) and the copy of today's body give the same
    /// response type, <c>ResponseName</c> and results (key, value and CLR type); the model twin given the request read in
    /// (<see cref="SdkMirror.In(OrganizationRequest)"/>) gives the name, keys, values and CLR types of <see cref="SdkMessages.ToModel(OrganizationResponse)"/>
    /// of the copy's response; and the three leave the same stored sequence (S.2f6c5a, Decision 3).
    /// </summary>
    [Fact]
    public async Task Autonumber_twins_agree()
    {
        await using var kit = await Probe.StartAsync(fx);
        var messages = kit.Services.GetRequiredService<AutoNumberMessages>();
        var caller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        var count = 0;
        try
        {
            foreach (var (label, request, taken) in Inputs())
            {
                await FreshAsync(kit, taken);
                var today = await TodaysExecuteAsync(kit, Copy(request), caller, null);
                var todaySequence = await SequenceAsync(kit);

                await FreshAsync(kit, taken);
                var shim = await messages.ExecuteAsync(request, caller, null, CancellationToken.None);
                (await SequenceAsync(kit)).Should().Be(todaySequence, label);
                shim.GetType().Should().Be(today.GetType(), label);
                shim.ResponseName.Should().Be(today.ResponseName, label);
                Results(shim.Results).Should().Be(Results(today.Results), label);

                await FreshAsync(kit, taken);
                ModelResponse model = await messages.ExecuteAsync(new SdkMirror().In(Copy(request))!, caller, null, CancellationToken.None);
                (await SequenceAsync(kit)).Should().Be(todaySequence, label);
                var expected = today.ToModel();
                model.Name.Should().Be(expected.Name, label);
                Results(model.Results).Should().Be(Results(expected.Results), label);
                count++;
            }

            // In a session of the caller's: committed, then rolled back.
            foreach (var commit in new[] { true, false })
            {
                var label = commit ? "in a committed session" : "in a rolled back session";
                await FreshAsync(kit, false);
                await InSessionAsync(kit, commit, s => TodaysExecuteAsync(kit, Set(4000L), caller, s));
                var todaySequence = await SequenceAsync(kit);
                await FreshAsync(kit, false);
                await InSessionAsync(kit, commit, s => messages.ExecuteAsync(Set(4000L), caller, s, CancellationToken.None));
                (await SequenceAsync(kit)).Should().Be(todaySequence, label);
                await FreshAsync(kit, false);
                await InSessionAsync(kit, commit, s => messages.ExecuteAsync(new SdkMirror().In(Set(4000L))!, caller, s, CancellationToken.None));
                (await SequenceAsync(kit)).Should().Be(todaySequence, label);
                todaySequence.Should().Be(commit ? "seed 4000, next 4000" : "seed 1000, next 1000", label);
            }
        }
        finally
        {
            await FreshAsync(kit, false);
        }
        count.Should().Be(Inputs().Count(), "every input ran");
    }

    /// <summary>
    /// A null request or caller, a missing parameter, a value of the wrong CLR type, a negative value, an unknown table and column, a
    /// column of each kind without a format, a name that is not an autonumber message, and the seed set as a member without the
    /// privileges: the shim, the model twin and the copy of today's body throw the same exception type with the same text and leave the
    /// sequence as it was (S.2f6c5a, Decision 3).
    /// </summary>
    [Fact]
    public async Task Autonumber_twins_refuse_alike()
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7000, 7099);
        await world.ForgetRangeAsync();
        var messages = kit.Services.GetRequiredService<AutoNumberMessages>();
        var caller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        try
        {
            await FreshAsync(kit, false);
            var nulls = new[]
            {
                await OutcomeAsync(() => TodaysExecuteAsync(kit, null!, caller, null)),
                await OutcomeAsync(() => messages.ExecuteAsync((OrganizationRequest)null!, caller, null, CancellationToken.None)),
                await OutcomeAsync(() => messages.ExecuteAsync((ModelRequest)null!, caller, null, CancellationToken.None)),
            };
            nulls.Distinct().Should().ContainSingle().Which.Should().StartWith(nameof(ArgumentNullException));
            var noCaller = new[]
            {
                await OutcomeAsync(() => TodaysExecuteAsync(kit, Set(1L), null!, null)),
                await OutcomeAsync(() => messages.ExecuteAsync(Set(1L), null!, null, CancellationToken.None)),
                await OutcomeAsync(() => messages.ExecuteAsync(new SdkMirror().In(Set(1L))!, null!, null, CancellationToken.None)),
            };
            noCaller.Distinct().Should().ContainSingle().Which.Should().StartWith(nameof(ArgumentNullException));

            var columns = kit.Store.GetTable(Table)!.Attributes!.Where(a => string.IsNullOrEmpty(a.AutoNumberFormat)).Select(a => a.LogicalName!).ToList();
            columns.Should().Contain([Probe.Text, Probe.Memo, Probe.Whole, Probe.Doc, Probe.Pic, "new_name", Probe.TableId, "createdon", "ownerid", "statecode"]);
            var cases = new List<(string, OrganizationRequest)>
            {
                ("no parameter", Plain("SetAutoNumberSeed")),
                ("EntityName missing", Plain("SetAutoNumberSeed", ("AttributeName", Code), ("Value", 1L))),
                ("AttributeName missing", Plain("SetAutoNumberSeed", ("EntityName", Table), ("Value", 1L))),
                ("Value missing", Plain("SetAutoNumberSeed", ("EntityName", Table), ("AttributeName", Code))),
                ("EntityName empty", Set(1L, "")),
                ("AttributeName empty", Set(1L, Table, "")),
                ("EntityName null", Set(1L, null!)),
                ("EntityName an Int32", Plain("SetAutoNumberSeed", ("EntityName", 1), ("AttributeName", Code), ("Value", 1L))),
                ("AttributeName an Int32", Plain("SetAutoNumberSeed", ("EntityName", Table), ("AttributeName", 1), ("Value", 1L))),
                ("Value null", Set(null)),
                ("Value a string", Set("3000")),
                ("Value a decimal", Set(3000m)),
                ("Value a double", Set(3000d)),
                ("Value an Int16", Set((short)3000)),
                ("Value an OptionSetValue", Set(new OptionSetValue(3000))),
                ("Value a negative Int32", Set(-1)),
                ("Value a negative Int64", Set(-5000000000L)),
                ("an unknown table", Set(1L, "new_f6c5anosuch")),
                ("an unknown column", Set(1L, Table, "new_f6c5anosuch")),
                ("GetAutoNumberSeed, no parameter", Plain("GetAutoNumberSeed")),
                ("GetAutoNumberSeed, an unknown table", Get("GetAutoNumberSeed", "new_f6c5anosuch")),
                ("GetNextAutoNumberValue, an unknown column", Get("GetNextAutoNumberValue", Table, "new_f6c5anosuch")),
                ("not an autonumber message", Get("WhoAmI")),
                ("a longer name", Get("SetAutoNumberSeeds")),
                ("no name", Get(null!)),
            };
            foreach (var column in columns)
            {
                cases.Add(("SetAutoNumberSeed, the column " + column, Set(1L, Table, column)));
                cases.Add(("GetNextAutoNumberValue, the column " + column, Get("GetNextAutoNumberValue", Table, column)));
            }
            foreach (var (label, request) in cases) await RefusedAlikeAsync(kit, messages, caller, label, request);

            var (_, oid) = await world.UserAsync("member without the privileges", "f6c5a twin other", ("prvReadAccount", Xrmd.Security.DepthMask.Basic));
            var other = await TestServices.CallerAsync(kit.Services, oid);
            await RefusedAlikeAsync(kit, messages, other, "SetAutoNumberSeed as a member without the privileges", Set(5000L));
        }
        finally
        {
            await StepsAsync(world.ForgetAsync, () => FreshAsync(kit, false));
        }
    }

    private static async Task RefusedAlikeAsync(CoreScenarioKit kit, AutoNumberMessages messages, Caller caller, string label, OrganizationRequest request)
    {
        await FreshAsync(kit, true);
        var before = await SequenceAsync(kit);
        var today = await OutcomeAsync(() => TodaysExecuteAsync(kit, Copy(request), caller, null));
        today.Should().NotBe("no fault", label);
        (await OutcomeAsync(() => messages.ExecuteAsync(Copy(request), caller, null, CancellationToken.None))).Should().Be(today, label);
        (await OutcomeAsync(() => messages.ExecuteAsync(new SdkMirror().In(Copy(request))!, caller, null, CancellationToken.None))).Should().Be(today, label);
        (await SequenceAsync(kit)).Should().Be(before, label);
    }

    // ==== the sequence ==============================================================================================================

    private static Xrmd.Model.Metadata.ColumnDefinition CodeColumn(CoreScenarioKit kit) =>
        kit.Store.GetTable(Table)!.Attributes!.First(a => a.LogicalName == Code);

    /// <summary>The sequence of <c>new_code</c> recreated at 1000 in SQL, then one value taken when <paramref name="taken"/>.</summary>
    internal static async Task FreshAsync(CoreScenarioKit kit, bool taken)
    {
        var column = CodeColumn(kit);
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        var dialect = SqlDialects.For(conn);
        await using (var reset = TestSql.Command(conn, AutoNumberSequences.ResetSql(column, 1000, dialect)))
            await reset.ExecuteNonQueryAsync();
        if (!taken) return;
        await using var next = TestSql.Command(conn, AutoNumberSequences.NextValueSql(column, dialect));
        await next.ExecuteScalarAsync();
    }

    /// <summary>The seed and the value the next Create takes, read in SQL.</summary>
    private static async Task<string> SequenceAsync(CoreScenarioKit kit)
    {
        var column = CodeColumn(kit);
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var cmd = TestSql.Command(conn, AutoNumberSequences.ReadSql(column, SqlDialects.For(conn)));
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? "seed " + I(reader.GetInt64(0)) + ", next " + I(reader.GetInt64(1)) : "none";
    }

    private static async Task InSessionAsync<T>(CoreScenarioKit kit, bool commit, Func<DataSession, Task<T>> work)
    {
        await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
        await using var tx = await conn.BeginTransactionAsync();
        await work(new DataSession(conn, tx));
        if (commit) await tx.CommitAsync();
        else await tx.RollbackAsync();
    }

    // ==== outcomes ==================================================================================================================

    /// <summary>The results in order, each key with its CLR type and value.</summary>
    private static string Results(IEnumerable<KeyValuePair<string, object?>> results) =>
        string.Join("; ", results.Select(r => r.Key + "=" + (r.Value is null ? "null" : r.Value.GetType().Name + ":" + Convert.ToString(r.Value, CultureInfo.InvariantCulture))));

    /// <summary>A fresh request of the same name with the same parameters in the same order.</summary>
    private static OrganizationRequest Copy(OrganizationRequest request)
    {
        var copy = new OrganizationRequest(request.RequestName);
        foreach (var (key, value) in request.Parameters) copy[key] = value;
        return copy;
    }

    private static async Task<string> OutcomeAsync<T>(Func<Task<T>> call)
    {
        try
        {
            await call();
            return "no fault";
        }
        catch (XrmdFaultException fault)
        {
            return $"{nameof(XrmdFaultException)}|{fault.ErrorCode}|{fault.HttpStatus}|{fault.Message}";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}|{ex.Message}";
        }
    }

    // ==== today's body, written out (the SDK member before S.2f6c5a) ================================================================

    private static readonly string[] TodaysMessages = ["SetAutoNumberSeed", "GetAutoNumberSeed", "GetNextAutoNumberValue"];

    private static async Task<OrganizationResponse> TodaysExecuteAsync(CoreScenarioKit kit, OrganizationRequest request, Caller caller, DataSession? session)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        var guard = kit.Services.GetRequiredService<SecurityGuard>();
        var factory = kit.Services.GetRequiredService<IDbConnectionFactory>();
        var ct = CancellationToken.None;
        var name = TodaysMessages.FirstOrDefault(m => string.Equals(m, request.RequestName, StringComparison.OrdinalIgnoreCase))
                   ?? throw new NotSupportedException($"Request '{request.RequestName}' is not an autonumber message.");
        var attribute = TodaysColumn(kit, request);
        if (name == "SetAutoNumberSeed")
        {
            var value = TodaysValue(request);
            await guard.DemandPrivilegeAsync(caller, PrivilegeNames.WriteAttribute, "Attributes", ct);
            await TodaysInSessionAsync(factory, session, transaction: true, async s =>
            {
                await using var cmd = s.Command(SdkAutoNumberSequences.ResetSql(attribute, value, s.Dialect));
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);
            return new SetAutoNumberSeedResponse();
        }

        long seed = 0, next = 0;
        await TodaysInSessionAsync(factory, session, transaction: false, async s =>
        {
            await using var cmd = s.Command(SdkAutoNumberSequences.ReadSql(attribute, s.Dialect));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) (seed, next) = (reader.GetInt64(0), reader.GetInt64(1));
            else (seed, next) = (AutoNumberFormat.DefaultSeed, AutoNumberFormat.DefaultSeed);
        }, ct);
        OrganizationResponse response = name == "GetAutoNumberSeed" ? new GetAutoNumberSeedResponse() : new GetNextAutoNumberValueResponse();
        if (name == "GetAutoNumberSeed") response.Results["AutoNumberSeedValue"] = seed;
        else response.Results["NextAutoNumberValue"] = next;
        return response;
    }

    private static StringAttributeMetadata TodaysColumn(CoreScenarioKit kit, OrganizationRequest request)
    {
        var entityName = TodaysText(request, "EntityName");
        var attributeName = TodaysText(request, "AttributeName");
        var entity = kit.Store.GetEntity(entityName.ToLowerInvariant())
                     ?? throw XrmdFaultException.InvalidArgument($"Entity '{entityName}' does not exist.");
        var attribute = (entity.Attributes ?? []).FirstOrDefault(a => string.Equals(a.LogicalName, attributeName, StringComparison.OrdinalIgnoreCase))
                        ?? throw XrmdFaultException.InvalidArgument($"Attribute '{attributeName}' does not exist on entity '{entity.LogicalName}'.");
        if (attribute is not StringAttributeMetadata { AutoNumberFormat: { Length: > 0 } } column)
            throw XrmdFaultException.InvalidArgument(
                $"Attribute '{entity.LogicalName}.{attribute.LogicalName}' is not an autonumber column: it has no AutoNumberFormat.");
        return column;
    }

    private static string TodaysText(OrganizationRequest request, string name) =>
        request.Parameters.TryGetValue(name, out var value) && value is string { Length: > 0 } text ? text : throw TodaysMissing(request, name);

    private static long TodaysValue(OrganizationRequest request)
    {
        if (!request.Parameters.TryGetValue("Value", out var raw) || raw is not (long or int)) throw TodaysMissing(request, "Value");
        var value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        if (value < 0) throw XrmdFaultException.InvalidArgument($"The parameter 'Value' of request '{request.RequestName}' cannot be negative ({value}).");
        return value;
    }

    private static XrmdFaultException TodaysMissing(OrganizationRequest request, string name) =>
        XrmdFaultException.InvalidArgument($"Required parameter '{name}' of request '{request.RequestName}' is missing or of the wrong type.");

    private static async Task TodaysInSessionAsync(IDbConnectionFactory factory, DataSession? session, bool transaction, Func<DataSession, Task> work,
        CancellationToken ct)
    {
        if (session is not null)
        {
            await work(session);
            return;
        }
        await using var conn = await factory.OpenAsync(ct);
        if (!transaction)
        {
            await work(new DataSession(conn, null));
            return;
        }
        await using var tx = await conn.BeginTransactionAsync(ct);
        var own = new DataSession(conn, tx);
        try
        {
            await work(own);
            await tx.CommitAsync(CancellationToken.None);
            own.Committed();
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // Already rolled back by the server: nothing is committed.
            }
            own.RolledBack();
            throw;
        }
    }
}
